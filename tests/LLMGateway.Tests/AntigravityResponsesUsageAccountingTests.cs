using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LLMGateway.Tests;

public sealed class AntigravityResponsesUsageAccountingTests
{
    [Theory]
    [InlineData("normal", 200, LogicalRequestStatus.Succeeded)]
    [InlineData("abort_after_complete", 200, LogicalRequestStatus.Succeeded)]
    [InlineData("disconnect_after_complete", 200, LogicalRequestStatus.Succeeded)]
    [InlineData("abort_before_complete", 499, LogicalRequestStatus.Cancelled)]
    [InlineData("disconnect_before_complete", 502, LogicalRequestStatus.Failed)]
    [InlineData("transport_failure", 502, LogicalRequestStatus.Failed)]
    public async Task Antigravity_responses_stream_records_correct_status_and_tokens(
        string scenario, int expectedCode, LogicalRequestStatus expectedStatus)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-antigravity-accounting-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "Test", LocalApiKey.ComputeSecretHash("sk-test"), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider("antigravity", "Google", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.AntigravityOAuth));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("gemini-model", "antigravity", "gemini-3-pro", "Gemini 3 Pro", "{}", true, 0));

            using var cancellation = new CancellationTokenSource();
            var handler = new ScenarioHandler(scenario, cancellation);

            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var services = app.Services;

            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var ledger = new InMemoryUsageLedger();

            var coordinator = new FakeTokenCoordinator();
            var account = new OAuthAccount("antigravity", "antigravity", OAuthProviderKind.Antigravity,
                "Google", "user@example.test", "subject-123", true, OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null,
                "{\"projectId\":\"test-project\"}");
            var credentials = new FakeCredentialRepository(account);
            var resolver = new AntigravityOAuthAccountResolver(credentials, coordinator);
            var chatAdapter = new AntigravityChatCompletionsAdapter(
                new FakeHttpClientFactory(new HttpClient(handler)),
                resolver,
                coordinator,
                AntigravityOAuthOptions.CreateDefault());
            var responsesAdapter = new AntigravityResponsesAdapter(chatAdapter);

            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = cancellation.Token };
            context.Request.Headers.Authorization = "Bearer sk-test";
            var streaming = scenario != "transport_failure";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { model = modelId, input = "hello", stream = streaming })));
            context.Response.Body = new MemoryStream();

            await ResponsesEndpoint.HandleAsync(
                context,
                services.GetRequiredService<GatewayAuthenticator>(),
                runtime,
                catalog,
                services.GetRequiredService<IHttpClientFactory>(),
                ledger,
                services.GetRequiredService<ILoggerFactory>(),
                services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
                new DummyCodexExecutor(),
                new CodexAccountResolver(credentials),
                responsesAdapter);

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal(expectedCode, record.FinalStatusCode);
            Assert.Equal(expectedStatus, record.FinalStatus);

            if (scenario == "transport_failure")
            {
                Assert.Equal(3, record.Attempts.Count);
                Assert.All(record.Attempts, attempt => Assert.Equal(StatusCodes.Status502BadGateway, attempt.StatusCode));
                Assert.All(record.Attempts, attempt => Assert.False(attempt.IsWinner));
                Assert.Equal("ResponseEnded", record.Attempts[0].FailureReason);
                Assert.Equal("antigravity_transport_failed", record.Attempts[^1].FailureReason);
            }
            else
            {
                var attempt = Assert.Single(record.Attempts);
                Assert.Equal(expectedCode, attempt.StatusCode);
                Assert.Equal(expectedCode == 200, attempt.IsWinner);
                Assert.Equal(expectedCode == 499, attempt.WasCancelled);
            }

            if (scenario == "normal" || scenario.EndsWith("_after_complete"))
            {
                var attempt = Assert.Single(record.Attempts);
                Assert.Equal(15, attempt.Tokens.TotalTokens);
                Assert.Equal(10, attempt.Tokens.InputTokens);
                Assert.Equal(5, attempt.Tokens.OutputTokens);
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class ScenarioHandler(string scenario, CancellationTokenSource cancellation) : HttpMessageHandler
    {
        private int _sendCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (scenario == "transport_failure")
            {
                _sendCount++;
                throw new HttpIOException(HttpRequestError.ResponseEnded, "simulated ResponseEnded", new IOException("response ended"));
            }

            var contentPart1 = "data: {\"response\":{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Hello\"}]}}]}}\n\n";
            var contentPart2 = "data: {\"response\":{\"candidates\":[{\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":10,\"candidatesTokenCount\":5,\"totalTokenCount\":15}}}\n\n";
            var contentDone = "data: [DONE]\n\n";

            Stream stream;
            if (scenario == "abort_before_complete")
            {
                stream = new TriggerActionStream(Encoding.UTF8.GetBytes(contentPart1), () => cancellation.Cancel(), null);
            }
            else if (scenario == "disconnect_before_complete")
            {
                stream = new TriggerActionStream(Encoding.UTF8.GetBytes(contentPart1), null, new IOException("upstream network dropped"));
            }
            else if (scenario == "abort_after_complete")
            {
                var bytes = Encoding.UTF8.GetBytes(contentPart1 + contentPart2 + contentDone);
                stream = new TriggerActionStream(bytes, () => cancellation.Cancel(), null);
            }
            else if (scenario == "disconnect_after_complete")
            {
                var bytes = Encoding.UTF8.GetBytes(contentPart1 + contentPart2 + contentDone);
                stream = new TriggerActionStream(bytes, null, new IOException("late connection drop"));
            }
            else
            {
                var bytes = Encoding.UTF8.GetBytes(contentPart1 + contentPart2 + contentDone);
                stream = new MemoryStream(bytes);
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }
    }

    private sealed class TriggerActionStream(byte[] bytes, Action? onEndAction, Exception? exceptionOnEnd) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                onEndAction?.Invoke();
                if (exceptionOnEnd is not null)
                {
                    throw exceptionOnEnd;
                }
            }
            return read;
        }
    }

    private sealed class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeTokenCoordinator : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new OAuthAccessTokenLease(accountId, "access-token", DateTimeOffset.UtcNow.AddHours(1), Metadata: new Dictionary<string, string> { ["projectId"] = "test-project" }, AccountSubjectId: "subject-123"));

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeCredentialRepository(OAuthAccount account) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(account);

        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(new OAuthCredential(id, "access-token", "refresh-token", null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1));

        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class DummyCodexExecutor : ICodexResponsesExecutor
    {
        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool requestStreaming, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
