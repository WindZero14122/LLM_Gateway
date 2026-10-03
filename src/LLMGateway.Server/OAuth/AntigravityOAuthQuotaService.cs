using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Server.OAuth;

public sealed class AntigravityOAuthQuotaService(
    IStoredGatewayConfigurationRepository configuration,
    IOAuthCredentialRepository credentials,
    IOAuthTokenCoordinator tokenCoordinator,
    AntigravityOAuthClient client,
    IAntigravityOAuthQuotaHistoryStore historyStore,
    AntigravityOAuthQuotaEstimateService estimator,
    ILogger<AntigravityOAuthQuotaService> logger)
{
    private readonly IStoredGatewayConfigurationRepository _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly IOAuthCredentialRepository _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    private readonly IOAuthTokenCoordinator _tokenCoordinator = tokenCoordinator ?? throw new ArgumentNullException(nameof(tokenCoordinator));
    private readonly AntigravityOAuthClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly IAntigravityOAuthQuotaHistoryStore _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));
    private readonly AntigravityOAuthQuotaEstimateService _estimator = estimator ?? throw new ArgumentNullException(nameof(estimator));
    private readonly ILogger<AntigravityOAuthQuotaService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public async Task<AntigravityQuotaSnapshot> ReadAsync(string providerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (provider, account) = await ResolveProviderAccountAsync(providerId, cancellationToken).ConfigureAwait(false);
            var lease = await _tokenCoordinator.AcquireAsync(account.Id, cancellationToken).ConfigureAwait(false);
            var scopeKey = GetRequiredScopeKey(lease.AccountSubjectId);
            EnsureSameSubject(account.SubjectId, lease.AccountSubjectId);
            var snapshot = await ReadWithOneUnauthorizedRetryAsync(provider.Id, account.Id, scopeKey, lease, account.Email, cancellationToken).ConfigureAwait(false);
            await EnsureCurrentSubjectAsync(account.Id, scopeKey, cancellationToken).ConfigureAwait(false);

            try
            {
                await _historyStore.RecordAsync(provider.Id, account.Id, scopeKey, snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Failed to persist Antigravity quota observation for provider {ProviderId}.", provider.Id);
            }

            var configurationSnapshot = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
            return await _estimator.EnrichAsync(
                provider.Id,
                account.Id,
                scopeKey,
                snapshot,
                configurationSnapshot.ProviderModels,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<AntigravityQuotaSnapshot> EstimateLatestAsync(string providerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var (provider, account) = await ResolveProviderAccountAsync(providerId, cancellationToken).ConfigureAwait(false);
        if (OAuthAccountScopeKey.FromAntigravitySubject(account.SubjectId) is not { } scopeKey)
            throw new OAuthTokenException("antigravity_account_identity_missing", "The Antigravity account identity could not be verified.");
        var latest = await _historyStore.GetLatestAsync(provider.Id, account.Id, scopeKey, cancellationToken).ConfigureAwait(false)
            ?? throw new OAuthTokenException("antigravity_quota_history_missing", "Fetch Antigravity quota once before estimating it.");
        await EnsureCurrentSubjectAsync(account.Id, scopeKey, cancellationToken).ConfigureAwait(false);
        var snapshot = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        return await _estimator.EnrichAsync(provider.Id, account.Id, scopeKey, latest, snapshot.ProviderModels, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AntigravityQuotaSnapshot> ReadWithOneUnauthorizedRetryAsync(
        string providerId,
        string accountId,
        string scopeKey,
        OAuthAccessTokenLease lease,
        string? accountEmail,
        CancellationToken cancellationToken)
    {
        var projectId = ReadProjectId(lease);
        AntigravityQuotaSnapshot snapshot;
        try
        {
            snapshot = await _client.RetrieveQuotaSummaryAsync(lease.AccessToken, projectId, accountEmail, cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception) when (exception.Code.EndsWith("_http_401", StringComparison.Ordinal))
        {
            await EnsureCurrentSubjectAsync(accountId, scopeKey, cancellationToken).ConfigureAwait(false);
            await _tokenCoordinator.InvalidateAsync(accountId, OAuthInvalidationReason.AccessTokenRejected, cancellationToken).ConfigureAwait(false);
            lease = await _tokenCoordinator.AcquireAsync(accountId, cancellationToken).ConfigureAwait(false);
            EnsureSameSubject(scopeKey, OAuthAccountScopeKey.FromAntigravitySubject(lease.AccountSubjectId));
            projectId = ReadProjectId(lease);
            snapshot = await _client.RetrieveQuotaSummaryAsync(lease.AccessToken, projectId, accountEmail, cancellationToken).ConfigureAwait(false);
        }

        var currentSubject = OAuthAccountScopeKey.FromAntigravitySubject(lease.AccountSubjectId);
        EnsureSameSubject(scopeKey, currentSubject);
        return snapshot with { IdentityStatus = AntigravityQuotaIdentityStatus.Verified };
    }

    private async Task<(StoredProvider Provider, OAuthAccount Account)> ResolveProviderAccountAsync(
        string providerId,
        CancellationToken cancellationToken)
    {
        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = configuration.Providers.FirstOrDefault(candidate =>
            candidate.Kind == ProviderKind.AntigravityOAuth &&
            string.Equals(candidate.Id, providerId, StringComparison.OrdinalIgnoreCase))
            ?? throw new OAuthTokenException("oauth_provider_missing", "The Antigravity OAuth provider was not found.");
        var account = await _credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null || account.Kind != OAuthProviderKind.Antigravity ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new OAuthTokenException("oauth_account_missing", "The Antigravity OAuth account is not configured.");
        }
        return (provider, account);
    }

    private async Task EnsureCurrentSubjectAsync(string accountId, string expectedScopeKey, CancellationToken cancellationToken)
    {
        var account = await _credentials.FindAccountAsync(accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new OAuthTokenException("antigravity_account_changed", "The Antigravity account changed during the request.");
        EnsureSameSubject(expectedScopeKey, OAuthAccountScopeKey.FromAntigravitySubject(account.SubjectId));
    }

    private static string GetRequiredScopeKey(string? subjectId)
        => OAuthAccountScopeKey.FromAntigravitySubject(subjectId)
           ?? throw new OAuthTokenException("antigravity_account_identity_missing", "The Antigravity account identity could not be verified.");

    private static string ReadProjectId(OAuthAccessTokenLease lease)
        => lease.Metadata?.GetValueOrDefault("projectId") is { } projectId && !string.IsNullOrWhiteSpace(projectId)
            ? projectId
            : throw new OAuthTokenException("antigravity_project_missing", "The Antigravity account has no saved Cloud Code Assist project ID; sign in again.");

    private static void EnsureSameSubject(string? expected, string? actual)
    {
        if (expected is null || !string.Equals(expected, actual, StringComparison.Ordinal))
            throw new OAuthTokenException("antigravity_account_changed", "The Antigravity account changed during the request.");
    }
}
