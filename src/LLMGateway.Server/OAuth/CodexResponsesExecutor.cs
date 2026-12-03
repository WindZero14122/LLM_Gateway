using System.Diagnostics;
using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Server.Diagnostics;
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

    Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        bool allowTransportRetry,
        CodexExecutionCapture? executionCapture,
        string? sessionId,
        IReadOnlyDictionary<string, string>? forwardedHeaders,
        CancellationToken cancellationToken)
        => ExecuteAsync(provider, accountId, rawJson, streaming, useFastMode, allowTransportRetry,
            executionCapture, sessionId, cancellationToken);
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

    public Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        bool allowTransportRetry,
        CodexExecutionCapture? executionCapture,
        string? sessionId,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(provider, accountId, rawJson, streaming, useFastMode, allowTransportRetry,
            executionCapture, sessionId, forwardedHeaders: null, cancellationToken);

    public async Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
        bool useFastMode,
        bool allowTransportRetry,
        CodexExecutionCapture? executionCapture,
        string? sessionId,
        IReadOnlyDictionary<string, string>? forwardedHeaders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        if (provider.Kind != ProviderKind.CodexOAuth)
        {
            throw new InvalidOperationException("The Codex Responses executor requires a CodexOAuth provider.");
        }

        var preparedJson = CodexFastModeRequest.Apply(rawJson, useFastMode);
        var normalizedJson = CodexResponsesRequestNormalizer.Normalize(preparedJson);
        var maxNativeRequestBytes = executionCapture?.RequestBodyLimitBytes ?? ResponsesRequestBodyBudget.CodexLimitBytes;
        var normalizedBytes = System.Text.Encoding.UTF8.GetByteCount(normalizedJson);
        if (normalizedBytes > maxNativeRequestBytes)
        {
            const string code = "request_too_large";
            executionCapture?.FailureReason = code;
            DiagnosticSession.Current?.Set("request_body.limit_bytes", maxNativeRequestBytes);
            DiagnosticSession.Current?.Set("request_body.observed_bytes_lower_bound", normalizedBytes);
            DiagnosticSession.Current?.Set("request_body.failure_phase", "serialized_body");
            DiagnosticSession.Current?.Set("request_body.upstream_sent", false);
            DiagnosticSession.Current?.Fail(413, code, "request_prepare");
            return new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    error = new
                    {
                        message = $"The normalized Codex request exceeds the {maxNativeRequestBytes / (1024 * 1024)} MiB gateway limit.",
                        type = "invalid_request_error", code,
                        details = new { limit_bytes = maxNativeRequestBytes, observed_bytes_lower_bound = normalizedBytes,
                            failure_phase = "serialized_body", retry_after_compaction = false }
                    }
                }), System.Text.Encoding.UTF8, "application/json")
            });
        }

        if (executionCapture is not null)
        {
            executionCapture.RawRequestJson = normalizedJson;
        }
        // Resolve and snapshot once so transport/auth retries share the same routing state.
        var effectiveSessionId = CodexRoutingHeaders.ResolveSessionId(rawJson, sessionId);
        var routingHeaders = CodexRoutingHeaders.Snapshot(forwardedHeaders);

        OAuthAccessTokenLease? quotaLease = null;
        // Resolve the identity before reading quota history. Reuse this lease
        // for the first send so the preflight and request share one credential.
        if (executionCapture?.IsAutoReviewRequest != true &&
            _runtimeConfiguration?.QuotaProtection.Enabled != false &&
            _historyStore is not null)
        {
            quotaLease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
            if (OAuthAccountScopeKey.FromCodexIdentity(quotaLease.ChatGptAccountId, quotaLease.AccountSubjectId) is { } accountScopeKey)
            {
                if (executionCapture is not null)
                {
                    executionCapture.OAuthAccountScopeKey = accountScopeKey;
                }
                var latestSnapshot = await _historyStore
                    .GetLatestAsync(provider.Id, accountId, accountScopeKey, cancellationToken)
                    .ConfigureAwait(false);
                var decision = CodexQuotaProtectionRules.Evaluate(
                    latestSnapshot,
                    _runtimeConfiguration?.QuotaProtection ?? CodexQuotaProtectionSettings.Default,
                    DateTimeOffset.UtcNow);
                if (decision.Blocked)
                {
                    var windowName = decision.WindowName ?? "quota";
                    var errorMessage = $"OpenAI account {windowName} quota remaining is {decision.RemainingPercent:0.#}% (below the configured {CodexQuotaProtectionSettings.FormatThreshold(decision.ThresholdPercent ?? 0m)}% safety threshold). Upstream requests are automatically blocked to prevent account exhaustion from disabling the send button.";
                    const string errorCode = "codex_quota_protection_blocked";
                    executionCapture?.FailureReason = errorCode;
                    var diagnostic = DiagnosticSession.Current;
                    diagnostic?.Set("quota_protection.window", windowName);
                    diagnostic?.Set("quota_protection.remaining_percent", decision.RemainingPercent);
                    diagnostic?.Set("quota_protection.threshold_percent", decision.ThresholdPercent);
                    diagnostic?.Fail((int)HttpStatusCode.Conflict, errorCode, "quota_protection");
                    var message = new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            error = new
                            {
                                message = errorMessage,
                                type = "quota_protection_error",
                                code = errorCode
                            }
                        }), System.Text.Encoding.UTF8, "application/json")
                    };
                    return new UpstreamResponse(message);
                }
            }
        }

        var sendBudget = new CodexSendBudget(MaxSendAttempts);
        var lease = quotaLease ?? await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
        var unauthorizedRetryUsed = false;

        while (true)
        {
            if (executionCapture is not null)
            {
                executionCapture.OAuthAccountScopeKey = GetAccountScopeKey(lease);
            }

            if (executionCapture?.ReplayAccountBinding is { } binding && !binding.Matches(lease))
                throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");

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
                if (executionCapture is not null)
                {
                    executionCapture.UpstreamRequestSent = true;
                }
                response = await _client.SendAsync(
                    lease.AccessToken,
                    normalizedJson,
                    streaming,
                    cancellationToken,
                    lease.ChatGptAccountId,
                    effectiveSessionId,
                    routingHeaders).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or HttpIOException)
            {
                var responseEnded = IsResponseEnded(exception);
                var reason = responseEnded ? HttpRequestError.ResponseEnded.ToString() : GetTransportFailureReason(exception);
                executionCapture?.Attempts.Add(new UpstreamTransportAttempt(
                    attemptIndex, 0, stopwatch.ElapsedMilliseconds, reason,
                    OAuthAccountScopeKey: GetAccountScopeKey(lease)));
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
                attemptIndex, response.StatusCode, stopwatch.ElapsedMilliseconds,
                OAuthAccountScopeKey: GetAccountScopeKey(lease)));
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
            var refreshedLease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
            if (routingHeaders?.ContainsKey("x-codex-turn-state") == true &&
                (!string.Equals(lease.ChatGptAccountId?.Trim(), refreshedLease.ChatGptAccountId?.Trim(), StringComparison.Ordinal) ||
                 !string.Equals(lease.AccountSubjectId?.Trim(), refreshedLease.AccountSubjectId?.Trim(), StringComparison.Ordinal)))
            {
                throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");
            }
            lease = refreshedLease;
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
    private static string? GetAccountScopeKey(OAuthAccessTokenLease lease)
        => OAuthAccountScopeKey.FromCodexIdentity(lease.ChatGptAccountId, lease.AccountSubjectId);

}
