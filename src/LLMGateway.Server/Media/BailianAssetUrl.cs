namespace LLMGateway.Server.Media;

/// <summary>Validate the shape of a link returned to the caller, not permission to fetch it.</summary>
internal static class BailianAssetUrl
{
    internal static string? Read(string? url)
        => url is { Length: > 0 and <= 8192 } &&
           !url.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') &&
           Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
           uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
           uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') &&
           uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
           ? url : null;
}
