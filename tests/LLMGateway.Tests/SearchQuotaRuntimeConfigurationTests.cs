using System.Text;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Search;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class SearchQuotaRuntimeConfigurationTests
{
    [Fact]
    public async Task ReloadAsync_DoesNotReplaceLiveSearchCountersWithPersistedSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "llm-gateway-search-quota-runtime-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new TestProtector();
            var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("LLMGateway", root));
            await repository.InitializeAsync();
            await repository.UpsertSearchProviderAsync(new StoredSearchProvider(
                "search-provider", "Search Provider", "SearXNG", "https://search.example.test/search", protector.Protect("fixture-key"),
                1, 1, null, null, null, null, null, null, true, 0));

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            await repository.UpdateSearchQuotaAsync(new StoredSearchQuota(
                "search-provider", 3, 8, 25, today.ToString("yyyy-MM-dd"), 0, null));

            var quotaManager = new SearchQuotaManager();
            var searchService = new SearchExecutionService(
                quotaManager,
                new StubHttpClientFactory(),
                NullLogger<SearchExecutionService>.Instance,
                configurationRepository: repository);
            var runtime = new GatewayRuntimeConfiguration(
                repository,
                new GatewayCatalog(),
                new LocalApiKeyService(),
                protector,
                NullLogger<GatewayRuntimeConfiguration>.Instance,
                new JsonFileDevelopmentConfigurationStore(Path.Combine(root, "legacy.json"), protector),
                searchService,
                quotaManager,
                new CodexOAuthRuntimeConfiguration(
                    new ConfigurationBuilder().Build(),
                    repository,
                    protector,
                    NullLogger<CodexOAuthRuntimeConfiguration>.Instance));

            await runtime.InitializeAsync();
            quotaManager.RecordSuccess("search-provider", today);
            await runtime.ReloadAsync();

            var usage = quotaManager.GetUsage("search-provider", today);
            Assert.Equal(4, usage.UsedToday);
            Assert.Equal(9, usage.UsedThisMonth);
            Assert.Equal(26, usage.TotalUsed);

            var persistedSnapshot = await repository.LoadAsync();
            var persisted = Assert.Single(persistedSnapshot.SearchQuotas!);
            Assert.Equal(3, persisted.UsedToday);
            Assert.Equal(25, persisted.TotalUsed);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler { UseProxy = false });
    }

    private sealed class TestProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext)
            => WindowsDpapiSecretProtector.EnvelopePrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string Unprotect(string protectedValue)
            => WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedValue)
                ? Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[WindowsDpapiSecretProtector.EnvelopePrefix.Length..]))
                : throw new InvalidOperationException("Unexpected protected value format.");
    }
}
