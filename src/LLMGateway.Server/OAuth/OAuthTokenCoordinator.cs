using System.Collections.Concurrent;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>Coordinates one refresh operation at a time for each OAuth account.</summary>
public sealed class OAuthTokenCoordinator : IOAuthTokenCoordinator
{
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TransientFailureCooldown = TimeSpan.FromSeconds(30);
    private readonly IOAuthCredentialRepository _repository;
    private readonly IOAuthTokenProtector _protector;
    private readonly IReadOnlyDictionary<OAuthProviderKind, IOAuthProvider> _providers;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _forceRefresh = new(StringComparer.Ordinal);

    public OAuthTokenCoordinator(
        IOAuthCredentialRepository repository,
        IOAuthTokenProtector protector,
        IEnumerable<IOAuthProvider> providers)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToDictionary(provider => provider.Kind);
    }

    public async Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var (account, credential) = await ReadStableAccountCredentialAsync(accountId, cancellationToken).ConfigureAwait(false);
        EnsureUsable(account);
        if (!NeedsRefresh(credential.ExpiresAtUtc) && !_forceRefresh.ContainsKey(accountId) && !IsWorkBuddyRefreshPlaceholder(account, credential))
        {
            return new OAuthAccessTokenLease(
                accountId,
                _protector.Unprotect(credential.ProtectedAccessToken),
                credential.ExpiresAtUtc,
                ReadChatGptAccountId(account.MetadataJson),
                ParseMetadata(account.MetadataJson),
                account.SubjectId);
        }

        var gate = _locks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (account, credential) = await ReadStableAccountCredentialAsync(accountId, cancellationToken).ConfigureAwait(false);
            EnsureUsable(account);
            if (!NeedsRefresh(credential.ExpiresAtUtc) && !_forceRefresh.ContainsKey(accountId) && !IsWorkBuddyRefreshPlaceholder(account, credential))
            {
                return new OAuthAccessTokenLease(
                    accountId,
                    _protector.Unprotect(credential.ProtectedAccessToken),
                    credential.ExpiresAtUtc,
                    ReadChatGptAccountId(account.MetadataJson),
                    ParseMetadata(account.MetadataJson),
                    account.SubjectId);
            }

            if (string.IsNullOrWhiteSpace(credential.ProtectedRefreshToken))
            {
                await _repository.UpdateAccountStateAsync(accountId, OAuthAccountState.LoginRequired, "oauth_refresh_token_missing", cancellationToken: cancellationToken).ConfigureAwait(false);
                throw new OAuthTokenException("oauth_refresh_token_missing", "The OAuth account requires login again.");
            }

            if (!_providers.TryGetValue(account.Kind, out var provider))
            {
                throw new OAuthTokenException("oauth_provider_unsupported", "The OAuth provider is not registered.");
            }

            try
            {
                var refreshed = await provider.RefreshAsync(
                    new OAuthRefreshContext(accountId, _protector.Unprotect(credential.ProtectedRefreshToken), credential.Scope, ParseMetadata(account.MetadataJson)),
                    cancellationToken).ConfigureAwait(false);
                var next = credential with
                {
                    ProtectedAccessToken = _protector.Protect(refreshed.AccessToken),
                    ProtectedRefreshToken = refreshed.RefreshToken is null ? credential.ProtectedRefreshToken : _protector.Protect(refreshed.RefreshToken),
                    ProtectedIdToken = refreshed.IdToken is null ? credential.ProtectedIdToken : _protector.Protect(refreshed.IdToken),
                    TokenType = refreshed.TokenType,
                    ExpiresAtUtc = refreshed.ExpiresAtUtc,
                    Scope = refreshed.Scope ?? credential.Scope,
                    Revision = checked(credential.Revision + 1)
                };
                await _repository.UpdateCredentialAsync(next, credential.Revision, cancellationToken).ConfigureAwait(false);
                _forceRefresh.TryRemove(accountId, out _);
                await _repository.UpdateAccountStateAsync(accountId, OAuthAccountState.Ready, cancellationToken: cancellationToken).ConfigureAwait(false);
                return new OAuthAccessTokenLease(
                    accountId,
                    _protector.Unprotect(next.ProtectedAccessToken),
                    next.ExpiresAtUtc,
                    ReadChatGptAccountId(account.MetadataJson),
                    ParseMetadata(account.MetadataJson),
                    account.SubjectId);
            }
            catch (OAuthTokenException exception)
            {
                var state = exception.Code is "invalid_grant" or "oauth_refresh_token_rejected"
                    ? OAuthAccountState.LoginRequired
                    : OAuthAccountState.TemporarilyUnavailable;
                DateTimeOffset? cooldownUntilUtc = state == OAuthAccountState.TemporarilyUnavailable
                    ? DateTimeOffset.UtcNow.Add(TransientFailureCooldown)
                    : null;
                await _repository.UpdateAccountStateAsync(accountId, state, exception.Code, cooldownUntilUtc, cancellationToken).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // Older WorkBuddy imports stored the refresh token in both fields when no
    // access token was captured. Never send that placeholder as a bearer token.
    private bool IsWorkBuddyRefreshPlaceholder(OAuthAccount account, OAuthCredential credential)
        => account.Kind == OAuthProviderKind.WorkBuddy &&
           !string.IsNullOrEmpty(credential.ProtectedRefreshToken) &&
           string.Equals(_protector.Unprotect(credential.ProtectedAccessToken),
               _protector.Unprotect(credential.ProtectedRefreshToken), StringComparison.Ordinal);

    public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (reason == OAuthInvalidationReason.AccessTokenRejected || reason == OAuthInvalidationReason.AccessTokenExpired)
        {
            _forceRefresh[accountId] = 0;
        }
        var state = reason switch
        {
            OAuthInvalidationReason.UserSignedOut => OAuthAccountState.LoginRequired,
            OAuthInvalidationReason.ProviderRevoked or OAuthInvalidationReason.RefreshTokenRejected => OAuthAccountState.LoginRequired,
            OAuthInvalidationReason.CredentialCorrupted => OAuthAccountState.Invalid,
            OAuthInvalidationReason.ProviderUnavailable or OAuthInvalidationReason.RefreshFailed => OAuthAccountState.TemporarilyUnavailable,
            _ => OAuthAccountState.Expiring
        };
        DateTimeOffset? cooldownUntilUtc = state == OAuthAccountState.TemporarilyUnavailable
            ? DateTimeOffset.UtcNow.Add(TransientFailureCooldown)
            : null;
        return _repository.UpdateAccountStateAsync(accountId, state, reason.ToString(), cooldownUntilUtc, cancellationToken);
    }

    private static bool NeedsRefresh(DateTimeOffset expiresAtUtc)
        => expiresAtUtc <= DateTimeOffset.UtcNow.Add(RefreshWindow);

    private async Task<(OAuthAccount Account, OAuthCredential Credential)> ReadStableAccountCredentialAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var account = await _repository.FindAccountAsync(accountId, cancellationToken).ConfigureAwait(false)
                ?? throw new OAuthTokenException("oauth_account_missing", "The OAuth account was not found.");
            EnsureUsable(account);
            var credential = await _repository.GetCredentialAsync(accountId, cancellationToken).ConfigureAwait(false)
                ?? throw new OAuthTokenException("oauth_credential_missing", "The OAuth credential is not configured.");
            if (account.Kind != OAuthProviderKind.Antigravity) return (account, credential);
            var confirmed = await _repository.FindAccountAsync(accountId, cancellationToken).ConfigureAwait(false)
                ?? throw new OAuthTokenException("oauth_account_missing", "The OAuth account was not found.");
            if (SameAccountBinding(account, confirmed)) return (confirmed, credential);
        }

        throw new OAuthTokenException("oauth_account_changed", "The OAuth account changed while credentials were being read.");
    }

    private static bool SameAccountBinding(OAuthAccount left, OAuthAccount right)
        => string.Equals(left.Id, right.Id, StringComparison.Ordinal) &&
           string.Equals(left.ProviderId, right.ProviderId, StringComparison.Ordinal) &&
           left.Kind == right.Kind &&
           string.Equals(left.SubjectId, right.SubjectId, StringComparison.Ordinal) &&
           string.Equals(left.MetadataJson, right.MetadataJson, StringComparison.Ordinal) &&
           left.Enabled == right.Enabled &&
           left.State == right.State;

    private static void EnsureUsable(OAuthAccount account)
    {
        if (!account.IsUsable(DateTimeOffset.UtcNow))
        {
            throw new OAuthTokenException(account.State switch
            {
                OAuthAccountState.LoginRequired => "oauth_login_required",
                OAuthAccountState.Disabled => "oauth_account_disabled",
                OAuthAccountState.Revoked => "oauth_access_revoked",
                OAuthAccountState.Invalid => "oauth_credential_invalid",
                _ => "oauth_account_unavailable"
            }, "The OAuth account is not available.");
        }
    }

    private static IReadOnlyDictionary<string, string> ParseMetadata(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String ||
                    property.Name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Contains("code", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = property.Value.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    values[property.Name] = value;
                }
            }

            return values;
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static string? ReadChatGptAccountId(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("chatgptAccountId", out var value) &&
                   value.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public interface IOAuthTokenCoordinator
{
    Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default);
    Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default);
}

public sealed record OAuthAccessTokenLease(
    string AccountId,
    string AccessToken,
    DateTimeOffset ExpiresAtUtc,
    string? ChatGptAccountId = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? AccountSubjectId = null);
