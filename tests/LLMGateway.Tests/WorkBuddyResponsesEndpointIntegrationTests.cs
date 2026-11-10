using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Providers.WorkBuddy;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LLMGateway.Tests;

public sealed class WorkBuddyResponsesEndpointIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HandleAsync_routes_workbuddy_provider_to_responses_successfully(bool streaming, bool rejected)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-wb-endpoint-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "Test", LocalApiKey.ComputeSecretHash("sk-test"), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider("wb", "WorkBuddy", "https://copilot.tencent.com", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.WorkBuddyOAuth));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("wb-model", "wb", "glm-5.3", "GLM 5.3", "{}", true, 0));

            var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"id\":\"chatcmpl-wb-end\",\"choices\":[{\"delta\":{\"content\":\"Endpoint success\"},\"finish_reason\":null}]}\n\n" +
                    (rejected ? "data: {\"code\":11128,\"retry_policy\":{\"retry\":false}}\n\n" : "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":5,\"total_tokens\":10}}\n\n") +
                    "data: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            });

            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var services = app.Services;

            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var ledger = new InMemoryUsageLedger();

            var coordinator = new Tokens();
            var account = new OAuthAccount("wb", "wb", OAuthProviderKind.WorkBuddy,
                "WorkBuddy", "user@example.test", "subject-wb", true, OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}");
            var credentials = new Credentials(account);
            var resolver = new WorkBuddyOAuthAccountResolver(credentials, coordinator);
            var chatAdapter = new WorkBuddyChatCompletionsAdapter(
                new Factory(new HttpClient(handler)),
                resolver,
                WorkBuddyOAuthOptions.CreateDefault());
            var responsesAdapter = new WorkBuddyResponsesAdapter(chatAdapter);

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Headers.Authorization = "Bearer sk-test";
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
                new FakeCodexExecutor(),
                new CodexAccountResolver(credentials),
                services.GetRequiredService<AntigravityResponsesAdapter>(),
                responsesAdapter);

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal(rejected ? (streaming ? 502 : 400) : 200, record.FinalStatusCode);
            Assert.Equal(rejected ? LogicalRequestStatus.Failed : LogicalRequestStatus.Succeeded, record.FinalStatus);
            Assert.Equal(!rejected, Assert.Single(record.Attempts).IsWinner);
            Assert.Equal(rejected && !streaming ? 400 : 200, context.Response.StatusCode);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }

    private sealed class Factory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Tokens : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new OAuthAccessTokenLease(accountId, "test-token", DateTimeOffset.UtcNow.AddHours(1)));

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class Credentials(OAuthAccount account) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(account);

        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeCodexExecutor : ICodexResponsesExecutor
    {
        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool requestStreaming, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
