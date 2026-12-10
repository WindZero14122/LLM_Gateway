using System.Diagnostics.CodeAnalysis;

namespace LLMGateway.App;

internal static class SidebarProgressCheckRoutePolicy
{
    public const string ExactMessage = "\u68c0\u67e5\u8fdb\u5ea6";
    public const int DefaultIntervalMinutes = 10;
    public const int MinimumIntervalMinutes = 1;
    public const int MaximumIntervalMinutes = 120;

    private const string RequiredHost = "chatgpt.com";

    public static bool TryParseStrictDotChatRoute(
        string? url,
        [NotNullWhen(true)] out ParsedDotChatRoute? route,
        out string failureReason)
    {
        route = null;
        var candidate = url?.Trim();
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains('\\'))
        {
            failureReason = "\u5f53\u524d\u6807\u7b7e\u9875\u6ca1\u6709\u6709\u6548\u7f51\u5740\u3002";
            return false;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            failureReason = "\u5f53\u524d\u7f51\u5740\u683c\u5f0f\u65e0\u6548\u3002";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            failureReason = "\u4ec5\u5141\u8bb8\u4e25\u683c HTTPS \u7684 chatgpt.com Dot \u4f1a\u8bdd\u9875\u9762\u3002";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            failureReason = "\u4e0d\u5141\u8bb8\u5305\u542b\u51ed\u636e\u7684\u7f51\u5740\u3002";
            return false;
        }

        if (!string.Equals(uri.IdnHost, RequiredHost, StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort)
        {
            failureReason = "\u4ec5\u5141\u8bb8\u9ed8\u8ba4\u7aef\u53e3\u7684 https://chatgpt.com/dots/... \u8def\u7531\u3002";
            return false;
        }

        var rawSegments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length != 2 || !string.Equals(rawSegments[0], "dots", StringComparison.Ordinal))
        {
            failureReason = "\u5f53\u524d\u9875\u9762\u4e0d\u662f\u5177\u4f53\u7684 /dots/<id> \u5df2\u6709 Dot \u4f1a\u8bdd\u8def\u7531\u3002";
            return false;
        }

        var urlSegment = rawSegments[1];
        if (string.IsNullOrWhiteSpace(urlSegment) ||
            string.Equals(urlSegment, ".", StringComparison.Ordinal) ||
            string.Equals(urlSegment, "..", StringComparison.Ordinal) ||
            string.Equals(urlSegment, "new", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(urlSegment, "create", StringComparison.OrdinalIgnoreCase) ||
            urlSegment.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
        {
            failureReason = "URL \u4e2d\u7684 Dot \u8def\u5f84\u6bb5\u65e0\u6548\u6216\u4e3a\u65b0\u5efa\u9875\u3002";
            return false;
        }

        // URL segment is route identity only; it is NOT a proven room ID.
        // Room identity must be re-verified by a unique DOM marker inside the page.
        var origin = "https://chatgpt.com";
        var pathname = uri.AbsolutePath;
        var search = uri.Query;
        var canonical = $"{origin}{pathname}{search}";
        route = new ParsedDotChatRoute(origin, pathname, search, canonical, urlSegment);
        failureReason = string.Empty;
        return true;
    }

    public static bool TryValidateIntervalMinutes(int minutes, out TimeSpan interval, out string failureReason)
    {
        if (minutes < MinimumIntervalMinutes || minutes > MaximumIntervalMinutes)
        {
            interval = default;
            failureReason = $"\u95f4\u9694\u5fc5\u987b\u5728 {MinimumIntervalMinutes} \u5230 {MaximumIntervalMinutes} \u5206\u949f\u4e4b\u95f4\u3002";
            return false;
        }

        interval = TimeSpan.FromMinutes(minutes);
        failureReason = string.Empty;
        return true;
    }
}
