using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class SqliteCodexOAuthQuotaHistoryStoreTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Persists_and_reads_non_secret_quota_samples()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "oauth-provider",
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));

        var accountId = "oauth-account";
        var scopeA = OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account-a", "subject")!;
        var scopeB = OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account-b", "subject-b")!;
        var oauthRepository = new SqliteOAuthCredentialRepository(directories);
        await oauthRepository.SaveAsync(
            new OAuthAccount(
                accountId,
                "oauth-provider",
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
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = "chatgpt-account-a" })),
            new OAuthCredential(
                accountId,
                "dpapi:v1:AA==",
                null,
                null,
                "Bearer",
                DateTimeOffset.UtcNow.AddHours(1),
                null,
                1));
        var store = new SqliteCodexOAuthQuotaHistoryStore(directories);
        var fetchedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        await store.RecordAsync(
            "oauth-provider",
            accountId,
            scopeA,
            new CodexOAuthUsageSnapshot(
                fetchedAt,
                "codex-default",
                "plus",
                new CodexOAuthUsageWindow(12.5m, 300, fetchedAt.AddHours(3)),
                new CodexOAuthUsageWindow(40m, 10_080, fetchedAt.AddDays(6)),
                new CodexOAuthCreditsSnapshot(true, false, "10")));

        var latestFetchedAt = fetchedAt.AddMinutes(1);
        await store.RecordAsync(
            "oauth-provider",
            accountId,
            scopeA,
            new CodexOAuthUsageSnapshot(
                latestFetchedAt,
                "codex-default",
                "plus",
                new CodexOAuthUsageWindow(18m, 300, latestFetchedAt.AddHours(3)),
                new CodexOAuthUsageWindow(35m, 10_080, latestFetchedAt.AddDays(6)),
                new CodexOAuthCreditsSnapshot(true, false, "9")));

        var otherAccountFetchedAt = latestFetchedAt.AddMinutes(1);
        await store.RecordAsync(
            "oauth-provider",
            accountId,
            scopeB,
            new CodexOAuthUsageSnapshot(
                otherAccountFetchedAt,
                "codex-default",
                "plus",
                new CodexOAuthUsageWindow(99m, 300, otherAccountFetchedAt.AddHours(3)),
                null,
                null));

        var legacyFetchedAt = otherAccountFetchedAt.AddMinutes(1);
        var dbOptions = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
            .Options;
        await using (var db = new GatewayDbContext(dbOptions))
        {
            db.CodexOAuthQuotaSnapshots.Add(new CodexOAuthQuotaSnapshotRow
            {
                Id = Guid.NewGuid().ToString("N"),
                ProviderId = "oauth-provider",
                AccountId = accountId,
                AccountScopeKey = null,
                FetchedAtUtc = legacyFetchedAt.UtcDateTime,
                PrimaryUsedPercent = 99.5m
            });
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.CodexOAuthQuotaSnapshots.CountAsync(row => row.AccountScopeKey == null));
        }

        var samples = await store.GetAsync("oauth-provider", accountId, scopeA, fetchedAt.AddMinutes(-1), legacyFetchedAt.AddMinutes(1));

        Assert.Equal(2, samples.Count);
        var sample = samples[0];
        Assert.Equal(12.5m, sample.Primary!.UsedPercent);
        Assert.Equal(10_080, sample.Secondary!.WindowMinutes);
        Assert.Equal("plus", sample.PlanType);
        Assert.Equal("10", sample.Credits!.Balance);

        var latest = await store.GetLatestAsync("oauth-provider", accountId, scopeA);

        Assert.NotNull(latest);
        Assert.Equal(latestFetchedAt, latest!.FetchedAtUtc);
        Assert.Equal(18m, latest.Primary!.UsedPercent);
        Assert.Equal("9", latest.Credits!.Balance);
        var desktopLatest = await store.GetLatestAsync("oauth-provider", accountId);
        Assert.Equal(latestFetchedAt, desktopLatest?.FetchedAtUtc);

        var otherAccountLatest = await store.GetLatestAsync("oauth-provider", accountId, scopeB);
        Assert.NotNull(otherAccountLatest);
        Assert.Equal(otherAccountFetchedAt, otherAccountLatest!.FetchedAtUtc);
        Assert.Equal(99m, otherAccountLatest.Primary!.UsedPercent);
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetLatestAsync("oauth-provider", accountId, scopeA.ToLowerInvariant()));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
        catch
        {
            // Best effort cleanup only.
        }
    }
}
