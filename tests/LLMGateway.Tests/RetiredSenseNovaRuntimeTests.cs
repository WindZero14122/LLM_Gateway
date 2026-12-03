using LLMGateway.Core;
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

public sealed class RetiredSenseNovaRuntimeTests
{
    [Fact]
    public async Task Reload_HidesRetiredBuiltInsFromRouting_WithoutDeletingStoredRecords()
    {
        var directory = Path.Combine(Path.GetTempPath(), "llm-gateway-sensenova-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("LLMGateway", directory));
            await repository.InitializeAsync();
            var oldIds = new[] { "provider-builtin-sensenova", "provider-builtin-sensenova-legacy" };
            foreach (var id in oldIds)
            {
                await repository.UpsertProviderAsync(new StoredProvider(id, id, "https://example.com/v1", new StubProtector().Protect("key"), true, 0));
                await repository.UpsertProviderModelAsync(new StoredProviderModel(
                    id + "-model", id, "upstream", "Model", "{}", true, 0));
            }

            const string replacementId = "provider-builtin-sensenova-responses";
            await repository.UpsertProviderAsync(new StoredProvider(replacementId, "商汤日日新", "https://token.sensenova.cn/v1", new StubProtector().Protect("key"), true, 1, Kind: ProviderKind.SenseNovaResponsesApiKey, Protocol: UpstreamProtocol.Responses));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(replacementId + "-model", replacementId, "upstream", "Model", "{}", true, 0));

            var catalog = new GatewayCatalog();
            var quotaManager = new SearchQuotaManager();
            var protector = new StubProtector();
            var snapshots = new GatewayRuntimeSnapshotStore(new Microsoft.AspNetCore.Http.HttpContextAccessor());
            catalog = new GatewayCatalog(snapshots);
            var runtime = new GatewayRuntimeConfiguration(
                repository, new LocalApiKeyService(), protector,
                NullLogger<GatewayRuntimeConfiguration>.Instance,
                new JsonFileDevelopmentConfigurationStore(Path.Combine(directory, "legacy.json"), protector),
                quotaManager,
                new CodexOAuthRuntimeConfiguration(new ConfigurationBuilder().Build(), repository, protector,
                    NullLogger<CodexOAuthRuntimeConfiguration>.Instance, snapshots),
                snapshots);
            await runtime.ReloadAsync();

            foreach (var id in oldIds)
            {
                Assert.Null(catalog.FindProviderById(id));
                Assert.Null(catalog.FindById(id + "-model"));
            }
            Assert.NotNull(catalog.FindProviderById(replacementId));
            Assert.NotNull(catalog.FindById(replacementId + "-model"));
            var stored = await repository.LoadAsync();
            Assert.All(oldIds, id => Assert.Contains(stored.Providers, provider => provider.Id == id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler { UseProxy = false });
    }

    private sealed class StubProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "dpapi:v1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));
        public string Unprotect(string protectedValue) => Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue["dpapi:v1:".Length..]));
    }
}
