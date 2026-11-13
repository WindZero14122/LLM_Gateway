namespace LLMGateway.Core;

public enum ProviderProxyMode
{
    Direct = 0,
    System = 1,
    Explicit = 2
}

/// <summary>Immutable outbound proxy configuration for a provider.</summary>
public sealed record ProviderNetworkOptions
{
    public static ProviderNetworkOptions Direct { get; } = new(ProviderProxyMode.Direct);

    public ProviderProxyMode Mode { get; }
    public string? ProxyUri { get; }

    public ProviderNetworkOptions(ProviderProxyMode mode = ProviderProxyMode.Direct, string? proxyUri = null)
    {
        Mode = mode;
        ProxyUri = proxyUri;
    }

    public ProviderNetworkOptions Normalize()
    {
        Validate();
        if (Mode != ProviderProxyMode.Explicit)
        {
            return Mode == ProviderProxyMode.Direct ? Direct : new ProviderNetworkOptions(Mode);
        }

        var uri = new Uri(ProxyUri!, UriKind.Absolute);
        return new ProviderNetworkOptions(ProviderProxyMode.Explicit, uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped));
    }

    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(Mode));
        }

        if (Mode != ProviderProxyMode.Explicit)
        {
            if (!string.IsNullOrWhiteSpace(ProxyUri))
            {
                throw new ArgumentException("A proxy URI is only valid in Explicit mode.", nameof(ProxyUri));
            }
            return;
        }

        if (!Uri.TryCreate(ProxyUri, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5") ||
            (uri.Scheme == "socks5" && uri.IsDefaultPort) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            (uri.AbsolutePath.Length > 1 && uri.AbsolutePath != "/"))
        {
            throw new ArgumentException("The explicit proxy must be an absolute http, https, or socks5 URI without credentials, path, query, or fragment.", nameof(ProxyUri));
        }
    }
}
