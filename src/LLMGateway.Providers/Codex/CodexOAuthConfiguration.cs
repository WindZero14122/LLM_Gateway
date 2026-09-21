namespace LLMGateway.Providers.Codex;

/// <summary>Validates Codex OAuth configuration and applies the built-in OpenAI defaults.</summary>
public static class CodexOAuthConfiguration
{
    public static bool TryCreate(IConfigurationView configuration, out CodexOAuthOptions? options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        options = null;
        var authorizationValue = configuration["AuthorizationEndpoint"] ?? CodexOAuthDefaults.AuthorizationEndpoint.ToString();
        var tokenValue = configuration["TokenEndpoint"] ?? CodexOAuthDefaults.TokenEndpoint.ToString();
        var clientId = configuration["ClientId"] ?? CodexOAuthDefaults.ClientId;
        if (!TryHttpUri(authorizationValue, out var authorization) ||
            !TryHttpUri(tokenValue, out var token) ||
            string.IsNullOrWhiteSpace(clientId))
        {
            return false;
        }

        Uri? userInfo = null;
        if (!string.IsNullOrWhiteSpace(configuration["UserInfoEndpoint"]) &&
            !TryHttpUri(configuration["UserInfoEndpoint"], out userInfo))
        {
            return false;
        }

        Uri? deviceAuthorization = null;
        if (!string.IsNullOrWhiteSpace(configuration["DeviceAuthorizationEndpoint"]) &&
            !TryHttpUri(configuration["DeviceAuthorizationEndpoint"], out deviceAuthorization))
        {
            return false;
        }

        options = CodexOAuthOptions.Create(authorization, token, clientId,
            configuration["ClientSecret"], userInfo,
            configuration["Scope"] ?? CodexOAuthDefaults.Scope,
            deviceAuthorization);
        return true;
    }

    public static bool TryCreateCompatibilityProfile(IConfigurationView configuration, out CodexCompatibilityProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        profile = null;
        var endpointValue = configuration["ResponsesEndpoint"] ?? CodexOAuthDefaults.ResponsesEndpoint.ToString();
        var originator = configuration["Originator"] ?? CodexOAuthDefaults.Originator;
        var userAgent = configuration["UserAgent"] ?? CodexOAuthDefaults.UserAgent;
        var clientVersion = configuration["ClientVersion"] ?? CodexOAuthDefaults.ClientVersion;
        if (!TryHttpUri(endpointValue, out var endpoint) ||
            string.IsNullOrWhiteSpace(originator) ||
            string.IsNullOrWhiteSpace(userAgent) ||
            string.IsNullOrWhiteSpace(clientVersion))
        {
            return false;
        }

        var revision = CodexOAuthDefaults.ProtocolRevision;
        if (!string.IsNullOrWhiteSpace(configuration["Revision"]) &&
            (!int.TryParse(configuration["Revision"], out revision) || revision < 1))
        {
            return false;
        }

        var profileId = configuration["ProfileId"] ?? CodexOAuthDefaults.ProtocolProfileId;
        profile = CodexCompatibilityProfile.Create(
            endpoint,
            originator,
            userAgent,
            revision,
            profileId,
            clientVersion);
        return true;
    }

    private static bool TryHttpUri(string? value, out Uri uri)
        => Uri.TryCreate(value, UriKind.Absolute, out uri!) &&
           string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}

public interface IConfigurationView
{
    string? this[string key] { get; }
}

public sealed class DictionaryConfigurationView(IReadOnlyDictionary<string, string?> values) : IConfigurationView
{
    private readonly IReadOnlyDictionary<string, string?> _values = values ?? throw new ArgumentNullException(nameof(values));
    public string? this[string key] => _values.TryGetValue(key, out var value) ? value : null;
}
