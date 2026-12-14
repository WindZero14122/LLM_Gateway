using LLMGateway.Core;

namespace LLMGateway.Providers.Codex;

/// <summary>
/// Protocol constants used by the OpenAI Codex ChatGPT login flow. These are
/// intentionally kept in code so a normal login never turns into a manual
/// OAuth configuration exercise. Persisted settings can still override them
/// for development or a future protocol migration.
/// </summary>
public static class CodexOAuthDefaults
{
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    public const string Scope = "openid profile email offline_access api.connectors.read api.connectors.invoke";
    public const string Originator = "codex_cli_rs";
    // The backend gates model availability by the client compatibility version.
    // Keep inference and discovery aligned: a newer catalog alone can expose
    // models that the old inference profile cannot request. Codex 0.177.4
    // lists gpt-6.3-astra for eligible accounts; keep the catalog account-driven.
    public const string ClientVersion = "0.177.4";
    public const string UserAgent = "codex_cli_rs/" + ClientVersion;
    public const string ModelsClientVersion = ClientVersion;
    public const string ResponsesBeta = "responses=experimental";
    public const string ProtocolProfileId = "codex-account-v1";
    // These loopback values are part of the Codex OAuth client's registered redirect allow-list.
    public const int BrowserCallbackPort = 1455;
    public const int BrowserCallbackFallbackPort = 1457;
    public const string BrowserCallbackPath = "/auth/callback";
    public const int ProtocolRevision = 1;

    public static Uri AuthorizationEndpoint => new("https://auth.openai.com/oauth/authorize");

    public static Uri TokenEndpoint => new("https://auth.openai.com/oauth/token");

    public static Uri ResponsesEndpoint => new("https://chatgpt.com/backend-api/codex/responses");

    /// <summary>Account-scoped model catalog for the Sign in with ChatGPT flow.</summary>
    public static Uri ModelsEndpoint => new("https://api.openai.com/v1/models");

    /// <summary>OpenAI/Codex account quota endpoint used by the official client surfaces.</summary>
    public static Uri UsageEndpoint => new("https://chatgpt.com/backend-api/wham/usage");

    public static Uri CreateBrowserCallbackUri(int port)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        return new Uri($"http://localhost:{port}{BrowserCallbackPath}", UriKind.Absolute);
    }
}

/// <summary>OpenAI Codex OAuth endpoints and client settings.</summary>
public sealed record CodexOAuthOptions(
    Uri AuthorizationEndpoint,
    Uri TokenEndpoint,
    string ClientId,
    string? ClientSecret = null,
    Uri? UserInfoEndpoint = null,
    string Scope = CodexOAuthDefaults.Scope,
    bool IsConfigured = true,
    Uri? DeviceAuthorizationEndpoint = null)
{
    public static CodexOAuthOptions Create(
        Uri authorizationEndpoint,
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret = null,
        Uri? userInfoEndpoint = null,
        string scope = CodexOAuthDefaults.Scope,
        Uri? deviceAuthorizationEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(authorizationEndpoint);
        ArgumentNullException.ThrowIfNull(tokenEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (!string.Equals(authorizationEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Codex authorization endpoint must use HTTPS.", nameof(authorizationEndpoint));
        }
        if (!string.Equals(tokenEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Codex token endpoint must use HTTPS.", nameof(tokenEndpoint));
        }
        if (userInfoEndpoint is not null && !string.Equals(userInfoEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Codex user-info endpoint must use HTTPS.", nameof(userInfoEndpoint));
        }
        if (deviceAuthorizationEndpoint is not null && !string.Equals(deviceAuthorizationEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Codex device-authorization endpoint must use HTTPS.", nameof(deviceAuthorizationEndpoint));
        }
        return new CodexOAuthOptions(authorizationEndpoint, tokenEndpoint, clientId.Trim(), clientSecret, userInfoEndpoint, scope.Trim(), true, deviceAuthorizationEndpoint);
    }

    public static CodexOAuthOptions Unconfigured()
        => new(
            new Uri("https://invalid.local/oauth/authorize"),
            new Uri("https://invalid.local/oauth/token"),
            "unconfigured-codex-client",
            IsConfigured: false);
}

/// <summary>Headers required by the Codex Responses compatibility profile.</summary>
public sealed record CodexCompatibilityProfile(
    Uri ResponsesEndpoint,
    string Originator,
    string UserAgent,
    int Revision = 1,
    string ProfileId = "codex-account-v1",
    string ClientVersion = CodexOAuthDefaults.ClientVersion,
    bool Enabled = true)
{
    // Only built-in account profiles should select a version from a caller.
    public bool UseDetectedClientVersion { get; init; }

    public CodexCompatibilityProfile WithDetectedClientVersion(string? value)
    {
        if (!UseDetectedClientVersion || CodexClientVersion.Normalize(value) is not { } version)
            return this;
        return this with { ClientVersion = version, UserAgent = "codex_cli_rs/" + version };
    }

    public static CodexCompatibilityProfile Create(
        Uri responsesEndpoint,
        string originator,
        string userAgent,
        int revision = 1,
        string profileId = "codex-account-v1",
        string clientVersion = CodexOAuthDefaults.ClientVersion,
        bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(responsesEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(originator);
        ArgumentException.ThrowIfNullOrWhiteSpace(userAgent);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientVersion);
        if (!string.Equals(responsesEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Codex Responses endpoint must use HTTPS.", nameof(responsesEndpoint));
        }
        if (revision < 1) throw new ArgumentOutOfRangeException(nameof(revision));
        return new CodexCompatibilityProfile(
            responsesEndpoint,
            originator.Trim(),
            userAgent.Trim(),
            revision,
            profileId.Trim(),
            clientVersion.Trim(),
            enabled);
    }

    public static CodexCompatibilityProfile Unconfigured()
        => Create(
            new Uri("https://invalid.local/codex/responses"),
            "unconfigured-codex",
            "LLMGateway-Codex/0.0",
            enabled: false,
            profileId: "unconfigured",
            clientVersion: CodexOAuthDefaults.ClientVersion);
}
