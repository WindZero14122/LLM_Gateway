namespace LLMGateway.App;

public static class StatisticsHeaderScrollRules
{
    public static string NormalizeTabKey(string? tabKey) => tabKey switch
    {
        "overview" or "race" or "search" or "logs" => tabKey,
        _ => "overview"
    };
}
