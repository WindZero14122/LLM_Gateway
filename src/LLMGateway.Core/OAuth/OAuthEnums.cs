namespace LLMGateway.Core;

/// <summary>Built-in upstream provider implementations.</summary>
public enum ProviderKind
{
    OpenAiCompatibleApiKey = 0,
    CodexOAuth = 1,
    AntigravityOAuth = 2,
    OpenCodeZenApiKey = 3,
    OpenCodeGoApiKey = 4,
    SenseNovaApiKey = 5,
    SenseNovaLegacyApiKey = 6,
    SenseNovaResponsesApiKey = 7,
    CommandCodeApiKey = 8,
    WorkBuddyOAuth = 9,
    AcpAgent = 10,
    BailianTokenPlan = 11,
    BailianPayAsYouGo = 12,
    Basalt = 13
}

/// <summary>OAuth-backed upstream families supported by the gateway.</summary>
public enum OAuthProviderKind
{
    Codex = 0,
    Antigravity = 1,
    WorkBuddy = 2
}

/// <summary>Persisted lifecycle state of an OAuth account.</summary>
public enum OAuthAccountState
{
    Ready = 0,
    Expiring = 1,

    /// <summary>Transient coordination state; startup recovery must never leave an account here.</summary>
    Refreshing = 2,

    LoginRequired = 3,

    /// <summary>Must always be persisted together with Enabled=false.</summary>
    Disabled = 4,

    /// <summary>Transient provider/network state; CooldownUntilUtc controls recovery.</summary>
    TemporarilyUnavailable = 5,
    Revoked = 6,
    Invalid = 7
}

/// <summary>Reason an OAuth account access token must be invalidated.</summary>
public enum OAuthInvalidationReason
{
    AccessTokenRejected = 0,
    RefreshFailed = 1,
    UserSignedOut = 2,
    ProviderRevoked = 3,

    /// <summary>The token lifetime elapsed; this does not imply that the account was revoked.</summary>
    AccessTokenExpired = 4,

    /// <summary>The refresh grant was rejected and the account normally requires login.</summary>
    RefreshTokenRejected = 5,

    /// <summary>The locally stored protected credential cannot be read or validated.</summary>
    CredentialCorrupted = 6,

    /// <summary>A non-authentication upstream failure should not invalidate the credential.</summary>
    ProviderUnavailable = 7
}

