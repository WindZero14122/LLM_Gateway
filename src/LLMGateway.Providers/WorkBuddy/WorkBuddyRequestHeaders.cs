using System.Net.Http.Headers;

namespace LLMGateway.Providers.WorkBuddy;

public enum WorkBuddyRequestPurpose { Chat, Catalog, Refresh }

public static class WorkBuddyRequestHeaders
{
    public static void Apply(HttpRequestMessage request, WorkBuddyOAuthOptions options,
        WorkBuddyRequestPurpose purpose, string? uid = null, string? domain = null)
    {
        foreach (var name in new[] { "User-Agent", "X-Product", "X-Requested-With", "Origin", "Referer",
            "X-User-Id", "X-No-User-Id", "X-Domain", "X-No-Department-Info" }) request.Headers.Remove(name);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(purpose == WorkBuddyRequestPurpose.Chat ? "text/event-stream" : "application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", purpose == WorkBuddyRequestPurpose.Catalog ? options.ProductUserAgent : options.ClientUserAgent);
        request.Headers.TryAddWithoutValidation("X-Product", purpose == WorkBuddyRequestPurpose.Chat ? options.ChatProduct : options.Product);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        var origin = options.BaseUrl.Host.Equals("www.workbuddy.ai", StringComparison.OrdinalIgnoreCase) ? "https://www.workbuddy.ai" : "https://www.codebuddy.cn";
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Referer", origin + "/");
        request.Headers.TryAddWithoutValidation(string.IsNullOrWhiteSpace(uid) ? "X-No-User-Id" : "X-User-Id", string.IsNullOrWhiteSpace(uid) ? "1" : uid);
        request.Headers.TryAddWithoutValidation(string.IsNullOrWhiteSpace(domain) ? "X-No-Department-Info" : "X-Domain", string.IsNullOrWhiteSpace(domain) ? "1" : domain);
    }
}
