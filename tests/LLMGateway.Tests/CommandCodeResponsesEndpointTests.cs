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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class CommandCodeResponsesEndpointTests
{
    [Fact]
    public async Task Third_party_responses_route_rejects_an_output_limit_that_consumes_its_context_window()
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var handler = new CapturingHandler([]);
        using var factory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(factory, new InMemoryUsageLedger(), """
            {"model":"commandcode-public","input":"continue","max_output_tokens":256000,"stream":false}
            """);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, result.StatusCode);
        Assert.Contains(ResponsesContextBudgetAssessment.OverBudgetCode, result.Body, StringComparison.Ordinal);
        Assert.Empty(handler.RequestBodies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_code_compaction_recovers_unknown_send_failure_without_losing_tool_history(bool streaming)
    {
        await using var fixture = await TestFixture.CreateAsync("deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler(
            ["""{"id":"resp-recovered-summary","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Recovered summary."}]}]}"""])
        { InitialFailure = new HttpRequestException("PRIVATE_TRANSPORT_MESSAGE") };
        using var factory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var input = new JsonArray();
        for (var index = 0; index < 277; index++)
        {
            input.Add(JsonSerializer.SerializeToNode(new { type = "function_call", call_id = $"call-{index}", name = "inspect", arguments = "{}" }));
            input.Add(JsonSerializer.SerializeToNode(new { type = "function_call_output", call_id = $"call-{index}", output = "fixture result" }));
        }
        input.Add(JsonNode.Parse("""{"type":"compaction_trigger"}"""));
        var result = await fixture.SendAsync(factory, ledger, JsonSerializer.Serialize(new
        {
            model = "commandcode-public", input, stream = streaming, reasoning = new { effort = "max", summary = "detailed" }
        }));

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Equal(handler.RequestBodies[0], handler.RequestBodies[1]);
        using var sent = JsonDocument.Parse(handler.RequestBodies[1]);
        Assert.False(sent.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(277, sent.RootElement.GetProperty("input").EnumerateArray().Count(i => i.GetProperty("type").GetString() == "function_call_output"));
        Assert.Contains("compaction", result.Body, StringComparison.Ordinal);
        Assert.Contains("completed", result.Body, StringComparison.Ordinal);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(200, usage.FinalStatusCode);
        Assert.Collection(usage.Attempts,
            a => { Assert.Equal("Unknown", a.FailureReason); Assert.False(a.IsWinner); },
            a => { Assert.Null(a.FailureReason); Assert.True(a.IsWinner); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_code_compaction_is_summarized_and_returns_one_compaction_item(bool streaming)
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var handler = new CapturingHandler(
        [
            """{"id":"resp-summary","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Compacted task summary."}]}]}"""
        ]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var requestJson = """
            {
              "model":"commandcode-public",
              "input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"history to summarize"}]},{"type":"compaction_trigger"}],
              "tools":[{"type":"function","name":"exec_command","parameters":{"type":"object"}}],
              "tool_choice":"auto",
              "stream":false,
              "client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"compaction\"}"}
            }
            """.Replace("\"stream\":false", $"\"stream\":{streaming.ToString().ToLowerInvariant()}", StringComparison.Ordinal);
        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), requestJson);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using (var upstream = JsonDocument.Parse(Assert.Single(handler.RequestBodies)))
        {
            var upstreamRequest = upstream.RootElement;
            Assert.False(upstreamRequest.GetProperty("stream").GetBoolean());
            Assert.False(upstreamRequest.TryGetProperty("tools", out _));
            Assert.False(upstreamRequest.TryGetProperty("tool_choice", out _));
            Assert.False(upstreamRequest.TryGetProperty("client_metadata", out _));
            Assert.DoesNotContain("compaction_trigger", upstreamRequest.GetProperty("input").GetRawText(), StringComparison.Ordinal);
        }

        JsonElement output;
        if (streaming)
        {
            var completedData = Assert.Single(result.Body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries),
                static block => block.Contains("event: response.completed", StringComparison.Ordinal));
            var dataLine = completedData.Split('\n').Single(static line => line.StartsWith("data:", StringComparison.Ordinal));
            using var completed = JsonDocument.Parse(dataLine["data:".Length..].Trim());
            output = completed.RootElement.GetProperty("response").GetProperty("output").Clone();
            Assert.Contains("response.completed", result.Body, StringComparison.Ordinal);
        }
        else
        {
            using var completed = JsonDocument.Parse(result.Body);
            output = completed.RootElement.GetProperty("output").Clone();
            Assert.Equal("completed", completed.RootElement.GetProperty("status").GetString());
        }

        var compactionItem = Assert.Single(output.EnumerateArray());
        Assert.Equal("compaction", compactionItem.GetProperty("type").GetString());
        Assert.True(CodexCompactionText.TryDecodeCheckpoint(
            compactionItem.GetProperty("encrypted_content").GetString(), out var checkpoint));
        Assert.Contains(checkpoint.RecentContext, static fact =>
            fact.Text == "Compacted task summary." && fact.SourceRole == "assistant" && fact.Status == "legacy_summary");
        Assert.Contains(checkpoint.RecentContext, static fact =>
            fact.Text == "history to summarize" && fact.SourceRole == "user" && fact.Status == "verbatim");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_code_compaction_returns_a_typed_error_when_the_merged_checkpoint_exceeds_one_mib(bool streaming)
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var handler = new CapturingHandler(
        [
            """{"id":"resp-summary","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"small summary"}]}]}"""
        ]);
        using var factory = new FakeHttpClientFactory(handler);
        const string sensitivePrefix = "CHECKPOINT_PRIVATE_TEXT_";
        var recentText = sensitivePrefix + new string('x', CodexCompactionText.MaxMergedCheckpointJsonBytes);
        var request = JsonSerializer.Serialize(new
        {
            model = "commandcode-public",
            input = new object[]
            {
                new { type = "message", role = "user", content = new[] { new { type = "input_text", text = recentText } } },
                new { type = "compaction_trigger" }
            },
            stream = streaming
        });

        var result = await fixture.SendAsync(factory, new InMemoryUsageLedger(), request);

        Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
        Assert.Contains("compaction_checkpoint_too_large", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(sensitivePrefix, result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("small summary", result.Body, StringComparison.Ordinal);
        Assert.Single(handler.RequestBodies);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    public async Task Command_code_compaction_preserves_upstream_error_without_fabricating_a_summary(
        HttpStatusCode upstreamStatus, bool streaming)
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var handler = new CapturingHandler(
            ["""{"error":{"type":"invalid_request_error","message":"rejected"}}"""],
            [upstreamStatus]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var request = """
            {"model":"commandcode-public","input":[{"type":"compaction_trigger"}],"stream":__STREAM__}
            """.Replace("__STREAM__", streaming.ToString().ToLowerInvariant(), StringComparison.Ordinal);
        var ledger = new InMemoryUsageLedger();
        var result = await fixture.SendAsync(httpClientFactory, ledger, request);

        Assert.Equal((int)upstreamStatus, result.StatusCode);
        Assert.Contains("rejected", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("compaction_summary_unavailable", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("response.completed", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\":\"compaction\"", result.Body, StringComparison.Ordinal);
        Assert.Single(handler.RequestBodies);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal((int)upstreamStatus, usage.FinalStatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_code_deepseek_compaction_retries_one_server_error_then_succeeds(bool streaming)
    {
        await using var fixture = await TestFixture.CreateAsync("deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler(
            [
                "{\"error\":{\"message\":\"temporary failure\"}}",
                """{"id":"resp-summary","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Recovered summary."}]}]}"""
            ],
            [HttpStatusCode.InternalServerError, HttpStatusCode.OK]);
        using var factory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var request = """
            {"model":"commandcode-public","input":[{"type":"compaction_trigger"}],"stream":__STREAM__}
            """.Replace("__STREAM__", streaming.ToString().ToLowerInvariant(), StringComparison.Ordinal);

        var result = await fixture.SendAsync(factory, ledger, request);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Equal(handler.RequestBodies[0], handler.RequestBodies[1]);
        Assert.Contains("compaction", result.Body, StringComparison.Ordinal);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status200OK, usage.FinalStatusCode);
        Assert.Collection(usage.Attempts,
            attempt => { Assert.Equal(500, attempt.StatusCode); Assert.Equal("compaction_server_error_transient", attempt.FailureReason); Assert.False(attempt.IsWinner); },
            attempt => { Assert.Equal(200, attempt.StatusCode); Assert.Null(attempt.FailureReason); Assert.True(attempt.IsWinner); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_code_deepseek_compaction_stops_after_one_server_error_retry(bool streaming)
    {
        await using var fixture = await TestFixture.CreateAsync("deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler(
            [
                "{\"error\":{\"message\":\"first failure\"}}",
                "{\"error\":{\"message\":\"last failure\"}}",
                "{\"id\":\"resp-unexpected\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"must not be sent\"}]}]}"
            ],
            [HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK]);
        using var factory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var request = """
            {"model":"commandcode-public","input":[{"type":"compaction_trigger"}],"stream":__STREAM__}
            """.Replace("__STREAM__", streaming.ToString().ToLowerInvariant(), StringComparison.Ordinal);

        var result = await fixture.SendAsync(factory, ledger, request);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Contains("last failure", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("compaction_summary_unavailable", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("must not be sent", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("response.completed", result.Body, StringComparison.Ordinal);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, usage.FinalStatusCode);
        Assert.Collection(usage.Attempts,
            attempt => { Assert.Equal(502, attempt.StatusCode); Assert.Equal("compaction_server_error_transient", attempt.FailureReason); Assert.False(attempt.IsWinner); },
            attempt => { Assert.Equal(503, attempt.StatusCode); Assert.Null(attempt.FailureReason); Assert.False(attempt.IsWinner); });
    }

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
            Assert.Equal(2, systemMessageCount);
            Assert.DoesNotContain("first round system guidance", handler.RequestBodies[1], StringComparison.Ordinal);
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

    [Fact]
    public async Task Command_code_strips_codex_tool_search_history_and_reasoning_summary_before_upstream()
    {
        await using var fixture = await TestFixture.CreateAsync(
            commandCodeUpstreamModelId: "deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler(
            ["""{"id":"resp-tools","object":"response","status":"completed","output":[]}"""]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), """
            {
              "model":"commandcode-public",
              "reasoning":{"effort":"high","summary":"auto"},
              "input":[
                {"type":"tool_search_call","call_id":"search-1","arguments":{"query":"mcp"}},
                {"type":"tool_search_output","call_id":"search-1","tools":[]},
                {"type":"message","role":"user","content":"continue"}
              ]
            }
            """);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using var upstream = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var root = upstream.RootElement;
        Assert.Equal("high", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(root.GetProperty("reasoning").TryGetProperty("summary", out _));
        Assert.DoesNotContain(root.GetProperty("input").EnumerateArray(),
            static item => item.TryGetProperty("type", out var type) &&
                           type.GetString() is "tool_search_call" or "tool_search_output");
        Assert.Equal("continue", Assert.Single(root.GetProperty("input").EnumerateArray())
            .GetProperty("content").GetString());
    }

    [Fact]
    public async Task Command_code_converts_agent_message_at_input_57_before_upstream()
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var handler = new CapturingHandler(
            [CompletedResponse("resp-commandcode-agent", "[]")]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var input = Enumerable.Range(0, 57)
            .Select(index => JsonSerializer.SerializeToNode(new
            {
                type = "message",
                role = "user",
                content = new[] { new { type = "input_text", text = $"turn-{index}" } }
            }))
            .Append(JsonNode.Parse("""{"type":"agent_message","author":"/root","recipient":"/root/review","content":[{"type":"input_text","text":"Inspect the project."}]}"""))
            .ToArray();

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(),
            JsonSerializer.Serialize(new { model = "commandcode-public", input }));

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using var upstream = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var replayed = upstream.RootElement.GetProperty("input");
        Assert.Equal(58, replayed.GetArrayLength());
        Assert.Equal("message", replayed[57].GetProperty("type").GetString());
        Assert.Equal("user", replayed[57].GetProperty("role").GetString());
        var text = replayed[57].GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("/root", text, StringComparison.Ordinal);
        Assert.Contains("/root/review", text, StringComparison.Ordinal);
        Assert.Contains("Inspect the project.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("agent_message", handler.RequestBodies[0], StringComparison.Ordinal);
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

        public static async Task<TestFixture> CreateAsync(
            string commandCodeUpstreamModelId = "commandcode-upstream")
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
                "commandcode-model", commandCodeProviderId, commandCodeUpstreamModelId, "CommandCode test model", "{}", true, 0,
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

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses;
        private readonly Queue<HttpStatusCode> _statuses;

        public CapturingHandler(IEnumerable<string> responses, IEnumerable<HttpStatusCode>? statuses = null)
        {
            _responses = new Queue<string>(responses);
            _statuses = new Queue<HttpStatusCode>(statuses ?? Enumerable.Repeat(HttpStatusCode.OK, _responses.Count));
        }

        public List<string> RequestBodies { get; } = [];
        public Exception? InitialFailure { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (RequestBodies.Count == 1 && InitialFailure is { } failure) throw failure;
            return new HttpResponseMessage(_statuses.Dequeue())
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json")
            };
        }
    }
}
