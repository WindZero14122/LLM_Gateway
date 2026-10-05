using System.Net;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;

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
}

public sealed class CodexResponsesExecutor : ICodexResponsesExecutor
{
    private readonly IOAuthTokenCoordinator _tokens;
    private readonly CodexResponsesClient _client;
    private readonly ICodexOAuthQuotaHistoryStore? _historyStore;
    private readonly GatewayRuntimeConfiguration? _runtimeConfiguration;

    public CodexResponsesExecutor(
        IOAuthTokenCoordinator tokens,
        CodexResponsesClient client,
        ICodexOAuthQuotaHistoryStore? historyStore = null,
        GatewayRuntimeConfiguration? runtimeConfiguration = null)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _historyStore = historyStore;
        _runtimeConfiguration = runtimeConfiguration;
    }

    public async Task<UpstreamResponse> ExecuteAsync(
        Provider provider,
        string accountId,
        string rawJson,
        bool streaming,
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

        var normalizedJson = CodexResponsesRequestNormalizer.Normalize(rawJson);
        var lease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
        var response = await _client.SendAsync(
            lease.AccessToken,
            normalizedJson,
            streaming,
            cancellationToken,
            lease.ChatGptAccountId).ConfigureAwait(false);
        if (response.StatusCode != (int)HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        await _tokens.InvalidateAsync(accountId, OAuthInvalidationReason.AccessTokenRejected, cancellationToken).ConfigureAwait(false);
        var retryLease = await _tokens.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
        return await _client.SendAsync(
            retryLease.AccessToken,
            normalizedJson,
            streaming,
            cancellationToken,
            retryLease.ChatGptAccountId).ConfigureAwait(false);
    }
}
