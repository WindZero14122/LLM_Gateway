using System.Diagnostics;
using System.Text;
using LLMGateway.Core;
using System.Text.Json.Nodes;
using LLMGateway.Providers.WorkBuddy;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Server;

/// <summary>Serves OpenAI Responses clients through WorkBuddy's Chat-compatible gateway bridge.</summary>
public sealed record WorkBuddyResponsesCompletionResult(int StatusCode, bool IsSuccessStatusCode, UsageTokens Tokens, long? TimeToFirstMeaningfulOutputMilliseconds, string? Body, string? OAuthAccountScopeKey = null, string? FailureReason = null, WorkBuddyUpstreamError? Error = null);

public sealed class WorkBuddyResponsesAdapter(WorkBuddyChatCompletionsAdapter chatAdapter)
{
    private readonly WorkBuddyChatCompletionsAdapter _chatAdapter = chatAdapter ?? throw new ArgumentNullException(nameof(chatAdapter));

    public async Task<WorkBuddyResponsesCompletionResult> ExecuteAsync(
        HttpContext context,
        Provider provider,
        string rawJson,
        string downstreamModelId,
        string upstreamModelId,
        bool streaming,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var chatJson = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(rawJson, upstreamModelId, out var toolNames);
        if (streaming)
        {
            await using var streamBridge = new ResponsesStreamBridge(downstreamModelId, toolNames, ResponsesChatCompletionsAdapter.RequiresStructuredTextOutput(rawJson));
            var streamed = await _chatAdapter.ExecuteAsync(
                context,
                provider,
                chatJson,
                upstreamModelId,
                streaming: true,
                cancellationToken,
                streamBridge).ConfigureAwait(false);
            return new WorkBuddyResponsesCompletionResult(
                streamed.StatusCode,
                streamed.IsSuccessStatusCode,
                streamed.Tokens,
                streamed.TimeToFirstMeaningfulOutputMilliseconds,
                streamBridge.Body.Length > 0 ? streamBridge.Body : streamed.Body,
                streamed.OAuthAccountScopeKey, streamed.FailureReason, streamed.Error);
        }

        var destination = context.Response.Body;
        await using var chatBuffer = new MemoryStream();
        context.Response.Body = chatBuffer;
        WorkBuddyChatCompletionResult chatResult;
        try
        {
            chatResult = await _chatAdapter.ExecuteAsync(
                context,
                provider,
                chatJson,
                upstreamModelId,
                streaming: false,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = destination;
        }

        chatBuffer.Position = 0;
        var chatBody = await ReadBufferAsync(chatBuffer, cancellationToken).ConfigureAwait(false);
        if (!chatResult.IsSuccessStatusCode)
        {
            context.Response.StatusCode = chatResult.StatusCode;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(chatBody, cancellationToken).ConfigureAwait(false);
            return new WorkBuddyResponsesCompletionResult(chatResult.StatusCode, false, chatResult.Tokens,
                chatResult.TimeToFirstMeaningfulOutputMilliseconds, chatBody, chatResult.OAuthAccountScopeKey, chatResult.FailureReason, chatResult.Error);
        }

        return await ForwardJsonAsync(context, chatBody, downstreamModelId, toolNames, chatResult, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<WorkBuddyResponsesCompletionResult> ForwardJsonAsync(
        HttpContext context,
        string chatBody,
        string model,
        ResponsesToolNameMap toolNames,
        WorkBuddyChatCompletionResult chatResult,
        CancellationToken cancellationToken)
    {
        var converted = OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(chatBody, model, toolNames);
        context.Response.StatusCode = chatResult.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(converted, cancellationToken).ConfigureAwait(false);
        return new WorkBuddyResponsesCompletionResult(chatResult.StatusCode, true,
            OpenAiUsageParser.Parse(chatBody), chatResult.TimeToFirstMeaningfulOutputMilliseconds, converted,
            chatResult.OAuthAccountScopeKey);
    }

    private static async Task WriteEventAsync(
        StreamWriter writer,
        ServerSentEvent @event,
        StringBuilder bodyLog,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(@event.Event))
        {
            await writer.WriteLineAsync($"event: {@event.Event}".AsMemory(), cancellationToken).ConfigureAwait(false);
            if (bodyLog.Length < 1_000_000) bodyLog.Append("event: ").Append(@event.Event).Append('\n');
        }
        foreach (var line in @event.Data.Split('\n'))
        {
            await writer.WriteLineAsync($"data: {line}".AsMemory(), cancellationToken).ConfigureAwait(false);
            if (bodyLog.Length < 1_000_000) bodyLog.Append("data: ").Append(line).Append('\n');
        }
        await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        if (bodyLog.Length < 1_000_000) bodyLog.Append('\n');
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadBufferAsync(Stream buffer, CancellationToken cancellationToken)
    {
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class ResponsesStreamBridge(string model, ResponsesToolNameMap toolNames, bool failEmptyCompletion = false) : IWorkBuddyChatStreamBridge, IAsyncDisposable
    {
        private readonly ChatCompletionsResponsesStreamAdapter _adapter = new(model, toolNames, failEmptyCompletion,
            requireTrustedFinish: true, collectTrailingUsage: true);
        private readonly StringBuilder _bodyLog = new(16 * 1024);
        private StreamWriter? _writer;

        public string Body => _bodyLog.ToString();
        public bool HasError => _adapter.HasError;

        public async Task StartAsync(HttpContext context, CancellationToken cancellationToken)
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            _writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
            foreach (var @event in _adapter.Start())
            {
                await WriteEventAsync(_writer, @event, _bodyLog, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task WriteChatChunkAsync(string chunk, CancellationToken cancellationToken)
        {
            var writer = _writer ?? throw new InvalidOperationException("The Responses stream has not started.");
            foreach (var @event in _adapter.Convert(new ServerSentEvent(chunk)))
            {
                await WriteEventAsync(writer, @event, _bodyLog, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task FailAsync(WorkBuddyUpstreamError error, CancellationToken cancellationToken)
        {
            var writer = _writer ?? throw new InvalidOperationException("The Responses stream has not started.");
            foreach (var evt in _adapter.Fail(error.Message, error.GatewayCode))
            {
                var node = JsonNode.Parse(evt.Data)!.AsObject();
                node["response"]!["error"] = error.ToErrorObject();
                await WriteEventAsync(writer, evt with { Data = node.ToJsonString() }, _bodyLog, cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_writer is { } writer)
            {
                _writer = null;
                await writer.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            var writer = _writer;
            if (writer is null) return;
            foreach (var @event in _adapter.Complete())
            {
                await WriteEventAsync(writer, @event, _bodyLog, cancellationToken).ConfigureAwait(false);
            }
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            await writer.DisposeAsync().ConfigureAwait(false);
            _writer = null;
        }
    }
}
