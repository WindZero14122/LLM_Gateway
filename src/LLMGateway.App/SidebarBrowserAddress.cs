using System.Diagnostics.CodeAnalysis;

namespace LLMGateway.App;

internal static class SidebarBrowserAddress
{
    public static bool TryParse(string input, [NotNullWhen(true)] out Uri? address)
    {
        input = input.Trim();
        if (!input.Contains("://", StringComparison.Ordinal)) input = "https://" + input;
        return TryGetWebAddress(input, out address);
    }

    public static bool IsWebAddress(string input) => TryGetWebAddress(input, out _);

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
}
