using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.Compatibility;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Server.OAuth;

public sealed record AntigravityChatCompletionResult(
    int StatusCode,
    bool IsSuccessStatusCode,
    UsageTokens Tokens,
    long? TimeToFirstMeaningfulOutputMilliseconds,
    string? Body,
    string? OAuthAccountScopeKey = null,
    AntigravityFailureInfo? Failure = null,
    int SendAttempts = 1,
    string? FailureReason = null);

public interface IAntigravityChatStreamBridge
{
    string Body { get; }
    bool HasError { get; }
    Task StartAsync(HttpContext context, CancellationToken cancellationToken);
    Task WriteChatChunkAsync(string chunk, CancellationToken cancellationToken);
    Task ReportErrorAsync(AntigravityProtocolException exception, CancellationToken cancellationToken);
    Task CompleteAsync(CancellationToken cancellationToken);
}

/// <summary>Executes OpenAI Chat Completions through Antigravity OAuth and Cloud Code Assist.</summary>
public sealed class AntigravityChatCompletionsAdapter(
    IHttpClientFactory httpClientFactory,
    AntigravityOAuthAccountResolver accountResolver,
    IOAuthTokenCoordinator tokenCoordinator,
    AntigravityOAuthOptions oauthOptions,
    ILogger<AntigravityChatCompletionsAdapter>? logger = null,
    AntigravityThoughtSignatureStore? thoughtSignatureStore = null,
    AntigravityCodexInstructionNormalizer? instructionNormalizer = null)
{
    // CPA routes consumer-account inference to daily; cloudcode-pa is used for
    // account/project discovery and is not the default inference endpoint.
    private const string GenerateContentEndpoint = "https://daily-cloudcode-pa.googleapis.com/v1internal:generateContent";
    private const string StreamGenerateContentEndpoint = "https://daily-cloudcode-pa.googleapis.com/v1internal:streamGenerateContent?alt=sse";
    private static readonly TimeSpan MaxTransient429RetryDelay = TimeSpan.FromSeconds(3);
    private const int MaxTransient429Attempts = 3;
    private const int MaxSendAttempts = 3;
    private static readonly TimeSpan FirstFallback429RetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    private readonly AntigravityOAuthAccountResolver _accountResolver = accountResolver ?? throw new ArgumentNullException(nameof(accountResolver));
    private readonly IOAuthTokenCoordinator _tokenCoordinator = tokenCoordinator ?? throw new ArgumentNullException(nameof(tokenCoordinator));
    private readonly AntigravityOAuthOptions _oauthOptions = oauthOptions ?? throw new ArgumentNullException(nameof(oauthOptions));
    private readonly ILogger<AntigravityChatCompletionsAdapter>? _logger = logger;
    private readonly AntigravityThoughtSignatureStore _thoughtSignatureStore = thoughtSignatureStore ?? new AntigravityThoughtSignatureStore();
    private readonly AntigravityCodexInstructionNormalizer _instructionNormalizer = instructionNormalizer ?? AntigravityCodexInstructionNormalizer.Default;

    public async Task<AntigravityChatCompletionResult> ExecuteAsync(
        HttpContext context,
        Provider provider,
        string rawJson,
        string upstreamModelId,
        bool streaming,
        CancellationToken cancellationToken = default,
        IAntigravityChatStreamBridge? streamBridge = null,
        bool allowTransient429Retry = true,
        bool allowTransportRetry = true,
        AntigravityExecutionCapture? executionCapture = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModelId);

        var instructionNormalization = _instructionNormalizer.NormalizeChatRequest(rawJson);
        rawJson = instructionNormalization.RequestJson;
        if (instructionNormalization.Status == AntigravityInstructionNormalizationStatus.Replaced)
        {
            _logger?.LogInformation(
                "Antigravity instruction compatibility applied provider={ProviderId} model={ModelId} request={RequestId} replacements={ReplacementCount} beforeChars={BeforeChars} afterChars={AfterChars}",
                provider.Id,
                upstreamModelId,
                context.TraceIdentifier,
                instructionNormalization.ReplacedCount,
                instructionNormalization.BeforeChars,
                instructionNormalization.AfterChars);
        }

        var lease = await _accountResolver.ResolveAsync(provider, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            throw new OAuthTokenException("oauth_account_missing", "The Antigravity OAuth account is not configured.");
        }

        var projectId = lease.Metadata?.GetValueOrDefault("projectId");
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new OAuthTokenException("oauth_project_missing", "The Antigravity account is missing its Cloud Code Assist project ID; sign in again.");
        }

        var accountScopeKey = OAuthAccountScopeKey.FromAntigravitySubject(lease.AccountSubjectId);
        if (accountScopeKey is not null) Diagnostics.DiagnosticSession.Current?.Set("auth.upstream_account.sha256", Diagnostics.DiagnosticSession.Fingerprint(accountScopeKey));
        if (executionCapture is not null)
        {
            executionCapture.OAuthAccountScopeKey = accountScopeKey;
        }
        // Claude-backed Antigravity models use the SSE endpoint even when the
        // downstream caller asks for a non-streaming Chat/Responses result.
        var claudeModel = upstreamModelId.Contains("claude", StringComparison.OrdinalIgnoreCase);
        var argonModel = AntigravityRequestAdapter.IsArgonModel(upstreamModelId);
        var upstreamStreaming = streaming || claudeModel || argonModel;
        var sendBudget = new AntigravitySendBudget(MaxSendAttempts);
        var sendResult = await SendAsync(provider, lease, projectId, rawJson, upstreamModelId, upstreamStreaming,
            accountScopeKey, sendBudget, cancellationToken, allowTransportRetry: allowTransportRetry,
            executionCapture: executionCapture).ConfigureAwait(false);
        var failure = (AntigravityFailureInfo?)null;
        try
        {
            while (!sendResult.Response.IsSuccessStatusCode)
            {
                var errorBody = await UpstreamResponseReader.ReadUtf8StringAsync(sendResult.Response.Content, cancellationToken).ConfigureAwait(false);
                if (IsRateLimited(sendResult.Response))
                {
                    if (executionCapture is not null)
                    {
                        executionCapture.RawResponseBody = errorBody;
                    }
                    failure = AntigravityUpstreamErrorParser.Parse(sendResult.Response, errorBody);
                    var retryDelay = allowTransient429Retry && sendBudget.HasRemaining
                        ? GetTransient429RetryDelay(sendBudget.Attempts, failure)
                        : null;
                    if (retryDelay is { } delay)
                    {
                        LogRateLimitDecision(context, provider, upstreamModelId, failure, sendBudget.Attempts, willRetry: true);
                        sendResult.Response.Dispose();
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        sendResult = await SendAsync(provider, sendResult.Lease, projectId, rawJson, upstreamModelId,
                            upstreamStreaming, accountScopeKey, sendBudget, cancellationToken,
                            allowUnauthorizedRetry: false, allowTransportRetry: allowTransportRetry,
                            executionCapture: executionCapture).ConfigureAwait(false);
                        failure = null;
                        continue;
                    }

                    LogRateLimitDecision(context, provider, upstreamModelId, failure, sendBudget.Attempts, willRetry: false);
                    var safeBody = await WriteRateLimitErrorAsync(context, failure, cancellationToken).ConfigureAwait(false);
                    return new AntigravityChatCompletionResult(
                        StatusCodes.Status429TooManyRequests,
                        false,
                        UsageTokens.Unknown,
                        null,
                        safeBody,
                        null,
                        failure,
                        sendBudget.Attempts,
                        failure.Kind.ToString());
                }

                if (executionCapture is not null)
                {
                    executionCapture.RawResponseBody = errorBody;
                }
                context.Response.StatusCode = (int)sendResult.Response.StatusCode;
                context.Response.ContentType = sendResult.Response.Content.Headers.ContentType?.ToString() ?? "application/json";
                await context.Response.WriteAsync(errorBody, cancellationToken).ConfigureAwait(false);
                return new AntigravityChatCompletionResult(
                    (int)sendResult.Response.StatusCode,
                    false,
                    UsageTokens.Unknown,
                    null,
                    errorBody,
                    accountScopeKey,
                    null,
                    sendBudget.Attempts,
                    "upstream_http_error");
            }

            var response = sendResult.Response;
            var result = streaming
                ? await ForwardStreamingAsync(context, response, provider.Id, upstreamModelId, accountScopeKey,
                    cancellationToken, streamBridge, executionCapture).ConfigureAwait(false)
                : (claudeModel || argonModel)
                    ? await ForwardNonStreamingSseAsync(context, response, provider.Id, upstreamModelId, accountScopeKey,
                        cancellationToken, executionCapture).ConfigureAwait(false)
                    : await ForwardJsonAsync(context, response, provider.Id, upstreamModelId, accountScopeKey,
                        cancellationToken, executionCapture).ConfigureAwait(false);
            return result with
            {
                OAuthAccountScopeKey = accountScopeKey,
                Failure = null,
                SendAttempts = sendBudget.Attempts
            };
        }
        finally
        {
            sendResult.Response.Dispose();
        }
    }

    private static TimeSpan? GetTransient429RetryDelay(int attemptsAlreadyMade, AntigravityFailureInfo failure)
    {
        if (!failure.IsRetryableRateLimit || attemptsAlreadyMade >= MaxTransient429Attempts)
        {
            return null;
        }

        if (failure.RetryAfter is { } retryAfter)
        {
            return retryAfter > TimeSpan.Zero && retryAfter <= MaxTransient429RetryDelay
                ? retryAfter
                : null;
        }

        // Cloud Code sometimes returns RESOURCE_EXHAUSTED without RetryInfo.
        // Keep the retry bounded so the downstream client does not exhaust its
        // own retry budget while the upstream per-minute window recovers.
        var multiplier = 1 << Math.Max(0, attemptsAlreadyMade - 1);
        return TimeSpan.FromMilliseconds(FirstFallback429RetryDelay.TotalMilliseconds * multiplier);
    }

    private async Task<(HttpResponseMessage Response, OAuthAccessTokenLease Lease, int Attempts)> SendAsync(
        Provider provider,
        OAuthAccessTokenLease lease,
        string projectId,
        string rawJson,
        string upstreamModelId,
        bool streaming,
        string? accountScopeKey,
        AntigravitySendBudget sendBudget,
        CancellationToken cancellationToken,
        bool allowUnauthorizedRetry = true,
        bool allowTransportRetry = true,
        AntigravityExecutionCapture? executionCapture = null)
    {
        var client = _httpClientFactory.CreateClient("AntigravityApi");
        var unauthorizedRetryUsed = false;
        while (true)
        {
            var requestJson = OpenAiRequestJson.ReplaceModelId(rawJson, upstreamModelId);
            requestJson = _thoughtSignatureStore.Apply(provider.Id, upstreamModelId, accountScopeKey, requestJson);
            var envelope = AntigravityRequestAdapter.ChatCompletionsToAntigravity(
                requestJson,
                projectId,
                "agent-" + Guid.NewGuid().ToString("D"));
            if (executionCapture is not null)
            {
                executionCapture.RawRequestJson = envelope;
            }
            if (AntigravityRequestAdapter.IsArgonModel(upstreamModelId))
            {
                using var wireDocument = JsonDocument.Parse(envelope);
                var wireRoot = wireDocument.RootElement;
                Diagnostics.DiagnosticSession.Current?.Set("antigravity.wire_model", wireRoot.GetProperty("model").GetString());
                Diagnostics.DiagnosticSession.Current?.Set("antigravity.thinking_level", wireRoot.GetProperty("request").GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
                Diagnostics.DiagnosticSession.Current?.Set("antigravity.upstream_method", streaming ? "streamGenerateContent" : "generateContent");
            }
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                streaming ? StreamGenerateContentEndpoint : GenerateContentEndpoint)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", lease.AccessToken);
            request.Headers.TryAddWithoutValidation("User-Agent", _oauthOptions.UserAgent);
            request.Headers.Accept.ParseAdd(streaming ? "text/event-stream" : "application/json");

            if (!sendBudget.TryBegin(out var attemptIndex))
            {
                throw new AntigravityTransportException(
                    "antigravity_transport_failed",
                    "The Antigravity upstream send budget was exhausted.",
                    sendBudget.Attempts,
                    new HttpRequestException("The Antigravity upstream send budget was exhausted."),
                    executionCapture?.Attempts.Attempts);
            }

            var stopwatch = Stopwatch.StartNew();
            var observe = LLMGateway.Core.Diagnostics.DiagnosticExecution.Current?.BeginAttempt(
                "AntigravityOAuth", request.RequestUri!.AbsoluteUri, upstreamModelId, "Antigravity", requestJson);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or HttpIOException)
            {
                observe?.Invoke(0, stopwatch.ElapsedMilliseconds, exception.GetType().Name, null);
                var responseEnded = IsResponseEnded(exception);
                executionCapture?.Attempts.Add(new UpstreamTransportAttempt(
                    attemptIndex, 0, stopwatch.ElapsedMilliseconds,
                    responseEnded ? HttpRequestError.ResponseEnded.ToString() : GetTransportFailureReason(exception),
                    OAuthAccountScopeKey: accountScopeKey));
                var reason = responseEnded ? HttpRequestError.ResponseEnded.ToString() : GetTransportFailureReason(exception);
                executionCapture?.FailureReason = reason;
                if (allowTransportRetry && responseEnded && sendBudget.HasRemaining)
                {
                    var delay = TimeSpan.FromSeconds(Math.Clamp(attemptIndex, 1, 2));
                    _logger?.LogWarning(exception,
                        "Antigravity upstream response ended before headers; retrying provider={ProviderId} model={ModelId} attempt={Attempt}/{MaxAttempts} delayMs={DelayMs}",
                        provider.Id, upstreamModelId, attemptIndex, MaxSendAttempts, delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new AntigravityTransportException(
                    "antigravity_transport_failed",
                    "The Antigravity upstream request could not be completed.",
                    sendBudget.Attempts,
                    exception,
                    executionCapture?.Attempts.Attempts);
            }

            observe?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, null,
                response.Headers.TryGetValues("x-request-id", out var traceIds) ? traceIds.FirstOrDefault() : null);
            executionCapture?.Attempts.Add(new UpstreamTransportAttempt(
                attemptIndex, (int)response.StatusCode, stopwatch.ElapsedMilliseconds,
                OAuthAccountScopeKey: accountScopeKey));
            executionCapture?.FailureReason = response.IsSuccessStatusCode ? null : "upstream_http_error";
            if (response.StatusCode != HttpStatusCode.Unauthorized || !allowUnauthorizedRetry || unauthorizedRetryUsed)
            {
                return (response, lease, sendBudget.Attempts);
            }

            if (!sendBudget.HasRemaining)
            {
                return (response, lease, sendBudget.Attempts);
            }

            response.Dispose();
            if (string.IsNullOrWhiteSpace(lease.AccountSubjectId))
            {
                throw new OAuthTokenException("antigravity_account_identity_missing", "The Antigravity account identity could not be verified for a retry.");
            }
            var currentLease = await _accountResolver.ResolveAsync(provider, cancellationToken).ConfigureAwait(false);
            if (currentLease is null ||
                !string.Equals(currentLease.AccountSubjectId, lease.AccountSubjectId, StringComparison.Ordinal))
            {
                throw new OAuthTokenException("antigravity_account_changed", "The Antigravity account changed during the request.");
            }
            lease = currentLease;
            await _tokenCoordinator.InvalidateAsync(lease.AccountId, OAuthInvalidationReason.AccessTokenRejected, cancellationToken).ConfigureAwait(false);
            lease = await _tokenCoordinator.AcquireAsync(lease.AccountId, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(lease.AccountSubjectId, currentLease.AccountSubjectId, StringComparison.Ordinal))
            {
                throw new OAuthTokenException("antigravity_account_changed", "The Antigravity account changed during the request.");
            }
            projectId = lease.Metadata?.GetValueOrDefault("projectId") ?? projectId;
            unauthorizedRetryUsed = true;
        }
    }

    private sealed class AntigravitySendBudget(int maximumAttempts)
    {
        public int Attempts { get; private set; }
        public bool HasRemaining => Attempts < maximumAttempts;

        public bool TryBegin(out int attemptIndex)
        {
            if (!HasRemaining)
            {
                attemptIndex = Attempts;
                return false;
            }

            attemptIndex = ++Attempts;
            return true;
        }
    }

    private static bool IsResponseEnded(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException requestException && requestException.HttpRequestError == HttpRequestError.ResponseEnded)
            {
                return true;
            }

            if (current is HttpIOException ioException && ioException.HttpRequestError == HttpRequestError.ResponseEnded)
            {
                return true;
            }
        }

        return false;
    }

    private static string GetTransportFailureReason(Exception exception)
        => exception is HttpRequestException requestException
            ? requestException.HttpRequestError.ToString()
            : exception.GetType().Name;

    private static bool IsRateLimited(HttpResponseMessage response)
        => response.StatusCode == HttpStatusCode.TooManyRequests;

    private static async Task<string> WriteRateLimitErrorAsync(
        HttpContext context,
        AntigravityFailureInfo failure,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.ContentType = "application/json";
        if (failure.RetryAfter is { } retryAfter)
        {
            var seconds = (long)Math.Ceiling(retryAfter.TotalSeconds);
            if (seconds > 0 && seconds <= (long)TimeSpan.FromDays(1).TotalSeconds)
            {
                context.Response.Headers["Retry-After"] = seconds.ToString(CultureInfo.InvariantCulture);
            }
        }

        var body = CreateRateLimitErrorBody(failure);
        await context.Response.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        return body;
    }

    private static string CreateRateLimitErrorBody(AntigravityFailureInfo failure)
    {
        var (message, code) = failure.Kind switch
        {
            AntigravityFailureKind.QuotaExhausted =>
                ("Antigravity quota is exhausted for this OAuth account. Retry later or check the account quota.", "antigravity_quota_exhausted"),
            AntigravityFailureKind.CapacityExhausted =>
                ("Antigravity is temporarily at capacity for this model. Retry later.", "antigravity_capacity_exhausted"),
            _ =>
                ("Antigravity is rate limiting this OAuth account. Retry after the upstream-requested delay.", "antigravity_rate_limited")
        };
        return JsonSerializer.Serialize(OpenAiApiErrorResponse.Create(message, code, "rate_limit_error"));
    }

    private void LogRateLimitDecision(
        HttpContext context,
        Provider provider,
        string upstreamModelId,
        AntigravityFailureInfo failure,
        int sendAttempt,
        bool willRetry)
    {
        _logger?.LogInformation(
            "Antigravity rate-limit response provider={ProviderId} model={ModelId} request={RequestId} kind={FailureKind} upstreamStatus={UpstreamStatus} retryAfterSeconds={RetryAfterSeconds} sendAttempt={SendAttempt} action={Action}",
            provider.Id,
            upstreamModelId,
            context.TraceIdentifier,
            failure.Kind,
            failure.UpstreamStatus ?? "UNKNOWN",
            failure.RetryAfter?.TotalSeconds,
            sendAttempt,
            willRetry ? "retry" : "return");
    }

    private async Task<AntigravityChatCompletionResult> ForwardJsonAsync(
        HttpContext context,
        HttpResponseMessage response,
        string providerId,
        string model,
        string? accountScopeKey,
        CancellationToken cancellationToken,
        AntigravityExecutionCapture? executionCapture = null)
    {
        var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (executionCapture is not null)
        {
            executionCapture.RawResponseBody = body;
        }
        string converted;
        try
        {
            converted = AntigravityResponseAdapter.AntigravityResponseToChatCompletions(body, model);
        }
        catch (AntigravityProtocolException exception)
        {
            return await WriteAdapterErrorAsync(context, exception, cancellationToken).ConfigureAwait(false);
        }

        _thoughtSignatureStore.Remember(providerId, model, accountScopeKey, converted);
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(converted, cancellationToken).ConfigureAwait(false);
        return new AntigravityChatCompletionResult(
            (int)response.StatusCode,
            true,
            OpenAiUsageParser.Parse(converted),
            null,
            converted);
    }

    private async Task<AntigravityChatCompletionResult> ForwardNonStreamingSseAsync(
        HttpContext context,
        HttpResponseMessage response,
        string providerId,
        string model,
        string? accountScopeKey,
        CancellationToken cancellationToken,
        AntigravityExecutionCapture? executionCapture = null)
    {
        var events = new List<string>();
        var rawResponse = new StringBuilder(16 * 1024);
        var stopwatch = Stopwatch.StartNew();
        long? ttft = null;
        await using var upstream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limited = UpstreamResponseReader.Limit(upstream);
        await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(limited, cancellationToken).ConfigureAwait(false))
        {
            if (upstreamEvent.IsDone) break;
            events.Add(upstreamEvent.Data);
            AppendRawUpstreamEvent(rawResponse, upstreamEvent);
            if (ttft is null)
            {
                try
                {
                    var chunk = AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(upstreamEvent.Data, model);
                    if (IsMeaningfulChunk(chunk)) ttft = stopwatch.ElapsedMilliseconds;
                }
                catch (AntigravityProtocolException exception)
                {
                    if (executionCapture is not null)
                    {
                        executionCapture.RawResponseBody = rawResponse.ToString();
                    }
                    return await WriteAdapterErrorAsync(context, exception, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (executionCapture is not null)
        {
            executionCapture.RawResponseBody = rawResponse.ToString();
        }

        string converted;
        try
        {
            converted = AntigravityResponseAdapter.AntigravitySseEventsToChatCompletions(events, model);
        }
        catch (AntigravityProtocolException exception)
        {
            return await WriteAdapterErrorAsync(context, exception, cancellationToken).ConfigureAwait(false);
        }

        _thoughtSignatureStore.Remember(providerId, model, accountScopeKey, converted);
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(converted, cancellationToken).ConfigureAwait(false);
        return new AntigravityChatCompletionResult((int)response.StatusCode, true,
            OpenAiUsageParser.Parse(converted), ttft, converted);
    }

    private async Task<AntigravityChatCompletionResult> ForwardStreamingAsync(
        HttpContext context,
        HttpResponseMessage response,
        string providerId,
        string model,
        string? accountScopeKey,
        CancellationToken cancellationToken,
        IAntigravityChatStreamBridge? streamBridge,
        AntigravityExecutionCapture? executionCapture = null)
    {
        context.Response.StatusCode = (int)response.StatusCode;
        if (streamBridge is null)
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
        }
        else
        {
            await streamBridge.StartAsync(context, cancellationToken).ConfigureAwait(false);
        }
        var stopwatch = Stopwatch.StartNew();
        var completionId = "chatcmpl-" + Guid.NewGuid().ToString("N");
        var toolCallIndexOffset = 0;
        var bodyLog = new StringBuilder(16 * 1024);
        var rawResponse = new StringBuilder(16 * 1024);
        var tokens = UsageTokens.Unknown;
        long? ttft = null;
        var sentDone = false;
        var streamFailed = false;

        await using var upstream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limited = UpstreamResponseReader.Limit(upstream);
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
        await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(limited, cancellationToken).ConfigureAwait(false))
        {
            AppendRawUpstreamEvent(rawResponse, upstreamEvent);
            string chunk;
            try
            {
                chunk = AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(
                    upstreamEvent.Data, model, completionId, toolCallIndexOffset);
            }
            catch (AntigravityProtocolException exception)
            {
                if (executionCapture is not null)
                {
                    executionCapture.ProtocolFailed = true;
                }

                if (streamBridge is not null)
                {
                    await streamBridge.ReportErrorAsync(exception, cancellationToken).ConfigureAwait(false);
                    sentDone = true;
                    streamFailed = true;
                    break;
                }

                if (bodyLog.Length == 0)
                {
                    return await WriteAdapterErrorAsync(context, exception, cancellationToken).ConfigureAwait(false);
                }

                await WriteAdapterStreamErrorAsync(writer, exception, bodyLog, cancellationToken).ConfigureAwait(false);
                sentDone = true;
                streamFailed = true;
                break;
            }

            toolCallIndexOffset += CountToolCalls(chunk);
            if (chunk == "[DONE]")
            {
                if (streamBridge is null)
                {
                    await WriteSseDataAsync(writer, chunk, bodyLog, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await streamBridge.WriteChatChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
                }
                sentDone = true;
                break;
            }

            _thoughtSignatureStore.Remember(providerId, model, accountScopeKey, chunk);
            if (ttft is null && IsMeaningfulChunk(chunk))
            {
                ttft = stopwatch.ElapsedMilliseconds;
                executionCapture?.UpdateTimeToFirstMeaningfulOutput(ttft.Value);
            }
            var chunkTokens = OpenAiUsageParser.Parse(chunk);
            if (chunkTokens.TotalTokens is not null || chunkTokens.InputTokens is not null || chunkTokens.OutputTokens is not null)
            {
                tokens = chunkTokens;
                executionCapture?.UpdateTokens(chunkTokens);
            }
            if (streamBridge is null)
            {
                await WriteSseDataAsync(writer, chunk, bodyLog, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await streamBridge.WriteChatChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!sentDone)
        {
            if (streamBridge is null)
            {
                await WriteSseDataAsync(writer, "[DONE]", bodyLog, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await streamBridge.WriteChatChunkAsync("[DONE]", cancellationToken).ConfigureAwait(false);
            }
        }

        if (streamBridge is not null)
        {
            await streamBridge.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }

        if (executionCapture is not null)
        {
            executionCapture.RawResponseBody = rawResponse.ToString();
        }

        return new AntigravityChatCompletionResult(
            streamFailed || streamBridge?.HasError == true ? StatusCodes.Status502BadGateway : (int)response.StatusCode,
            !streamFailed && streamBridge?.HasError != true,
            tokens,
            ttft,
            streamBridge?.Body ?? bodyLog.ToString());
    }

    private static void AppendRawUpstreamEvent(StringBuilder builder, ServerSentEvent upstreamEvent)
    {
        if (upstreamEvent.Event is { Length: > 0 } eventName)
        {
            AppendCappedSseLine(builder, "event: " + eventName);
        }
        if (upstreamEvent.Id is { Length: > 0 } id)
        {
            AppendCappedSseLine(builder, "id: " + id);
        }
        foreach (var dataLine in upstreamEvent.Data.Split('\n'))
        {
            AppendCappedSseLine(builder, "data: " + dataLine);
        }
        AppendCappedSseLine(builder, string.Empty);
    }

    private static void AppendCappedSseLine(StringBuilder builder, string line)
    {
        const int captureLimit = 8193;
        if (builder.Length >= captureLimit)
        {
            return;
        }

        var remaining = captureLimit - builder.Length;
        if (line.Length + 1 <= remaining)
        {
            builder.Append(line).Append('\n');
            return;
        }

        builder.Append(line.AsSpan(0, Math.Max(0, remaining - 1))).Append('\n');
    }

    private static async Task<AntigravityChatCompletionResult> WriteAdapterErrorAsync(
        HttpContext context,
        AntigravityProtocolException exception,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        context.Response.ContentType = "application/json";
        var body = JsonSerializer.Serialize(new
        {
            error = new
            {
                message = exception.Message,
                type = "upstream_protocol_error",
                param = exception.Parameter,
                code = exception.Code
            }
        });
        await context.Response.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        return new AntigravityChatCompletionResult(StatusCodes.Status502BadGateway, false, UsageTokens.Unknown, null, body);
    }

    private static async Task WriteSseDataAsync(
        StreamWriter writer,
        string data,
        StringBuilder bodyLog,
        CancellationToken cancellationToken)
    {
        await writer.WriteLineAsync($"data: {data}".AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (bodyLog.Length < 1_000_000)
        {
            bodyLog.Append("data: ").Append(data).Append("\n\n");
        }
    }

    private static async Task WriteAdapterStreamErrorAsync(
        StreamWriter writer,
        AntigravityProtocolException exception,
        StringBuilder bodyLog,
        CancellationToken cancellationToken)
    {
        var error = JsonSerializer.Serialize(new
        {
            error = new
            {
                message = exception.Message,
                type = "upstream_protocol_error",
                param = exception.Parameter,
                code = exception.Code
            }
        });
        await WriteSseDataAsync(writer, error, bodyLog, cancellationToken).ConfigureAwait(false);
        await WriteSseDataAsync(writer, "[DONE]", bodyLog, cancellationToken).ConfigureAwait(false);
    }

    private static int CountToolCalls(string chunk)
    {
        if (string.IsNullOrWhiteSpace(chunk) || string.Equals(chunk, "[DONE]", StringComparison.Ordinal))
        {
            return 0;
        }

        try
        {
            using var document = JsonDocument.Parse(chunk);
            return document.RootElement.TryGetProperty("choices", out var choices) &&
                   choices.ValueKind == JsonValueKind.Array &&
                   choices.GetArrayLength() > 0 &&
                   choices[0].TryGetProperty("delta", out var delta) &&
                   delta.ValueKind == JsonValueKind.Object &&
                   delta.TryGetProperty("tool_calls", out var toolCalls) &&
                   toolCalls.ValueKind == JsonValueKind.Array
                ? toolCalls.GetArrayLength()
                : 0;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return 0;
        }
    }

    private static bool IsMeaningfulChunk(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var choices = document.RootElement.GetProperty("choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return false;
            var delta = choices[0].GetProperty("delta");
            return (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(content.GetString())) ||
                   (delta.TryGetProperty("tool_calls", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

}
