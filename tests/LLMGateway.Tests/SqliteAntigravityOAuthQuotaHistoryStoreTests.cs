using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class SqliteAntigravityOAuthQuotaHistoryStoreTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task History_is_isolated_by_provider_account_and_subject_scope()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "agy-provider", "Antigravity", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.AntigravityOAuth));
        var accountId = "agy-account";
        var credentials = new SqliteOAuthCredentialRepository(directories);
        await credentials.SaveAsync(
            new OAuthAccount(accountId, "agy-provider", OAuthProviderKind.Antigravity, "Antigravity", "user@example.test", "subject-a",
                true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}"),
            new OAuthCredential(accountId, "dpapi:v1:AA==", null, null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1));

        var store = new SqliteAntigravityOAuthQuotaHistoryStore(directories);
        var scopeA = OAuthAccountScopeKey.FromAntigravitySubject("subject-a")!;
        var scopeB = OAuthAccountScopeKey.FromAntigravitySubject("subject-b")!;
        var now = DateTimeOffset.UtcNow;
        await store.RecordAsync("agy-provider", accountId, scopeA, Snapshot(now, 20m));
        await store.RecordAsync("agy-provider", accountId, scopeB, Snapshot(now.AddMinutes(1), 80m));

        var cachedA = await store.GetLatestAsync("agy-provider", accountId, scopeA);
        var cachedB = await store.GetLatestAsync("agy-provider", accountId, scopeB);
        var samples = await store.GetAsync("agy-provider", accountId, scopeA, now.AddMinutes(-1), now.AddMinutes(2));

        Assert.Equal(20m, Assert.Single(cachedA!.Groups).Buckets[0].GetUsedPercent());
        Assert.Equal(80m, Assert.Single(cachedB!.Groups).Buckets[0].GetUsedPercent());
        Assert.Single(samples);
        Assert.Equal("user@example.test", cachedA.AccountDisplayName);
    }

    private static AntigravityQuotaSnapshot Snapshot(DateTimeOffset fetchedAtUtc, decimal usedPercent)
        => new(fetchedAtUtc, AntigravityQuotaSource.OAuth, AntigravityQuotaIdentityStatus.Verified,
            "user@example.test", "pro", null,
            [new AntigravityQuotaGroup("gemini", "Gemini", null,
                [new AntigravityQuotaBucket("five-hour", "5 hours", (100m - usedPercent) / 100m, fetchedAtUtc.AddHours(4), null, false, "5h")],
                AntigravityModelFamily.Gemini)]);

    public void Dispose()
    {
        try { Directory.Delete(_temporaryRoot, recursive: true); }
        catch { }
    }
}
