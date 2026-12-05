using LLMGateway.Core.Search;

namespace LLMGateway.Tests;

public sealed class SearchRouterTests
{
    private static readonly DateOnly Today = new(2026, 8, 30);
    private static readonly DateTimeOffset Now = new(2026, 8, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PriorityFailover_SortsByPriorityAscending()
    {
        var providers = new[]
        {
            new SearchProviderConfig("p3", "Provider 3", SearchProviderKind.Tavily, "http://p3", Priority: 3),
            new SearchProviderConfig("p1", "Provider 1", SearchProviderKind.Bailian, "http://p1", Priority: 1),
            new SearchProviderConfig("p2", "Provider 2", SearchProviderKind.Metaso, "http://p2", Priority: 2),
        };

        var usages = new Dictionary<string, SearchQuotaUsage>();
        var candidates = SearchRouter.SelectCandidates(providers, usages, SearchRoutingStrategy.PriorityFailover, Today, Now);

        Assert.Equal(3, candidates.Count);
        Assert.Equal("p1", candidates[0].Config.Id);
        Assert.Equal("p2", candidates[1].Config.Id);
        Assert.Equal("p3", candidates[2].Config.Id);
    }

    [Fact]
    public void QuotaRollover_WhenPrimaryExceeded_FallbackToNextCandidate()
    {
        var p1Quota = new SearchQuotaConfig(DailyLimit: 10);
        var providers = new[]
        {
            new SearchProviderConfig("p1", "Primary Provider", SearchProviderKind.Bailian, "http://p1", Priority: 1, Quota: p1Quota),
            new SearchProviderConfig("p2", "Secondary Provider", SearchProviderKind.Tavily, "http://p2", Priority: 2),
        };

        // p1 今日已消耗 10 次（已超额）
        var usages = new Dictionary<string, SearchQuotaUsage>
        {
            ["p1"] = new SearchQuotaUsage("p1", UsedToday: 10, UsedThisMonth: 10, TotalUsed: 10, LastResetDate: Today)
        };

        var candidates = SearchRouter.SelectCandidates(providers, usages, SearchRoutingStrategy.QuotaRollover, Today, Now);

        Assert.Single(candidates);
        // p2 仍有额度，排在最前面
        Assert.Equal("p2", candidates[0].Config.Id);
        Assert.False(candidates[0].IsExceeded);
    }

    [Fact]
    public void CostFirst_PrioritizesFreeAndLowCostProviders()
    {
        var providers = new[]
        {
            new SearchProviderConfig("paid_expensive", "Expensive", SearchProviderKind.Tavily, "http://tavily", CostPerSearch: 0.05m, Priority: 1),
            new SearchProviderConfig("free_pkg", "Free Package", SearchProviderKind.Bailian, "http://bailian", CostPerSearch: null, Priority: 2),
            new SearchProviderConfig("paid_cheap", "Cheap", SearchProviderKind.Serper, "http://serper", CostPerSearch: 0.01m, Priority: 3),
        };

        var usages = new Dictionary<string, SearchQuotaUsage>();
        var candidates = SearchRouter.SelectCandidates(providers, usages, SearchRoutingStrategy.CostFirst, Today, Now);

        Assert.Equal("free_pkg", candidates[0].Config.Id);
        Assert.Equal("paid_cheap", candidates[1].Config.Id);
        Assert.Equal("paid_expensive", candidates[2].Config.Id);
    }

    [Fact]
    public void CircuitBreaker_ExcludesBrokenProvider()
    {
        var providers = new[]
        {
            new SearchProviderConfig("p1", "Provider 1", SearchProviderKind.Bailian, "http://p1", Priority: 1),
            new SearchProviderConfig("p2", "Provider 2", SearchProviderKind.Tavily, "http://p2", Priority: 2),
        };

        // p1 处于熔断冷却期内（直到 12:05）
        var usages = new Dictionary<string, SearchQuotaUsage>
        {
            ["p1"] = new SearchQuotaUsage("p1", 0, 0, 0, Today, ConsecutiveFailures: 3, CircuitBreakerUntilUtc: Now.AddMinutes(5))
        };

        var candidates = SearchRouter.SelectCandidates(providers, usages, SearchRoutingStrategy.PriorityFailover, Today, Now);

        var candidate = Assert.Single(candidates);
        Assert.Equal("p2", candidate.Config.Id);
        Assert.False(candidate.IsCircuitBroken);
    }

    [Fact]
    public void AllHardQuotasExhausted_ReturnsNoCandidates()
    {
        var providers = new[]
        {
            new SearchProviderConfig("p1", "Provider 1", SearchProviderKind.Bailian, "http://p1", Quota: new SearchQuotaConfig(DailyLimit: 1)),
            new SearchProviderConfig("p2", "Provider 2", SearchProviderKind.Tavily, "http://p2", Quota: new SearchQuotaConfig(MonthlyLimit: 1)),
            new SearchProviderConfig("p3", "Provider 3", SearchProviderKind.Metaso, "http://p3", Quota: new SearchQuotaConfig(TotalLimit: 1))
        };
        var usages = new Dictionary<string, SearchQuotaUsage>
        {
            ["p1"] = new("p1", 1, 1, 1, Today),
            ["p2"] = new("p2", 1, 1, 1, Today),
            ["p3"] = new("p3", 1, 1, 1, Today)
        };

        var candidates = SearchRouter.SelectCandidates(providers, usages, SearchRoutingStrategy.RaceSpeed, Today, Now);

        Assert.Empty(candidates);
    }
}
