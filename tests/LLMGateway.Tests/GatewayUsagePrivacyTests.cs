using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class GatewayUsagePrivacyTests
{
    [Fact]
    public async Task Rejected_chat_request_does_not_store_the_callers_model_id_or_body()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-usage-privacy-" + Guid.NewGuid().ToString("N"));
        const string key = "sk-synthetic-privacy-test-authorization";
        const string badModel = "synthetic-private-model-canary-C643";
        const string privateText = "synthetic-private-prompt-canary-284B";
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "fixture", "Fixture", LocalApiKey.ComputeSecretHash(key), true, DateTime.UtcNow, null));

            await using (var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories))
            {
                await app.StartAsync();
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                {
                    BaseAddress = new Uri(app.Urls.Single())
                };
                using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                request.Headers.Add("Cookie", "session=synthetic-private-cookie-D178");
                request.Content = new StringContent(JsonSerializer.Serialize(new
                {
                    model = badModel,
                    messages = new[] { new { role = "user", content = privateText } }
                }), Encoding.UTF8, "application/json");

                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                var ledger = app.Services.GetRequiredService<IUsageLedger>();
                var row = Assert.Single(await ledger.GetRecentAsync(10));
                Assert.Equal("unknown_model", row.PublicModelId);
                await app.StopAsync();
            }

            var files = Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories).ToArray();
            Assert.Contains(files, path => Path.GetFileName(path) == "LLMGateway-server.log");
            foreach (var file in files)
            {
                var text = await File.ReadAllTextAsync(file);
                foreach (var canary in new[] { key, badModel, privateText, "synthetic-private-cookie-D178" })
                    Assert.DoesNotContain(canary, text, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { } // A pooled SQLite connection may still hold this unique test directory on Windows.
        }
    }
}
