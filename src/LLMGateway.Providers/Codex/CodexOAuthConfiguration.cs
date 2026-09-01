namespace LLMGateway.Providers.Codex;

/// <summary>Validates explicit Codex OAuth configuration without supplying production defaults.</summary>
public static class CodexOAuthConfiguration
{
    public static bool TryCreate(IConfigurationView configuration, out CodexOAuthOptions? options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        options = null;
        if (!TryHttpUri(configuration["AuthorizationEndpoint"], out var authorization) ||
            !TryHttpUri(configuration["TokenEndpoint"], out var token) ||
            string.IsNullOrWhiteSpace(configuration["ClientId"]))
        {
            return false;
        }

        Uri? userInfo = null;
        if (!string.IsNullOrWhiteSpace(configuration["UserInfoEndpoint"]) &&
            !TryHttpUri(configuration["UserInfoEndpoint"], out userInfo))
        {
            return false;
        }

        options = CodexOAuthOptions.Create(authorization, token, configuration["ClientId"]!,
            configuration["ClientSecret"], userInfo,
            configuration["Scope"] ?? "openid profile email offline_access");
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

