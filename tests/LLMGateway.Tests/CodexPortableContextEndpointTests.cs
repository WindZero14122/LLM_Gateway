using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class CodexPortableContextEndpointTests
{
    [Fact]
    public async Task First_party_tool_continuation_uses_portable_history_and_keeps_verified_native_reasoning_route_bound()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-portable-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local",
            "Portable context tests",
            LocalApiKey.ComputeSecretHash("sk-portable-test"),
            true,
            DateTime.UtcNow,
            null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            Assert.True(runtime.PortableContextEnabled);
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var executor = new RecordingCodexExecutor(
                """{"id":"resp-first-tool","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"source-route-state"},{"type":"function_call","id":"fc1","call_id":"call-weather","name":"weather","arguments":"{}"}]}""",
                """{"id":"resp-tool-result","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"The forecast is clear."}]}]}""",
                """
                event: response.output_text.delta
                data: {"type":"response.output_text.delta","delta":"The forecast remains clear."}

                event: response.completed
                data: {"type":"response.completed","response":{"id":"resp-source-summary","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"The forecast remains clear."}]}]}}

                """);
            var ledger = new InMemoryUsageLedger();

            var first = await SendAsync("""{"input":"Check the weather."}""", modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status200OK, first.StatusCode);
            using var firstResponse = JsonDocument.Parse(first.Body);
            var firstResponseId = firstResponse.RootElement.GetProperty("id").GetString();

            var second = await SendAsync(
                $$"""{"previous_response_id":"{{firstResponseId}}","input":[{"type":"function_call_output","call_id":"call-weather","output":"sunny"}]}""",
                modelId,
                services,
                runtime,
                catalog,
                ledger,
                executor);
            Assert.Equal(StatusCodes.Status200OK, second.StatusCode);
            Assert.Equal(2, executor.Requests.Count);
            using var secondResponse = JsonDocument.Parse(second.Body);
            var secondResponseId = secondResponse.RootElement.GetProperty("id").GetString();

            using var nativeRequest = JsonDocument.Parse(executor.Requests[1]);
            Assert.False(nativeRequest.RootElement.TryGetProperty("previous_response_id", out _));
            Assert.Equal("reasoning", nativeRequest.RootElement.GetProperty("input")[1].GetProperty("type").GetString());
            Assert.Equal("function_call", nativeRequest.RootElement.GetProperty("input")[2].GetProperty("type").GetString());
            Assert.Equal("function_call_output", nativeRequest.RootElement.GetProperty("input")[3].GetProperty("type").GetString());
            Assert.Contains("Check the weather.", executor.Requests[1], StringComparison.Ordinal);

            var stores = services.GetRequiredService<ResponsesReplayStores>();
            var thirdParty = stores.Portable.PreparePortableRequest(
                """{"model":"vendor","previous_response_id":"resp-tool-result","input":"And tomorrow?"}""",
                "vendor/model",
                "Bearer sk-portable-test",
                includeNativeToolReasoning: false);
            Assert.DoesNotContain("source-route-state", thirdParty.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("encrypted_content", thirdParty.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Contains("The forecast is clear.", thirdParty.UpstreamRequestJson, StringComparison.Ordinal);

            var compacted = await SendAsync(
                $$"""{"previous_response_id":"{{secondResponseId}}","input":[{"type":"compaction_trigger"}]}""",
                modelId,
                services,
                runtime,
                catalog,
                ledger,
                executor);
            Assert.Equal(StatusCodes.Status200OK, compacted.StatusCode);
            Assert.True(executor.StreamingRequests[2]);
            using var compactRequest = JsonDocument.Parse(executor.Requests[2]);
            Assert.True(compactRequest.RootElement.GetProperty("stream").GetBoolean());
            using var compactResponse = JsonDocument.Parse(compacted.Body);
            var compactResponseId = compactResponse.RootElement.GetProperty("id").GetString();
            Assert.Equal("compaction", compactResponse.RootElement.GetProperty("output")[0].GetProperty("type").GetString());
            var afterCompaction = stores.Portable.PreparePortableRequest(
                $$"""{"model":"vendor","previous_response_id":"{{compactResponseId}}","input":"And tomorrow?"}""",
                "vendor/model",
                "Bearer sk-portable-test",
                includeNativeToolReasoning: false);
            Assert.Contains("The forecast remains clear.", afterCompaction.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Equal(3, (await ledger.GetRecentAsync()).Count);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static async Task<(int StatusCode, string Body)> SendAsync(
        string requestBody,
        string modelId,
        IServiceProvider services,
        GatewayRuntimeConfiguration runtime,
        GatewayCatalog catalog,
        IUsageLedger ledger,
        ICodexResponsesExecutor executor)
    {
        using var parsed = JsonDocument.Parse(requestBody);
        var input = parsed.RootElement.TryGetProperty("model", out _) ? requestBody : AddModel(requestBody, modelId);
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = CancellationToken.None,
            TraceIdentifier = Guid.NewGuid().ToString("N")
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Headers.Authorization = "Bearer sk-portable-test";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(input));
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
            executor,
            new CodexAccountResolver(new FakeAccounts()),
            services.GetRequiredService<AntigravityResponsesAdapter>());

        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    private static string AddModel(string requestBody, string modelId)
    {
        var request = JsonNode.Parse(requestBody)!.AsObject();
        request["model"] = modelId;
        return request.ToJsonString();
    }

    private sealed class RecordingCodexExecutor(params string[] responses) : ICodexResponsesExecutor
    {
        private readonly Queue<string> _responses = new(responses);
        public List<string> Requests { get; } = [];
        public List<bool> StreamingRequests { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
        {
            Requests.Add(rawJson);
            StreamingRequests.Add(streaming);
            var response = _responses.Dequeue();
            var content = new StringContent(response, Encoding.UTF8,
                response.StartsWith("event:", StringComparison.Ordinal) ? "text/event-stream" : "application/json");
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        }
    }

    private sealed class FakeAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("account", "codex-oauth", OAuthProviderKind.Codex,
                "Test", null, null, true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}"));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
