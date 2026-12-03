using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

public sealed record ResponsesChatCompletionsResult(
    int StatusCode,
    bool IsSuccessStatusCode,
    UsageTokens Tokens,
    long? TimeToFirstMeaningfulOutputMilliseconds,
    string? Body,
    string? OAuthAccountScopeKey = null);

/// <summary>
/// Keeps the public Responses contract while calling an API-key provider that
/// only exposes Chat Completions. The provider never receives the downstream
/// Responses JSON and the client never sees the upstream Chat shape.
/// </summary>
public sealed class ResponsesChatCompletionsAdapter(IUpstreamClient upstreamClient)
{
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));

    public async Task<ResponsesChatCompletionsResult> ExecuteAsync(
        HttpContext context,
        Provider provider,
        string rawJson,
        string downstreamModelId,
        string upstreamModelId,
        string apiKey,
        bool streaming,
        CancellationToken cancellationToken = default,
        string? providerCredentialId = null,
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null,
        UpstreamAttemptCollector? attemptCollector = null,
        int? providerCredentialRevision = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(downstreamModelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        var chatJson = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(rawJson, upstreamModelId, out var toolNames);
        chatJson = ProviderUpstreamRequestFactory.AdaptChatRequest(provider, chatJson);
        var request = new UpstreamRequest(
            ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider),
            apiKey,
            chatJson,
            streaming,
            ProviderUpstreamRequestFactory.UpstreamHeaders(provider, context.Request.Headers, context.TraceIdentifier, chatJson),
            UpstreamAuthentication.Bearer,
            new UpstreamExecutionContext(provider.Kind, provider.BaseUrl, upstreamModelId, UpstreamProtocol.ChatCompletions,
                AllowRetry: true, ProviderCredentialId: providerCredentialId,
                AuthenticationFailoverResolver: authenticationFailoverResolver,
                AttemptCollector: attemptCollector,
                ProviderId: provider.Id,
                ProviderCredentialRevision: providerCredentialRevision,
                ProviderProtocol: provider.Protocol));
        await using var response = await _upstreamClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.Message.Content.Headers.ContentType?.ToString() ?? "application/json";
            var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
            await context.Response.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            return new ResponsesChatCompletionsResult(response.StatusCode, false, UsageTokens.Unknown, null, body);
        }

        return streaming
            ? await ForwardStreamingAsync(
                context,
                response,
                provider,
                downstreamModelId,
                toolNames,
                RequiresStructuredTextOutput(rawJson),
                cancellationToken).ConfigureAwait(false)
            : await ForwardJsonAsync(context, response, provider, downstreamModelId, toolNames, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ResponsesChatCompletionsResult> ForwardJsonAsync(
        HttpContext context,
        UpstreamResponse response,
        Provider provider,
        string downstreamModelId,
        ResponsesToolNameMap toolNames,
        CancellationToken cancellationToken)
    {
        var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
        body = ProviderUpstreamRequestFactory.AdaptChatResponse(provider, body);
        var converted = OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(body, downstreamModelId, toolNames);
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(converted, cancellationToken).ConfigureAwait(false);
        return new ResponsesChatCompletionsResult(
            response.StatusCode,
            true,
            OpenAiUsageParser.Parse(body),
            null,
            converted);
    }

    private static async Task<ResponsesChatCompletionsResult> ForwardStreamingAsync(
        HttpContext context,
        UpstreamResponse response,
        Provider provider,
        string downstreamModelId,
        ResponsesToolNameMap toolNames,
        bool promoteReasoningAsTextFallback,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        var adapter = new ChatCompletionsResponsesStreamAdapter(downstreamModelId, toolNames, promoteReasoningAsTextFallback,
            requireTrustedFinish: true, collectTrailingUsage: true);
        var stopwatch = Stopwatch.StartNew();
        long? ttft = null;
        int? failureStatus = null;
        var bodyLog = new StringBuilder(32 * 1024);
        await using var upstreamStream = await response.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limitedStream = UpstreamResponseReader.Limit(upstreamStream);
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);

        foreach (var @event in adapter.Start())
        {
            await WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(limitedStream, cancellationToken))
            {
                var normalizedEvent = upstreamEvent with
                {
                    Data = ProviderUpstreamRequestFactory.AdaptChatStreamingData(provider, upstreamEvent.Data)
                };
                foreach (var @event in adapter.Convert(normalizedEvent))
                {
                    if (ttft is null && IsMeaningfulEvent(@event.Data))
                    {
                        ttft = stopwatch.ElapsedMilliseconds;
                    }

                    await WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
                }
                if (adapter.IsFinished) break;
            }
        }
        catch (Exception exception) when (adapter.HasTrustedFinish && !context.RequestAborted.IsCancellationRequested &&
            exception is IOException or HttpRequestException or OperationCanceledException)
        {
            // finish_reason proves completion. An optional usage tail may close
            // or time out; it must not undo the already completed model output.
        }
        catch (Exception exception) when (!context.RequestAborted.IsCancellationRequested &&
            exception is IOException or HttpRequestException or OperationCanceledException)
        {
            // The provider deadline may already be cancelled. The downstream
            // connection has its own lifetime and still needs a terminal event.
            var timedOut = exception is OperationCanceledException;
            failureStatus = timedOut ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway;
            foreach (var @event in adapter.Fail(
                timedOut ? "The upstream Chat Completions request timed out before completing. Check the provider request timeout."
                    : "The upstream Chat Completions connection closed before completing.",
                timedOut ? "upstream_timeout" : "upstream_stream_incomplete"))
            {
                await WriteEventAsync(writer, @event, bodyLog, context.RequestAborted).ConfigureAwait(false);
            }
        }

        foreach (var @event in adapter.Complete())
        {
            await WriteEventAsync(writer, @event, bodyLog, context.RequestAborted).ConfigureAwait(false);
        }

        return new ResponsesChatCompletionsResult(
            failureStatus ?? (adapter.HasError ? StatusCodes.Status502BadGateway : response.StatusCode),
            !adapter.HasError,
            adapter.Tokens,
            ttft,
            bodyLog.ToString());
    }

    private static async Task WriteEventAsync(StreamWriter writer, ServerSentEvent @event, StringBuilder bodyLog, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(@event.Event))
        {
            await writer.WriteLineAsync($"event: {@event.Event}".AsMemory(), cancellationToken).ConfigureAwait(false);
            AppendLog(bodyLog, "event: ", @event.Event);
        }

        if (!string.IsNullOrEmpty(@event.Id))
        {
            await writer.WriteLineAsync($"id: {@event.Id}".AsMemory(), cancellationToken).ConfigureAwait(false);
            AppendLog(bodyLog, "id: ", @event.Id);
        }

        foreach (var line in @event.Data.Split('\n'))
        {
            await writer.WriteLineAsync($"data: {line}".AsMemory(), cancellationToken).ConfigureAwait(false);
            AppendLog(bodyLog, "data: ", line);
        }

        await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        if (bodyLog.Length < 1_000_000) bodyLog.Append('\n');
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsMeaningfulEvent(string data)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            return ReadString(document.RootElement, "type") is "response.output_text.delta" or "response.function_call_arguments.delta";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement root, string propertyName)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static bool RequiresStructuredTextOutput(string rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.Object &&
                text.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object &&
                ReadString(format, "type") is "json_schema" or "json_object")
            {
                return true;
            }

            return root.TryGetProperty("response_format", out var responseFormat) &&
                   responseFormat.ValueKind == JsonValueKind.Object &&
                   ReadString(responseFormat, "type") is "json_schema" or "json_object";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void AppendLog(StringBuilder log, string prefix, string value)
    {
        if (log.Length < 1_000_000) log.Append(prefix).Append(value).Append('\n');
    }
}
