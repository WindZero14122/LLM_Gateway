namespace LLMGateway.Providers.WorkBuddy;

public sealed record WorkBuddyOAuthOptions(
    Uri BaseUrl,
    string ClientUserAgent = "CLI/2.63.2 CodeBuddy/2.63.2",
    string ProductUserAgent = "WorkBuddy/5.8.3 WorkBuddy/5.8.3 CLI/2.161.0",
    string ClientVersion = "5.8.3",
    string Product = "WorkBuddy",
    string ChatProduct = "SaaS")
{
    public static readonly Uri DefaultCnBaseUrl = new("https://copilot.tencent.com");
    public static readonly Uri DefaultGlobalBaseUrl = new("https://www.workbuddy.ai");

    public static WorkBuddyOAuthOptions CreateDefault(bool isGlobal = false) => new(
        BaseUrl: isGlobal ? DefaultGlobalBaseUrl : DefaultCnBaseUrl);
}