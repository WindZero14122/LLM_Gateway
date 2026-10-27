using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class ResponsesRaceUsageAccountingTests
{
    [Fact]
    public async Task Race_responses_preserve_real_attempts_instead_of_outer_empty_overwrite()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-race-usage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "Race usage test", LocalApiKey.ComputeSecretHash("sk-race-usage-test"), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider(
                "race-p", "Race Provider", "https://race-p.example/v1",
                new WindowsDpapiSecretProtector().Protect("race-secret"), true, 0));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "race-pm", "race-p", "race-upstream", "Race Upstream", "{}", true, 0));
            await repository.UpsertRacePoolAsync(new StoredRacePool(
                "pool", "Review Pool", false,
                [new StoredRacePoolMember("member", "pool", "race-pm", 0, true)]));
            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                "race", "Review", "Review", "Race", null, null, true, 0, "pool"));

            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = app.Services.GetRequiredService<GatewayCatalog>();
            var ledger = new SqliteUsageLedger(directories);
            var upstream = new RecordingUpstreamClient(_ => Success("race winner"));
            var raceService = new RaceExecutionService(
                catalog, new TestCredentialResolver(), upstream, new MeaningfulOutputDetector(),
                new TestAuditSink(), ledger, new TestConcurrencyGate());
            using var requestServices = new ServiceCollection()
                .AddSingleton(new RaceResponsesRelay(catalog, raceService))
                .BuildServiceProvider();
            var context = new DefaultHttpContext
            {
                RequestServices = requestServices,
                TraceIdentifier = "race-request"
            };
            context.Request.Headers.Authorization = "Bearer sk-race-usage-test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
                """{"model":"Review","input":"hello","stream":false}"""));
            context.Response.Body = new MemoryStream();

            await ResponsesEndpoint.HandleAsync(
                context,
                app.Services.GetRequiredService<GatewayAuthenticator>(),
                runtime,
                catalog,
                app.Services.GetRequiredService<IHttpClientFactory>(),
                ledger,
                app.Services.GetRequiredService<ILoggerFactory>(),
                app.Services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
                app.Services.GetRequiredService<ICodexResponsesExecutor>(),
                app.Services.GetRequiredService<CodexAccountResolver>(),
                app.Services.GetRequiredService<AntigravityResponsesAdapter>());

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal("race-request", record.RequestId);
            Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
            var attempt = Assert.Single(record.Attempts);
            Assert.Equal("race-pm", attempt.ProviderModelId);
            Assert.Equal("race-upstream", attempt.UpstreamModelId);
            Assert.True(attempt.IsWinner);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static UpstreamResponse Success(string content)
        => new(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"" + content + "\"},\"finish_reason\":\"stop\"}]}",
                Encoding.UTF8,
                "application/json")
        });

    private sealed class RecordingUpstreamClient(Func<UpstreamRequest, UpstreamResponse> handler) : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(handler(request));
    }

    private sealed class TestCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "test-key-" + providerId;
    }

    private sealed class TestAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent)
        {
        }
    }
}
