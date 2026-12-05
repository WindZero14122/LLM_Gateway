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
}

public sealed class CodexResponsesExecutor : ICodexResponsesExecutor
{
    private const int MaxSendAttempts = 3;

    private readonly IOAuthTokenCoordinator _tokens;
    private readonly CodexResponsesClient _client;
    private readonly GatewayRuntimeConfiguration? _runtimeConfiguration;
    private readonly ILogger<CodexResponsesExecutor>? _logger;
    private readonly CodexOAuthProvider? _oauthProvider;

    public CodexResponsesExecutor(
        IOAuthTokenCoordinator tokens,
        CodexResponsesClient client,
        GatewayRuntimeConfiguration? runtimeConfiguration = null,
        ILogger<CodexResponsesExecutor>? logger = null,
        CodexOAuthProvider? oauthProvider = null)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _runtimeConfiguration = runtimeConfiguration;
        _logger = logger;
        _oauthProvider = oauthProvider;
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
        // Resolve once so transport/auth retries share the same affinity even for legacy callers.
        sessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId : CodexSessionAffinity.Resolve(rawJson) ?? Guid.NewGuid().ToString("D");

        var quotaSettings = _runtimeConfiguration?.QuotaProtection ??
            (_oauthProvider is not null ? CodexQuotaProtectionSettings.Default : new CodexQuotaProtectionSettings(false, 0m, 0m));
        var shouldRunQuotaProtection = executionCapture?.IsAutoReviewRequest != true &&
            quotaSettings.Enabled &&
            (quotaSettings.FiveHourRemainingThresholdPercent > 0m || quotaSettings.WeeklyRemainingThresholdPercent > 0m) &&
            (_runtimeConfiguration is not null || _oauthProvider is not null);
        OAuthAccessTokenLease? quotaLease = null;
        if (shouldRunQuotaProtection)
        {
            if (_oauthProvider is null)
            {
                return CreateQuotaProtectionUnavailableResponse(executionCapture, failureCode: "quota_reader_unconfigured");
            }

            quotaLease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
            var quotaCheck = await CheckQuotaProtectionAsync(
                provider,
                accountId,
                quotaLease,
                quotaSettings,
                executionCapture,
                cancellationToken).ConfigureAwait(false);
            quotaLease = quotaCheck.Lease;
            if (quotaCheck.Response is not null) return quotaCheck.Response;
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
                    sessionId).ConfigureAwait(false);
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
            lease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
            if (executionCapture?.ReplayAccountBinding is { } replayBinding && !replayBinding.Matches(lease))
            {
                throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");
            }
            if (shouldRunQuotaProtection)
            {
                var quotaCheck = await CheckQuotaProtectionAsync(
                    provider,
                    accountId,
                    lease,
                    quotaSettings,
                    executionCapture,
                    cancellationToken).ConfigureAwait(false);
                lease = quotaCheck.Lease;
                if (quotaCheck.Response is not null) return quotaCheck.Response;
            }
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

    private static OAuthAccountContext CreateQuotaAccountContext(string accountId, OAuthAccessTokenLease lease)
    {
        IReadOnlyDictionary<string, string>? metadata = string.IsNullOrWhiteSpace(lease.ChatGptAccountId)
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["chatgptAccountId"] = lease.ChatGptAccountId
            };
        var identity = new OAuthIdentity(
            lease.AccountSubjectId ?? accountId,
            Email: null,
            DisplayName: null,
            AccountId: lease.ChatGptAccountId);
        return new OAuthAccountContext(accountId, identity, lease.AccessToken, metadata);
    }

    private async Task<QuotaProtectionCheckResult> CheckQuotaProtectionAsync(
        Provider provider,
        string accountId,
        OAuthAccessTokenLease lease,
        CodexQuotaProtectionSettings settings,
        CodexExecutionCapture? executionCapture,
        CancellationToken cancellationToken)
    {
        var activeLease = lease;
        CodexOAuthUsageSnapshot? snapshot;
        if (_oauthProvider is { } oauthProvider)
        {
            try
            {
                snapshot = await oauthProvider.GetUsageAsync(
                    CreateQuotaAccountContext(accountId, activeLease),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OAuthTokenException exception) when (exception.Code == "codex_usage_http_401")
            {
                try
                {
                    await _tokens.InvalidateAsync(accountId, OAuthInvalidationReason.AccessTokenRejected, cancellationToken).ConfigureAwait(false);
                    activeLease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
                    if (executionCapture?.ReplayAccountBinding is { } replayBinding && !replayBinding.Matches(activeLease))
                    {
                        return new QuotaProtectionCheckResult(
                            activeLease,
                            CreateQuotaProtectionUnavailableResponse(executionCapture, failureCode: "oauth_account_changed"));
                    }

                    snapshot = await oauthProvider.GetUsageAsync(
                        CreateQuotaAccountContext(accountId, activeLease),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception retryException) when (IsQuotaPreflightFailure(retryException))
                {
                    return new QuotaProtectionCheckResult(
                        activeLease,
                        CreateQuotaProtectionUnavailableResponse(executionCapture, retryException));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsQuotaPreflightFailure(exception))
            {
                return new QuotaProtectionCheckResult(
                    activeLease,
                    CreateQuotaProtectionUnavailableResponse(executionCapture, exception));
            }
        }
        else
        {
            return new QuotaProtectionCheckResult(
                activeLease,
                CreateQuotaProtectionUnavailableResponse(executionCapture, failureCode: "quota_reader_unconfigured"));
        }

        var accountScopeKey = GetAccountScopeKey(activeLease);
        if (accountScopeKey is not null && executionCapture is not null)
        {
            executionCapture.OAuthAccountScopeKey = accountScopeKey;
        }

        var now = DateTimeOffset.UtcNow;
        if (!CodexQuotaProtectionRules.HasUsableWindow(snapshot, settings, now))
        {
            return new QuotaProtectionCheckResult(
                activeLease,
                CreateQuotaProtectionUnavailableResponse(executionCapture, failureCode: "quota_window_unavailable"));
        }

        var decision = CodexQuotaProtectionRules.Evaluate(snapshot, settings, now);
        if (!decision.Blocked)
        {
            return new QuotaProtectionCheckResult(activeLease, null);
        }

        var windowName = decision.WindowName ?? "quota";
        var errorMessage = $"OpenAI account {windowName} quota remaining is {decision.RemainingPercent:0.#}% (below the configured {CodexQuotaProtectionSettings.FormatThreshold(decision.ThresholdPercent ?? 0m)}% safety threshold). Upstream requests are automatically blocked to prevent account exhaustion from disabling the send button.";
        const string errorCode = "codex_quota_protection_blocked";
        if (executionCapture is not null)
        {
            executionCapture.FailureReason = errorCode;
            if (executionCapture.Attempts.Attempts.Count == 0)
            {
                executionCapture.UpstreamRequestSent = false;
            }
        }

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
        return new QuotaProtectionCheckResult(activeLease, new UpstreamResponse(message));
    }

    private UpstreamResponse CreateQuotaProtectionUnavailableResponse(
        CodexExecutionCapture? executionCapture,
        Exception? exception = null,
        string? failureCode = null)
    {
        const string errorCode = "codex_quota_protection_unavailable";
        failureCode ??= exception switch
        {
            OAuthTokenException oauthException => oauthException.Code,
            HttpRequestException => "quota_usage_unreachable",
            OperationCanceledException => "quota_usage_timeout",
            _ => "quota_usage_check_failed"
        };
        if (executionCapture is not null)
        {
            executionCapture.FailureReason = errorCode;
            if (executionCapture.Attempts.Attempts.Count == 0)
            {
                executionCapture.UpstreamRequestSent = false;
            }
        }
        DiagnosticSession.Current?.Set("quota_protection.preflight_error", failureCode);
        DiagnosticSession.Current?.Fail((int)HttpStatusCode.ServiceUnavailable, errorCode, "quota_protection_preflight");
        _logger?.LogWarning(
            "Codex quota preflight failed with {FailureCode}; no further inference send was made.",
            failureCode);

        var errorMessage = executionCapture?.Attempts.Attempts.Count > 0
            ? "The current OpenAI account quota could not be verified. Because quota protection is enabled, no further inference request was sent. Retry when quota information is available."
            : "The current OpenAI account quota could not be verified. Because quota protection is enabled, this request was not sent. Retry when quota information is available.";
        var message = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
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

    private static bool IsQuotaPreflightFailure(Exception exception)
        => exception is OAuthTokenException or HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException;

    private sealed record QuotaProtectionCheckResult(OAuthAccessTokenLease Lease, UpstreamResponse? Response);

}
