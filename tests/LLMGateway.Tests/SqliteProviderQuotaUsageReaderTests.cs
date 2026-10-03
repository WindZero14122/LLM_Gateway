using LLMGateway.Core;
using LLMGateway.Core.Quota;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class SqliteProviderQuotaUsageReaderTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    private async Task<SqliteUsageLedger> CreateLedgerAsync(string root)
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        return new SqliteUsageLedger(directories);
    }

    private static UsageTokens Tokens(long input, long output)
        => new(input, null, null, output, null, input + output);

    private static UsageRecord Record(
        string requestId,
        DateTimeOffset startedAt,
        params UsageAttempt[] attempts)
        => new(requestId, startedAt, "exposed-a", false, 200, 900, attempts);

    private static SqliteProviderQuotaUsageReader Reader(string root)
        => new(new LocalAppDataDirectoryProvider("GatewayData", root));

    [Fact]
    public async Task Aggregates_known_costs_per_provider_and_window()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(10, 5), 100, 700,
                10m, new UsagePriceSnapshot(null, null, null, null, "CNY"), "configured"),
            new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(10, 5), 100, 700,
                2m, new UsagePriceSnapshot(null, null, null, null, "USD"), "configured"),
            new UsageAttempt("p1", "m1", "up1", 200, true, false, UsageTokens.Unknown, null, 800)));
        await ledger.RecordAsync(Record("r2", now,
            new UsageAttempt("p2", "m2", "up2", 200, true, false, Tokens(10, 5), 100, 700,
                99m, new UsagePriceSnapshot(null, null, null, null, "CNY"), "configured")));
        await ledger.RecordAsync(Record("r3", now.AddHours(-3),
            new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(10, 5), 100, 700,
                77m, new UsagePriceSnapshot(null, null, null, null, "CNY"), "configured")));

        // 窗口 [now-1h, now+5min)：r1 全部计入；r2 是别的供应商；r3 早于窗口起点。
        var aggregate = await Reader(_temporaryRoot).GetCostAsync("p1", now.AddHours(-1), now.AddMinutes(5));

        // CNY ¥10 + USD $2×6.8 = ¥13.6 → ¥23.6；未上报用量的尝试计为未知。
        Assert.Equal(23.6m, aggregate.KnownCostCny);
        Assert.Equal(2, aggregate.KnownAttemptCount);
        Assert.Equal(1, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Window_without_rows_returns_unknown_not_zero()
    {
        var now = DateTimeOffset.UtcNow;
        await CreateLedgerAsync(_temporaryRoot);

        var aggregate = await Reader(_temporaryRoot).GetCostAsync("p1", now.AddHours(-1), now.AddMinutes(5));

        Assert.Null(aggregate.KnownCostCny);
        Assert.Equal(0, aggregate.KnownAttemptCount);
        Assert.Equal(0, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Unknown_currency_counts_as_unknown_attempts()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(10, 5), 100, 700,
                5m, new UsagePriceSnapshot(null, null, null, null, "EUR"), "configured")));

        var aggregate = await Reader(_temporaryRoot).GetCostAsync("p1", now.AddHours(-1), now.AddMinutes(5));

        // 未知币种不伪造为 0：整组按未知计，KnownCostCny 保持 null。
        Assert.Null(aggregate.KnownCostCny);
        Assert.Equal(1, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Rmb_alias_converts_to_cny()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(10, 5), 100, 700,
                10m, new UsagePriceSnapshot(null, null, null, null, "RMB"), "configured")));

        var aggregate = await Reader(_temporaryRoot).GetCostAsync("p1", now.AddHours(-1), now.AddMinutes(5));

        Assert.Equal(10m, aggregate.KnownCostCny);
        Assert.Equal(1, aggregate.KnownAttemptCount);
    }

    [Fact]
    public async Task Failed_attempts_with_cost_are_included()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt("p1", "m1", "up1", 429, false, false, Tokens(10, 5), 100, 700,
                3m, new UsagePriceSnapshot(null, null, null, null, "CNY"), "configured"),
            new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(10, 5), 100, 700,
                4m, new UsagePriceSnapshot(null, null, null, null, "CNY"), "configured")));

        var aggregate = await Reader(_temporaryRoot).GetCostAsync("p1", now.AddHours(-1), now.AddMinutes(5));

        // 竞争落选/失败但已产生用量的尝试同样可能被供应商计费，全部计入。
        Assert.Equal(7m, aggregate.KnownCostCny);
        Assert.Equal(2, aggregate.KnownAttemptCount);
    }

    [Fact]
    public async Task Recalculates_window_cost_with_current_model_pricing()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt(
                "p1",
                "m1",
                "up1",
                200,
                true,
                false,
                Tokens(1_000_000, 100_000),
                100,
                700)));

        var aggregate = await Reader(_temporaryRoot).GetCostWithPricingAsync(
            "p1",
            now.AddMinutes(-1),
            now.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });

        Assert.Equal(2.3m, aggregate.KnownCostCny);
        Assert.Equal(1, aggregate.KnownAttemptCount);
        Assert.Equal(0, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Complete_quota_cost_marks_partially_priced_usage_unknown()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt(
                "p1",
                "m1",
                "up1",
                200,
                true,
                false,
                Tokens(1_000_000, 100_000),
                100,
                700)));

        var aggregate = await Reader(_temporaryRoot).GetCompleteCostWithPricingAsync(
            "p1",
            now.AddMinutes(-1),
            now.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, null, "CNY")
            });

        Assert.Null(aggregate.KnownCostCny);
        Assert.Equal(0, aggregate.KnownAttemptCount);
        Assert.Equal(1, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Complete_quota_cost_marks_missing_input_usage_unknown()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt(
                "p1",
                "m1",
                "up1",
                200,
                true,
                false,
                new UsageTokens(null, null, null, 100_000, null, 100_000),
                100,
                700)));

        var aggregate = await Reader(_temporaryRoot).GetCompleteCostWithPricingAsync(
            "p1",
            now.AddMinutes(-1),
            now.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });

        Assert.Null(aggregate.KnownCostCny);
        Assert.Equal(0, aggregate.KnownAttemptCount);
        Assert.Equal(1, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Complete_quota_cost_marks_unexplained_total_tokens_unknown()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt(
                "p1",
                "m1",
                "up1",
                200,
                true,
                false,
                new UsageTokens(1_000_000, null, null, null, null, 1_500_000),
                100,
                700)));

        var aggregate = await Reader(_temporaryRoot).GetCompleteCostWithPricingAsync(
            "p1",
            now.AddMinutes(-1),
            now.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });

        Assert.Null(aggregate.KnownCostCny);
        Assert.Equal(0, aggregate.KnownAttemptCount);
        Assert.Equal(1, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Antigravity_cost_is_filtered_by_account_scope_and_unknown_models_are_reported()
    {
        var now = DateTimeOffset.UtcNow;
        var scopeA = new string('A', 64);
        var scopeB = new string('B', 64);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("r1", now,
            new UsageAttempt("agy", "m1", "gemini-pro", 200, true, false, Tokens(1_000_000, 100_000), 100, 900,
                OAuthAccountScopeKey: scopeA)));
        await ledger.RecordAsync(Record("r2", now,
            new UsageAttempt("agy", "m1", "gemini-pro", 200, true, false, Tokens(2_000_000, 100_000), 100, 900,
                OAuthAccountScopeKey: scopeB)));
        await ledger.RecordAsync(Record("r3", now,
            new UsageAttempt("agy", "m2", "unclassified-model", 200, true, false, Tokens(10, 5), 100, 900,
                OAuthAccountScopeKey: scopeA)));
        await ledger.RecordAsync(Record("r4", now,
            new UsageAttempt("agy", "m1", "gemini-pro", 200, true, false, Tokens(1_000_000, 100_000), 100, 900)));

        var reader = Reader(_temporaryRoot);
        var cost = await reader.GetCompleteAntigravityCostWithPricingAsync(
            "agy", scopeA, ["m1"], now.AddMinutes(-1), now.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });
        var unattributed = await reader.GetUnattributedAntigravityAttemptCountAsync(
            "agy", scopeA, ["m1"], now.AddMinutes(-1), now.AddMinutes(1));

        Assert.Equal(2.3m, cost.KnownCostCny);
        Assert.Equal(1, cost.KnownAttemptCount);
        Assert.Equal(0, cost.UnknownAttemptCount);
        Assert.Equal(2, unattributed);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结果。
        }
    }
}
