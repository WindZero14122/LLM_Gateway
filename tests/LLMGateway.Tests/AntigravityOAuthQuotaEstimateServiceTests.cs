using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class AntigravityOAuthQuotaEstimateServiceTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Estimates_only_costs_from_the_matching_account_scope_and_model_family()
    {
        var (directories, history, usage, model, scopeA, scopeB, from, _, _, current) = await CreateFixtureAsync();
        await usage.RecordAsync(Record("scope-a", from.AddSeconds(20),
            new UsageAttempt("agy-provider", model.Id, model.UpstreamModelId, 200, true, false,
                Tokens(1_000_000, 100_000), 100, 700, OAuthAccountScopeKey: scopeA)));
        await usage.RecordAsync(Record("scope-b", from.AddSeconds(30),
            new UsageAttempt("agy-provider", model.Id, model.UpstreamModelId, 200, true, false,
                Tokens(2_000_000, 100_000), 100, 700, OAuthAccountScopeKey: scopeB)));

        var service = new AntigravityOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EnrichAsync("agy-provider", "agy-account", scopeA, current, [model]);
        var bucket = Assert.Single(Assert.Single(result.Groups).Buckets);

        Assert.Equal(23m, bucket.EstimatedAmountCny);
        Assert.Equal("available", bucket.EstimateStatus);
        Assert.Equal("低置信度参考", bucket.EstimateReference);
    }

    [Fact]
    public async Task Refuses_estimation_when_a_legacy_unscoped_attempt_overlaps_and_no_known_cost_exists()
    {
        var (directories, history, usage, model, _, _, from, _, _, current) = await CreateFixtureAsync();
        await usage.RecordAsync(Record("legacy", from.AddSeconds(20),
            new UsageAttempt("agy-provider", model.Id, model.UpstreamModelId, 200, true, false,
                Tokens(1_000_000, 100_000), 100, 700)));

        var service = new AntigravityOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EnrichAsync(
            "agy-provider", "agy-account", OAuthAccountScopeKey.FromAntigravitySubject("subject-a"), current, [model]);
        var bucket = Assert.Single(Assert.Single(result.Groups).Buckets);

        Assert.Null(bucket.EstimatedAmountCny);
        Assert.Equal("存在无法归类到额度分组的网关调用", bucket.EstimateStatus);
    }

    [Fact]
    public async Task Degrades_to_conservative_estimate_when_unscoped_attempts_coexist_with_known_cost()
    {
        var (directories, history, usage, model, scopeA, _, from, _, _, current) = await CreateFixtureAsync();
        // 有效可计价调用
        await usage.RecordAsync(Record("scope-a", from.AddSeconds(10),
            new UsageAttempt("agy-provider", model.Id, model.UpstreamModelId, 200, true, false,
                Tokens(1_000_000, 100_000), 100, 700, OAuthAccountScopeKey: scopeA)));
        // 无 scope 的旧调用
        await usage.RecordAsync(Record("legacy", from.AddSeconds(20),
            new UsageAttempt("agy-provider", model.Id, model.UpstreamModelId, 200, true, false,
                Tokens(1_000_000, 100_000), 100, 700)));

        var service = new AntigravityOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EnrichAsync(
            "agy-provider", "agy-account", scopeA, current, [model]);
        var bucket = Assert.Single(Assert.Single(result.Groups).Buckets);

        Assert.NotNull(bucket.EstimatedAmountCny);
        Assert.Equal(23m, bucket.EstimatedAmountCny);
        Assert.Equal("available", bucket.EstimateStatus);
        Assert.Equal(LLMGateway.Core.OAuth.QuotaEstimateQuality.Conservative, bucket.EstimateMetadata?.Quality);
        Assert.Equal("低置信度参考", bucket.EstimateReference);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refuses_estimation_when_multiple_source_groups_share_one_model_family(bool omitSecondSourceGroupId)
    {
        var (directories, history, usage, model, scopeA, _, from, to, resetAt, current) = await CreateFixtureAsync();
        await usage.RecordAsync(Record("scope-a", from.AddSeconds(10),
            new UsageAttempt("agy-provider", model.Id, model.UpstreamModelId, 200, true, false,
                Tokens(1_000_000, 100_000), 100, 700, OAuthAccountScopeKey: scopeA)));
        var ambiguous = current with
        {
            Groups =
            [
                current.Groups[0] with { SourceGroupId = "group-a" },
                current.Groups[0] with
                {
                    Id = "gemini-secondary",
                    SourceGroupId = omitSecondSourceGroupId ? null : "group-b",
                    Buckets =
                    [
                        current.Groups[0].Buckets[0] with { BucketId = "five-hour-2" }
                    ]
                }
            ]
        };
        await history.RecordAsync("agy-provider", "agy-account", scopeA, ambiguous with { FetchedAtUtc = to });

        var service = new AntigravityOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EnrichAsync("agy-provider", "agy-account", scopeA, ambiguous, [model]);

        Assert.All(result.Groups.SelectMany(group => group.Buckets), bucket =>
        {
            Assert.Null(bucket.EstimatedAmountCny);
            Assert.Equal("同一模型族存在多个额度分组，无法唯一归集网关调用", bucket.EstimateStatus);
        });
    }

    [Fact]
    public async Task Marks_an_expired_cached_snapshot_as_historical_and_low_confidence()
    {
        var (directories, history, usage, model, scopeA, _, from, _, _, _) = await CreateFixtureAsync();
        await usage.RecordAsync(Record("scope-a", DateTimeOffset.UtcNow.AddMinutes(-11).AddSeconds(10),
            new UsageAttempt("agy-provider", model.Id, model.UpstreamModelId, 200, true, false,
                new UsageTokens(1_000_000, null, null, 100_000, null, 1_100_000), 100, 700, OAuthAccountScopeKey: scopeA)));
        var resetAt = DateTimeOffset.UtcNow.AddHours(1);
        var expired = Snapshot(DateTimeOffset.UtcNow.AddMinutes(-9), 20m, resetAt);
        await history.RecordAsync("agy-provider", "agy-account", scopeA, Snapshot(DateTimeOffset.UtcNow.AddMinutes(-11), 10m, resetAt));
        await history.RecordAsync("agy-provider", "agy-account", scopeA, expired);

        var service = new AntigravityOAuthQuotaEstimateService(history, new SqliteProviderQuotaUsageReader(directories));
        var result = await service.EnrichAsync("agy-provider", "agy-account", scopeA, expired, [model]);
        var bucket = Assert.Single(Assert.Single(result.Groups).Buckets);

        Assert.NotNull(bucket.EstimateMetadata);
        Assert.True(bucket.EstimateMetadata.IsHistorical);
        Assert.Equal(QuotaEstimateQuality.Conservative, bucket.EstimateMetadata.Quality);
        Assert.Equal("低", bucket.EstimateMetadata.Confidence);
    }

    private async Task<(LocalAppDataDirectoryProvider Directories, SqliteAntigravityOAuthQuotaHistoryStore History,
        SqliteUsageLedger Usage, StoredProviderModel Model, string ScopeA, string ScopeB,
        DateTimeOffset From, DateTimeOffset To, DateTimeOffset ResetAt, AntigravityQuotaSnapshot Current)> CreateFixtureAsync()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "agy-provider", "Antigravity", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.AntigravityOAuth));
        var accountId = "agy-account";
        var accountRepository = new SqliteOAuthCredentialRepository(directories);
        await accountRepository.SaveAsync(
            new OAuthAccount(accountId, "agy-provider", OAuthProviderKind.Antigravity, "Antigravity",
                "user@example.test", "subject-a", true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1),
                null, null, null, null, null, "{}"),
            new OAuthCredential(accountId, "dpapi:v1:AA==", null, null, "Bearer",
                DateTimeOffset.UtcNow.AddHours(1), null, 1));
        var model = new StoredProviderModel(
            "agy-gemini-model", "agy-provider", "gemini-2.5-pro", "Gemini Pro", "{}", true, 0,
            GatewayConfigurationJson.SerializePricing(new ProviderModelPricing(2m, null, null, 3m, "CNY")));
        await repository.UpsertProviderModelAsync(model);

        var history = new SqliteAntigravityOAuthQuotaHistoryStore(directories);
        var from = DateTimeOffset.UtcNow.AddMinutes(-2);
        var to = from.AddMinutes(1);
        var resetAt = from.AddHours(5);
        var scopeA = OAuthAccountScopeKey.FromAntigravitySubject("subject-a")!;
        var scopeB = OAuthAccountScopeKey.FromAntigravitySubject("subject-b")!;
        var first = Snapshot(from, 10m, resetAt);
        var current = Snapshot(to, 20m, resetAt);
        await history.RecordAsync("agy-provider", "agy-account", scopeA, first);
        await history.RecordAsync("agy-provider", "agy-account", scopeA, current);

        return (directories, history, new SqliteUsageLedger(directories), model, scopeA, scopeB,
            from, to, resetAt, current);
    }

    private static AntigravityQuotaSnapshot Snapshot(DateTimeOffset fetchedAt, decimal usedPercent, DateTimeOffset resetAt)
        => new(fetchedAt, AntigravityQuotaSource.OAuth, AntigravityQuotaIdentityStatus.Verified,
            "user@example.test", "pro", null,
            [new AntigravityQuotaGroup(AntigravityModelFamily.Gemini, "Gemini Models", null,
                [new AntigravityQuotaBucket("five-hour", "5 hours", (100m - usedPercent) / 100m,
                    resetAt, null, false, "5h")], AntigravityModelFamily.Gemini)]);

    private static UsageTokens Tokens(long input, long output)
        => new(input, null, null, output, null, input + output);

    private static UsageRecord Record(string requestId, DateTimeOffset startedAt, params UsageAttempt[] attempts)
        => new(requestId, startedAt, "public-model", false, 200, 900, attempts,
            FinishedAt: startedAt.AddSeconds(1));

    public void Dispose()
    {
        try { Directory.Delete(_temporaryRoot, recursive: true); }
        catch { }
    }
}


