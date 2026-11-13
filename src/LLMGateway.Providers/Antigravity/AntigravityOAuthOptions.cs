using System.Text;

namespace LLMGateway.Providers.Antigravity;

/// <summary>Endpoints and public installed-application OAuth settings for Antigravity.</summary>
public sealed record AntigravityOAuthOptions(
    Uri AuthorizationEndpoint,
    Uri TokenEndpoint,
    Uri UserInfoEndpoint,
    Uri LoadCodeAssistEndpoint,
    Uri OnboardUserEndpoint,
    Uri ModelCatalogEndpoint,
    string ClientId,
    string ClientSecret,
    string Scope,
    string UserAgent,
    string OnboardUserAgent,
    string GoogleApiClient,
    TimeSpan OnboardPollInterval,
    int OnboardMaxAttempts,
    Uri? QuotaSummaryEndpoint = null,
    // Fingerprint used only for model discovery. Upstream gates the catalog on the advertised
    // client version, so this is refreshed at runtime while inference keeps UserAgent.
    string CatalogUserAgent = AntigravityFingerprints.CatalogUserAgent)
{
    private const string PublicClientSecretBase64 = "R09DU1BYLUs1OEZXUjQ4NkxkTEoxbUxCOHNYQzR6NnFEQWY=";



    /// <summary>
    /// Defaults follow CLIProxyAPI's Antigravity OAuth/control-plane flow. The embedded
    /// installed-app client secret is public-client material and cannot be treated as confidential.
    /// </summary>
    public static AntigravityOAuthOptions CreateDefault() => new(
        new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
        new Uri("https://oauth2.googleapis.com/token"),
        new Uri("https://www.googleapis.com/oauth2/v2/userinfo?alt=json"),
        new Uri("https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist"),
        new Uri("https://daily-cloudcode-pa.googleapis.com/v1internal:onboardUser"),
        // Match the official CLI catalog: the production host can lag new model rollouts.
        new Uri("https://daily-cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels"),
        "1071006060591-tmhssin2h21lcre235vtolojh4g403ep.apps.googleusercontent.com",
        Encoding.UTF8.GetString(Convert.FromBase64String(PublicClientSecretBase64)),
        string.Join(' ', new[]
        {
            "https://www.googleapis.com/auth/cloud-platform",
            "https://www.googleapis.com/auth/userinfo.email",
            "https://www.googleapis.com/auth/userinfo.profile",
            "https://www.googleapis.com/auth/cclog",
            "https://www.googleapis.com/auth/experimentsandconfigs"
        }),
        "antigravity/hub/3.0.0 windows/amd64",
        "antigravity/hub/3.0.0 windows/amd64 google-api-nodejs-client/10.3.0",
        "gl-node/22.21.1",
        TimeSpan.FromSeconds(2),
        5,
        new Uri("https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary"),
        BuildCatalogUserAgent(AntigravityFingerprints.DefaultClientVersion));

    /// <summary>
    /// Returns a copy whose model-catalog fingerprint advertises <paramref name="clientVersion"/>.
    /// Only discovery is affected: inference keeps the fingerprint that is already proven against
    /// this account, so refreshing the catalog can never change generation behaviour.
    /// </summary>
    public AntigravityOAuthOptions WithCatalogClientVersion(string clientVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientVersion);
        return this with { CatalogUserAgent = ReplaceVersion(CatalogUserAgent, clientVersion) };
    }

    private static string BuildCatalogUserAgent(string clientVersion) => $"antigravity/hub/{clientVersion} windows/x64";

    /// <summary>Swaps only the version token so platform suffixes and trailing client ids survive.</summary>
    private static string ReplaceVersion(string userAgent, string clientVersion)
    {
        const string marker = "antigravity/hub/";
        var start = userAgent.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return userAgent;

        var versionStart = start + marker.Length;
        var versionEnd = versionStart;
        while (versionEnd < userAgent.Length &&
               (char.IsAsciiDigit(userAgent[versionEnd]) || userAgent[versionEnd] == '.'))
        {
            versionEnd++;
        }

        return string.Concat(userAgent.AsSpan(0, versionStart), clientVersion, userAgent.AsSpan(versionEnd));
    }

    public override string ToString()
        => $"{nameof(AntigravityOAuthOptions)} {{ AuthorizationEndpoint = {AuthorizationEndpoint}, TokenEndpoint = {TokenEndpoint}, ClientId = {ClientId}, ClientSecret = [REDACTED], Scope = [configured], UserAgent = {UserAgent} }}";
}
