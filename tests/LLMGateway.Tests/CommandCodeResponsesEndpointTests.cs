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
        Assert.StartsWith("lgw1:", compactionItem.GetProperty("encrypted_content").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(45, false, false)]
    [InlineData(45, false, true)]
    [InlineData(45, true, false)]
    [InlineData(45, true, true)]
    [InlineData(46, false, false)]
    [InlineData(46, false, true)]
    [InlineData(46, true, false)]
    [InlineData(46, true, true)]
    public async Task Command_code_compaction_converts_agent_messages_at_late_input_indexes(
        int agentMessageIndex,
        bool portableContext,
        bool streaming)
    {
        await using var fixture = await TestFixture.CreateAsync(portableContextEnabled: portableContext);
        using var handler = new CapturingHandler(
        [
            """{"id":"resp-agent-summary","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Compacted agent task summary."}]}]}"""
        ]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var input = Enumerable.Range(0, agentMessageIndex)
            .Select(index => $$"""{"type":"message","role":"user","content":[{"type":"input_text","text":"history-{{index:D2}}"}]}""")
            .ToList();
        input.Add("""{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Message Type: MESSAGE\nSender: agent:planner\nPayload:\nInspect the repository."}]}""");
        input.Add("""{"type":"compaction_trigger"}""");
        using var agentInput = JsonDocument.Parse(input[agentMessageIndex]);
        Assert.Equal("agent_message", agentInput.RootElement.GetProperty("type").GetString());

        var requestJson = $$$"""
            {
              "model":"commandcode-public",
              "input":[{{{string.Join(",", input)}}}],
              "tools":[{"type":"function","name":"exec_command","parameters":{"type":"object"}}],
              "tool_choice":"auto",
              "stream":{{{streaming.ToString().ToLowerInvariant()}}},
              "client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"compaction\"}"}
            }
            """;

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), requestJson);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using (var upstream = JsonDocument.Parse(Assert.Single(handler.RequestBodies)))
        {
            var upstreamRequest = upstream.RootElement;
            Assert.False(upstreamRequest.GetProperty("stream").GetBoolean());
            Assert.False(upstreamRequest.TryGetProperty("tools", out _));
            Assert.False(upstreamRequest.TryGetProperty("tool_choice", out _));
            Assert.False(upstreamRequest.TryGetProperty("client_metadata", out _));
            var sentInput = upstreamRequest.GetProperty("input").EnumerateArray().ToArray();
            Assert.Equal(agentMessageIndex + 2, sentInput.Length); // History, converted agent message, compaction prompt.
            for (var index = 0; index < agentMessageIndex; index++)
            {
                Assert.Equal($"history-{index:D2}", sentInput[index].GetProperty("content")[0].GetProperty("text").GetString());
            }

            var converted = sentInput[agentMessageIndex];
            Assert.Equal("message", converted.GetProperty("type").GetString());
            Assert.Equal("user", converted.GetProperty("role").GetString());
            var convertedText = converted.GetProperty("content")[0].GetProperty("text").GetString();
            Assert.Contains("agent:planner", convertedText, StringComparison.Ordinal);
            Assert.Contains("agent:executor", convertedText, StringComparison.Ordinal);
            Assert.Contains("Inspect the repository.", convertedText, StringComparison.Ordinal);
            Assert.DoesNotContain("agent_message", upstreamRequest.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("compaction_trigger", upstreamRequest.GetRawText(), StringComparison.Ordinal);
            Assert.Contains("Compaction", sentInput[^1].GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        JsonElement output;
        if (streaming)
        {
            var completedData = Assert.Single(result.Body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries),
                static block => block.Contains("event: response.completed", StringComparison.Ordinal));
            var dataLine = completedData.Split('\n').Single(static line => line.StartsWith("data:", StringComparison.Ordinal));
            using var completed = JsonDocument.Parse(dataLine["data:".Length..].Trim());
            output = completed.RootElement.GetProperty("response").GetProperty("output").Clone();
        }
        else
        {
            using var completed = JsonDocument.Parse(result.Body);
            Assert.Equal("completed", completed.RootElement.GetProperty("status").GetString());
            output = completed.RootElement.GetProperty("output").Clone();
        }

        var compactionItem = Assert.Single(output.EnumerateArray());
        Assert.Equal("compaction", compactionItem.GetProperty("type").GetString());
        Assert.StartsWith("lgw1:", compactionItem.GetProperty("encrypted_content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Command_code_agent_message_before_final_function_output_still_requests_continuation()
    {
        await using var fixture = await TestFixture.CreateAsync(
            commandCodeUpstreamModelId: "deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler(
        [
            """{"id":"resp-agent-tool-result","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Continuing after the tool result."}]}]}"""
        ]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), """
            {
              "model":"commandcode-public",
              "input":[
                {"type":"message","role":"user","content":[{"type":"input_text","text":"run a tool"}]},
                {"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Inspect the output."}]},
                {"type":"function_call_output","call_id":"call-1","output":"command result"}
              ]
            }
            """);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using (var upstream = JsonDocument.Parse(Assert.Single(handler.RequestBodies)))
        {
            var input = upstream.RootElement.GetProperty("input").EnumerateArray().ToArray();
            Assert.Equal("run a tool", input[0].GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal("message", input[1].GetProperty("type").GetString());
            Assert.Contains("agent:planner", input[1].GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.Contains("agent:executor", input[1].GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.Equal("function_call_output", input[^1].GetProperty("type").GetString());
            Assert.DoesNotContain("agent_message", upstream.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        using var response = JsonDocument.Parse(result.Body);
        Assert.False(response.RootElement.GetProperty("end_turn").GetBoolean());
    }

    [Fact]
    public async Task Command_code_compaction_upstream_error_does_not_become_a_successful_compaction()
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var handler = new CapturingHandler(
            ["""{"error":{"type":"invalid_request_error","message":"rejected"}}"""],
            [HttpStatusCode.BadRequest]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), """
            {"model":"commandcode-public","input":[{"type":"compaction_trigger"}],"stream":true}
            """);

        Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
        Assert.Contains("compaction_summary_unavailable", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("response.completed", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\":\"compaction\"", result.Body, StringComparison.Ordinal);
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
    public async Task Command_code_streaming_tool_result_forces_one_bounded_continuation()
    {
        const string completed = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","sequence_number":1,"delta":"I will continue with the next step."}

            event: response.completed
            data: {"type":"response.completed","sequence_number":2,"response":{"id":"resp-commandcode-tool-result","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"I will continue with the next step."}]}],"usage":{"input_tokens":12,"output_tokens":7,"total_tokens":19}}}

            """;
        await using var fixture = await TestFixture.CreateAsync(
            commandCodeUpstreamModelId: "deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler([completed], mediaType: "text/event-stream");
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();

        var result = await fixture.SendAsync(httpClientFactory, ledger, """
            {
              "model":"commandcode-public",
              "stream":true,
              "input":[
                {"type":"function_call","call_id":"call-1","name":"exec_command","arguments":"{}"},
                {"type":"function_call_output","call_id":"call-1","output":"command result"}
              ]
            }
            """);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        Assert.Contains("I will continue with the next step.", result.Body, StringComparison.Ordinal);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(result.Body));
        var events = new List<ServerSentEvent>();
        await foreach (var item in ServerSentEvents.ReadAsync(stream))
        {
            events.Add(item);
        }

        var delta = Assert.Single(events, static item => item.Event == "response.output_text.delta");
        Assert.DoesNotContain("end_turn", delta.Data, StringComparison.Ordinal);
        var terminalEvent = Assert.Single(events, static item => item.Event == "response.completed");
        using var terminal = JsonDocument.Parse(terminalEvent.Data);
        var response = terminal.RootElement.GetProperty("response");
        Assert.False(response.GetProperty("end_turn").GetBoolean());
        Assert.Equal(19, response.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        Assert.Single(handler.RequestBodies);
        Assert.Equal(StatusCodes.Status200OK, Assert.Single(await ledger.GetRecentAsync()).FinalStatusCode);
    }

    [Fact]
    public async Task Command_code_streaming_request_without_final_tool_output_keeps_upstream_completion()
    {
        const string completed = """
            event: response.completed
            data: {"type":"response.completed","sequence_number":1,"response":{"id":"resp-commandcode-final","object":"response","status":"completed","output":[]}}

            """;
        await using var fixture = await TestFixture.CreateAsync(
            commandCodeUpstreamModelId: "deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler([completed], mediaType: "text/event-stream");
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), """
            {
              "model":"commandcode-public",
              "stream":true,
              "input":[
                {"type":"function_call","call_id":"call-1","name":"exec_command","arguments":"{}"},
                {"type":"function_call_output","call_id":"call-1","output":"command result"},
                {"type":"message","role":"user","content":"Now answer without another tool."}
              ]
            }
            """);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using var terminal = JsonDocument.Parse(CompletedEventData(result.Body));
        Assert.False(terminal.RootElement.GetProperty("response").TryGetProperty("end_turn", out _));
    }

    [Fact]
    public async Task Command_code_streaming_tool_result_for_lookalike_model_keeps_upstream_completion()
    {
        const string completed = """
            event: response.completed
            data: {"type":"response.completed","sequence_number":1,"response":{"id":"resp-commandcode-lookalike","object":"response","status":"completed","output":[]}}

            """;
        await using var fixture = await TestFixture.CreateAsync(
            commandCodeUpstreamModelId: "another/deepseek-v4.1-flash");
        using var handler = new CapturingHandler([completed], mediaType: "text/event-stream");
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), """
            {
              "model":"commandcode-public",
              "stream":true,
              "input":[{"type":"function_call_output","call_id":"call-1","output":"command result"}]
            }
            """);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using var terminal = JsonDocument.Parse(CompletedEventData(result.Body));
        Assert.False(terminal.RootElement.GetProperty("response").TryGetProperty("end_turn", out _));
    }

    [Fact]
    public async Task Command_code_streaming_tool_result_survives_instruction_normalization()
    {
        const string completed = """
            event: response.completed
            data: {"type":"response.completed","sequence_number":1,"response":{"id":"resp-commandcode-normalized","object":"response","status":"completed","output":[]}}

            """;
        await using var fixture = await TestFixture.CreateAsync(
            commandCodeUpstreamModelId: "deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler([completed], mediaType: "text/event-stream");
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), """
            {
              "model":"commandcode-public",
              "stream":true,
              "input":[
                {"type":"function_call","call_id":"call-1","name":"exec_command","arguments":"{}"},
                {"type":"function_call_output","call_id":"call-1","output":"command result"},
                {"type":"message","role":"developer","content":"Continue the task."}
              ]
            }
            """);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using (var upstream = JsonDocument.Parse(Assert.Single(handler.RequestBodies)))
        {
            var last = upstream.RootElement.GetProperty("input").EnumerateArray().Last();
            Assert.Equal("function_call_output", last.GetProperty("type").GetString());
        }

        using var terminal = JsonDocument.Parse(CompletedEventData(result.Body));
        Assert.False(terminal.RootElement.GetProperty("response").GetProperty("end_turn").GetBoolean());
    }

    [Fact]
    public async Task Command_code_non_streaming_tool_result_forces_one_bounded_continuation()
    {
        const string completed = """
            {"id":"resp-commandcode-nonstreaming","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"I will continue."}]}],"usage":{"input_tokens":9,"output_tokens":3,"total_tokens":12}}
            """;
        await using var fixture = await TestFixture.CreateAsync(
            commandCodeUpstreamModelId: "deepseek/deepseek-v4.1-flash");
        using var handler = new CapturingHandler([completed]);
        using var httpClientFactory = new FakeHttpClientFactory(handler);

        var result = await fixture.SendAsync(httpClientFactory, new InMemoryUsageLedger(), """
            {
              "model":"commandcode-public",
              "stream":false,
              "input":[{"type":"function_call_output","call_id":"call-1","output":"command result"}]
            }
            """);

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        using var terminal = JsonDocument.Parse(result.Body);
        Assert.False(terminal.RootElement.GetProperty("end_turn").GetBoolean());
        Assert.Equal(12, terminal.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    private static string CompletedResponse(string id, string output)
        => $$"""{"id":"{{id}}","object":"response","status":"completed","error":null,"output":{{output}}}""";

    private static string CompletedEventData(string body)
        => Assert.Single(body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries),
                static block => block.Contains("event: response.completed", StringComparison.Ordinal))
            .Split('\n').Single(static line => line.StartsWith("data:", StringComparison.Ordinal))["data:".Length..].Trim();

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
            string commandCodeUpstreamModelId = "commandcode-upstream",
            bool portableContextEnabled = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "llmgateway-commandcode-responses-" + Guid.NewGuid().ToString("N"));
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.SetAppSettingAsync(
                GatewayRuntimeConfiguration.PortableContextSettingKey,
                portableContextEnabled ? "true" : "false");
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
        private readonly string _mediaType;

        public CapturingHandler(
            IEnumerable<string> responses,
            IEnumerable<HttpStatusCode>? statuses = null,
            string mediaType = "application/json")
        {
            _responses = new Queue<string>(responses);
            _statuses = new Queue<HttpStatusCode>(statuses ?? Enumerable.Repeat(HttpStatusCode.OK, _responses.Count));
            _mediaType = mediaType;
        }

        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(_statuses.Dequeue())
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, _mediaType)
            };
        }
    }
}
