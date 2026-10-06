namespace LLMGateway.Core;

/// <summary>Identifies the built-in CommandCode API-key provider.</summary>
public static class CommandCodeProviderIdentity
{
    private const string CanonicalHost = "api.commandcode.ai";

    public static bool IsCanonicalEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !string.Equals(baseUrl, baseUrl.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && IsCanonicalEndpoint(uri);
    }

    public static bool IsCanonicalEndpoint(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.Equals(uri.Host, CanonicalHost, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var path = uri.AbsolutePath;
        if (path.EndsWith("/", StringComparison.Ordinal))
        {
            path = path[..^1];
        }

        return string.Equals(path, "/provider", StringComparison.Ordinal) ||
               string.Equals(path, "/provider/v1", StringComparison.Ordinal);
    }

    public static bool IsCommandCode(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return IsCommandCode(provider.Kind, provider.BaseUrl);
    }

    public static bool IsCommandCode(ProviderKind kind, string? baseUrl)
        => kind == ProviderKind.CommandCodeApiKey ||
           kind == ProviderKind.OpenAiCompatibleApiKey && IsCanonicalEndpoint(baseUrl);
}
