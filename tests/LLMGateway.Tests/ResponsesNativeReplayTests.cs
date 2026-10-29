using System.Text.Json;
using LLMGateway.Core;
using Microsoft.Extensions.Logging;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesNativeReplayTests
{
    [Theory]
    [InlineData("""{"type":"shell_call","id":"sh1","call_id":"call1","action":{"commands":["echo test"]},"status":"completed"}""")]
    [InlineData("""{"type":"apply_patch_call","id":"patch1","call_id":"call1","operation":{"type":"delete_file","path":"fixture.txt"},"status":"completed"}""")]
    [InlineData("""{"type":"shell_call_output","call_id":"call1","output":[{"stdout":"fixture","stderr":"","outcome":{"type":"exit","exit_code":0}}]}""")]
    [InlineData("""{"type":"apply_patch_call_output","call_id":"call1","status":"completed","output":"fixture"}""")]
    [InlineData("""{"type":"computer_call","id":"computer1","call_id":"call1","action":{"type":"screenshot"}}""")]
    [InlineData("""{"type":"computer_call_output","call_id":"call1","output":{"type":"computer_screenshot","image_url":"https://example.test/fixture.png"}}""")]
    [InlineData("""{"type":"mcp_list_tools","id":"mcp1","server_label":"fixture","tools":[]}""")]
    [InlineData("""{"type":"mcp_call","id":"mcp1","server_label":"fixture","name":"lookup","arguments":"{}","output":"fixture"}""")]
    [InlineData("""{"type":"mcp_approval_request","id":"approval1","server_label":"fixture","name":"lookup","arguments":"{}"}""")]
    [InlineData("""{"type":"mcp_approval_response","approval_request_id":"approval1","approve":true}""")]
    [InlineData("""{"type":"file_search_call","id":"search1","queries":["fixture"]}""")]
    [InlineData("""{"type":"code_interpreter_call","id":"code1","container_id":"fixture","code":"print(1)"}""")]
    [InlineData("""{"type":"image_generation_call","id":"image1","result":"fixture"}""")]
    public void First_party_full_input_keeps_native_tools_and_rejects_cross_route_replay(string item)
    {
        var store = new ResponsesConversationReplayStore();
        var request = $$"""{"model":"m","input":[{"role":"user","content":"earlier"},{{item}},{"role":"user","content":"continue"}]}""";
        var prepared = store.PreparePortableRequest(request, "codex/model", "key", true, true, allowNativeOnlyItems: true);
        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        Assert.Equal(3, upstream.RootElement.GetProperty("input").GetArrayLength());
        using var itemDocument = JsonDocument.Parse(item);
        Assert.Equal(itemDocument.RootElement.GetProperty("type").GetString(),
            upstream.RootElement.GetProperty("input")[1].GetProperty("type").GetString());
        Assert.False(prepared.IsPortable);
        Assert.True(store.TryStorePortableCompleted(prepared, Response("resp_native"), false, "codex/model", "key", true));
        var next = store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp_native","input":"next"}""",
            "codex/model", "key", true, true, true);
        Assert.False(next.IsPortable);
        Assert.Contains("previous_response_id", next.UpstreamRequestJson);
        Assert.Equal("native_item_not_portable", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp_native","input":"next"}""",
                "another/model", "key", false)).Code);
    }

    [Fact]
    public void Full_first_party_input_keeps_sidecarless_reasoning_and_encrypted_agent_message_on_its_native_route()
    {
        var store = new ResponsesConversationReplayStore();
        const string request = """{"model":"m","input":[{"type":"message","role":"user","content":"before tools"},{"type":"reasoning","id":"reasoning1","encrypted_content":"reasoning-state"},{"type":"function_call","id":"fc1","call_id":"call1","name":"first","arguments":"{}"},{"type":"function_call","id":"fc2","call_id":"call2","name":"second","arguments":"{}"},{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"handoff header"},{"type":"encrypted_content","encrypted_content":"agent-state"}]},{"type":"function_call_output","call_id":"call1","output":"first result"},{"type":"function_call_output","call_id":"call2","output":"second result"}]}""";

        var prepared = Prepare(store, request);

        using (var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson))
        {
            var input = upstream.RootElement.GetProperty("input");
            Assert.Equal(7, input.GetArrayLength());
            Assert.Equal("reasoning-state", input[1].GetProperty("encrypted_content").GetString());
            Assert.Equal("call1", input[2].GetProperty("call_id").GetString());
            Assert.Equal("call2", input[3].GetProperty("call_id").GetString());
            Assert.Equal("agent_message", input[4].GetProperty("type").GetString());
            Assert.Equal("agent-state", input[4].GetProperty("content")[1].GetProperty("encrypted_content").GetString());
            Assert.Equal("call1", input[5].GetProperty("call_id").GetString());
            Assert.Equal("call2", input[6].GetProperty("call_id").GetString());
        }
        Assert.False(prepared.IsPortable);
        Assert.Equal("agent_message", prepared.PortabilityBlocker!.ItemType);
        Assert.DoesNotContain("reasoning-state", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("agent-state", prepared.PortableRequestJson, StringComparison.Ordinal);

        Assert.True(store.TryStorePortableCompleted(prepared, Response("resp-agent-native"), false, "codex/model", "key", true));
        var sameRoute = Prepare(store,
            """{"model":"m","previous_response_id":"resp-agent-native","input":"continue"}""");
        Assert.Contains("previous_response_id", sameRoute.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.False(sameRoute.IsPortable);
        Assert.Equal("opaque_agent_message_not_portable", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp-agent-native","input":"switch"}""",
                "codex/other-model", "key", true, true, true)).Code);
        Assert.Equal("native_item_source_mismatch", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest(request, "codex/other-model", "key", true, true, true)).Code);

        var differentPartition = store.PreparePortableRequest(request, "codex/other-model", "other-key", true, true, true);
        Assert.Contains("agent-state", differentPartition.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Sidecarless_reasoning_requires_every_adjacent_tool_call_to_have_a_complete_round()
    {
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"reasoning1","encrypted_content":"reasoning-state"},{"type":"function_call","call_id":"complete-call","name":"first","arguments":"{}"},{"type":"function_call","call_id":"incomplete-call","name":"second","arguments":"{}"},{"type":"function_call_output","call_id":"complete-call","output":"first result"},{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"encrypted_content","encrypted_content":"agent-state"}]}]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(new(), request));

        Assert.Equal("native_tool_context_unavailable", exception.Code);
    }

    [Fact]
    public void Sidecarless_reasoning_keeps_a_mixed_function_and_custom_tool_round()
    {
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"reasoning1","encrypted_content":"reasoning-state"},{"type":"function_call","call_id":"function-call","name":"first","arguments":"{}"},{"type":"custom_tool_call","call_id":"custom-call","name":"second","input":"{}"},{"type":"function_call_output","call_id":"function-call","output":"first result"},{"type":"custom_tool_call_output","call_id":"custom-call","output":"second result"}]}""";

        var prepared = Prepare(new(), request);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal(5, input.GetArrayLength());
        Assert.Equal("reasoning", input[0].GetProperty("type").GetString());
        Assert.Equal("function_call", input[1].GetProperty("type").GetString());
        Assert.Equal("custom_tool_call", input[2].GetProperty("type").GetString());
        Assert.Equal("function_call_output", input[3].GetProperty("type").GetString());
        Assert.Equal("custom_tool_call_output", input[4].GetProperty("type").GetString());
        Assert.True(prepared.IsPortable);
        Assert.DoesNotContain("reasoning-state", prepared.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Sidecarless_reasoning_rejects_an_adjacent_tool_call_without_a_call_id()
    {
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"reasoning1","encrypted_content":"reasoning-state"},{"type":"function_call","name":"first","arguments":"{}"},{"type":"function_call_output","call_id":"function-call","output":"first result"}]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(new(), request));

        Assert.Equal("native_tool_context_unavailable", exception.Code);
    }

    [Fact]
    public void Sidecarless_reasoning_rejects_a_conflicting_route_for_any_adjacent_tool_call()
    {
        var store = new ResponsesConversationReplayStore();
        var foreign = store.PreparePortableRequest(
            """{"model":"m","input":"foreign tool turn"}""",
            "codex/foreign-model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);
        const string foreignResponse = """{"id":"resp-foreign-tool","object":"response","status":"completed","output":[{"type":"function_call","id":"fc-foreign","call_id":"call2","name":"second","arguments":"{}"}]}""";
        Assert.True(store.TryStorePortableCompleted(foreign, foreignResponse, false, "codex/foreign-model", "key", true));

        const string request = """{"model":"m","input":[{"type":"reasoning","id":"reasoning1","encrypted_content":"reasoning-state"},{"type":"function_call","id":"fc1","call_id":"call1","name":"first","arguments":"{}"},{"type":"function_call","id":"fc2","call_id":"call2","name":"second","arguments":"{}"},{"type":"function_call_output","call_id":"call1","output":"first result"},{"type":"function_call_output","call_id":"call2","output":"second result"},{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"encrypted_content","encrypted_content":"agent-state"}]}]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(store, request));

        Assert.Equal("native_tool_context_unavailable", exception.Code);
    }

    [Fact]
    public void Sidecarless_reasoning_rejects_a_call_id_stored_on_both_routes_without_a_reasoning_sidecar()
    {
        var store = new ResponsesConversationReplayStore();
        var current = Prepare(store, """{"model":"m","input":"current route turn"}""");
        const string currentResponse = """{"id":"resp-current-tool","object":"response","status":"completed","output":[{"type":"function_call","id":"fc-current","call_id":"shared-call","name":"current","arguments":"{}"}]}""";
        Assert.True(store.TryStorePortableCompleted(current, currentResponse, false, "codex/model", "key", true));

        var foreign = store.PreparePortableRequest(
            """{"model":"m","input":"foreign route turn"}""",
            "codex/foreign-model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);
        const string foreignResponse = """{"id":"resp-foreign-shared-tool","object":"response","status":"completed","output":[{"type":"function_call","id":"fc-foreign","call_id":"shared-call","name":"foreign","arguments":"{}"}]}""";
        Assert.True(store.TryStorePortableCompleted(foreign, foreignResponse, false, "codex/foreign-model", "key", true));

        const string request = """{"model":"m","input":[{"type":"reasoning","id":"reasoning1","encrypted_content":"unmatched-reasoning-state"},{"type":"function_call","id":"fc-input","call_id":"shared-call","name":"current","arguments":"{}"},{"type":"function_call_output","call_id":"shared-call","output":"result"}]}""";
        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(store, request));

        Assert.Equal("native_tool_context_unavailable", exception.Code);
    }

    [Fact]
    public void Unknown_input_reports_exact_location_without_echoing_arbitrary_type_text()
    {
        var store = new ResponsesConversationReplayStore();
        var exception = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            """{"model":"m","input":[{"role":"user","content":"keep private"},{"type":"future_native_item"}]}""",
            "codex/model", "key", true, true));
        Assert.Equal("unsupported_conversation_replay", exception.Code);
        Assert.Equal("input[1].type", exception.Parameter);
        Assert.Contains("unrecognized", exception.Message);
        Assert.DoesNotContain("future_native_item", exception.Message);
        Assert.DoesNotContain("keep private", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Completed_native_tool_response_keeps_route_continuation_and_barrier_across_turns(bool streaming)
    {
        var store = new ResponsesConversationReplayStore();
        var prepared = Prepare(store, """{"model":"m","input":"run a command"}""");
        const string nativeOutput = """{"type":"shell_call","id":"sh-output","call_id":"call1","action":{"commands":["echo fixture"]},"status":"completed"}""";
        var response = $$"""{"id":"resp-tool","object":"response","status":"completed","output":[{{nativeOutput}}]}""";
        var payload = streaming
            ? "data: {\"type\":\"response.output_item.done\",\"item\":" + nativeOutput + "}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp-tool\",\"object\":\"response\",\"status\":\"completed\",\"output\":[]}}\n\n"
            : response;
        Assert.True(store.TryStorePortableCompleted(prepared, payload, streaming, "codex/model", "key", true));
        const string continuation = """{"model":"m","previous_response_id":"resp-tool","input":[{"type":"shell_call_output","call_id":"call1","output":[{"stdout":"fixture","stderr":"","outcome":{"type":"exit","exit_code":0}}]}]}""";
        var next = Prepare(store, continuation);
        Assert.False(next.IsPortable);
        Assert.Equal("shell_call", next.PortabilityBlocker!.ItemType);
        Assert.Equal(continuation, next.UpstreamRequestJson);
        Assert.True(store.TryStorePortableCompleted(next, Response("resp-answer"), false, "codex/model", "key", true));
        var third = Prepare(store, """{"model":"m","previous_response_id":"resp-answer","input":"continue"}""");
        Assert.False(third.IsPortable);
        Assert.Contains("run a command", third.PortableRequestJson);
        Assert.Equal("native_item_not_portable", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp-answer","input":"continue"}""",
                "codex/other-model", "key", true, true, true)).Code);
        Assert.Equal("previous_response_unavailable", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest(continuation, "codex/model", "different-key", true, true, true)).Code);
    }

    [Fact]
    public void Loaded_tool_definitions_stay_in_native_input_and_create_an_explicit_portability_barrier()
    {
        var store = new ResponsesConversationReplayStore();
        const string request = """{"model":"m","prompt_cache_key":"stable-key","instructions":"current only","input":[{"type":"tool_search_call","execution":"client","call_id":"search1","arguments":{"query":"fixture"}},{"type":"tool_search_output","execution":"client","call_id":"search1","tools":[{"type":"function","name":"loaded_tool","parameters":{"type":"object"}}]},{"role":"user","content":"use loaded tool"}]}""";
        var prepared = Prepare(store, request);
        Assert.Equal(request, prepared.UpstreamRequestJson);
        Assert.False(prepared.IsPortable);
        Assert.DoesNotContain("loaded_tool", prepared.PortableRequestJson);
        Assert.DoesNotContain("current only", prepared.PortableRequestJson);
        Assert.Contains("stable-key", prepared.PortableRequestJson);
        Assert.True(store.TryStorePortableCompleted(prepared, Response("resp-loaded"), false, "codex/model", "key", true));
        Assert.Equal("native_item_not_portable", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp-loaded","input":"switch"}""",
                "vendor/model", "key", false)).Code);
        Assert.Equal("native_item_source_mismatch", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest(request, "codex/other-model", "key", true, true, true)).Code);
    }

    [Theory]
    [InlineData("""{"type":"shell_call","call_id":"call1","action":{}}""")]
    [InlineData("""{"type":"apply_patch_call","call_id":"call1","operation":{"type":"update_file","path":"fixture"}}""")]
    [InlineData("""{"type":"tool_search_output","tools":"invalid"}""")]
    [InlineData("""{"type":"shell_call","call_id":"call1","action":{"commands":["echo test"]},"encrypted_content":"opaque"}""")]
    public void Malformed_native_items_fail_with_location(string item)
    {
        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(new(), $$"""{"model":"m","input":[{{item}}]}"""));
        Assert.Equal("invalid_native_input_item", exception.Code);
        Assert.Equal("input[0]", exception.Parameter);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"private-type\\nAuthorization:secret\"")]
    public void Non_object_items_are_diagnosed_without_a_server_exception(string item)
    {
        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(new(), $$"""{"model":"m","input":[{{item}}]}"""));
        Assert.Equal("input[0].type", exception.Parameter);
        Assert.DoesNotContain("secret", exception.Message);
    }

    [Fact]
    public void Unknown_type_cannot_inject_body_text_into_diagnostics()
    {
        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(new(), """{"model":"m","input":[{"type":"private\nAuthorization:secret"}]}"""));
        Assert.Contains("unrecognized", exception.Message);
        Assert.DoesNotContain("secret", exception.Message);
    }

    [Fact]
    public void Native_tool_round_does_not_silently_drop_unknown_reasoning_after_restart()
    {
        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(new(),
            """{"model":"m","input":[{"type":"reasoning","id":"rs1","encrypted_content":"unverified"},{"type":"shell_call","call_id":"c1","action":{"commands":["echo fixture"]}}]}"""));
        Assert.Equal("native_tool_context_unavailable", exception.Code);
    }

    [Fact]
    public void Failed_response_does_not_create_a_native_continuation_snapshot()
    {
        var store = new ResponsesConversationReplayStore();
        var prepared = Prepare(store, """{"model":"m","input":"fixture"}""");
        Assert.False(store.TryStorePortableCompleted(prepared,
            """{"id":"resp-failed","object":"response","status":"failed","output":[]}""", false, "codex/model", "key", true));
        Assert.Equal("previous_response_unavailable", Assert.Throws<ProtocolAdapterException>(() =>
            Prepare(store, """{"model":"m","previous_response_id":"resp-failed","input":"continue"}""")).Code);
    }

    [Fact]
    public void Diagnostic_index_points_to_original_input_before_reasoning_is_removed()
    {
        var exception = Assert.Throws<ProtocolAdapterException>(() => Prepare(new(),
            """{"model":"m","input":[{"type":"reasoning","encrypted_content":"private opaque"},{"role":"user","content":"private body"},{"type":"future_native_item"}]}"""));
        Assert.Equal("input[2].type", exception.Parameter);
        Assert.DoesNotContain("private", exception.Message);
    }

    [Fact]
    public void Native_barrier_expires_with_its_snapshot_and_gateway_compaction_can_replace_it()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new ResponsesConversationReplayStore(8, 32768, 16384, 8, TimeSpan.FromMinutes(1), () => now);
        var prepared = Prepare(store, """{"model":"m","input":[{"type":"apply_patch_call_output","call_id":"patch1","status":"completed","output":"fixture"}]}""");
        Assert.True(store.TryStorePortableCompleted(prepared, Response("resp-native"), false, "codex/model", "key", true));
        var continuation = Prepare(store, """{"model":"m","previous_response_id":"resp-native","input":"summarize"}""");
        var envelope = CodexCompactionText.Encode("Summary of the completed fixture patch.");
        var compacted = $$$"""{"id":"resp-compact","object":"response","status":"completed","output":[{"type":"compaction","encrypted_content":"{{{envelope}}}"}]}""";
        Assert.True(store.TryStorePortableCompleted(continuation, compacted, false, "codex/model", "key", true));
        var switched = store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp-compact","input":"continue"}""", "vendor/model", "key", false);
        Assert.True(switched.IsPortable);
        Assert.Contains("Summary of the completed fixture patch.", switched.UpstreamRequestJson);
        now += TimeSpan.FromMinutes(2);
        Assert.Equal("previous_response_unavailable", Assert.Throws<ProtocolAdapterException>(() =>
            Prepare(store, """{"model":"m","previous_response_id":"resp-native","input":"continue"}""")).Code);
    }

    [Fact]
    public void Rejection_log_contains_only_bounded_request_structure()
    {
        var logger = new CapturingLogger();
        ResponsesReplayDiagnostics.LogRejected(logger,
            """{"model":"m","previous_response_id":"private-id","input":[{"type":"reasoning","encrypted_content":"private opaque"},{"role":"user","content":"private body"},{"type":"private\nAuthorization:secret"}]}""",
            new ProtocolAdapterException("unsupported_conversation_replay", "omitted", "input[2].type"), "request-fixture", true, true, "hashed-route");
        Assert.Contains("input_types=reasoning,message,unrecognized", logger.Text);
        Assert.Contains("parameter=input[2].type", logger.Text);
        Assert.DoesNotContain("private", logger.Text);
        Assert.DoesNotContain("secret", logger.Text);
    }

    [Fact]
    public void Rejection_log_fails_open_on_unparseable_input()
    {
        var logger = new CapturingLogger();
        ResponsesReplayDiagnostics.LogRejected(logger,
            "not-json private-body", new ProtocolAdapterException("invalid_protocol_payload", "omitted", "input"),
            "request-fixture", true, true, "hashed-route");
        Assert.Contains("code=invalid_protocol_payload", logger.Text);
        Assert.Contains("diagnostics=unavailable", logger.Text);
        Assert.DoesNotContain("private-body", logger.Text);
    }

    [Theory]
    [InlineData("""{"model":"m","input":[{"type":"agent_message","author":"a","recipient":"b","content":[{"type":"input_text","text":"header"},{"type":"encrypted_content","encrypted_content":"opaque"}]}]}""", true)]
    [InlineData("""{"model":"m","input":[{"type":"agent_message","author":"a","recipient":"b","content":[{"type":"input_text","text":"plain"}]}]}""", false)]
    [InlineData("""{"model":"m","input":"text"}""", false)]
    public void Encrypted_agent_message_detection_matches_only_native_opaque_items(string json, bool expected)
        => Assert.Equal(expected, ResponsesRaceRelayPolicy.ContainsEncryptedAgentMessage(json));

    [Fact]
    public async Task Diagnostic_replay_capture_keeps_structured_parameter_and_safe_item_type()
    {
        var (_, store, session, _) = DiagnosticResponseTests.Fixture("/v1/responses", 409, "application/json");
        var exception = new ProtocolAdapterException("unsupported_conversation_replay", "omitted", "input.tools", "other");
        session.CaptureReplayRejected("""{"model":"m","input":[{"type":"agent_message","author":"a","recipient":"b","content":[{"type":"input_text","text":"private"}]}]}""", exception);
        await session.SaveAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal(409, record.StatusCode);
        Assert.Equal("input.tools", record.Configuration["replay.reject.parameter"]);
        Assert.Equal("other", record.Configuration["replay.reject.input_type"]);
        Assert.Equal("False", record.Configuration["replay.reject.upstream_sent"]);
        Assert.Equal("1", record.Configuration["replay.agent_message.count"]);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(record));
    }

    [Fact]
    public async Task Diagnostic_replay_capture_does_not_guess_item_type_from_replay_index()
    {
        var (_, store, session, _) = DiagnosticResponseTests.Fixture("/v1/responses", 409, "application/json");
        var exception = new ProtocolAdapterException("unsupported_conversation_replay", "omitted", "input[2].type");
        session.CaptureReplayRejected(
            """{"model":"m","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"private"}]},{"type":"reasoning","summary":[]},{"type":"agent_message","author":"a","recipient":"b","content":[{"type":"input_text","text":"private"}]}]}""",
            exception);
        await session.SaveAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal("input[2].type", record.Configuration["replay.reject.parameter"]);
        Assert.Equal("not_available", record.Configuration["replay.reject.input_type"]);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(record));
    }

    [Fact]
    public void Protocol_adapter_status_is_shared_for_malformed_and_nonportable_errors()
    {
        Assert.Equal(400, LLMGateway.Server.Diagnostics.DiagnosticSession.ProtocolAdapterStatus(
            new ProtocolAdapterException("invalid_protocol_parameter", "omitted", "input.tools")));
        Assert.Equal(400, LLMGateway.Server.Diagnostics.DiagnosticSession.ProtocolAdapterStatus(
            new ProtocolAdapterException("invalid_native_input_item", "omitted", "input[0]")));
        Assert.Equal(400, LLMGateway.Server.Diagnostics.DiagnosticSession.ProtocolAdapterStatus(
            new ProtocolAdapterException("invalid_compaction_envelope", "omitted", "input")));
        Assert.Equal(409, LLMGateway.Server.Diagnostics.DiagnosticSession.ProtocolAdapterStatus(
            new ProtocolAdapterException("opaque_agent_message_not_portable", "omitted", "input[0].type")));
    }

    [Fact]
    public void First_party_portable_fallback_still_captures_new_native_output()
    {
        var store = new ResponsesConversationReplayStore();
        Assert.True(store.TryStorePortableCompleted("""{"model":"m","input":"earlier vendor turn"}""", Response("vendor-response"), false, "vendor/model", "key"));
        var prepared = Prepare(store, """{"model":"m","previous_response_id":"vendor-response","input":"continue with first party"}""");
        Assert.DoesNotContain("previous_response_id", prepared.UpstreamRequestJson);
        const string nativeResponse = """{"id":"native-response","object":"response","status":"completed","output":[{"type":"apply_patch_call","id":"patch1","call_id":"patch-call","operation":{"type":"delete_file","path":"fixture"}}]}""";
        Assert.True(store.TryStorePortableCompleted(prepared, nativeResponse, false, "codex/model", "key", true));
        var next = Prepare(store, """{"model":"m","previous_response_id":"native-response","input":"continue"}""");
        Assert.False(next.IsPortable);
        Assert.Contains("earlier vendor turn", next.PortableRequestJson);
    }

    [Fact]
    public void Stored_native_identity_cannot_be_injected_into_another_native_response_chain()
    {
        var store = new ResponsesConversationReplayStore();
        const string nativeInput = """{"model":"m","input":[{"type":"shell_call","id":"shell1","call_id":"shell-call","action":{"commands":["echo fixture"]}}]}""";
        var foreign = store.PreparePortableRequest(nativeInput, "codex/foreign-model", "key", true, true, true);
        Assert.True(store.TryStorePortableCompleted(foreign, Response("foreign"), false, "codex/foreign-model", "key", true));
        Assert.True(store.TryStorePortableCompleted(Prepare(store, """{"model":"m","input":"safe source turn"}"""), Response("source"), false, "codex/model", "key", true));
        const string injected = """{"model":"m","previous_response_id":"source","input":[{"type":"shell_call_output","call_id":"shell-call","output":[{"stdout":"fixture","stderr":"","outcome":{"type":"exit","exit_code":0}}]}]}""";
        Assert.Equal("native_item_source_mismatch", Assert.Throws<ProtocolAdapterException>(() => Prepare(store, injected)).Code);
    }

    [Fact]
    public void Tool_search_result_identity_matches_the_original_call_even_with_different_type_case()
    {
        var store = new ResponsesConversationReplayStore();
        var first = Prepare(store, """{"model":"m","input":"find tools"}""");
        const string response = """{"id":"search-response","object":"response","status":"completed","output":[{"type":"tool_search_call","call_id":"search1","execution":"client","arguments":{"query":"fixture"}}]}""";
        Assert.True(store.TryStorePortableCompleted(first, response, false, "codex/model", "key", true));
        const string foreignInput = """{"model":"m","input":[{"type":"TOOL_SEARCH_OUTPUT","call_id":"search1","tools":[{"type":"function","name":"loaded","parameters":{"type":"object"}}]}]}""";
        Assert.Equal("native_item_source_mismatch", Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest(foreignInput, "codex/foreign-model", "key", true, true, true)).Code);
    }

    private sealed class CapturingLogger : ILogger
    {
        public string Text { get; private set; } = "";
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Text = formatter(state, exception);
    }

    private static PreparedResponsesContext Prepare(ResponsesConversationReplayStore store, string json)
        => store.PreparePortableRequest(json, "codex/model", "key", true, true, true);

    private static string Response(string id) => $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]}""";
}
