namespace LLMGateway.Core;

/// <summary>Authorization material resolved for one outbound provider request.</summary>
public abstract record ProviderAuthorization
{
    private ProviderAuthorization() { }

    public sealed record ApiKey(string Value) : ProviderAuthorization
    {
        public string ApiKeyValue => Value;

        public override string ToString() => "[REDACTED API KEY AUTHORIZATION]";
    }

    public sealed record OAuth(
        string AccountId,
        string AccessToken,
        DateTimeOffset ExpiresAtUtc,
        IReadOnlyDictionary<string, string>? Metadata = null) : ProviderAuthorization
    {
        public IReadOnlyDictionary<string, string> Metadata { get; } =
            Metadata is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(Metadata, StringComparer.Ordinal);

        public override string ToString() => "[REDACTED OAUTH AUTHORIZATION]";
    }
}

/// <summary>Token set returned by an OAuth token endpoint.</summary>
public sealed record OAuthTokenSet(
    string AccessToken,
    string? RefreshToken,
    string? IdToken,
    string TokenType,
    DateTimeOffset ExpiresAtUtc,
    string? Scope)
{
    public override string ToString() => "[REDACTED OAUTH TOKEN SET]";
}

/// <summary>Non-secret identity information obtained after OAuth login.</summary>
public sealed record OAuthIdentity(
    string SubjectId,
    string? Email,
    string? DisplayName,
    string? AccountId = null)
{
    public string EffectiveDisplayName =>
        string.IsNullOrWhiteSpace(DisplayName)
            ? Email ?? SubjectId
            : DisplayName.Trim();
}

/// <summary>Persisted OAuth account metadata; token material is stored separately.</summary>
public sealed record OAuthAccount(
    string Id,
    string ProviderId,
    OAuthProviderKind Kind,
    string DisplayName,
    string? Email,
    string? SubjectId,
    bool Enabled,
    OAuthAccountState State,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset? LastRefreshAtUtc,
    DateTimeOffset? LastSuccessAtUtc,
    DateTimeOffset? LastFailureAtUtc,
    string? LastErrorCode,
    DateTimeOffset? CooldownUntilUtc,
    string MetadataJson)
{
    public string EffectiveDisplayName =>
        string.IsNullOrWhiteSpace(DisplayName)
            ? Email ?? SubjectId ?? Id
            : DisplayName.Trim();

    /// <summary>Returns a stable persisted state, recovering transient Refreshing after a restart.</summary>
    public OAuthAccountState RecoverAfterStartup()
        => State == OAuthAccountState.Refreshing
            ? OAuthAccountState.Ready
            : State;

    /// <summary>Enforces the single source of truth for user-disabled accounts.</summary>
    public bool IsUsable(DateTimeOffset nowUtc)
        => Enabled &&
           (State is OAuthAccountState.Ready or OAuthAccountState.Expiring ||
            State == OAuthAccountState.TemporarilyUnavailable &&
            CooldownUntilUtc is not null && CooldownUntilUtc <= nowUtc) &&
           (CooldownUntilUtc is null || CooldownUntilUtc <= nowUtc);
}

/// <summary>Protected OAuth token material persisted for an account.</summary>
public sealed record OAuthCredential(
    string AccountId,
    string ProtectedAccessToken,
    string? ProtectedRefreshToken,
    string? ProtectedIdToken,
    string TokenType,
    DateTimeOffset ExpiresAtUtc,
    string? Scope,
    long Revision);

/// <summary>OAuth account metadata returned by a provider-specific model discovery call.</summary>
public sealed record DiscoveredOAuthModel(
    string UpstreamModelId,
    string DisplayName,
    CapabilityProfile Capabilities,
    IReadOnlyList<ReasoningEffort>? ReasoningEfforts,
    string MetadataJson);

/// <summary>Provider-neutral OAuth contract implemented by Codex and Antigravity adapters.</summary>
public interface IOAuthProvider
{
    OAuthProviderKind Kind { get; }

    Task<OAuthLoginStartResult> StartLoginAsync(
        OAuthLoginOptions options,
        CancellationToken cancellationToken = default);

    Task<OAuthLoginResult> CompleteLoginAsync(
        OAuthCallback callback,
        CancellationToken cancellationToken = default);

    Task<OAuthTokenSet> RefreshAsync(
        OAuthRefreshContext context,
        CancellationToken cancellationToken = default);

    Task<OAuthIdentity> GetIdentityAsync(
        string accessToken,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken = default);
}

public sealed record OAuthLoginOptions(
    string TransactionId,
    Uri RedirectUri,
    string CodeChallenge,
    string State,
    string? CodeVerifier = null,
    bool PreferDeviceCode = false);

public sealed record OAuthLoginStartResult(
    string TransactionId,
    Uri AuthorizationUri,
    Uri RedirectUri,
    DateTimeOffset ExpiresAtUtc,
    bool RequiresManualCallback);

/// <summary>Non-secret instructions shown to a user during a device-code login.</summary>
public sealed record OAuthDeviceCodeLoginInstructions(
    string TransactionId,
    Uri VerificationUri,
    string UserCode,
    DateTimeOffset ExpiresAtUtc);

public sealed record OAuthCallback(
    string TransactionId,
    string? Code,
    string? State,
    string? Error,
    string? ErrorDescription,
    string? ClientId = null,
    string? Scope = null);

public sealed record OAuthLoginResult(
    OAuthIdentity Identity,
    OAuthTokenSet Tokens,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record OAuthRefreshContext(
    string AccountId,
    string RefreshToken,
    string? Scope,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record OAuthAccountContext(
    string AccountId,
    OAuthIdentity? Identity,
    string AccessToken,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Stable, sanitized OAuth failure returned by provider adapters.</summary>
public class OAuthTokenException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Protects token strings at the boundary between runtime and persistence.</summary>
public interface IOAuthTokenProtector
{
    string Protect(string secret);

    string Unprotect(string protectedSecret);
}

/// <summary>Repository boundary for protected OAuth material and account state.</summary>
public interface IOAuthCredentialRepository
{
    Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default);

    Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default);

    Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default);

    Task UpdateCredentialAsync(
        OAuthCredential credential,
        long expectedRevision,
        CancellationToken cancellationToken = default);

    Task UpdateAccountStateAsync(
        string accountId,
        OAuthAccountState state,
        string? errorCode = null,
        DateTimeOffset? cooldownUntilUtc = null,
        CancellationToken cancellationToken = default);

    /// <summary>Commits a refresh outcome only for the unchanged account and credential that started it.</summary>
    Task<bool> TryCommitRefreshOutcomeAsync(
        OAuthAccount expectedAccount,
        OAuthCredential expectedCredential,
        OAuthCredential? refreshedCredential,
        OAuthAccountState state,
        string? errorCode = null,
        DateTimeOffset? cooldownUntilUtc = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The OAuth repository must support atomic refresh outcomes.");

    Task DeleteAsync(string accountId, CancellationToken cancellationToken = default);
}

/// <summary>Optional read-only lookup for Codex accounts stored under their provider IDs.</summary>
public interface ICodexOAuthAccountLookup
{
    Task<IReadOnlyList<OAuthAccount>> ListProviderKeyedCodexAccountsAsync(CancellationToken cancellationToken = default);

    /// <summary>Discovery only. Also include legacy account-keyed registrations, never their credentials.</summary>
    Task<IReadOnlyList<OAuthAccount>> ListCodexCatalogAccountsAsync(CancellationToken cancellationToken = default)
        => ListProviderKeyedCodexAccountsAsync(cancellationToken);
}

/// <summary>Redacts OAuth/API secrets before values reach logs or diagnostics.</summary>
public interface ISensitiveDataRedactor
{
    string Redact(string value);
}
