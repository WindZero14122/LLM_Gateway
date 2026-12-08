using System.Globalization;

namespace LLMGateway.Core;

public static class BasaltProvider
{
    public const int DefaultPort = 18082;
    public static string BaseUrl(int port) => new UriBuilder("http", "127.0.0.1", port, "v1").Uri.AbsoluteUri;

    public static bool TryGetPort(string url, out int port)
    {
        port = 0;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.Port < 1024 ||
            uri.AbsolutePath.TrimEnd('/') != "/v1" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        port = uri.Port;
        return true;
    }

    public static bool TryParsePort(string value, out int port)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1024 and <= 65535;
}
