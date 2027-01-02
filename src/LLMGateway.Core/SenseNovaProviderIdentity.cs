namespace LLMGateway.Core;

/// <summary>Identifies SenseNova API-key providers across built-in kinds and official HTTPS endpoints.</summary>
public static class SenseNovaProviderIdentity
{
    private static readonly string[] CanonicalHosts =
    [
        "token.sensenova.cn",
        "api.sensenova.cn"
    ];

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
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        return CanonicalHosts.Any(host => string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsSenseNova(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return IsSenseNova(provider.Kind, provider.BaseUrl);
    }

    public static bool IsSenseNova(ProviderKind kind, string? baseUrl)
        => kind is ProviderKind.SenseNovaResponsesApiKey
            or ProviderKind.SenseNovaApiKey
            or ProviderKind.SenseNovaLegacyApiKey
            || (kind == ProviderKind.OpenAiCompatibleApiKey && IsCanonicalEndpoint(baseUrl));
}
