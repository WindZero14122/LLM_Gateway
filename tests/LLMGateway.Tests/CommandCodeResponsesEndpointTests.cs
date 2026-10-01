using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class CommandCodeResponsesEndpointTests
{
    [Fact]
    public async Task Command_code_replays_function_history_without_native_state_and_normalizes_request()
    {
        var commandCodeResponseId = "resp-commandcode-" + Guid.NewGuid().ToString("N");
        var commandCodeNextResponseId = "resp-commandcode-next-" + Guid.NewGuid().ToString("N");
        var otherResponseId = "resp-other-" + Guid.NewGuid().ToString("N");
        var otherNextResponseId = "resp-other-next-" + Guid.NewGuid().ToString("N");
        const string callId = "call-commandcode-123";
        const string otherCallId = "call-other-456";

        await using var fixture = await TestFixture.CreateAsync();
        using var handler = new CapturingHandler(
        [
            CompletedResponse(commandCodeResponseId,
                $$"""[{"id":"fc-commandcode","type":"function_call","call_id":"{{callId}}","name":"exec_command","arguments":"{}"}]"""),
            CompletedResponse(commandCodeNextResponseId, "[]"),
            CompletedResponse(otherResponseId,
                $$"""[{"id":"fc-other","type":"function_call","call_id":"{{otherCallId}}","name":"exec_command","arguments":"{}"}]"""),
            CompletedResponse(otherNextResponseId, "[]")
        ]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();

        var firstCommandCode = await fixture.SendAsync(httpClientFactory, ledger, $$"""
            {"model":"commandcode-public","instructions":"first round system guidance","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"run a command"}]}]}
            """);
        Assert.Equal(StatusCodes.Status200OK, firstCommandCode.StatusCode);

        var secondCommandCode = await fixture.SendAsync(httpClientFactory, ledger, $$"""
            {
              "model":"commandcode-public",
              "previous_response_id":"{{commandCodeResponseId}}",
              "instructions":"current round system guidance",
              "input":[
                {"type":"function_call_output","call_id":"{{callId}}","output":"command result"},
                {"type":"message","role":"developer","content":[{"type":"input_text","text":"current developer guidance"}]}
              ],
              "store":true,
              "tool_choice":"required"
            }
            """);
        Assert.Equal(StatusCodes.Status200OK, secondCommandCode.StatusCode);

        using (var normalized = JsonDocument.Parse(handler.RequestBodies[1]))
        {
            var root = normalized.RootElement;
            Assert.False(root.TryGetProperty("previous_response_id", out _));
            Assert.False(root.TryGetProperty("store", out _));
            Assert.Equal("auto", root.GetProperty("tool_choice").GetString());

            var input = root.GetProperty("input");
            var functionCall = Assert.Single(input.EnumerateArray(),
                static item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call");
            Assert.Equal(callId, functionCall.GetProperty("call_id").GetString());
            var functionOutput = Assert.Single(input.EnumerateArray(),
                static item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output");
            Assert.Equal(functionCall.GetProperty("call_id").GetString(), functionOutput.GetProperty("call_id").GetString());
            Assert.Equal("command result", functionOutput.GetProperty("output").GetString());
            var inputItems = input.EnumerateArray().ToArray();
            var systemMessageCount = inputItems.Count(IsSystemMessage);
            Assert.Equal(3, systemMessageCount);
            Assert.All(inputItems.Take(systemMessageCount), item => Assert.True(IsSystemMessage(item)));
            Assert.DoesNotContain(inputItems.Skip(systemMessageCount), IsSystemMessage);
            var functionCallIndex = Array.IndexOf(inputItems, functionCall);
            var functionOutputIndex = Array.IndexOf(inputItems, functionOutput);
            Assert.True(functionCallIndex < functionOutputIndex);
            Assert.DoesNotContain(inputItems.Skip(functionCallIndex + 1).Take(functionOutputIndex - functionCallIndex - 1), IsSystemMessage);
            Assert.DoesNotContain(input.EnumerateArray(), static item =>
                item.TryGetProperty("role", out var role) && role.GetString() == "developer");
        }

        var firstOther = await fixture.SendAsync(httpClientFactory, ledger, $$"""
            {"model":"other-public","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"other route"}]}]}
            """);
        Assert.Equal(StatusCodes.Status200OK, firstOther.StatusCode);

        var secondOther = await fixture.SendAsync(httpClientFactory, ledger, $$"""
            {"model":"other-public","previous_response_id":"{{otherResponseId}}","input":"continue"}
            """);
        Assert.Equal(StatusCodes.Status200OK, secondOther.StatusCode);

        using (var unchanged = JsonDocument.Parse(handler.RequestBodies[3]))
        {
            Assert.Equal(otherResponseId, unchanged.RootElement.GetProperty("previous_response_id").GetString());
        }

        Assert.Equal(4, handler.RequestBodies.Count);
        Assert.All(await ledger.GetRecentAsync(), static record => Assert.Equal(StatusCodes.Status200OK, record.FinalStatusCode));
    }

    private static string CompletedResponse(string id, string output)
        => $$"""{"id":"{{id}}","object":"response","status":"completed","error":null,"output":{{output}}}""";

    private static bool IsSystemMessage(JsonElement item)
        => item.TryGetProperty("type", out var type) && type.GetString() == "message" &&
           item.TryGetProperty("role", out var role) && role.GetString() == "system";

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly string _root;
        private readonly WebApplication _app;

        private TestFixture(string root, WebApplication app, GatewayRuntimeConfiguration runtime, GatewayCatalog catalog)
        {
            _root = root;
            _app = app;
            Runtime = runtime;
            Catalog = catalog;
        }

        private GatewayRuntimeConfiguration Runtime { get; }
        private GatewayCatalog Catalog { get; }
        private IServiceProvider Services => _app.Services;

        public static async Task<TestFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "llmgateway-commandcode-responses-" + Guid.NewGuid().ToString("N"));
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            var secretProtector = new WindowsDpapiSecretProtector();
            var commandCodeProviderId = "commandcode-provider-" + Guid.NewGuid().ToString("N");
            var otherProviderId = "other-provider-" + Guid.NewGuid().ToString("N");
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "CommandCode endpoint test", LocalApiKey.ComputeSecretHash("sk-commandcode-endpoint-test"), true, DateTime.UtcNow, null));

            await repository.UpsertProviderAsync(new StoredProvider(
                commandCodeProviderId, "CommandCode", "https://api.commandcode.ai/provider/v1",
                secretProtector.Protect("commandcode-test-key"), true, 0, TimeoutSeconds: 30, Protocol: UpstreamProtocol.Responses));
            await repository.UpsertProviderAsync(new StoredProvider(
                otherProviderId, "Other Responses provider", "https://responses.other.invalid/provider/v1",
                secretProtector.Protect("other-test-key"), true, 1, TimeoutSeconds: 30, Protocol: UpstreamProtocol.Responses));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "commandcode-model", commandCodeProviderId, "commandcode-upstream", "CommandCode test model", "{}", true, 0,
                PublicModelId: "commandcode-public"));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "other-model", otherProviderId, "other-upstream", "Other Responses test model", "{}", true, 0,
                PublicModelId: "other-public"));

            var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            try
            {
                var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
                await runtime.ReloadAsync();
                var catalog = app.Services.GetRequiredService<GatewayCatalog>();
                return new TestFixture(root, app, runtime, catalog);
            }
            catch
            {
                await app.DisposeAsync();
                TryDelete(root);
                throw;
            }
        }

        public async Task<(int StatusCode, string Body)> SendAsync(
            IHttpClientFactory clientFactory,
            IUsageLedger ledger,
            string requestJson)
        {
            var context = new DefaultHttpContext { RequestServices = Services };
            context.Request.Headers.Authorization = "Bearer sk-commandcode-endpoint-test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(requestJson));
            context.Response.Body = new MemoryStream();
            await ResponsesEndpoint.HandleAsync(context,
                Services.GetRequiredService<GatewayAuthenticator>(), Runtime, Catalog,
                clientFactory, ledger, Services.GetRequiredService<ILoggerFactory>(),
                Services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
                Services.GetRequiredService<ICodexResponsesExecutor>(),
                new CodexAccountResolver(Services.GetRequiredService<IOAuthCredentialRepository>()),
                Services.GetRequiredService<AntigravityResponsesAdapter>());
            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
            return (context.Response.StatusCode, await reader.ReadToEndAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            TryDelete(_root);
        }

        private static void TryDelete(string root)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // SQLite's process-local connection pool can retain the isolated fixture briefly.
            }
        }
    }

    private sealed class FakeHttpClientFactory(CapturingHandler handler) : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("ResponsesProxy", name);
            return _client;
        }

        public void Dispose() => _client.Dispose();
    }

    private sealed class CapturingHandler(IEnumerable<string> responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);

        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json")
            };
        }
    }
}
