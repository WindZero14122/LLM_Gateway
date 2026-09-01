namespace LLMGateway.Providers.Codex;

/// <summary>Explicit Codex OAuth endpoints and client settings.</summary>
public sealed record CodexOAuthOptions(
    Uri AuthorizationEndpoint,
    Uri TokenEndpoint,
    string ClientId,
    string? ClientSecret = null,
    Uri? UserInfoEndpoint = null,
    string Scope = "openid profile email offline_access")
{
    public static CodexOAuthOptions Create(
        Uri authorizationEndpoint,
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret = null,
        Uri? userInfoEndpoint = null,
        string scope = "openid profile email offline_access")
    {
        ArgumentNullException.ThrowIfNull(authorizationEndpoint);
        ArgumentNullException.ThrowIfNull(tokenEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return new CodexOAuthOptions(authorizationEndpoint, tokenEndpoint, clientId.Trim(), clientSecret, userInfoEndpoint, scope.Trim());
    }
}

/// <summary>Headers required by the Codex Responses compatibility profile.</summary>
public sealed record CodexCompatibilityProfile(
    Uri ResponsesEndpoint,
    string Originator,
    string UserAgent,
    int Revision = 1)
{
    public static CodexCompatibilityProfile Create(Uri responsesEndpoint, string originator, string userAgent, int revision = 1)
    {
        ArgumentNullException.ThrowIfNull(responsesEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(originator);
        ArgumentException.ThrowIfNullOrWhiteSpace(userAgent);
        if (revision < 1) throw new ArgumentOutOfRangeException(nameof(revision));
        return new CodexCompatibilityProfile(responsesEndpoint, originator.Trim(), userAgent.Trim(), revision);
    }
}
