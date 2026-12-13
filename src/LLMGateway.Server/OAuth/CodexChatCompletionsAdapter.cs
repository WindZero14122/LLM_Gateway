using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server.OAuth;

public sealed record CodexChatCompletionResult(
    int StatusCode,
    bool IsSuccessStatusCode,
    UsageTokens Tokens,
    long? TimeToFirstMeaningfulOutputMilliseconds,
    string? Body,
    string? OAuthAccountScopeKey = null,
    IReadOnlyList<UpstreamTransportAttempt>? TransportAttempts = null,
    string? FailureReason = null);

/// <summary>
/// Executes a Chat Completions request against the Codex Responses endpoint and
/// converts the result back to the downstream Chat Completions contract.
/// </summary>
public sealed class CodexChatCompletionsAdapter(
    ICodexResponsesExecutor executor,
    CodexAccountResolver accountResolver)
{
    private readonly ICodexResponsesExecutor _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    private readonly CodexAccountResolver _accountResolver = accountResolver ?? throw new ArgumentNullException(nameof(accountResolver));

    public async Task<CodexChatCompletionResult> ExecuteAsync(
        HttpContext context,
        Provider provider,
        string rawJson,
        string upstreamModelId,
        bool streaming,
        CancellationToken cancellationToken = default,
        bool useFastMode = false,
        bool allowTransportRetry = true,
        CodexExecutionCapture? executionCapture = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModelId);

        var accountId = await _accountResolver
            .ResolveAsync(provider, CodexClientToken.GetAuthenticated(context), cancellationToken)
            .ConfigureAwait(false);
        if (accountId is null)
        {
            throw new OAuthTokenException("oauth_account_missing", "The Codex OAuth account is not configured.");
        }

        var responsesJson = OpenAiProtocolAdapter.ChatCompletionsToResponses(
            rawJson, upstreamModelId, out var downstreamModelId, out var includeUsage);
        executionCapture ??= new CodexExecutionCapture();
        await using var response = await _executor.ExecuteAsync(
            provider,
            accountId,
            responsesJson,
            streaming,
            useFastMode,
            allowTransportRetry,
            executionCapture,
            sessionId: CodexSessionAffinity.Resolve(rawJson, name => context.Request.Headers[name].FirstOrDefault()),
            forwardedHeaders: ResponsesEndpoint.ReadCodexForwardedHeaders(context.Request.Headers),
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.Message.Content.Headers.ContentType?.ToString() ?? "application/json";
            var errorBody = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
            await context.Response.WriteAsync(errorBody, cancellationToken).ConfigureAwait(false);
            return new CodexChatCompletionResult(
                response.StatusCode,
                false,
                UsageTokens.Unknown,
                null,
                errorBody,
                executionCapture.OAuthAccountScopeKey,
                executionCapture.Attempts.Attempts,
                executionCapture.FailureReason);
        }

        return streaming
            ? await ForwardStreamingAsync(
                context,
                response,
                downstreamModelId,
                includeUsage,
                executionCapture.OAuthAccountScopeKey,
                executionCapture.Attempts.Attempts,
                executionCapture.FailureReason,
                cancellationToken).ConfigureAwait(false)
            : await ForwardJsonAsync(
                context,
                response,
                rawJson,
                executionCapture.OAuthAccountScopeKey,
                executionCapture.Attempts.Attempts,
                executionCapture.FailureReason,
                cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<CodexChatCompletionResult> ForwardJsonAsync(
        HttpContext context,
        UpstreamResponse response,
        string rawChatRequest,
        string? oauthAccountScopeKey,
        IReadOnlyList<UpstreamTransportAttempt>? transportAttempts,
        string? failureReason,
        CancellationToken cancellationToken)
    {
        var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
        var downstreamModelId = TryReadModel(rawChatRequest) ?? "unknown_model";
        var converted = OpenAiProtocolAdapter.ResponsesToChatCompletions(body, downstreamModelId);
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(converted, cancellationToken).ConfigureAwait(false);
        return new CodexChatCompletionResult(
            response.StatusCode,
            true,
            OpenAiUsageParser.Parse(body),
            null,
            converted,
            oauthAccountScopeKey,
            transportAttempts,
            failureReason);
    }

    internal static async Task<CodexChatCompletionResult> ForwardStreamingAsync(
        HttpContext context,
        UpstreamResponse response,
        string downstreamModelId,
        bool includeUsage,
        string? oauthAccountScopeKey,
        IReadOnlyList<UpstreamTransportAttempt>? transportAttempts,
        string? failureReason,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = response.StatusCode;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        var adapter = new ResponsesChatCompletionStreamAdapter(downstreamModelId, requireTrustedTerminal: true, includeUsage: includeUsage);
        var turnBoundary = context.Features.Get<RaceResponsesTurnBoundary>();
        var stopwatch = Stopwatch.StartNew();
        long? ttft = null;
        var bodyLog = new StringBuilder(32 * 1024);
        await using var upstreamStream = await response.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limitedStream = UpstreamResponseReader.Limit(upstreamStream);
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);

        foreach (var @event in adapter.Start())
        {
            await SseResponseWriter.WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
        }

        await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(limitedStream, cancellationToken))
        {
            var events = adapter.Convert(upstreamEvent);
            foreach (var @event in events)
            {
                if (turnBoundary is not null && adapter.EndTurn is { } endTurn)
                    turnBoundary.EndTurn = endTurn;
                if (ttft is null && OpenAiStreamSignals.IsMeaningfulChatDelta(@event.Data))
                {
                    ttft = stopwatch.ElapsedMilliseconds;
                }

                await SseResponseWriter.WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
            }
            // A completed or failed stream has already been flushed. Do not wait for transport EOF.
            if (events.Count > 0 && events[^1].IsDone) break;
        }

        foreach (var @event in adapter.Complete())
        {
            await SseResponseWriter.WriteEventAsync(writer, @event, bodyLog, cancellationToken).ConfigureAwait(false);
        }

        return new CodexChatCompletionResult(
            adapter.HasError ? StatusCodes.Status502BadGateway : response.StatusCode,
            !adapter.HasError,
            adapter.Tokens,
            ttft,
            bodyLog.ToString(),
            oauthAccountScopeKey,
            transportAttempts,
            failureReason);
    }

    private static string? TryReadModel(string rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return document.RootElement.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
                ? model.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
