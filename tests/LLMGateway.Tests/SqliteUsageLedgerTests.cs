using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Tests;

public sealed class SqliteUsageLedgerTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    private static async Task<SqliteUsageLedger> CreateLedgerAsync(string root)
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        return new SqliteUsageLedger(directories);
    }

    private static UsageRecord CreateRecord(
        string requestId,
        DateTimeOffset startedAt,
        string publicModelId = "auto-fast",
        LogicalRequestStatus finalStatus = LogicalRequestStatus.Succeeded,
        params UsageAttempt[] attempts)
        => new(requestId, startedAt, publicModelId, false, 200, 900, attempts, finalStatus);

    private static UsageTokens Tokens(long input, long output)
        => new(input, null, null, output, null, input + output);

    [Fact]
    public async Task Tier_rollback_and_upgrade_preserve_existing_usage_as_unknown()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("historical", DateTimeOffset.UtcNow, attempts:
        [
            new UsageAttempt("codex", "old", "codex", 200, true, false, Tokens(10, 5), 100, 800,
                RequestedServiceTier: "priority", ReportedServiceTier: "default")
        ]));
        var before = Assert.Single(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        Assert.Equal("priority", before.RequestedServiceTier);
        Assert.Equal("default", before.ReportedServiceTier);
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
            .Options;
        const string previousMigration = "202612190060_UnboundMcpCredential";
        const string tierMigration = "202612190061_CodexUsageServiceTiers";
        await using (var db = new GatewayDbContext(options))
        {
            var ids = db.Database.GetService<IMigrationsIdGenerator>();
            var migrator = db.Database.GetService<IMigrator>();
            var previous = ids.GetName(previousMigration);
            var tier = ids.GetName(tierMigration);
            // Exercise the tier migration itself, even when initialization applied newer migrations.
            await migrator.MigrateAsync(tier);
            Assert.Equal(tierMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());

            var downSql = migrator.GenerateScript(tier, previous);
            Assert.Contains("ALTER TABLE upstream_attempts DROP COLUMN RequestedServiceTier;", downSql);
            Assert.Contains("ALTER TABLE upstream_attempts DROP COLUMN ReportedServiceTier;", downSql);
            await migrator.MigrateAsync(previous);
            Assert.Equal(previousMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());

            await db.Database.OpenConnectionAsync();
            await using var check = db.Database.GetDbConnection().CreateCommand();
            check.CommandText = "SELECT sqlite_version()";
            Assert.True(Version.Parse((string)(await check.ExecuteScalarAsync())!) >= new Version(3, 35, 0));
            check.CommandText = "SELECT count(*) FROM pragma_table_info('upstream_attempts') WHERE name IN ('RequestedServiceTier','ReportedServiceTier')";
            Assert.Equal(0L, await check.ExecuteScalarAsync());
            check.CommandText = "SELECT count(*) FROM upstream_attempts";
            Assert.Equal(1L, await check.ExecuteScalarAsync());
            await db.Database.CloseConnectionAsync();

            await migrator.MigrateAsync(tier);
            Assert.Equal(tierMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
        }

        var row = Assert.Single(Assert.Single(await new SqliteUsageLedger(directories).GetRecentAsync()).Attempts);
        Assert.Equal(before with { RequestedServiceTier = null, ReportedServiceTier = null }, row);
    }

    [Fact]
    public async Task Latest_upgrade_from_tier_schema_initializes_project_memory_journal()
    {
        const string tierMigration = "202612190061_CodexUsageServiceTiers";
        const string journalMigration = "202612220062_ProjectMemorySyncJournal";
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(connection).Options;
        await using var db = new GatewayDbContext(options);
        var ids = db.Database.GetService<IMigrationsIdGenerator>();
        await db.Database.GetService<IMigrator>().MigrateAsync(ids.GetName(tierMigration));
        Assert.Equal(tierMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='memory_sync_clock'";
        Assert.Equal(0L, await check.ExecuteScalarAsync());

        await db.Database.MigrateAsync();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.Contains(journalMigration, applied);
        Assert.Equal(db.Database.GetMigrations().ToArray(), applied);
        check.CommandText = "SELECT rev FROM memory_sync_clock WHERE singleton=1";
        Assert.Equal(1L, await check.ExecuteScalarAsync());
        await db.Database.ExecuteSqlRawAsync("INSERT INTO memory_sync_scope(space,enabled) VALUES('fixture',1)");
        Assert.Equal(2L, await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Persists_requested_and_reported_oauth_tiers_independently()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("request-tiers", DateTimeOffset.UtcNow, attempts:
        [
            new UsageAttempt("codex", "fast", "codex", 200, true, false, Tokens(10, 5), 100, 800,
                RequestedServiceTier: "priority", ReportedServiceTier: "default"),
            new UsageAttempt("codex", "older", "codex", 502, false, false, UsageTokens.Unknown, null, 10),
            new UsageAttempt("codex", "invalid", "codex", 200, false, false, UsageTokens.Unknown, null, 10,
                RequestedServiceTier: "arbitrary input", ReportedServiceTier: "arbitrary upstream")
        ]));

        var record = Assert.Single(await new SqliteUsageLedger(
            new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot)).GetRecentAsync());
        var fast = Assert.Single(record.Attempts, row => row.ProviderModelId == "fast");
        Assert.Equal("priority", fast.RequestedServiceTier);
        Assert.Equal("default", fast.ReportedServiceTier);
        Assert.All(record.Attempts.Where(row => row.ProviderModelId != "fast"), row =>
        {
            Assert.Null(row.RequestedServiceTier);
            Assert.Null(row.ReportedServiceTier);
        });
    }

    [Fact]
    public async Task Home_snapshot_uses_one_read_for_summary_and_performance_and_keeps_unknown_values_null()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
        var recordReads = 0;
        var ledger = new SqliteUsageLedger(directories, () => recordReads++);
        var startedAt = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(CreateRecord("home-unknown", startedAt,
            attempts:
            [
                new UsageAttempt("provider", "model", "upstream", 200, true, false,
                    UsageTokens.Unknown, 180, 800)
            ]));

        var snapshot = await ledger.GetHomeSnapshotAsync(startedAt.AddHours(-24));

        Assert.Equal(1, recordReads);
        Assert.Equal(1, snapshot.Summary.RequestCount);
        Assert.Null(snapshot.Summary.InputTokens);
        Assert.Null(snapshot.Summary.OutputTokens);
        Assert.Null(snapshot.Summary.EstimatedCost);
        Assert.Equal(1, snapshot.Performance.Overall!.RequestCount);
        Assert.Equal(180d, snapshot.Performance.Overall.AverageTimeToFirstTokenMilliseconds!.Value);
        Assert.Null(snapshot.Performance.Overall.AverageOutputTokensPerSecond);
    }

    [Fact]
    public async Task Records_persist_across_new_instances()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("request-1", DateTimeOffset.UtcNow,
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(50, 10), 180, 800,
                    0.001m, new UsagePriceSnapshot(1m, null, null, 2m, "USD"), "configured")
            ]));

        var fresh = new SqliteUsageLedger(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        var summary = await fresh.GetSummaryAsync();

        Assert.Equal(1, summary.RequestCount);
        Assert.Equal(1, summary.AttemptCount);
        Assert.Equal(50, summary.InputTokens);
        Assert.Equal(10, summary.OutputTokens);
        Assert.Equal(0.0068m, summary.EstimatedCost);
        Assert.Equal("CNY", summary.CostCurrency);
    }

    [Fact]
    public async Task Unknown_tokens_stay_null_after_round_trip()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("request-1", DateTimeOffset.UtcNow,
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, UsageTokens.Unknown, null, 800)
            ]));

        var fresh = new SqliteUsageLedger(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        var summary = await fresh.GetSummaryAsync();

        Assert.Null(summary.InputTokens);
        Assert.Null(summary.OutputTokens);
        Assert.Null(summary.EstimatedCost);
    }

    [Fact]
    public async Task Persists_local_finish_time_and_each_attempt_oauth_account_scope()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var scopeA = new string('A', 64);
        var scopeB = new string('B', 64);
        var beforeRecord = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(CreateRecord("request-antigravity", DateTimeOffset.UtcNow,
            attempts:
            [
                new UsageAttempt("agy", "gemini-model", "gemini-pro", 200, true, false,
                    Tokens(10, 5), 100, 800, OAuthAccountScopeKey: scopeA),
                new UsageAttempt("codex", "codex-model", "gpt-model", 200, false, false,
                    Tokens(20, 10), 150, 900, OAuthAccountScopeKey: scopeB)
            ]));
        var afterRecord = DateTimeOffset.UtcNow;

        var recent = await new SqliteUsageLedger(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot)).GetRecentAsync();
        var record = Assert.Single(recent);
        var attempts = record.Attempts;

        Assert.NotNull(record.FinishedAt);
        Assert.InRange(record.FinishedAt.Value, beforeRecord, afterRecord);
        Assert.Equal(scopeA, Assert.Single(attempts, attempt => attempt.ProviderId == "agy").OAuthAccountScopeKey);
        Assert.Equal(scopeB, Assert.Single(attempts, attempt => attempt.ProviderId == "codex").OAuthAccountScopeKey);
    }

    [Fact]
    public async Task Persists_provider_credential_id_for_each_attempt()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("request-provider-keys", DateTimeOffset.UtcNow,
            attempts:
            [
                new UsageAttempt("provider", "model", "upstream", 401, false, false,
                    UsageTokens.Unknown, null, 20, ProviderCredentialId: "credential-a"),
                new UsageAttempt("provider", "model", "upstream", 200, true, false,
                    Tokens(10, 3), 100, 80, ProviderCredentialId: "credential-b")
            ]));

        var record = Assert.Single(await new SqliteUsageLedger(
            new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot)).GetRecentAsync());

        Assert.Equal("credential-a", Assert.Single(record.Attempts, attempt => attempt.StatusCode == 401).ProviderCredentialId);
        Assert.Equal("credential-b", Assert.Single(record.Attempts, attempt => attempt.StatusCode == 200).ProviderCredentialId);
    }

    [Fact]
    public async Task Preserves_explicit_finish_time_for_historical_replay()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var finishedAt = startedAt.AddSeconds(3);
        await ledger.RecordAsync(new UsageRecord(
            "replayed-request",
            startedAt,
            "public-model",
            false,
            200,
            3000,
            [new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(10, 5), 100, 3000)],
            FinishedAt: finishedAt));

        var record = Assert.Single(await new SqliteUsageLedger(
            new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot)).GetRecentAsync());

        Assert.Equal(finishedAt, record.FinishedAt);
    }

    [Fact]
    public async Task Race_attempt_identifiers_round_trip_without_field_aliasing()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("request-race", DateTimeOffset.UtcNow, "Review",
            attempts:
            [
                new UsageAttempt("provider", "catalog-model", "actual-upstream", 200, true, false,
                    Tokens(10, 5), 100, 800, PoolStage: "Competition")
            ]));

        var recent = await new SqliteUsageLedger(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot)).GetRecentAsync();
        var attempt = Assert.Single(Assert.Single(recent).Attempts);

        Assert.Equal("Review", Assert.Single(recent).PublicModelId);
        Assert.Equal("catalog-model", attempt.ProviderModelId);
        Assert.Equal("actual-upstream", attempt.UpstreamModelId);
        Assert.Equal("Competition", attempt.PoolStage);
    }

    [Fact]
    public async Task Re_recording_same_request_id_with_empty_attempts_replaces_real_attempts()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var now = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(CreateRecord("request-race", now, "Review",
            attempts:
            [
                new UsageAttempt("provider", "catalog-model", "actual-upstream", 200, true, false,
                    Tokens(10, 5), 100, 800, PoolStage: "Competition")
            ]));
        await ledger.RecordAsync(CreateRecord("request-race", now.AddSeconds(1), "Review", attempts: []));

        var record = Assert.Single(await ledger.GetRecentAsync());

        Assert.Empty(record.Attempts);
    }

    [Fact]
    public async Task Re_recording_same_request_id_is_idempotent()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var now = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(CreateRecord("request-1", now,
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(50, 10), 180, 800)
            ]));
        await ledger.RecordAsync(CreateRecord("request-1", now.AddSeconds(1),
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(60, 20), 190, 900)
            ]));

        var fresh = new SqliteUsageLedger(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        var recent = await fresh.GetRecentAsync();

        Assert.Single(recent);
        Assert.Single(recent[0].Attempts);
        Assert.Equal(60, recent[0].Attempts[0].Tokens.InputTokens);
    }

    [Fact]
    public async Task Record_batch_keeps_one_logical_request_and_latest_attempts_per_request_id()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var startedAt = DateTimeOffset.UtcNow;
        await ledger.RecordBatchAsync(
        [
            CreateRecord("batch-replay", startedAt,
                attempts: [new UsageAttempt("first", "model-a", "upstream-a", 502, false, false, Tokens(10, 2), null, 10)]),
            CreateRecord("other-request", startedAt.AddSeconds(1),
                attempts: [new UsageAttempt("other", "model-c", "upstream-c", 200, true, false, Tokens(30, 4), null, 20)]),
            CreateRecord("batch-replay", startedAt.AddSeconds(2),
                attempts: [new UsageAttempt("retry", "model-b", "upstream-b", 200, true, false, Tokens(20, 3), null, 15)])
        ]);

        var recent = await new SqliteUsageLedger(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot))
            .GetRecentAsync();

        Assert.Equal(2, recent.Count);
        var replay = Assert.Single(recent, record => record.RequestId == "batch-replay");
        Assert.Equal(startedAt.AddSeconds(2), replay.StartedAt);
        var attempt = Assert.Single(replay.Attempts);
        Assert.Equal("retry", attempt.ProviderId);
        Assert.Equal(20, attempt.Tokens.InputTokens);
        Assert.Equal(2, (await ledger.GetSummaryAsync()).RequestCount);
        Assert.Equal(2, (await ledger.GetSummaryAsync()).AttemptCount);
    }

    [Fact]
    public async Task Persisted_attempt_numbers_start_at_one()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("request-1", DateTimeOffset.UtcNow,
            attempts:
            [
                new UsageAttempt("slow", "slow-model", "slow", 499, false, true, UsageTokens.Unknown, null, 500),
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(10, 5), 100, 700)
            ]));

        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_temporaryRoot, "GatewayData", "gateway.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT AttemptNumber FROM upstream_attempts WHERE LogicalRequestId = $requestId ORDER BY AttemptNumber";
        command.Parameters.AddWithValue("$requestId", "request-1");
        await using var reader = await command.ExecuteReaderAsync();
        var numbers = new List<int>();
        while (await reader.ReadAsync())
        {
            numbers.Add(reader.GetInt32(0));
        }

        Assert.Equal([1, 2], numbers);
    }

    [Fact]
    public async Task Analytics_snapshot_reads_once_and_excludes_the_upper_window_boundary()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
        var reads = 0;
        var ledger = new SqliteUsageLedger(directories, () => reads++);
        var from = new DateTimeOffset(2025, 12, 31, 16, 0, 0, TimeSpan.Zero);
        var until = from.AddDays(1);
        await ledger.RecordAsync(CreateRecord("before", from.AddTicks(-1), attempts:
            [new UsageAttempt("p", "m", "m", 200, true, false, Tokens(1, 2), 5, 10)]));
        await ledger.RecordAsync(CreateRecord("inside", from.AddMinutes(10), attempts:
            [new UsageAttempt("p", "m", "m", 200, true, false, Tokens(3, 4), 5, 10)]));
        await ledger.RecordAsync(CreateRecord("at-until", until, attempts:
            [new UsageAttempt("p", "m", "m", 200, true, false, Tokens(5, 6), 5, 10)]));

        var snapshot = await ledger.GetUsageAnalyticsSnapshotAsync(from, until, TimeZoneInfo.CreateCustomTimeZone(
            "SqliteUsageUtcPlusEight", TimeSpan.FromHours(8), "UTC+08", "UTC+08"));

        Assert.Equal(1, reads);
        Assert.Equal(1, snapshot.Summary.RequestCount);
        Assert.Equal(3, snapshot.Summary.InputTokens);
        Assert.Equal(4, snapshot.Summary.OutputTokens);
        Assert.Equal("2026-01-01", Assert.Single(snapshot.ByDay).Key);
    }

    [Fact]
    public async Task Heatmap_snapshot_uses_local_calendar_year_and_keeps_missing_tokens_unknown()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var timeZone = TimeZoneInfo.CreateCustomTimeZone(
            "SqliteHeatmapUtcPlusEight", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
        await ledger.RecordAsync(CreateRecord("new-year", new DateTimeOffset(2026, 12, 31, 16, 0, 0, TimeSpan.Zero),
            attempts:
            [
                new UsageAttempt("p", "m", "m", 200, true, false, Tokens(10, 5), 5, 10),
                new UsageAttempt("p2", "m2", "m2", 200, false, false, UsageTokens.Unknown, null, 10)
            ]));
        await ledger.RecordAsync(CreateRecord("no-attempts", new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero)));

        var days = await ledger.GetHeatmapSnapshotAsync(2027, timeZone);
        var years = await ledger.GetUsageYearsAsync(timeZone);

        Assert.Collection(days,
            day =>
            {
                Assert.Equal(new DateOnly(2027, 1, 1), day.Date);
                Assert.Equal(UsageHeatmapDayStatus.Partial, day.Status);
                Assert.Equal(15, day.TotalTokens);
            },
            day =>
            {
                Assert.Equal(new DateOnly(2027, 3, 1), day.Date);
                Assert.Equal(UsageHeatmapDayStatus.Unknown, day.Status);
            });
        Assert.Contains(2027, years);
    }

    [Fact]
    public async Task Get_usage_years_uses_local_years_across_utc_boundary_and_omits_gaps()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var timeZone = TimeZoneInfo.CreateCustomTimeZone(
            "SqliteUsageYearsUtcPlusEight", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
        await ledger.RecordAsync(CreateRecord(
            "local-2026", new DateTimeOffset(2025, 12, 31, 16, 0, 0, TimeSpan.Zero)));
        await ledger.RecordAsync(CreateRecord(
            "local-2028", new DateTimeOffset(2027, 12, 31, 16, 0, 0, TimeSpan.Zero)));

        var years = await ledger.GetUsageYearsAsync(timeZone);

        Assert.Equal(new[] { 2028, 2026 }, years);
    }

    [Fact]
    public async Task Get_usage_years_falls_back_to_scan_for_wide_date_ranges()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        await ledger.RecordAsync(CreateRecord("historical", new DateTimeOffset(1900, 6, 1, 0, 0, 0, TimeSpan.Zero)));
        await ledger.RecordAsync(CreateRecord("recent", new DateTimeOffset(2200, 6, 1, 0, 0, 0, TimeSpan.Zero)));

        var years = await ledger.GetUsageYearsAsync(TimeZoneInfo.Utc);

        Assert.Equal(new[] { 2200, 1900 }, years);
    }

    [Fact]
    public async Task Groups_by_day_provider_provider_model_and_exposed_model()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var now = new DateTimeOffset(2026, 8, 10, 10, 0, 0, TimeSpan.Zero);
        await ledger.RecordAsync(CreateRecord("request-1", now, "exposed-a",
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(50, 10), 180, 800)
            ]));
        await ledger.RecordAsync(CreateRecord("request-2", now.AddHours(2), "exposed-b",
            attempts:
            [
                new UsageAttempt("slow", "slow-model", "slow", 200, true, false, Tokens(10, 5), 200, 900)
            ]));
        await ledger.RecordAsync(CreateRecord("request-3", now.AddDays(-1), "exposed-a",
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(1, 1), 100, 700)
            ]));

        var byDay = await ledger.GetGroupsAsync(UsageGroupBy.Day);
        Assert.Collection(byDay,
            group => { Assert.Equal("2026-08-09", group.Key); Assert.Equal(1, group.Summary.RequestCount); },
            group => { Assert.Equal("2026-08-10", group.Key); Assert.Equal(2, group.Summary.RequestCount); });

        var byProvider = await ledger.GetGroupsAsync(UsageGroupBy.Provider);
        Assert.Collection(byProvider,
            group => { Assert.Equal("fast", group.Key); Assert.Equal(2, group.Summary.RequestCount); },
            group => { Assert.Equal("slow", group.Key); Assert.Equal(1, group.Summary.RequestCount); });

        var byProviderModel = await ledger.GetGroupsAsync(UsageGroupBy.ProviderModel);
        Assert.Collection(byProviderModel,
            group => Assert.Equal("fast-model", group.Key),
            group => Assert.Equal("slow-model", group.Key));

        var byExposedModel = await ledger.GetGroupsAsync(UsageGroupBy.ExposedModel);
        Assert.Collection(byExposedModel,
            group => { Assert.Equal("exposed-a", group.Key); Assert.Equal(2, group.Summary.RequestCount); },
            group => { Assert.Equal("exposed-b", group.Key); Assert.Equal(1, group.Summary.RequestCount); });
    }

    [Fact]
    public async Task From_filter_limits_summary_and_groups()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var now = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(CreateRecord("request-1", now.AddDays(-2),
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(10, 5), 100, 700)
            ]));
        await ledger.RecordAsync(CreateRecord("request-2", now,
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(50, 10), 180, 800)
            ]));

        var summary = await ledger.GetSummaryAsync(from: now.AddDays(-1));
        Assert.Equal(1, summary.RequestCount);
        Assert.Equal(50, summary.InputTokens);

        var groups = await ledger.GetGroupsAsync(UsageGroupBy.Provider, from: now.AddDays(-1));
        Assert.Single(groups);
    }

    [Fact]
    public async Task Performance_snapshot_uses_from_filter_and_excludes_model_test_requests()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var now = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(CreateRecord("old-request", now.AddDays(-31),
            attempts:
            [
                new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(10, 100), 100, 1_100)
            ]));
        await ledger.RecordAsync(CreateRecord("daily-request", now,
            attempts:
            [
                new UsageAttempt("provider", "model", "upstream", 200, true, false, Tokens(10, 100), 100, 1_100)
            ]));
        await ledger.RecordAsync(CreateRecord("test-manual-diagnostic", now,
            attempts:
            [
                new UsageAttempt("provider", "model", "upstream", 500, false, false, Tokens(10, 900), 50, 1_000)
            ]));

        var snapshot = await new SqliteUsageLedger(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot))
            .GetPerformanceSnapshotAsync(now.AddDays(-30));

        var provider = snapshot.ByProviderId["provider"];
        Assert.Equal(1, provider.RequestCount);
        Assert.Equal(1, provider.SuccessfulRequestCount);
        Assert.Equal(1d, provider.SuccessRate);
        Assert.Equal(100d, provider.AverageOutputTokensPerSecond!.Value, 6);
        Assert.Equal(1, snapshot.ByProviderModelId["model"].RequestCount);
    }

    [Fact]
    public async Task Sidebar_cost_snapshot_filters_window_and_diagnostics_in_sql_and_aggregates_once()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var now = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        await ledger.RecordAsync(CreateRecord("lower-bound", now.AddHours(-12),
            attempts: [new UsageAttempt("p", "m", "u", 200, true, false, Tokens(1, 1), 100, 1_000, 1m,
                new UsagePriceSnapshot(null, null, null, null, "CNY"))]));
        await ledger.RecordAsync(CreateRecord("inside", now.AddHours(-1),
            attempts: [new UsageAttempt("p", "m", "u", 200, true, false, Tokens(10, 5), 100, 1_100, 2m,
                new UsagePriceSnapshot(null, null, null, null, "CNY"))]));
        await ledger.RecordAsync(CreateRecord("test-by-request", now.AddMinutes(-30),
            attempts: [new UsageAttempt("p", "m", "u", 500, false, false, Tokens(100, 50), 50, 1_000, 10m,
                new UsagePriceSnapshot(null, null, null, null, "CNY"))]));
        await ledger.RecordAsync(CreateRecord("test-by-model", now.AddMinutes(-20), "test-model",
            attempts: [new UsageAttempt("p", "m", "u", 500, false, false, Tokens(100, 50), 50, 1_000, 10m,
                new UsagePriceSnapshot(null, null, null, null, "CNY"))]));
        await ledger.RecordAsync(CreateRecord("upper-bound", now,
            attempts: [new UsageAttempt("p", "m", "u", 200, true, false, Tokens(100, 50), 50, 1_000, 10m,
                new UsagePriceSnapshot(null, null, null, null, "CNY"))]));

        var snapshot = await ledger.GetSidebarCostSnapshotAsync(now);

        Assert.Equal(now.AddHours(-12), snapshot.From);
        Assert.Equal(now, snapshot.Until);
        Assert.Equal(2, snapshot.Summary.RequestCount);
        Assert.Equal(2, snapshot.Summary.AttemptCount);
        Assert.Equal(11, snapshot.Summary.InputTokens);
        Assert.Equal(3m, snapshot.Summary.EstimatedCost);
        Assert.NotNull(snapshot.Performance);
        Assert.Equal(2, snapshot.Performance.RequestCount);
        Assert.Equal(2, snapshot.Performance.SuccessfulRequestCount);
    }

    [Fact]
    public async Task Migration_two_keeps_legacy_configuration_tables_readable()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider("fast", "Fast Provider", "https://fast.example/v1", "dpapi:v1:fast", true, 10));

        var ledger = new SqliteUsageLedger(directories);
        await ledger.RecordAsync(CreateRecord("request-1", DateTimeOffset.UtcNow,
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(50, 10), 180, 800)
            ]));

        var fresh = new SqliteGatewayConfigurationRepository(directories);
        var snapshot = await fresh.LoadAsync();
        Assert.Equal("fast", Assert.Single(snapshot.Providers).Id);
        Assert.Equal(1, (await new SqliteUsageLedger(directories).GetSummaryAsync()).RequestCount);
    }

    [Fact]
    public async Task Get_recent_orders_newest_first_and_validates_maximum()
    {
        var ledger = await CreateLedgerAsync(_temporaryRoot);
        var now = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(CreateRecord("request-1", now.AddMinutes(-2),
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(10, 5), 100, 700)
            ]));
        await ledger.RecordAsync(CreateRecord("request-2", now.AddMinutes(-1),
            attempts:
            [
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, Tokens(20, 6), 110, 750)
            ]));

        var recent = await ledger.GetRecentAsync(1);
        Assert.Single(recent);
        Assert.Equal("request-2", recent[0].RequestId);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ledger.GetRecentAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ledger.GetRecentAsync(10_001));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryRoot))
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
    }
}
