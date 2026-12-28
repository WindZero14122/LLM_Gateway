namespace LLMGateway.Core;

public static class SpecialModelEndpointPolicy
{
    public static bool SupportsApiKeyDispatch(ProviderKind kind) => kind is
        ProviderKind.OpenAiCompatibleApiKey or ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey or
        ProviderKind.SenseNovaApiKey or ProviderKind.SenseNovaLegacyApiKey or ProviderKind.SenseNovaResponsesApiKey or
        ProviderKind.CommandCodeApiKey or ProviderKind.Basalt;

    public static bool TryReadBaseUrl(string? baseUrl, out Uri? uri)
    {
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var value) && value.Host.Length > 0 &&
            (value.Scheme == Uri.UriSchemeHttps || value.Scheme == Uri.UriSchemeHttp && value.IsLoopback) &&
            value.UserInfo.Length == 0 && value.Query.Length == 0 && value.Fragment.Length == 0)
        {
            uri = value;
            return true;
        }
        uri = null;
        return false;
    }

    public static Uri ResolveOperation(Uri baseUrl, string operationPath)
    {
        var path = baseUrl.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(operationPath, StringComparison.Ordinal)) return new UriBuilder(baseUrl) { Path = path }.Uri;

        // Strip a known API root or endpoint, keeping an optional reverse-proxy prefix.
        var roots = operationPath.StartsWith("/v1/", StringComparison.Ordinal)
            ? new[] { "/v1" }
            : new[] { "/compatible-mode/v1", "/compatible-api/v1", "/api/v1", "/v1" };
        foreach (var marker in roots)
        {
            var index = path.LastIndexOf(marker, StringComparison.Ordinal);
            if (index < 0 || path.Length != index + marker.Length && path[index + marker.Length] != '/') continue;
            path = path[..index];
            break;
        }
        return new UriBuilder(baseUrl) { Path = path + operationPath }.Uri;
    }
}
