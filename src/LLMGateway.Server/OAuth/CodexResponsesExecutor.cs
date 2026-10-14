using System.Diagnostics;
using System.Net;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Server.OAuth;

/// <summary>Explicit Codex Responses execution path. It is never selected for API-key providers.</summary>
public interface ICodexResponsesExecutor
{
    Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken = default);

    Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(
            provider,
            accountId,
            CodexFastModeRequest.Apply(rawJson, useFastMode),
            streaming,
            cancellationToken);

    Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        bool allowTransportRetry,
        CodexExecutionCapture? executionCapture,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(
            provider,
            accountId,
            rawJson,
            streaming,
            useFastMode,
            cancellationToken);

    Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        bool allowTransportRetry,
        CodexExecutionCapture? executionCapture,
        string? sessionId,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(
            provider,
            accountId,
            rawJson,
            streaming,
            useFastMode,
            allowTransportRetry,
            executionCapture,
            cancellationToken);
}

public sealed class CodexResponsesExecutor : ICodexResponsesExecutor
{
    private const int MaxSendAttempts = 3;

    private readonly IOAuthTokenCoordinator _tokens;
    private readonly CodexResponsesClient _client;
    private readonly ICodexOAuthQuotaHistoryStore? _historyStore;
    private readonly GatewayRuntimeConfiguration? _runtimeConfiguration;
    private readonly ILogger<CodexResponsesExecutor>? _logger;

    public CodexResponsesExecutor(
        IOAuthTokenCoordinator tokens,
        CodexResponsesClient client,
        ICodexOAuthQuotaHistoryStore? historyStore = null,
        GatewayRuntimeConfiguration? runtimeConfiguration = null,
        ILogger<CodexResponsesExecutor>? logger = null)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _historyStore = historyStore;
        _runtimeConfiguration = runtimeConfiguration;
        _logger = logger;
    }

    public Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(provider, accountId, rawJson, streaming, useFastMode: false, allowTransportRetry: true, executionCapture: null, sessionId: null, cancellationToken);

    public Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(provider, accountId, rawJson, streaming, useFastMode, allowTransportRetry: true, executionCapture: null, sessionId: null, cancellationToken);

    public Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        bool allowTransportRetry,
        CodexExecutionCapture? executionCapture,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(provider, accountId, rawJson, streaming, useFastMode, allowTransportRetry, executionCapture, sessionId: null, cancellationToken);

    public async Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        bool allowTransportRetry,
        CodexExecutionCapture? executionCapture,
        string? sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        if (provider.Kind != ProviderKind.CodexOAuth)
        {
            throw new InvalidOperationException("The Codex Responses executor requires a CodexOAuth provider.");
        }

        // 额度保护：若开启且历史快照显示有效窗口剩余额度小于 3%，拦截请求并返回 HTTP 409
        if (_runtimeConfiguration?.QuotaProtectionEnabled != false && _historyStore is not null)
        {
            var latestSnapshot = await _historyStore.GetLatestAsync(provider.Id, accountId, cancellationToken).ConfigureAwait(false);
            if (latestSnapshot is not null)
            {
                var now = DateTimeOffset.UtcNow;
                var primaryActive = latestSnapshot.Primary is { } p && (p.ResetsAtUtc is null || p.ResetsAtUtc > now);
                var secondaryActive = latestSnapshot.Secondary is { } s && (s.ResetsAtUtc is null || s.ResetsAtUtc > now);

                decimal? minRemaining = null;
                if (primaryActive && latestSnapshot.Primary!.RemainingPercent is { } pRem)
                {
                    minRemaining = pRem;
                }
                if (secondaryActive && latestSnapshot.Secondary!.RemainingPercent is { } sRem)
                {
                    minRemaining = minRemaining.HasValue ? Math.Min(minRemaining.Value, sRem) : sRem;
                }

                if (minRemaining.HasValue && minRemaining.Value < 3.0m)
                {
                    var errorMessage = $"OpenAI account quota remaining is {minRemaining.Value:0.#}% in the current cycle (below 3% safety threshold). Upstream requests are automatically blocked to prevent account exhaustion from disabling the send button.";
                    var message = new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(errorMessage, System.Text.Encoding.UTF8, "text/plain")
                    };
                    return new UpstreamResponse(message);
                }
            }
        }

        var preparedJson = CodexFastModeRequest.Apply(rawJson, useFastMode);
        var normalizedJson = CodexResponsesRequestNormalizer.Normalize(preparedJson);
        // Keep one isolated session identity for this logical request across
        // token refreshes and bounded transport retries.
        var effectiveSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? Guid.NewGuid().ToString("D")
            : sessionId.Trim();

        var sendBudget = new CodexSendBudget(MaxSendAttempts);
        var lease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
        var unauthorizedRetryUsed = false;

        while (true)
        {
            if (!sendBudget.TryBegin(out var attemptIndex))
            {
                throw new CodexTransportException(
                    "codex_transport_failed",
                    "The Codex upstream send budget was exhausted.",
                    sendBudget.Attempts,
                    new HttpRequestException("The Codex upstream send budget was exhausted."),
                    executionCapture?.Attempts.Attempts);
            }

            var stopwatch = Stopwatch.StartNew();
            UpstreamResponse response;
            try
            {
                response = await _client.SendAsync(
                    lease.AccessToken,
                    normalizedJson,
                    streaming,
                    cancellationToken,
                    lease.ChatGptAccountId,
                    effectiveSessionId).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or HttpIOException)
            {
                var responseEnded = IsResponseEnded(exception);
                var reason = responseEnded ? HttpRequestError.ResponseEnded.ToString() : GetTransportFailureReason(exception);
                executionCapture?.Attempts.Add(new UpstreamTransportAttempt(
                    attemptIndex, 0, stopwatch.ElapsedMilliseconds, reason));
                if (executionCapture is not null)
                {
                    executionCapture.FailureReason = reason;
                }

                if (allowTransportRetry && responseEnded && sendBudget.HasRemaining)
                {
                    var delay = TimeSpan.FromSeconds(Math.Clamp(attemptIndex, 1, 2));
                    _logger?.LogWarning(exception,
                        "Codex upstream response ended before headers; retrying provider={ProviderId} account={AccountId} attempt={Attempt}/{MaxAttempts} delayMs={DelayMs}",
                        provider.Id, accountId, attemptIndex, MaxSendAttempts, delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new CodexTransportException(
                    "codex_transport_failed",
                    "The Codex upstream request could not be completed.",
                    sendBudget.Attempts,
                    exception,
                    executionCapture?.Attempts.Attempts);
            }

            executionCapture?.Attempts.Add(new UpstreamTransportAttempt(
                attemptIndex, response.StatusCode, stopwatch.ElapsedMilliseconds));
            if (executionCapture is not null)
            {
                executionCapture.FailureReason = response.IsSuccessStatusCode ? null : "upstream_http_error";
            }

            if (response.StatusCode != (int)HttpStatusCode.Unauthorized || unauthorizedRetryUsed || !sendBudget.HasRemaining)
            {
                return response;
            }

            response.Dispose();
            await _tokens.InvalidateAsync(accountId, OAuthInvalidationReason.AccessTokenRejected, cancellationToken).ConfigureAwait(false);
            lease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
            unauthorizedRetryUsed = true;
        }
    }

    private sealed class CodexSendBudget(int maximumAttempts)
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
}
