namespace LLMGateway.Providers.WorkBuddy;

public sealed record WorkBuddyOAuthOptions(
    Uri BaseUrl,
    string ClientUserAgent = "CLI/2.63.2 CodeBuddy/2.63.2",
    string Product = "SaaS")
{
    public static readonly Uri DefaultCnBaseUrl = new("https://copilot.tencent.com");
    public static readonly Uri DefaultGlobalBaseUrl = new("https://www.workbuddy.ai");

    public static WorkBuddyOAuthOptions CreateDefault(bool isGlobal = false) => new(
        BaseUrl: isGlobal ? DefaultGlobalBaseUrl : DefaultCnBaseUrl);
}
