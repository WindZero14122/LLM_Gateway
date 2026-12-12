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

    Task<UpstreamResponse> ExecuteMappedAsync(
        Provider provider, string accountId, string preparedJson, string upstreamModelId,
        bool streaming, bool useFastMode, CodexExecutionCapture? executionCapture, string? sessionId,
        IReadOnlyDictionary<string, string>? forwardedHeaders, CancellationToken cancellationToken)
        => ExecuteAsync(provider, accountId, OpenAiRequestJson.ReplaceModelId(preparedJson, upstreamModelId),
            streaming, useFastMode, true, executionCapture, sessionId, forwardedHeaders, cancellationToken);
}

public sealed class CodexResponsesExecutor : ICodexResponsesExecutor
{
    private const int MaxSendAttempts = 3;

    private readonly IOAuthTokenCoordinator _tokens;
    private readonly CodexResponsesClient _client;
    private readonly ICodexOAuthQuotaHistoryStore? _historyStore;
    private readonly GatewayRuntimeConfiguration? _runtimeConfiguration;
    private readonly ILogger<CodexResponsesExecutor>? _logger;
    private readonly CodexOAuthProvider? _oauthProvider;
    private readonly CodexLiveQuotaPreflightCache _preflightCache;

    public CodexResponsesExecutor(
        IOAuthTokenCoordinator tokens,
        CodexResponsesClient client,
        ICodexOAuthQuotaHistoryStore? historyStore = null,
        GatewayRuntimeConfiguration? runtimeConfiguration = null,
        ILogger<CodexResponsesExecutor>? logger = null,
        CodexOAuthProvider? oauthProvider = null,
        CodexLiveQuotaPreflightCache? preflightCache = null)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _historyStore = historyStore;
        _runtimeConfiguration = runtimeConfiguration;
        _logger = logger;
        _oauthProvider = oauthProvider;
        _preflightCache = preflightCache ?? new CodexLiveQuotaPreflightCache();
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

    public Task<UpstreamResponse> ExecuteAsync(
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
        => ExecuteCoreAsync(provider, accountId, rawJson, null, streaming, useFastMode, allowTransportRetry,
            executionCapture, sessionId, forwardedHeaders, cancellationToken);

    public Task<UpstreamResponse> ExecuteMappedAsync(
        Provider provider, string accountId, string preparedJson, string upstreamModelId,
        bool streaming, bool useFastMode, CodexExecutionCapture? executionCapture, string? sessionId,
        IReadOnlyDictionary<string, string>? forwardedHeaders, CancellationToken cancellationToken)
        => ExecuteCoreAsync(provider, accountId, preparedJson, upstreamModelId, streaming, useFastMode, true,
            executionCapture, sessionId, forwardedHeaders, cancellationToken);

    private async Task<UpstreamResponse> ExecuteCoreAsync(
        Provider provider, string accountId, string rawJson, string? upstreamModelId,
        bool streaming, bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture,
        string? sessionId, IReadOnlyDictionary<string, string>? forwardedHeaders, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        if (provider.Kind != ProviderKind.CodexOAuth)
        {
            throw new InvalidOperationException("The Codex Responses executor requires a CodexOAuth provider.");
        }

        string? normalizedJson = null;
        ReadOnlyMemory<byte> normalizedUtf8 = default;
        string effectiveSessionId;
        if (upstreamModelId is null)
        {
            normalizedJson = CodexResponsesRequestNormalizer.Normalize(CodexFastModeRequest.Apply(rawJson, useFastMode));
            effectiveSessionId = CodexRoutingHeaders.ResolveSessionId(rawJson, sessionId);
        }
        else
        {
            using var document = JsonDocument.Parse(rawJson);
            normalizedUtf8 = CodexResponsesRequestNormalizer.RewriteMappedRequest(document.RootElement, upstreamModelId, useFastMode);
            effectiveSessionId = CodexRoutingHeaders.ResolveSessionId(document.RootElement, sessionId);
        }
        var maxNativeRequestBytes = executionCapture?.RequestBodyLimitBytes ?? ResponsesRequestBodyBudget.CodexLimitBytes;
        var normalizedBytes = normalizedJson is null ? normalizedUtf8.Length : System.Text.Encoding.UTF8.GetByteCount(normalizedJson);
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
        var routingHeaders = CodexRoutingHeaders.Snapshot(forwardedHeaders);

        var quotaSettings = _runtimeConfiguration?.QuotaProtection ??
            (_oauthProvider is not null
                ? CodexQuotaProtectionSettings.Default
                : new CodexQuotaProtectionSettings(false, 0m, 0m));
        var shouldRunQuotaProtection = executionCapture?.IsAutoReviewRequest != true &&
            quotaSettings.Enabled &&
            (quotaSettings.FiveHourRemainingThresholdPercent > 0m || quotaSettings.WeeklyRemainingThresholdPercent > 0m) &&
            (_runtimeConfiguration is not null || _oauthProvider is not null);

        OAuthAccessTokenLease? quotaLease = null;
        // Resolve the OAuth identity before live quota reads. Reuse the same
        // lease for the first inference send and keep routing headers snapshotted above.
        if (shouldRunQuotaProtection)
        {
            if (_oauthProvider is null)
            {
                return CreateQuotaProtectionUnavailableResponse(executionCapture, "quota_reader_unconfigured");
            }

            quotaLease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
            if (executionCapture?.ReplayAccountBinding is { } binding && !binding.Matches(quotaLease))
            {
                throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");
            }

            var quotaCheck = await CheckQuotaProtectionAsync(
                provider,
                accountId,
                quotaLease,
                quotaSettings,
                executionCapture,
                routingHeaders,
                forceRefresh: false,
                cancellationToken).ConfigureAwait(false);
            quotaLease = quotaCheck.Lease;
            if (quotaCheck.Response is not null) return quotaCheck.Response;
        }

        var sendBudget = new UpstreamSendBudget(MaxSendAttempts);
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
                response = normalizedJson is null
                    ? await _client.SendAsync(lease.AccessToken, normalizedUtf8, streaming, cancellationToken,
                        lease.ChatGptAccountId, effectiveSessionId, routingHeaders).ConfigureAwait(false)
                    : await _client.SendAsync(lease.AccessToken, normalizedJson, streaming, cancellationToken,
                        lease.ChatGptAccountId, effectiveSessionId, routingHeaders).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or HttpIOException)
            {
                var responseEnded = UpstreamTransportRetryHelper.IsResponseEnded(exception);
                var reason = responseEnded
                    ? HttpRequestError.ResponseEnded.ToString()
                    : UpstreamTransportRetryHelper.GetHttpRequestFailureReason(exception);
                executionCapture?.Attempts.Add(new UpstreamTransportAttempt(
                    attemptIndex, 0, stopwatch.ElapsedMilliseconds, reason,
                    OAuthAccountScopeKey: GetAccountScopeKey(lease)));
                if (executionCapture is not null)
                {
                    executionCapture.FailureReason = reason;
                }

                if (allowTransportRetry && responseEnded && sendBudget.HasRemaining)
                {
                    var delay = UpstreamTransportRetryHelper.GetResponseEndedRetryDelay(attemptIndex);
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
            var refreshedLease = await _tokens.AcquireAfterRejectedAsync(accountId, lease, cancellationToken).ConfigureAwait(false);
            if (routingHeaders?.ContainsKey("x-codex-turn-state") == true &&
                (!string.Equals(lease.ChatGptAccountId?.Trim(), refreshedLease.ChatGptAccountId?.Trim(), StringComparison.Ordinal) ||
                 !string.Equals(lease.AccountSubjectId?.Trim(), refreshedLease.AccountSubjectId?.Trim(), StringComparison.Ordinal)))
            {
                throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");
            }
            lease = refreshedLease;
            if (shouldRunQuotaProtection)
            {
                var quotaCheck = await CheckQuotaProtectionAsync(
                    provider,
                    accountId,
                    lease,
                    quotaSettings,
                    executionCapture,
                    routingHeaders,
                    forceRefresh: true,
                    cancellationToken).ConfigureAwait(false);
                lease = quotaCheck.Lease;
                if (quotaCheck.Response is not null) return quotaCheck.Response;
            }
            unauthorizedRetryUsed = true;
        }
    }

    private async Task<QuotaProtectionCheckResult> CheckQuotaProtectionAsync(
        Provider provider,
        string accountId,
        OAuthAccessTokenLease lease,
        CodexQuotaProtectionSettings settings,
        CodexExecutionCapture? executionCapture,
        IReadOnlyDictionary<string, string>? routingHeaders,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var activeLease = lease;
        if (executionCapture?.ReplayAccountBinding is { } binding && !binding.Matches(activeLease))
        {
            throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");
        }

        var result = await ReadQuotaSnapshotAsync(
            provider,
            accountId,
            activeLease,
            settings,
            forceRefresh,
            cancellationToken).ConfigureAwait(false);

        if (string.Equals(result.FailureCode, "codex_usage_http_401", StringComparison.Ordinal))
        {
            var currentFingerprint = CodexLiveQuotaPreflightCache.GetCredentialFingerprint(activeLease.AccessToken);
            if (string.Equals(result.SourceCredentialFingerprint ?? currentFingerprint, currentFingerprint, StringComparison.Ordinal))
            {
                try
                {
                    activeLease = await _tokens.AcquireAfterRejectedAsync(accountId, activeLease, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OAuthTokenException exception) when (exception.Code == "oauth_account_changed")
                {
                    throw;
                }
                catch
                {
                    return new(activeLease, CreateQuotaProtectionUnavailableResponse(executionCapture, "quota_token_refresh_failed"));
                }

                if (routingHeaders?.ContainsKey("x-codex-turn-state") == true &&
                    (!string.Equals(lease.ChatGptAccountId?.Trim(), activeLease.ChatGptAccountId?.Trim(), StringComparison.Ordinal) ||
                     !string.Equals(lease.AccountSubjectId?.Trim(), activeLease.AccountSubjectId?.Trim(), StringComparison.Ordinal)))
                {
                    throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");
                }

                if (executionCapture?.ReplayAccountBinding is { } replayBinding && !replayBinding.Matches(activeLease))
                {
                    throw new OAuthTokenException("oauth_account_changed", "The Codex OAuth account changed before the request was sent. Retry with the current account.");
                }
            }

            result = await ReadQuotaSnapshotAsync(
                provider,
                accountId,
                activeLease,
                settings,
                forceRefresh: true,
                cancellationToken).ConfigureAwait(false);
        }

        if (executionCapture is not null)
        {
            executionCapture.OAuthAccountScopeKey = GetAccountScopeKey(activeLease);
        }

        if (result.UsedRecentFallback && !result.WasCached)
        {
            _logger?.LogWarning(
                "Codex quota preflight used a recent account-scoped snapshot after a transient usage failure. failureCode={FailureCode}",
                result.FailureCode ?? "quota_usage_check_failed");
        }
        else if (!result.WasCached && result.FailureCode is { } failureCode && result.Snapshot is null)
        {
            _logger?.LogWarning(
                "Codex quota preflight could not verify a usable usage snapshot. failureCode={FailureCode}",
                failureCode);
        }

        var now = DateTimeOffset.UtcNow;
        if (!CodexQuotaProtectionRules.HasUsableWindow(result.Snapshot, settings, now))
        {
            return new(
                activeLease,
                CreateQuotaProtectionUnavailableResponse(
                    executionCapture,
                    result.FailureCode ?? "quota_window_unavailable"));
        }

        var decision = CodexQuotaProtectionRules.Evaluate(result.Snapshot, settings, now);
        if (!decision.Blocked)
        {
            return new(activeLease, null);
        }

        var windowName = decision.WindowName ?? "quota";
        var errorMessage = $"OpenAI account {windowName} quota remaining is {decision.RemainingPercent:0.#}% (below the configured {CodexQuotaProtectionSettings.FormatThreshold(decision.ThresholdPercent ?? 0m)}% safety threshold). Upstream requests are automatically blocked to prevent account exhaustion from disabling the send button.";
        const string errorCode = "codex_quota_protection_blocked";
        executionCapture?.FailureReason = errorCode;

        var diagnostic = DiagnosticSession.Current;
        diagnostic?.Set("quota_protection.window", windowName);
        diagnostic?.Set("quota_protection.remaining_percent", decision.RemainingPercent);
        diagnostic?.Set("quota_protection.threshold_percent", decision.ThresholdPercent);
        diagnostic?.Fail((int)HttpStatusCode.Conflict, errorCode, "quota_protection");
        return new(activeLease, new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.Conflict)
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
        }));
    }

    private async Task<CodexLiveQuotaPreflightResult> ReadQuotaSnapshotAsync(
        Provider provider,
        string accountId,
        OAuthAccessTokenLease lease,
        CodexQuotaProtectionSettings settings,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var oauthProvider = _oauthProvider ?? throw new InvalidOperationException("The Codex OAuth usage reader is not configured.");
        var accountScopeKey = GetAccountScopeKey(lease);
        if (accountScopeKey is null)
        {
            try
            {
                var directSnapshot = await oauthProvider.GetUsageAsync(CreateQuotaAccountContext(accountId, lease), cancellationToken).ConfigureAwait(false);
                return new CodexLiveQuotaPreflightResult(directSnapshot, IsLiveSnapshot: true, WasCached: false,
                    UsedRecentFallback: false, FailureCode: null)
                {
                    SourceCredentialFingerprint = CodexLiveQuotaPreflightCache.GetCredentialFingerprint(lease.AccessToken)
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return new CodexLiveQuotaPreflightResult(null, IsLiveSnapshot: false, WasCached: false,
                    UsedRecentFallback: false, FailureCode: CodexLiveQuotaPreflightCache.GetFailureCode(exception))
                {
                    SourceCredentialFingerprint = CodexLiveQuotaPreflightCache.GetCredentialFingerprint(lease.AccessToken)
                };
            }
        }

        return await _preflightCache.GetOrRefreshAsync(
            provider.Id,
            accountScopeKey,
            lease.AccessToken,
            settings,
            forceRefresh,
            token => oauthProvider.GetUsageAsync(CreateQuotaAccountContext(accountId, lease), token),
            (previous, token) => ReadRecentQuotaFallbackAsync(provider.Id, accountId, accountScopeKey, previous, settings, token),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<CodexOAuthUsageSnapshot?> ReadRecentQuotaFallbackAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        CodexOAuthUsageSnapshot? previous,
        CodexQuotaProtectionSettings settings,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (IsRecentUsableQuotaSnapshot(previous, settings, now)) return previous;
        if (_historyStore is null) return null;

        var persisted = await _historyStore
            .GetLatestAsync(providerId, accountId, accountScopeKey, cancellationToken)
            .ConfigureAwait(false);
        return IsRecentUsableQuotaSnapshot(persisted, settings, now) ? persisted : null;
    }

    private static bool IsRecentUsableQuotaSnapshot(
        CodexOAuthUsageSnapshot? snapshot,
        CodexQuotaProtectionSettings settings,
        DateTimeOffset now)
        => snapshot is not null &&
           snapshot.FetchedAtUtc <= now &&
           now - snapshot.FetchedAtUtc <= CodexLiveQuotaPreflightCache.DefaultFallbackMaximumAge &&
           CodexQuotaProtectionRules.HasUsableWindow(snapshot, settings, now);

    private static OAuthAccountContext CreateQuotaAccountContext(string accountId, OAuthAccessTokenLease lease)
    {
        IReadOnlyDictionary<string, string>? metadata = string.IsNullOrWhiteSpace(lease.ChatGptAccountId)
            ? lease.Metadata
            : new Dictionary<string, string>(lease.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal)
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

    private UpstreamResponse CreateQuotaProtectionUnavailableResponse(
        CodexExecutionCapture? executionCapture,
        string failureCode)
    {
        const string errorCode = "codex_quota_protection_unavailable";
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
            "Codex quota preflight failed without a recent usable snapshot; inference was not sent. failureCode={FailureCode}",
            failureCode);

        return new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = new
                {
                    message = "The Codex account quota could not be verified. The request was not sent.",
                    type = "quota_protection_error",
                    code = errorCode
                }
            }), System.Text.Encoding.UTF8, "application/json")
        });
    }

    private sealed record QuotaProtectionCheckResult(OAuthAccessTokenLease Lease, UpstreamResponse? Response);

    private static string? GetAccountScopeKey(OAuthAccessTokenLease lease)
        => OAuthAccountScopeKey.FromCodexIdentity(lease.ChatGptAccountId, lease.AccountSubjectId);
}
