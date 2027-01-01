using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Quota;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.OAuth;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class CodexOAuthQuotaEstimateServiceTests : IDisposable
{
    private const string ChatGptAccountId = "test-chatgpt-account";
    private const string AccountSubjectId = "subject";
    private static readonly string AccountScopeKey = OAuthAccountScopeKey.FromCodexIdentity(ChatGptAccountId, AccountSubjectId)!;
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Estimates_both_windows_from_one_shared_observation_interval()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(4);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 0), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Equal(10m, result.Primary?.EstimatedCycleLimitCny);
        Assert.Equal(20m, result.Secondary?.EstimatedCycleLimitCny);
    }

    [Fact]
    public async Task Estimates_only_usage_from_the_requested_codex_account_scope()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var reset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, reset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, reset, weeklyReset));
        await usage.RecordAsync(Record("target-request", from.AddSeconds(10),
            new UsageAttempt("provider", "model", "upstream", 200, true, false,
                Tokens(1_000_000, 0), 100, 700, OAuthAccountScopeKey: AccountScopeKey)));
        await usage.RecordAsync(Record("other-account-request", from.AddSeconds(20),
            new UsageAttempt("provider", "model", "upstream", 200, true, false,
                Tokens(9_000_000, 0), 100, 700,
                OAuthAccountScopeKey: OAuthAccountScopeKey.FromCodexIdentity("other-account", "other-subject"))));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Equal(1m, result.Primary?.GatewayCostCny);
        Assert.Equal(10m, result.Primary?.EstimatedCycleLimitCny);
        Assert.Equal(0, result.Primary?.Metadata?.UnattributedAttemptCount);
    }

    [Fact]
    public async Task Rejects_estimation_when_the_account_scope_is_missing()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var service = new CodexOAuthQuotaEstimateService(
            new SqliteCodexOAuthQuotaHistoryStore(directories),
            new SqliteProviderQuotaUsageReader(directories));

        await Assert.ThrowsAsync<ArgumentException>(() => service.EstimateAsync(
            "provider",
            "account",
            " ",
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            new Dictionary<string, ProviderModelPricing>()));
    }

    [Fact]
    public async Task Marks_estimates_as_historical_when_the_latest_observation_is_stale()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var now = DateTimeOffset.UtcNow;
        var from = now.AddMinutes(-8);
        var to = now.AddMinutes(-7);
        var reset = now.AddHours(1);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, reset, reset.AddDays(6)));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, reset, reset.AddDays(6)));
        await usage.RecordAsync(Record("stale-estimate", from.AddSeconds(10),
            new UsageAttempt("provider", "model", "upstream", 200, true, false,
                Tokens(1_000_000, 0), 100, 700, OAuthAccountScopeKey: AccountScopeKey)));
        await SetFinishedAtAsync("stale-estimate", from.AddSeconds(20));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            now.AddDays(-1),
            now,
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Equal(10m, result.Primary?.EstimatedCycleLimitCny);
        Assert.True(result.Primary?.Metadata?.IsHistorical);
        Assert.True(result.PrimaryDiagnostic.IsHistorical);
        Assert.Contains("historical_observation", result.PrimaryDiagnostic.Warnings!);
        Assert.Equal(to, result.PrimaryDiagnostic.ObservedToUtc);
    }

    [Fact]
    public async Task Marks_observations_after_the_quota_reset_as_historical()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var now = DateTimeOffset.UtcNow;
        var from = now.AddMinutes(-2);
        var to = now.AddMinutes(-1);
        var reset = now.AddSeconds(-30);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, reset, reset.AddDays(6)));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, reset, reset.AddDays(6)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            now.AddDays(-1),
            now,
            new Dictionary<string, ProviderModelPricing>());

        Assert.True(result.PrimaryDiagnostic.IsHistorical);
        Assert.Contains("historical_observation", result.PrimaryDiagnostic.Warnings!);
        Assert.Equal(to, result.PrimaryDiagnostic.ObservedToUtc);
    }

    [Fact]
    public async Task Does_not_calculate_a_delta_across_a_reset_between_observations()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var now = DateTimeOffset.UtcNow;
        var from = now.AddMinutes(-1);
        var to = now.AddMinutes(1);
        await history.RecordAsync("provider", "account", AccountScopeKey,
            Snapshot(from, 50m, 50m, now, now.AddDays(1)));
        await history.RecordAsync("provider", "account", AccountScopeKey,
            Snapshot(to, 1m, 1m, now, now.AddDays(1)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            now.AddDays(-1),
            now.AddMinutes(2),
            new Dictionary<string, ProviderModelPricing>());

        Assert.Null(result.Primary);
        Assert.Equal("quota_window_reset_waiting", result.PrimaryDiagnostic.ReasonCode);
        Assert.Equal(1, result.PrimaryDiagnostic.SampleCount);
    }

    [Fact]
    public async Task Uses_a_historical_primary_segment_when_the_latest_short_window_is_incomplete()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-2);
        var middle = from.AddMinutes(3);
        var reset = from.AddMinutes(4);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(middle, 20m, 10m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(reset, 1m, 11m, reset.AddHours(5), weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 0), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            reset.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Equal(10m, result.Primary?.EstimatedCycleLimitCny);
        Assert.True(result.PrimaryDiagnostic.IsHistorical);
        Assert.Equal("available", result.PrimaryDiagnostic.ReasonCode);
        // Robust slicing isolates the clean [from, middle] 5% interval (1 CNY / 5% = 20 CNY)
        // instead of diluting it with the trailing 1% zero-cost tail.
        Assert.Equal(20m, result.Secondary?.EstimatedCycleLimitCny);
        Assert.False(result.SecondaryDiagnostic.IsHistorical);
    }

    [Fact]
    public async Task Returns_the_available_window_when_the_other_window_was_not_reported()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, SnapshotWithoutPrimary(from, 5m, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, SnapshotWithoutPrimary(to, 10m, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 0), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Null(result.Primary);
        Assert.Equal("quota_window_not_reported", result.PrimaryDiagnostic.ReasonCode);
        Assert.Equal(20m, result.Secondary?.EstimatedCycleLimitCny);
        Assert.Equal("available", result.SecondaryDiagnostic.ReasonCode);
    }

    [Fact]
    public async Task Reports_that_a_small_quota_delta_is_waiting_for_more_usage()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 10.05m, 5.1m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 0), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Null(result.Primary);
        Assert.Equal("awaiting_usage_change", result.PrimaryDiagnostic.ReasonCode);
        Assert.Equal(0.05m, result.PrimaryDiagnostic.ObservedPercentDelta);
        Assert.Equal("small_observed_delta", Assert.Single(result.PrimaryDiagnostic.Warnings!));
        Assert.NotNull(result.Secondary);
        Assert.Equal(0.1m, result.Secondary.ObservedPercentDelta);
        Assert.Equal("低", result.Secondary.Confidence);
        Assert.Equal(QuotaEstimateQuality.Conservative, result.Secondary.Metadata?.Quality);
    }

    [Fact]
    public async Task Uses_conservative_estimate_when_pricing_is_partial()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 100_000), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.NotNull(result.Primary);
        Assert.Equal(10m, result.Primary.EstimatedCycleLimitCny);
        Assert.False(result.Primary.IsLowerBound);
        Assert.Equal(LLMGateway.Core.OAuth.QuotaEstimateQuality.Conservative, result.Primary.Metadata?.Quality);
    }

    [Fact]
    public async Task Marks_missing_output_usage_as_partial_when_total_or_reasoning_proves_output_exists()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record(
            "missing-output-evidence",
            from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false,
                new UsageTokens(1_000_000, null, null, null, null, 1_100_000), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey),
            new UsageAttempt("provider", "model", "upstream", 200, true, false,
                new UsageTokens(1_000_000, null, null, null, 10_000, 1_000_000), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, 2m, "CNY")
            });

        Assert.Equal(2m, result.Primary?.GatewayCostCny);
        Assert.Equal(2, result.Primary?.Metadata?.PartiallyPricedAttemptCount);
        Assert.Equal(QuotaEstimateQuality.Conservative, result.Primary?.Metadata?.Quality);
        Assert.Contains("output_tokens_missing", result.Primary?.Metadata?.Warnings ?? Array.Empty<string>());
    }

    [Fact]
    public async Task Reports_unpriced_gateway_usage_when_no_known_cost_could_be_computed()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        var to = from.AddMinutes(2);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "unpriced_model", "upstream", 200, true, false, Tokens(1_000_000, 100_000), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            AccountScopeKey,
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Null(result.Primary);
        Assert.Equal("unpriced_gateway_usage", result.PrimaryDiagnostic.ReasonCode);
        Assert.Equal(1, result.PrimaryDiagnostic.UnknownAttemptCount);
    }

    [Fact]
    public async Task Model_usage_only_includes_exact_account_and_counts_requests_once_per_model()
    {
        var directories = await CreateDataDirectoryAsync();
        var ledger = new SqliteUsageLedger(directories);
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        UsageAttempt Attempt(string provider, string? scope, string model, long? input, long? cache, long? output)
            => new(provider, "same-alias", model, 200, true, false,
                new UsageTokens(input, cache, null, output, null, null), 20, 100,
                OAuthAccountScopeKey: scope);

        await ledger.RecordAsync(Record("in", time,
            Attempt("provider", AccountScopeKey, "real-a", 100, 25, 10),
            Attempt("provider", AccountScopeKey, "real-a", null, null, null),
            Attempt("provider", AccountScopeKey, "real-b", 0, null, 0),
            Attempt("provider", AccountScopeKey, "real-b", 10, 14, null),
            Attempt("provider", AccountScopeKey, "real-c", 8, 8, null)));
        await ledger.RecordAsync(Record("outside-scope", time,
            Attempt("provider", "other-scope", "real-a", 900, 800, 50),
            Attempt("provider", null, "real-a", 900, 800, 50),
            Attempt("other-provider", AccountScopeKey, "real-a", 900, 800, 50)));
        await ledger.RecordAsync(Record("end-exclusive", time.AddMinutes(1),
            Attempt("provider", AccountScopeKey, "real-a", 900, 800, 50)));

        var reader = new SqliteProviderQuotaUsageReader(directories);
        var slice = await reader.ReadCodexModelUsageAsync("provider", AccountScopeKey, time, time.AddMinutes(1));
        Assert.False(slice.IsTruncated);
        Assert.Collection(slice.Models,
            row => Assert.Equal(new CodexModelUsageObservation("real-a", 1, 2, 100, 1, 25, 1, 10, 1, 75, 1, TotalTokens: 110), row),
            row => Assert.Equal(new CodexModelUsageObservation("real-b", 1, 2, 10, 2, null, 0, 0, 1, null, 0, TotalTokens: 10), row),
            row => Assert.Equal(new CodexModelUsageObservation("real-c", 1, 1, 8, 1, 8, 1, null, 0, 0, 1, TotalTokens: 8), row));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            reader.ReadCodexModelUsageAsync("provider", AccountScopeKey, time, time.AddDays(8)));
    }

    [Fact]
    public async Task Api_short_reference_uses_only_complete_coherent_attempts_for_verified_exact_model()
    {
        var directories = await CreateDataDirectoryAsync();
        var ledger = new SqliteUsageLedger(directories);
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        UsageAttempt Attempt(string model, long? input, long? cache, long? output, long? write = null)
            => new("provider", "alias", model, 200, true, false,
                new UsageTokens(input, cache, write, output, null, null), 20, 100,
                OAuthAccountScopeKey: AccountScopeKey);

        await ledger.RecordAsync(Record("reference", time,
            Attempt("gpt-6.3-astra", 272_000, 20_000, 1_000),
            Attempt("gpt-6.3-astra", 272_001, 20_000, 1_000),
            Attempt("gpt-6.3-astra", 100, null, 1_000),
            Attempt("gpt-6.3-astra", 100, 101, 1_000),
            Attempt("gpt-6.3-astra", 100, 5, null),
            Attempt("gpt-6.3-astra", 100, 5, 10, 7),
            Attempt("gpt-6.3-astra-alias", 100, 5, 10),
            Attempt("codex-auto-review", 100, 5, 10),
            Attempt("gpt-6-luna", 0, 0, 0)));

        var result = await new SqliteProviderQuotaUsageReader(directories)
            .ReadCodexModelUsageAsync("provider", AccountScopeKey, time, time.AddMinutes(1));
        Assert.Equal(new CodexApiShortStandardReference(2.064m, 1),
            Assert.Single(result.Models, row => row.UpstreamModelId == "gpt-6.3-astra").ApiShortStandardReference);
        Assert.Equal(new CodexApiShortStandardReference(0m, 1),
            Assert.Single(result.Models, row => row.UpstreamModelId == "gpt-6-luna").ApiShortStandardReference);
        Assert.All(result.Models.Where(row => row.UpstreamModelId is "codex-auto-review" or "gpt-6.3-astra-alias"),
            row => Assert.Null(row.ApiShortStandardReference));
    }

    [Fact]
    public async Task Codex_null_cache_write_with_no_cache_write_price_is_fully_priced()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-2);
        var to = from.AddMinutes(1);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("codex-full", from.AddSeconds(10),
            new UsageAttempt("provider", "model", "gpt-6.2-sol", 200, true, false,
                new UsageTokens(1_000_000, 500_000, null, 100_000, null, 1_100_000), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));
        await SetFinishedAtAsync("codex-full", from.AddSeconds(20));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider", "account", AccountScopeKey, from.AddDays(-1), to.AddSeconds(30),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(2m, 0.10m, null, 10m, "USD")
            });

        Assert.NotNull(result.Primary);
        Assert.Equal(QuotaEstimateQuality.Complete, result.Primary.Metadata?.Quality);
        Assert.Equal(1, result.Primary.Metadata?.FullyPricedAttemptCount);
        Assert.Equal(0, result.Primary.Metadata?.PartiallyPricedAttemptCount);
        Assert.Equal("高", result.Primary.Confidence);
    }

    [Fact]
    public async Task Rejects_weekly_estimate_when_it_falls_below_five_hour_estimate()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(2);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", AccountScopeKey, Snapshot(to, 20m, 25m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("inconsistent", from.AddSeconds(10),
            new UsageAttempt("provider", "model", "gpt-6.2-sol", 200, true, false,
                new UsageTokens(1_000_000, 0, null, 0, null, 1_000_000), 100, 700,
                OAuthAccountScopeKey: AccountScopeKey)));
        await SetFinishedAtAsync("inconsistent", from.AddSeconds(20));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider", "account", AccountScopeKey, from.AddDays(-1), to.AddSeconds(30),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, 0m, null, 1m, "CNY")
            });

        Assert.Equal(10m, result.Primary?.EstimatedCycleLimitCny);
        Assert.Null(result.Secondary);
        Assert.Equal("inconsistent_window_estimate", result.SecondaryDiagnostic.ReasonCode);
    }

    [Fact]
    public async Task Model_usage_includes_long_context_cny_cost_tiers_and_sorts_by_cost()
    {
        var directories = await CreateDataDirectoryAsync();
        var ledger = new SqliteUsageLedger(directories);
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        await ledger.RecordAsync(Record("models", time,
            // Long context (>272k) gpt-6.2-sol with preset pricing fallback.
            new UsageAttempt("provider", "m-sol", "gpt-6.2-sol", 200, true, false,
                new UsageTokens(1_000_000, 900_000, null, 10_000, null, 1_010_000), 20, 100,
                OAuthAccountScopeKey: AccountScopeKey, ReportedServiceTier: "priority"),
            // Higher attempt count but much cheaper model.
            new UsageAttempt("provider", "m-luna", "gpt-6-luna", 200, true, false,
                new UsageTokens(100_000, 0, null, 1_000, null, 101_000), 20, 100,
                OAuthAccountScopeKey: AccountScopeKey),
            new UsageAttempt("provider", "m-luna", "gpt-6-luna", 200, true, false,
                new UsageTokens(100_000, 0, null, 1_000, null, 101_000), 20, 100,
                OAuthAccountScopeKey: AccountScopeKey),
            // Unpriced custom model.
            new UsageAttempt("provider", "m-custom", "unknown-model", 200, true, false,
                new UsageTokens(50_000, 0, null, 500, null, 50_500), 20, 100,
                OAuthAccountScopeKey: AccountScopeKey)));

        var slice = await new SqliteProviderQuotaUsageReader(directories)
            .ReadCodexModelUsageAsync("provider", AccountScopeKey, time.AddMinutes(-1), time.AddMinutes(5));

        Assert.Collection(slice.Models,
            row =>
            {
                Assert.Equal("gpt-6.2-sol", row.UpstreamModelId);
                Assert.Equal(1_010_000L, row.TotalTokens);
                // 0.1M * 2 + 0.9M * 0.1 + 0.01M * 10 = 0.39 USD * 6.8 = 2.652 CNY
                Assert.Equal(2.652m, row.EstimatedApiCostCny);
                Assert.Equal(1, row.PricedAttemptCount);
                Assert.Equal(1, row.LongContextAttemptCount);
                Assert.Equal(1, row.FastTierAttemptCount);
            },
            row =>
            {
                Assert.Equal("gpt-6-luna", row.UpstreamModelId);
                Assert.Equal(202_000L, row.TotalTokens);
                Assert.True(row.EstimatedApiCostCny > 0m);
                Assert.Equal(2, row.PricedAttemptCount);
                Assert.Equal(0, row.LongContextAttemptCount);
            },
            row =>
            {
                Assert.Equal("unknown-model", row.UpstreamModelId);
                Assert.Equal(50_500L, row.TotalTokens);
                Assert.Null(row.EstimatedApiCostCny);
                Assert.Equal(0, row.PricedAttemptCount);
            });
    }

    private async Task<LocalAppDataDirectoryProvider> CreateDataDirectoryAsync()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var configuration = new SqliteGatewayConfigurationRepository(directories);
        await configuration.InitializeAsync();
        await configuration.UpsertProviderAsync(new StoredProvider(
            "provider",
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));
        var accountId = "account";
        await new SqliteOAuthCredentialRepository(directories).SaveAsync(
            new OAuthAccount(
                accountId,
                "provider",
                OAuthProviderKind.Codex,
                "OpenAI account",
                "account@example.test",
                "subject",
                true,
                OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = ChatGptAccountId })),
            new OAuthCredential(
                accountId,
                "dpapi:v1:AA==",
                null,
                null,
                "Bearer",
                DateTimeOffset.UtcNow.AddHours(1),
                null,
                1));
        return directories;
    }

    private static CodexOAuthUsageSnapshot Snapshot(
        DateTimeOffset fetchedAt,
        decimal primaryUsed,
        decimal secondaryUsed,
        DateTimeOffset primaryReset,
        DateTimeOffset secondaryReset)
        => new(
            fetchedAt,
            "codex-default",
            "plus",
            new CodexOAuthUsageWindow(primaryUsed, 300, primaryReset),
            new CodexOAuthUsageWindow(secondaryUsed, 10_080, secondaryReset),
            null);

    private static CodexOAuthUsageSnapshot SnapshotWithoutPrimary(
        DateTimeOffset fetchedAt,
        decimal secondaryUsed,
        DateTimeOffset secondaryReset)
        => new(
            fetchedAt,
            "codex-default",
            "plus",
            null,
            new CodexOAuthUsageWindow(secondaryUsed, 10_080, secondaryReset),
            null);

    private static UsageTokens Tokens(long input, long output)
        => new(input, null, null, output, null, input + output);

    private static UsageRecord Record(string requestId, DateTimeOffset startedAt, params UsageAttempt[] attempts)
        => new(requestId, startedAt, "exposed-a", false, 200, 900, attempts);

    private async Task SetFinishedAtAsync(string requestId, DateTimeOffset finishedAt)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_temporaryRoot, "GatewayData", "gateway.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE logical_requests SET FinishedAtUtc = $finishedAt WHERE Id = $requestId";
        command.Parameters.AddWithValue("$finishedAt", finishedAt.UtcDateTime);
        command.Parameters.AddWithValue("$requestId", requestId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of isolated test data.
        }
    }
}

