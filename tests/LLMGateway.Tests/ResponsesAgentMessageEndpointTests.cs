using System.Net;
using System.Net.Http.Headers;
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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class ResponsesAgentMessageEndpointTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Title_request_with_cross_route_plaintext_agent_message_reaches_codex_executor(bool streaming)
    {
        await using var fixture = await Fixture.StartCodexAsync(portable: true);
        var model = fixture.Services.GetRequiredService<GatewayCatalog>().GetEnabledModels()
            .Single(model => model.DisplayName == "Codex").PublicModelId;
        const string item = """{"id":"agent-from-source","type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Inspect the project."}]}""";
        var request = JsonSerializer.Serialize(new
        {
            model, input = new[] { JsonNode.Parse(item) }, stream = streaming,
            client_metadata = new Dictionary<string, string>
            {
                ["x-codex-turn-metadata"] = """{"thread_source":"thread_title"}"""
            }
        });
        var store = fixture.Services.GetRequiredService<ResponsesReplayStores>().Portable;
        var source = store.PreparePortableRequest(request, "different-source-route", "Bearer " + Fixture.ApiKey, true, true, allowNativeOnlyItems: true);
        Assert.True(store.TryStorePortableCompleted(source, Completed("resp-source-title"), streaming: false,
            "different-source-route", "Bearer " + Fixture.ApiKey));
        var executor = new RecordingCodexExecutor(Completed("resp-target-title"));
        var result = await fixture.SendAsync(request, executor);
        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        var sent = Assert.Single(executor.Requests);
        Assert.DoesNotContain("agent-from-source", sent);
        using var json = JsonDocument.Parse(sent);
        var message = Assert.Single(json.RootElement.GetProperty("input").EnumerateArray());
        Assert.Equal("message", message.GetProperty("type").GetString());
        var text = message.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("agent:planner", text);
        Assert.Contains("agent:executor", text);
        Assert.Contains("Inspect the project.", text);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task First_party_preserves_native_agent_messages_and_blocks_encrypted_history_on_route_switch(bool portable, bool streaming)
    {
        await using var fixture = await Fixture.StartCodexAsync(portable);
        var executor = new RecordingCodexExecutor(
            Completed("resp-plain-1"), Completed("resp-plain-2"),
            Completed("resp-encrypted-1"), Completed("resp-encrypted-2"));
        var services = fixture.Services;
        var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
        var catalog = services.GetRequiredService<GatewayCatalog>();
        var codexModel = catalog.GetEnabledModels().Single(model => model.DisplayName == "Codex").PublicModelId;
        string WithStreaming(string json)
        {
            var request = JsonNode.Parse(json)!.AsObject();
            request["stream"] = streaming;
            return request.ToJsonString();
        }

        const string plainItem = """{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Message Type: MESSAGE\nSender: agent:planner\nPayload:\nInspect the project."}]}""";
        const string encryptedItem = """{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Message Type: MESSAGE\nSender: agent:planner\nPayload:\n"},{"type":"encrypted_content","encrypted_content":"opaque-agent-payload"}]}""";

        var plainFirst = await fixture.SendAsync(WithStreaming($$"""{"model":"{{codexModel}}","input":[{{plainItem}}]}"""), executor);
        Assert.Equal(StatusCodes.Status200OK, plainFirst.StatusCode);
        using (var sent = JsonDocument.Parse(executor.Requests[0]))
            Assert.Equal("agent_message", sent.RootElement.GetProperty("input")[0].GetProperty("type").GetString());
        var plainContinuation = await fixture.SendAsync(WithStreaming(JsonSerializer.Serialize(new { model = codexModel, previous_response_id = "resp-plain-1", input = "Continue." })), executor);
        Assert.Equal(StatusCodes.Status200OK, plainContinuation.StatusCode);
        using (var sent = JsonDocument.Parse(executor.Requests[1]))
            Assert.Equal("resp-plain-1", sent.RootElement.GetProperty("previous_response_id").GetString());

        var encryptedFirst = await fixture.SendAsync(WithStreaming($$"""{"model":"{{codexModel}}","input":[{{encryptedItem}}]}"""), executor);
        Assert.Equal(StatusCodes.Status200OK, encryptedFirst.StatusCode);
        Assert.Contains("opaque-agent-payload", executor.Requests[2], StringComparison.Ordinal);
        var encryptedContinuation = await fixture.SendAsync(WithStreaming(JsonSerializer.Serialize(new { model = codexModel, previous_response_id = "resp-encrypted-1", input = "Continue." })), executor);
        Assert.Equal(StatusCodes.Status200OK, encryptedContinuation.StatusCode);
        using (var sent = JsonDocument.Parse(executor.Requests[3]))
            Assert.Equal("resp-encrypted-1", sent.RootElement.GetProperty("previous_response_id").GetString());
        Assert.DoesNotContain("opaque-agent-payload", encryptedContinuation.Body, StringComparison.Ordinal);

        var beforeSwitch = fixture.UpstreamRequests.Count;
        const string switchRequest = """{"model":"Stub/Vendor","previous_response_id":"resp-encrypted-2","input":"Continue with another model."}""";
        var rejected = await fixture.SendAsync(switchRequest, executor);
        Assert.Equal(StatusCodes.Status409Conflict, rejected.StatusCode);
        using var error = JsonDocument.Parse(rejected.Body);
        Assert.Equal("opaque_agent_message_not_portable", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("opaque-agent-payload", rejected.Body, StringComparison.Ordinal);
        Assert.Equal(beforeSwitch, fixture.UpstreamRequests.Count);
        Assert.Equal(4, executor.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Agent_message_at_input_57_replays_to_third_party_responses(bool portable)
    {
        await using var fixture = await Fixture.StartAsync(portable);
        using var first = await fixture.PostAsync("""{"model":"Stub/Source","input":"Earlier task."}""");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var previousId = firstJson.RootElement.GetProperty("id").GetString();

        var input = Enumerable.Range(0, 57).Select(i => JsonSerializer.SerializeToNode(new { type = "message", role = "user", content = new[] { new { type = "input_text", text = $"turn-{i}" } } })).ToList();
        input.Add(JsonNode.Parse("""{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Message Type: MESSAGE\nSender: agent:planner\nPayload:\nInspect the project."}]}"""));
        var continuation = JsonSerializer.Serialize(new { model = "Stub/Responses target", previous_response_id = previousId, input, stream = false });
        using var second = await fixture.PostAsync(continuation);
        var responseBody = await second.Content.ReadAsStringAsync();
        Assert.True(second.StatusCode == HttpStatusCode.OK, responseBody);

        using var upstream = JsonDocument.Parse(fixture.Requests[1]);
        var replayed = upstream.RootElement.GetProperty("input");
        Assert.Equal(60, replayed.GetArrayLength());
        Assert.Equal("message", replayed[59].GetProperty("type").GetString());
        Assert.Equal("user", replayed[59].GetProperty("role").GetString());
        var text = replayed[59].GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("agent:planner", text, StringComparison.Ordinal);
        Assert.Contains("agent:executor", text, StringComparison.Ordinal);
        Assert.Contains("Inspect the project.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("agent_message", fixture.Requests[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_message_reaches_third_party_chat_adapter_as_attributed_user_text()
    {
        await using var fixture = await Fixture.StartAsync(portable: true);
        using var first = await fixture.PostAsync("""{"model":"Stub/Source","input":"Earlier task."}""");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var input = """[{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Check the build."}]}]""";
        var continuation = $$"""{"model":"Stub/Chat target","previous_response_id":"{{firstJson.RootElement.GetProperty("id").GetString()}}","input":{{input}}}""";
        using var second = await fixture.PostAsync(continuation);
        var responseBody = await second.Content.ReadAsStringAsync();
        Assert.True(second.StatusCode == HttpStatusCode.OK, responseBody);

        using var upstream = JsonDocument.Parse(fixture.Requests[1]);
        var message = Assert.Single(upstream.RootElement.GetProperty("messages").EnumerateArray(),
            item => item.GetProperty("role").GetString() == "user" &&
                    ReadChatMessageText(item).Contains("Check the build.", StringComparison.Ordinal));
        var text = ReadChatMessageText(message);
        Assert.Contains("agent:planner", text, StringComparison.Ordinal);
        Assert.Contains("agent:executor", text, StringComparison.Ordinal);
        Assert.DoesNotContain("agent_message", fixture.Requests[1], StringComparison.Ordinal);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public const string ApiKey = "sk-agent-message-test";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgateway-agent-message-endpoint-" + Guid.NewGuid().ToString("N"));
        private WebApplication? _upstream;
        private WebApplication? _gateway;
        private HttpClient? _client;
        public List<string> Requests { get; } = [];
        public List<string> UpstreamRequests { get; } = [];
        public IServiceProvider Services => _gateway!.Services;

        public static async Task<Fixture> StartAsync(bool portable)
        {
            var fixture = new Fixture();
            await fixture.StartCoreAsync(portable);
            return fixture;
        }

        public static async Task<Fixture> StartCodexAsync(bool portable)
        {
            var fixture = new Fixture();
            try
            {
                await fixture.StartCodexCoreAsync(portable);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        private async Task StartCodexCoreAsync(bool portable)
        {
            var upstreamBuilder = WebApplication.CreateBuilder();
            upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            _upstream = upstreamBuilder.Build();
            _upstream.MapPost("/v1/responses", async (HttpContext context) =>
            {
                using var reader = new StreamReader(context.Request.Body);
                UpstreamRequests.Add(await reader.ReadToEndAsync());
                return Results.Content(Completed("resp-vendor-" + UpstreamRequests.Count), "application/json", Encoding.UTF8);
            });
            await _upstream.StartAsync();

            var directories = new LocalAppDataDirectoryProvider("LLMGateway", _root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, portable ? "true" : "false");
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "Agent message endpoint test", LocalApiKey.ComputeSecretHash(ApiKey), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider("codex", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
            await repository.UpsertProviderAsync(new StoredProvider("stub", "Stub", _upstream.Urls.First() + "/v1", new WindowsDpapiSecretProtector().Protect("fake-key"), true, 1, Protocol: UpstreamProtocol.Responses));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex", "gpt-test", "Codex", "{}", true, 0));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("vendor-model", "stub", "responses-model", "Vendor", "{}", true, 1));

            _gateway = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            await _gateway.StartAsync();
            _client = new HttpClient { BaseAddress = new Uri(_gateway.Urls.First()) };
        }

        public async Task<(int StatusCode, string Body)> SendAsync(string json, ICodexResponsesExecutor executor)
        {
            var context = new DefaultHttpContext
            {
                RequestServices = Services,
                RequestAborted = CancellationToken.None,
                TraceIdentifier = Guid.NewGuid().ToString("N")
            };
            context.Request.Method = HttpMethods.Post;
            context.Request.ContentType = "application/json";
            context.Request.Headers.Authorization = "Bearer " + ApiKey;
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
            using var body = new MemoryStream();
            context.Response.Body = body;
            var services = Services;
            await ResponsesEndpoint.HandleAsync(context,
                services.GetRequiredService<GatewayAuthenticator>(),
                services.GetRequiredService<GatewayRuntimeConfiguration>(),
                services.GetRequiredService<GatewayCatalog>(),
                services.GetRequiredService<IHttpClientFactory>(),
                new InMemoryUsageLedger(),
                services.GetRequiredService<ILoggerFactory>(),
                services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
                executor,
                new CodexAccountResolver(new FakeAccounts()),
                services.GetRequiredService<AntigravityResponsesAdapter>());
            return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
        }

        private async Task StartCoreAsync(bool portable)
        {
            var upstreamBuilder = WebApplication.CreateBuilder();
            upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            _upstream = upstreamBuilder.Build();
            _upstream.MapPost("/v1/responses", async (HttpContext context) =>
            {
                await CaptureAsync(context);
                return Results.Json(new
                {
                    id = "resp-agent-" + Requests.Count,
                    @object = "response",
                    status = "completed",
                    output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Acknowledged." } } } }
                });
            });
            _upstream.MapPost("/v1/chat/completions", async (HttpContext context) =>
            {
                await CaptureAsync(context);
                return Results.Json(new
                {
                    id = "chat-agent-" + Requests.Count,
                    @object = "chat.completion",
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = "Acknowledged." }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 }
                });
            });
            await _upstream.StartAsync();

            var directories = new LocalAppDataDirectoryProvider("LLMGateway", _root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, portable ? "true" : "false");
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "Agent message endpoint test", LocalApiKey.ComputeSecretHash(ApiKey), true, DateTime.UtcNow, null));
            var endpoint = _upstream.Urls.First() + "/v1";
            await repository.UpsertProviderAsync(new StoredProvider(
                "stub", "Stub", endpoint, new WindowsDpapiSecretProtector().Protect("fake-key"), true, 0, Protocol: UpstreamProtocol.Responses));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("source", "stub", "source-model", "Source", "{}", true, 0));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("responses-target", "stub", "responses-model", "Responses target", "{}", true, 1, Protocol: UpstreamProtocol.Responses));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("chat-target", "stub", "chat-model", "Chat target", "{}", true, 2, Protocol: UpstreamProtocol.ChatCompletions));

            _gateway = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            await _gateway.StartAsync();
            _client = new HttpClient { BaseAddress = new Uri(_gateway.Urls.First()) };
        }

        private async Task CaptureAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body);
            Requests.Add(await reader.ReadToEndAsync());
        }

        public async Task<HttpResponseMessage> PostAsync(string json)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            return await _client!.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_gateway is not null) { await _gateway.StopAsync(); await _gateway.DisposeAsync(); }
            if (_upstream is not null) { await _upstream.StopAsync(); await _upstream.DisposeAsync(); }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }
    }

    private static string Completed(string id) => $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Acknowledged."}]}]}""";

    private static string ReadChatMessageText(JsonElement message)
    {
        var content = message.GetProperty("content");
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        return string.Join("\n", content.EnumerateArray()
            .Where(item => item.TryGetProperty("text", out _))
            .Select(item => item.GetProperty("text").GetString()));
    }

    private sealed class RecordingCodexExecutor(params string[] responses) : ICodexResponsesExecutor
    {
        private readonly Queue<string> _responses = new(responses);
        public List<string> Requests { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
        {
            Requests.Add(rawJson);
            var response = _responses.Dequeue();
            if (streaming) response = $"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{response}}}\n\n";
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, streaming ? "text/event-stream" : "application/json")
            }));
        }
    }

    private sealed class FakeAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("account", "codex", OAuthProviderKind.Codex,
                "Test", null, null, true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}"));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
