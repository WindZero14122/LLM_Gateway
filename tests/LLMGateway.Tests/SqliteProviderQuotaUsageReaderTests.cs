using LLMGateway.Core;
using LLMGateway.Core.Quota;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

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

    private async Task SetFinishedAtAsync(string requestId, DateTimeOffset? finishedAt)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_temporaryRoot, "GatewayData", "gateway.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE logical_requests SET FinishedAtUtc = $finishedAt WHERE Id = $requestId";
        command.Parameters.AddWithValue("$finishedAt", finishedAt is { } value ? value.UtcDateTime : DBNull.Value);
        command.Parameters.AddWithValue("$requestId", requestId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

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
    public async Task Quota_cost_excludes_requests_crossing_either_sampling_boundary()
    {
        var from = new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
        var to = from.AddMinutes(1);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var usage = new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(1_000_000, 100_000), 100, 900);

        await ledger.RecordAsync(Record("inside", from.AddSeconds(10), usage));
        await SetFinishedAtAsync("inside", from.AddSeconds(20));
        await ledger.RecordAsync(Record("cross-lower", from.AddSeconds(-10), usage));
        await SetFinishedAtAsync("cross-lower", from.AddSeconds(5));
        await ledger.RecordAsync(Record("cross-upper", from.AddSeconds(30), usage));
        await SetFinishedAtAsync("cross-upper", to);
        await ledger.RecordAsync(Record("cross-entire-window", from.AddSeconds(-10), usage));
        await SetFinishedAtAsync("cross-entire-window", to.AddSeconds(10));

        var aggregate = await Reader(_temporaryRoot).GetCompleteCostWithPricingAsync(
            "p1",
            from,
            to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });

        Assert.Equal(2.3m, aggregate.KnownCostCny);
        Assert.Equal(1, aggregate.KnownAttemptCount);
        Assert.Equal(0, aggregate.UnknownAttemptCount);
    }

    [Fact]
    public async Task Null_finish_time_is_excluded_from_quota_cost_but_legacy_cost_queries_keep_start_time()
    {
        var from = new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
        var to = from.AddMinutes(1);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("legacy", from.AddSeconds(10),
            new UsageAttempt("p1", "m1", "up1", 200, true, false, Tokens(1_000_000, 100_000), 100, 900,
                5m, new UsagePriceSnapshot(2m, null, null, 3m, "CNY"), "configured")));
        await SetFinishedAtAsync("legacy", null);

        var reader = Reader(_temporaryRoot);
        var quotaCost = await reader.GetCompleteCostWithPricingAsync(
            "p1", from, to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });
        var recalculatedCost = await reader.GetCostWithPricingAsync(
            "p1", from, to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["m1"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });
        var recordedCost = await reader.GetCostAsync("p1", from, to);

        Assert.Null(quotaCost.KnownCostCny);
        Assert.Equal(0, quotaCost.KnownAttemptCount);
        Assert.Equal(0, quotaCost.UnknownAttemptCount);
        Assert.Equal(2.3m, recalculatedCost.KnownCostCny);
        Assert.Equal(5m, recordedCost.KnownCostCny);
    }

    [Fact]
    public async Task Quota_pricing_evidence_reports_pricing_account_and_completion_time_quality()
    {
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var scopeA = new string('A', 64);
        var knownUsage = new UsageTokens(1_000_000, 0, 0, 100_000, null, 1_100_000);

        await ledger.RecordAsync(Record("full", from.AddSeconds(10),
            new UsageAttempt("p1", "full", "up", 200, true, false, knownUsage, 10, 100, OAuthAccountScopeKey: scopeA)));
        await SetFinishedAtAsync("full", from.AddSeconds(11));
        await ledger.RecordAsync(Record("partial", from.AddSeconds(20),
            new UsageAttempt("p1", "partial", "up", 200, true, false, knownUsage, 10, 100, OAuthAccountScopeKey: scopeA)));
        await SetFinishedAtAsync("partial", from.AddSeconds(21));
        await ledger.RecordAsync(Record("unknown", from.AddSeconds(30),
            new UsageAttempt("p1", "full", "up", 200, true, false, UsageTokens.Unknown, 10, 100, OAuthAccountScopeKey: scopeA)));
        await SetFinishedAtAsync("unknown", from.AddSeconds(31));
        await ledger.RecordAsync(Record("unattributed", from.AddSeconds(40),
            new UsageAttempt("p1", "full", "up", 200, true, false, knownUsage, 10, 100)));
        await SetFinishedAtAsync("unattributed", from.AddSeconds(41));
        await ledger.RecordAsync(Record("cross-boundary", from.AddSeconds(50),
            new UsageAttempt("p1", "full", "up", 200, true, false, knownUsage, 10, 100, OAuthAccountScopeKey: scopeA)));
        await SetFinishedAtAsync("cross-boundary", to.AddSeconds(1));
        await ledger.RecordAsync(Record("missing-finish", from.AddSeconds(60),
            new UsageAttempt("p1", "full", "up", 200, true, false, knownUsage, 10, 100, OAuthAccountScopeKey: scopeA)));
        await SetFinishedAtAsync("missing-finish", null);
        await ledger.RecordAsync(Record("cross-lower-boundary", from.AddSeconds(-10),
            new UsageAttempt("p1", "full", "up", 200, true, false, knownUsage, 10, 100, OAuthAccountScopeKey: scopeA)));
        await SetFinishedAtAsync("cross-lower-boundary", from.AddSeconds(5));

        var evidence = await Reader(_temporaryRoot).ReadQuotaPricingEvidenceAsync(
            "p1",
            from,
            to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["full"] = new ProviderModelPricing(2m, null, null, 3m, "CNY"),
                ["partial"] = new ProviderModelPricing(2m, null, null, null, "CNY")
            },
            scopeA,
            ["full", "partial"]);

        Assert.Equal(4.3m, evidence.KnownCostCny);
        Assert.Equal(1, evidence.FullyPricedAttemptCount);
        Assert.Equal(1, evidence.PartiallyPricedAttemptCount);
        Assert.Equal(1, evidence.UnpricedAttemptCount);
        Assert.Equal(1, evidence.UnattributedAttemptCount);
        Assert.Equal(2, evidence.BoundaryExcludedAttemptCount);
        Assert.Equal(1, evidence.MissingFinishedAtAttemptCount);
        Assert.Contains("request_window_boundary_excluded", evidence.Warnings);
        Assert.Contains("request_completion_time_missing", evidence.Warnings);
    }

    [Fact]
    public async Task Quota_pricing_evidence_counts_known_cache_cost_when_input_total_is_unknown()
    {
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("cache-only", from.AddSeconds(10),
            new UsageAttempt("p1", "model", "upstream", 200, true, false,
                new UsageTokens(null, 1_000_000, 500_000, null, null, null), 100, 800)));

        var evidence = await Reader(_temporaryRoot).ReadQuotaPricingEvidenceAsync(
            "p1",
            from,
            to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["model"] = new ProviderModelPricing(null, 2m, 4m, null, "CNY")
            });

        Assert.Equal(4m, evidence.KnownCostCny);
        Assert.Equal(0, evidence.FullyPricedAttemptCount);
        Assert.Equal(1, evidence.PartiallyPricedAttemptCount);
        Assert.Equal(0, evidence.UnpricedAttemptCount);
    }

    [Fact]
    public async Task Quota_pricing_evidence_keeps_known_cost_null_when_no_item_can_be_priced()
    {
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("unpriced", from.AddSeconds(10),
            new UsageAttempt("p1", "model", "upstream", 200, true, false, UsageTokens.Unknown, 100, 800)));

        var evidence = await Reader(_temporaryRoot).ReadQuotaPricingEvidenceAsync(
            "p1",
            from,
            to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["model"] = new ProviderModelPricing(1m, null, null, 1m, "CNY")
            });

        Assert.Null(evidence.KnownCostCny);
        Assert.Equal(1, evidence.UnpricedAttemptCount);
    }

    [Fact]
    public async Task Quota_pricing_evidence_marks_unknown_output_as_partial_even_without_explicit_evidence()
    {
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("input-only", from.AddSeconds(10),
            new UsageAttempt("p1", "model", "upstream", 200, true, false,
                new UsageTokens(1_000_000, null, null, null, null, null), 100, 800)));

        var evidence = await Reader(_temporaryRoot).ReadQuotaPricingEvidenceAsync(
            "p1",
            from,
            to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["model"] = new ProviderModelPricing(2m, null, null, 3m, "CNY")
            });

        Assert.Equal(2m, evidence.KnownCostCny);
        Assert.Equal(0, evidence.FullyPricedAttemptCount);
        Assert.Equal(1, evidence.PartiallyPricedAttemptCount);
        Assert.Contains("output_tokens_missing", evidence.Warnings);
    }

    [Fact]
    public async Task Quota_pricing_evidence_does_not_treat_unknown_cache_counts_as_zero()
    {
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(Record("cache-unknown", from.AddSeconds(10),
            new UsageAttempt("p1", "model", "upstream", 200, true, false,
                new UsageTokens(1_000_000, null, null, 100_000, null, 1_100_000), 100, 800)));

        var evidence = await Reader(_temporaryRoot).ReadQuotaPricingEvidenceAsync(
            "p1",
            from,
            to,
            new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase)
            {
                ["model"] = new ProviderModelPricing(2m, 1m, 1m, 3m, "CNY")
            });

        Assert.Equal(2.3m, evidence.KnownCostCny);
        Assert.Equal(0, evidence.FullyPricedAttemptCount);
        Assert.Equal(1, evidence.PartiallyPricedAttemptCount);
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
