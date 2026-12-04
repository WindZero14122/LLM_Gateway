using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace LLMGateway.App;

internal static class SidebarBrowserAddress
{
    internal const string DefaultSearchUrlTemplate = "https://www.bing.com/search?q={0}";

    public static bool TryParse(string input, [NotNullWhen(true)] out Uri? address)
    {
        input = input.Trim();
        if (!input.Contains("://", StringComparison.Ordinal)) input = "https://" + input;
        return TryGetWebAddress(input, out address);
    }

    public static bool IsWebAddress(string input) => TryGetWebAddress(input, out _);

    public static bool TryResolveUserInput(
        string input,
        string searchUrlTemplate,
        [NotNullWhen(true)] out Uri? target)
    {
        target = null;
        var value = input?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\\')) return false;

        if (IsLocalhostInput(value))
            return TryGetWebAddress("http://" + value, out target);

        if (IsHostWithPort(value))
        {
            var authority = value[..value.LastIndexOf(':')];
            var authorityScheme = IPAddress.TryParse(authority, out var address) && IPAddress.IsLoopback(address)
                ? "http://"
                : "https://";
            return TryGetWebAddress(authorityScheme + value, out target);
        }

        if (TryGetExplicitScheme(value, out var scheme))
        {
            if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;

            return TryGetWebAddress(value, out target);
        }

        if (TryParseWebAddressInput(value, out target)) return true;
        if (!IsValidSearchUrlTemplate(searchUrlTemplate)) return false;

        var encodedQuery = Uri.EscapeDataString(value);
        var searchAddress = searchUrlTemplate.Replace("{0}", encodedQuery, StringComparison.Ordinal);
        if (TryGetWebAddress(searchAddress, out target)) return true;

        target = null;
        return false;
    }

    internal static bool TryParseWebAddressInput(string input, [NotNullWhen(true)] out Uri? address)
    {
        address = null;
        var value = input?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\\')) return false;

        if (IsLocalhostInput(value) && !value.Contains("://", StringComparison.Ordinal))
            return TryGetWebAddress("http://" + value, out address);

        if (TryGetExplicitScheme(value, out var scheme))
        {
            if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
            return TryGetWebAddress(value, out address);
        }

        if (!TryParse(value, out var candidate) || candidate is null ||
            !IsPlausibleBareWebHost(candidate.IdnHost)) return false;

        address = candidate;
        return true;
    }

    internal static bool IsValidSearchUrlTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return false;
        var tokenIndex = template.IndexOf("{0}", StringComparison.Ordinal);
        if (tokenIndex < 0 || template.IndexOf("{0}", tokenIndex + 3, StringComparison.Ordinal) >= 0)
            return false;

        var probe = template.Replace("{0}", "query", StringComparison.Ordinal);
        return TryGetWebAddress(probe, out _);
    }

    private static bool TryGetWebAddress(string input, [NotNullWhen(true)] out Uri? address)
    {
        if (!input.Contains('\\') && Uri.TryCreate(input, UriKind.Absolute, out var candidate) &&
            (candidate.Scheme is "http" or "https") && candidate.Host.Length > 0 && candidate.UserInfo.Length == 0)
        {
            address = candidate;
            return true;
        }

        address = null;
        return false;
    }

    private static bool IsLocalhostInput(string value)
        => value.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
           value.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase) ||
           value.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase) ||
           value.StartsWith("localhost?", StringComparison.OrdinalIgnoreCase) ||
           value.StartsWith("localhost#", StringComparison.OrdinalIgnoreCase);

    private static bool IsHostWithPort(string value)
    {
        var colon = value.LastIndexOf(':');
        if (colon <= 0 || colon == value.Length - 1 ||
            !value[(colon + 1)..].All(char.IsAsciiDigit)) return false;

        var candidate = value[..colon];
        if (candidate.Contains(':')) return false;
        return candidate.Contains('.') || IPAddress.TryParse(candidate, out _);
    }

    private static bool TryGetExplicitScheme(string value, [NotNullWhen(true)] out string? scheme)
    {
        var colon = value.IndexOf(':');
        if (colon <= 0)
        {
            scheme = null;
            return false;
        }

        for (var index = 0; index < colon; index++)
        {
            var character = value[index];
            var valid = index == 0
                ? char.IsAsciiLetter(character)
                : char.IsAsciiLetterOrDigit(character) || character is '+' or '-' or '.';
            if (!valid)
            {
                scheme = null;
                return false;
            }
        }

        scheme = value[..colon];
        return true;
    }

    private static bool IsPlausibleBareWebHost(string host)
    {
        var unwrappedHost = host.Length > 1 && host[0] == '[' && host[^1] == ']'
            ? host[1..^1]
            : host;
        if (IPAddress.TryParse(unwrappedHost, out _)) return true;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        var normalizedHost = host.TrimEnd('.');
        var labels = normalizedHost.Split('.');
        if (labels.Length < 2 || labels.Any(label => label.Length is 0 or > 63)) return false;
        if (labels.Any(label => label[0] == '-' || label[^1] == '-' ||
                                label.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')))
            return false;

        var suffix = labels[^1];
        return suffix.StartsWith("xn--", StringComparison.OrdinalIgnoreCase) ||
               (suffix.Length >= 2 && suffix.Any(char.IsAsciiLetter));
    }
}
