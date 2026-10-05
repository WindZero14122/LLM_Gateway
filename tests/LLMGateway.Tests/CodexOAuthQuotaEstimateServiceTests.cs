using LLMGateway.Core;
using LLMGateway.Core.Quota;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexOAuthQuotaEstimateServiceTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Estimates_both_windows_from_one_shared_observation_interval()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(1);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 0), 100, 700)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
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
    public async Task Uses_a_historical_primary_segment_when_the_latest_short_window_is_incomplete()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-4);
        var middle = from.AddMinutes(1);
        var reset = from.AddMinutes(2);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", Snapshot(middle, 20m, 10m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", Snapshot(reset, 1m, 11m, reset.AddHours(5), weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 0), 100, 700)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            from.AddDays(-1),
            reset.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Equal(10m, result.Primary?.EstimatedCycleLimitCny);
        Assert.True(result.PrimaryDiagnostic.IsHistorical);
        Assert.Equal("available", result.PrimaryDiagnostic.ReasonCode);
        Assert.Equal(16.67m, result.Secondary?.EstimatedCycleLimitCny);
        Assert.False(result.SecondaryDiagnostic.IsHistorical);
    }

    [Fact]
    public async Task Returns_the_available_window_when_the_other_window_was_not_reported()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(1);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", SnapshotWithoutPrimary(from, 5m, weeklyReset));
        await history.RecordAsync("provider", "account", SnapshotWithoutPrimary(to, 10m, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 0), 100, 700)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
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
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(1);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", Snapshot(to, 10.2m, 5.1m, fiveHourReset, weeklyReset));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.Null(result.Primary);
        Assert.Equal("awaiting_usage_change", result.PrimaryDiagnostic.ReasonCode);
        Assert.Equal(0.2m, result.PrimaryDiagnostic.ObservedPercentDelta);
        Assert.Null(result.Secondary);
        Assert.Equal("awaiting_usage_change", result.SecondaryDiagnostic.ReasonCode);
    }

    [Fact]
    public async Task Uses_conservative_estimate_when_pricing_is_partial()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(1);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(1_000_000, 100_000), 100, 700)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
            from.AddDays(-1),
            to.AddMinutes(1),
            new Dictionary<string, ProviderModelPricing>
            {
                ["model"] = new ProviderModelPricing(1m, null, null, null, "CNY")
            });

        Assert.NotNull(result.Primary);
        Assert.Equal(10m, result.Primary.EstimatedCycleLimitCny);
        Assert.True(result.Primary.IsLowerBound);
        Assert.Equal(LLMGateway.Core.OAuth.QuotaEstimateQuality.Conservative, result.Primary.Metadata?.Quality);
    }

    [Fact]
    public async Task Reports_unpriced_gateway_usage_when_no_known_cost_could_be_computed()
    {
        var directories = await CreateDataDirectoryAsync();
        var history = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var usage = new SqliteUsageLedger(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-3);
        var to = from.AddMinutes(1);
        var fiveHourReset = from.AddHours(4);
        var weeklyReset = from.AddDays(6);
        await history.RecordAsync("provider", "account", Snapshot(from, 10m, 5m, fiveHourReset, weeklyReset));
        await history.RecordAsync("provider", "account", Snapshot(to, 20m, 10m, fiveHourReset, weeklyReset));
        await usage.RecordAsync(Record("request", from.AddSeconds(30),
            new UsageAttempt("provider", "unpriced_model", "upstream", 200, true, false, Tokens(1_000_000, 100_000), 100, 700)));

        var service = new CodexOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EstimateAsync(
            "provider",
            "account",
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
                "{}"),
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

