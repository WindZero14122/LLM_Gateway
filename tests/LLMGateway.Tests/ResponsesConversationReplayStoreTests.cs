using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesConversationReplayStoreTests
{
    [Theory]
    [InlineData("""{"model":"fixture","input":"hello","stream":true}""", true)]
    [InlineData("""{"model":"fixture","input":"hello","previous_response_id":"resp_1"}""", false)]
    [InlineData("""{"model":"fixture","input":"hello","input":"duplicate"}""", false)]
    [InlineData("""{"model":"fixture","input":[{"type":"reasoning","encrypted_content":"opaque"}]}""", false)]
    public void Standalone_text_shortcut_excludes_history_and_ambiguous_requests(string request, bool expected)
    {
        using var document = JsonDocument.Parse(request);
        Assert.Equal(expected, ResponsesConversationReplayStore.IsStandaloneTextInput(document.RootElement));
        if (expected)
        {
            Assert.Equal(request, CreateStore().PrepareRequest(request, "fixture", statelessUpstream: true));
        }
    }

    [Fact]
    public void Serialized_entry_size_counter_matches_legacy_unicode_and_escaping()
    {
        var payload = new
        {
            SemanticItems = new object[]
            {
                new { type = "message", text = "你好 😀 \u0000 & < \"quoted\"" },
                new { type = "function_call", arguments = "{\\\"path\\\":\\\"a\\nb\\\"}" }
            },
            NativeReasoning = new[]
            {
                new { CallIds = new[] { "call-1" }, Item = JsonNode.Parse("""{"type":"reasoning","encrypted_content":" opaque 😀 "}""") }
            },
            OutputToolCalls = new[] { new { CallId = "call-1", RouteKey = "route/α" } },
            PortabilityBlocker = (string?)null,
            NativeItemIdentities = new[] { new { RouteKey = "route/α", Hash = "hash-1" } }
        };
        var legacyJson = JsonSerializer.Serialize(payload);

        Assert.Equal(
            Encoding.UTF8.GetByteCount(legacyJson),
            ResponsesConversationReplayStore.CountSerializedEntryBytes(payload));
    }

    [Fact]
    public void Usage_snapshot_reports_entry_count_and_serialized_budget()
    {
        var store = CreateStore();
        var initial = store.GetUsageSnapshot();
        Assert.Equal((0, 0L), initial);

        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"hello"}""",
            Response("resp_usage", "answer"),
            streaming: false,
            "provider/model"));

        var usage = store.GetUsageSnapshot();
        Assert.Equal(1, usage.EntryCount);
        Assert.True(usage.SerializedBytes > 0);
    }

    [Fact]
    public void Compressed_replay_keeps_the_uncompressed_limit_and_caller_partition()
    {
        const string request = """{"model":"m","input":"hello"}""";
        const string next = """{"model":"m","previous_response_id":"resp_zip","input":"next"}""";
        var response = Response("resp_zip", new string('a', 65536));
        var store = CreateStore();
        Assert.True(store.TryStoreCompleted(request, response, false, "route", "first"));
        var bytes = checked((int)store.GetUsageSnapshot().SerializedBytes);
        Assert.True(bytes > 65536);
        Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(next, "route", true, "second"));
        var smaller = new ResponsesConversationReplayStore(16, 1024 * 1024, bytes - 1, 16,
            TimeSpan.FromHours(1), () => DateTimeOffset.UtcNow);
        Assert.False(smaller.TryStoreCompleted(request, response, false, "route", "first"));
        Assert.Equal((0, 0L), smaller.GetUsageSnapshot());
    }

    [Fact]
    public void Large_semantic_replay_items_round_trip_from_compact_storage()
    {
        var store = CreateStore();
        var largeAnswer = new string('x', 64 * 1024);
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"hello"}""",
            Response("resp_compact", largeAnswer),
            streaming: false,
            "provider/model"));

        var continuation = store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_compact","input":"next"}""",
            "other/model",
            statelessUpstream: true);

        Assert.Contains(largeAnswer, continuation);
        Assert.Contains("\"input\":[", continuation);
    }

    [Fact]
    public void Native_responses_continuation_resolves_the_original_provider_credential()
    {
        var store = CreateStore();
        const string response = """{"id":"resp-key-bound","object":"response","status":"completed","output":[{"type":"message","id":"msg-key-bound","role":"assistant","content":[{"type":"output_text","text":"hello"}]}]}""";
        Assert.True(store.TryStoreCompleted("""{"model":"m","input":"hello"}""", response, false,
            "route-with-key-a", "caller", providerId: "provider-a", providerCredentialId: "key-a"));

        const string continuation = """{"model":"m","previous_response_id":"resp-key-bound","input":"again"}""";
        Assert.Equal("key-a", store.GetRequiredProviderCredentialId(continuation, "caller", "provider-a"));
        Assert.Null(store.GetRequiredProviderCredentialId(continuation, "caller", "provider-b"));
    }

    [Fact]
    public void Native_responses_continuation_uses_route_identity_of_the_credential_that_succeeded()
    {
        var store = CreateStore();
        const string response = """{"id":"resp-failover-key","object":"response","status":"completed","output":[{"type":"message","id":"msg-key","role":"assistant","content":[{"type":"output_text","text":"prior answer"}]}]}""";
        Assert.True(store.TryStoreCompleted("""{"model":"m","input":"hello"}""", response, false,
            "route-with-key-b", "caller", providerId: "provider-a", providerCredentialId: "key-b"));

        const string continuation = """{"model":"m","previous_response_id":"resp-failover-key","input":"again"}""";
        Assert.Equal("key-b", store.GetRequiredProviderCredentialId(continuation, "caller", "provider-a"));
        var prepared = store.PreparePortableRequest(continuation, "route-with-key-b", "caller", true, true, true);
        Assert.Equal("resp-failover-key", JsonNode.Parse(prepared.UpstreamRequestJson)!["previous_response_id"]!.GetValue<string>());
        var otherRoute = store.PreparePortableRequest(continuation, "route-with-key-a", "caller", true, true, true);
        Assert.Null(JsonNode.Parse(otherRoute.UpstreamRequestJson)!["previous_response_id"]);
        Assert.Contains("prior answer", otherRoute.UpstreamRequestJson);
    }

    [Fact]
    public void Native_responses_continuation_fails_closed_when_credential_provenance_is_missing()
    {
        var store = CreateStore();
        const string response = """{"id":"resp-missing-key","object":"response","status":"completed","output":[{"type":"message","id":"msg-missing-key","role":"assistant","content":[{"type":"output_text","text":"hello"}]}]}""";
        Assert.True(store.TryStoreCompleted("""{"model":"m","input":"hello"}""", response, false,
            "route-legacy", "caller", providerId: "provider-a"));

        const string continuation = """{"model":"m","previous_response_id":"resp-missing-key","input":"again"}""";
        Assert.Null(store.GetRequiredProviderCredentialId(continuation, "caller", "provider-a"));
        var error = Assert.Throws<ProtocolAdapterException>(() =>
            store.GetRequiredProviderCredentialId(continuation, "caller", "provider-a", requiresCredentialProvenance: true));
        Assert.Equal("native_credential_unavailable", error.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflicting_output_sources_are_rejected_before_native_fast_paths(bool reasoning)
    {
        var store = CreateStore();
        const string response = """{"object":"response","id":"source-a","status":"completed","output":[{"type":"function_call","call_id":"collision","name":"lookup","arguments":"{}"}]}""";
        Assert.True(store.TryStorePortableCompleted("{\"input\":[]}", response, false, "a", "key", true));
        Assert.True(store.TryStorePortableCompleted("{\"input\":[]}", response.Replace("source-a", "source-b"), false, "b", "key", true));
        var input = new JsonArray();
        if (reasoning) input.Add(new JsonObject { ["type"] = "reasoning", ["encrypted_content"] = "fixture-secret" });
        input.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = "collision", ["name"] = "lookup", ["arguments"] = "{}" });
        input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = "collision", ["output"] = "done" });
        var (_, diagnosticStore, session, _) = DiagnosticResponseTests.Fixture("/v1/responses", 409, "application/json");
        var previous = LLMGateway.Core.Diagnostics.DiagnosticExecution.Current;
        try
        {
            LLMGateway.Core.Diagnostics.DiagnosticExecution.Current = session;
            var request = new JsonObject { ["input"] = input }.ToJsonString();
            var exception = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(request, "a", "key", true, true, true));
            Assert.Equal("native_tool_context_unavailable", exception.Code);
            session.CaptureReplayRejected(request, exception);
            await session.SaveAsync();
            var record = Assert.Single(diagnosticStore.Records);
            Assert.Equal("tool_source_conflict", record.Configuration["replay.reject.reason"]);
            Assert.Equal("Conflict", record.Configuration["replay.reject.tool_source"]);
            Assert.DoesNotContain("fixture-secret", JsonSerializer.Serialize(record));
            Assert.DoesNotContain("collision", JsonSerializer.Serialize(record));
        }
        finally { LLMGateway.Core.Diagnostics.DiagnosticExecution.Current = previous; }
    }

    [Fact]
    public void Long_mixed_foreign_history_preserves_twenty_eight_complete_tool_rounds()
    {
        var store = new ResponsesConversationReplayStore();
        var input = new JsonArray();
        for (var i = 0; i < 21; i++) input.Add(new JsonObject { ["role"] = "user", ["content"] = "fixture" });
        for (var i = 0; i < 28; i++)
        {
            var reasoning = new JsonObject { ["type"] = "reasoning", ["id"] = $"r{i}", ["encrypted_content"] = $"foreign-secret-{i}" };
            var call = new JsonObject { ["type"] = i < 26 ? "custom_tool_call" : "function_call", ["call_id"] = $"c{i}", ["name"] = "lookup", [i < 26 ? "input" : "arguments"] = "{}" };
            var response = new JsonObject { ["object"] = "response", ["id"] = $"source-{i}", ["status"] = "completed", ["output"] = new JsonArray(reasoning.DeepClone(), call.DeepClone()) };
            Assert.True(store.TryStorePortableCompleted("{\"input\":[]}", response.ToJsonString(), false, "foreign", "key", true));
            input.Add(reasoning); input.Add(call);
            input.Add(new JsonObject { ["type"] = i < 26 ? "custom_tool_call_output" : "function_call_output", ["call_id"] = $"c{i}", ["output"] = "done" });
        }
        for (var i = 0; i < 2; i++) input.Add(new JsonObject { ["type"] = "agent_message", ["author"] = "/root", ["recipient"] = "/root/child", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "fixture" }) });
        input.Add(new JsonObject { ["type"] = "additional_tools", ["tools"] = new JsonArray() });
        input.Add(new JsonObject { ["type"] = "configuration_update", ["reasoning"] = new JsonObject { ["effort"] = "medium" } });
        Assert.Equal(109, input.Count);
        var prepared = store.PreparePortableRequest(new JsonObject { ["input"] = input }.ToJsonString(), "target", "key", true, true, true);
        Assert.DoesNotContain("foreign-secret", prepared.UpstreamRequestJson);
        Assert.DoesNotContain("foreign-secret", prepared.PortableRequestJson);
        using var doc = JsonDocument.Parse(prepared.UpstreamRequestJson);
        Assert.Equal(28, doc.RootElement.GetProperty("input").EnumerateArray().Count(item => item.TryGetProperty("type", out var type) && type.GetString() is "function_call_output" or "custom_tool_call_output"));
    }

    [Theory]
    [InlineData("function_call", "function_call_output", "arguments")]
    [InlineData("custom_tool_call", "custom_tool_call_output", "input")]
    public void Foreign_full_and_delta_rounds_have_equivalent_portable_history(string callType, string outputType, string argumentKey)
    {
        var store = CreateStore();
        var call = new JsonObject { ["type"] = callType, ["id"] = "fc", ["call_id"] = "c", ["name"] = "lookup", [argumentKey] = "{}" };
        var reasoning = new JsonObject { ["type"] = "reasoning", ["id"] = "r", ["encrypted_content"] = "foreign-secret" };
        var response = new JsonObject { ["id"] = "source", ["object"] = "response", ["status"] = "completed", ["output"] = new JsonArray(reasoning.DeepClone(), call.DeepClone()) };
        Assert.True(store.TryStorePortableCompleted("{\"input\":[]}", response.ToJsonString(), false, "source-route", "partition", true));
        var result = new JsonObject { ["type"] = outputType, ["call_id"] = "c", ["output"] = "done" };
        var full = new JsonObject { ["input"] = new JsonArray(reasoning, call, result.DeepClone()) };
        var delta = new JsonObject { ["previous_response_id"] = "source", ["input"] = new JsonArray(result) };
        var fullPrepared = store.PreparePortableRequest(full.ToJsonString(), "target-route", "partition", true, true, true);
        var deltaPrepared = store.PreparePortableRequest(delta.ToJsonString(), "target-route", "partition", true, true, true);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(fullPrepared.UpstreamRequestJson)!["input"], JsonNode.Parse(deltaPrepared.UpstreamRequestJson)!["input"]));
        Assert.DoesNotContain("foreign-secret", fullPrepared.UpstreamRequestJson);
        Assert.DoesNotContain("foreign-secret", fullPrepared.PortableRequestJson);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",{\"type\":\"custom_tool_call_output\",\"call_id\":\"c\",\"output\":\"wrong type\"}")]
    public void Foreign_round_requires_a_matching_result(string suffix)
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted("{\"input\":[]}", "{\"id\":\"source\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"call_id\":\"c\",\"name\":\"lookup\",\"arguments\":\"{}\"}]}", false, "source-route", "partition", true));
        var request = "{\"input\":[{\"type\":\"reasoning\",\"encrypted_content\":\"foreign-secret\"},{\"type\":\"function_call\",\"call_id\":\"c\",\"name\":\"lookup\",\"arguments\":\"{}\"}" + suffix + "]}";
        Assert.Equal("native_tool_context_unavailable", Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(request, "target-route", "partition", true, true, true)).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Shared_foreign_reasoning_is_never_restored_for_an_uncached_parallel_member(bool complete)
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted("{\"input\":[]}", "{\"id\":\"source\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"call_id\":\"a\",\"name\":\"lookup\",\"arguments\":\"{}\"}]}", false, "source-route", "partition", true));
        var input = new JsonArray(new JsonObject { ["type"] = "reasoning", ["encrypted_content"] = "foreign-secret" });
        foreach (var id in new[] { "a", "b" })
            input.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = id, ["name"] = "lookup", ["arguments"] = "{}" });
        input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = "a", ["output"] = "done" });
        if (complete) input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = "b", ["output"] = "done" });
        var request = new JsonObject { ["input"] = input }.ToJsonString();
        if (complete)
            Assert.DoesNotContain("foreign-secret", store.PreparePortableRequest(request, "target-route", "partition", true, true, true).UpstreamRequestJson);
        else
            Assert.Equal("native_tool_context_unavailable", Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(request, "target-route", "partition", true, true, true)).Code);
    }

    [Fact]
    public void Replays_tool_call_and_result_when_conversation_switches_to_chat_model()
    {
        var store = CreateStore();
        const string firstRequest = """{"model":"gateway/gpt","instructions":"Be concise","input":"Find the weather","tools":[{"type":"function","name":"weather","parameters":{"type":"object"}}]}""";
        const string firstResponse = """{"id":"resp_tool","object":"response","status":"completed","output":[{"type":"function_call","id":"fc_item","call_id":"call_weather","name":"weather","arguments":"{\"city\":\"Oslo\"}"}]}""";
        Assert.True(store.TryStoreCompleted(firstRequest, firstResponse, streaming: false, "codex/gpt"));

        const string toolRequest = """{"model":"gateway/gpt","previous_response_id":"resp_tool","input":[{"type":"function_call_output","call_id":"call_weather","output":"-2 C"}]}""";
        const string toolResponse = """{"id":"resp_after_tool","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"It is -2 C."}]}]}""";
        Assert.True(store.TryStoreCompleted(toolRequest, toolResponse, streaming: false, "codex/gpt"));

        const string nextRequest = """{"model":"third-party/model","previous_response_id":"resp_after_tool","input":"And tomorrow?"}""";
        var prepared = store.PrepareRequest(nextRequest, "provider/model", statelessUpstream: true);
        using var json = JsonDocument.Parse(prepared);
        var root = json.RootElement;
        Assert.False(root.TryGetProperty("previous_response_id", out _));
        var input = root.GetProperty("input");
        Assert.Equal(5, input.GetArrayLength());
        Assert.Equal("Find the weather", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("function_call", input[1].GetProperty("type").GetString());
        Assert.Equal("call_weather", input[1].GetProperty("call_id").GetString());
        Assert.Equal("function_call_output", input[2].GetProperty("type").GetString());
        Assert.Equal("call_weather", input[2].GetProperty("call_id").GetString());
        Assert.Equal("It is -2 C.", input[3].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("And tomorrow?", input[4].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("\"Be concise\"", prepared, StringComparison.Ordinal);

        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(prepared, "upstream-model"));
        var messages = chat.RootElement.GetProperty("messages");
        Assert.Contains(messages.EnumerateArray(), message =>
            message.TryGetProperty("tool_calls", out var calls) && calls[0].GetProperty("id").GetString() == "call_weather");
        Assert.Contains(messages.EnumerateArray(), message =>
            message.TryGetProperty("tool_call_id", out var callId) && callId.GetString() == "call_weather" &&
            message.GetProperty("content").GetString() == "-2 C");
    }

    [Fact]
    public void Keeps_native_previous_response_id_only_when_route_is_unchanged()
    {
        var store = CreateStore();
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"hello"}""",
            """{"id":"resp_1","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hi"}]}]}""",
            streaming: false,
            "provider/model"));

        const string continuation = """{"model":"m","previous_response_id":"resp_1","input":"again"}""";
        Assert.Equal(continuation, store.PrepareRequest(continuation, "provider/model", statelessUpstream: false));
        var switched = store.PrepareRequest(continuation, "other/model", statelessUpstream: false);
        using var json = JsonDocument.Parse(switched);
        Assert.False(json.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.Equal(3, json.RootElement.GetProperty("input").GetArrayLength());
    }

    [Fact]
    public void Normalizes_gateway_compaction_in_full_input_even_without_previous_response_id()
    {
        var store = CreateStore();
        var envelope = CodexCompactionText.Encode("Earlier steps: configured the project.");
        var request = $$"""{"model":"m","input":[{"type":"compaction","id":"cmp_1","encrypted_content":"{{envelope}}"}]}""";

        var portable = store.PrepareRequest(request, "vendor/model", statelessUpstream: true);
        var nativeRoute = store.PrepareRequest(request, "codex/model", statelessUpstream: false, preserveNativeCompaction: true);

        foreach (var prepared in new[] { portable, nativeRoute })
        {
            using var document = JsonDocument.Parse(prepared);
            var message = Assert.Single(document.RootElement.GetProperty("input").EnumerateArray());
            Assert.Equal("message", message.GetProperty("type").GetString());
            Assert.Contains("Earlier steps: configured the project.", message.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Rejects_opaque_compaction_for_other_routes_but_preserves_it_for_codex_oauth()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"r1","encrypted_content":"native reasoning"},{"type":"compaction","id":"cmp_opaque","encrypted_content":"gAAAAABopaque"}]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            store.PrepareRequest(request, "vendor/model", statelessUpstream: true));
        Assert.Equal("opaque_compaction_not_portable", exception.Code);
        Assert.Contains("Restart the conversation", exception.Message, StringComparison.Ordinal);

        Assert.Equal(request, store.PrepareRequest(
            request,
            "codex/model",
            statelessUpstream: false,
            preserveNativeCompaction: true));
    }

    [Fact]
    public void Compaction_response_resets_replayed_history_to_its_summary()
    {
        var store = CreateStore();
        const string previousResponse = """{"id":"resp_before_compaction","object":"response","status":"completed","output":[{"type":"function_call","id":"fc_old","call_id":"call_old","name":"old_tool","arguments":"{}"}]}""";
        Assert.True(store.TryStoreCompleted(
            """{"model":"codex-model","input":"Old history sentinel."}""",
            previousResponse,
            false,
            "codex/model"));

        var envelope = CodexCompactionText.Encode("Summary sentinel: keep the architecture decision.");
        var compactedResponse = $$"""{"id":"resp_compacted","object":"response","status":"completed","output":[{"type":"compaction","id":"cmp_gateway","encrypted_content":"{{envelope}}"}]}""";
        Assert.True(store.TryStoreCompleted(
            """{"model":"codex-model","previous_response_id":"resp_before_compaction","instructions":"Discard with the old context.","input":[{"type":"function_call_output","call_id":"call_old","output":"tool output sentinel"},{"type":"message","role":"user","content":[{"type":"input_text","text":"pre-compaction request sentinel"}]}]}""",
            compactedResponse,
            false,
            "codex/model"));

        var prepared = store.PrepareRequest(
            """{"model":"vendor-model","previous_response_id":"resp_compacted","input":"continue"}""",
            "vendor/model",
            statelessUpstream: true);

        using var document = JsonDocument.Parse(prepared);
        var input = document.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(2, input.Length);
        Assert.Equal("message", input[0].GetProperty("type").GetString());
        Assert.Contains("Summary sentinel: keep the architecture decision.", input[0].GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("continue", input[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("Old history sentinel", prepared, StringComparison.Ordinal);
        Assert.DoesNotContain("call_old", prepared, StringComparison.Ordinal);
        Assert.DoesNotContain("tool output sentinel", prepared, StringComparison.Ordinal);
        Assert.DoesNotContain("pre-compaction request sentinel", prepared, StringComparison.Ordinal);
        Assert.DoesNotContain("Discard with the old context", prepared, StringComparison.Ordinal);
        Assert.DoesNotContain("encrypted_content", prepared, StringComparison.Ordinal);
    }

    [Fact]
    public void Stores_native_opaque_compaction_for_its_source_without_fabricating_fallback_history()
    {
        var store = CreateStore();
        const string nativeResponse = """{"id":"resp_native_compact","object":"response","status":"completed","output":[{"type":"compaction","id":"cmp_native","encrypted_content":"gAAAAABnative"}]}""";
        Assert.True(store.TryStoreCompleted("""{"model":"codex-model","input":"history"}""", nativeResponse, false, "codex/model"));

        const string sameRouteRequest = """{"model":"codex-model","previous_response_id":"resp_native_compact","input":"continue"}""";
        Assert.Equal(sameRouteRequest, store.PrepareRequest(
            sameRouteRequest,
            "codex/model",
            statelessUpstream: false,
            preserveNativeCompaction: true));

        var exception = Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(
            """{"model":"vendor-model","previous_response_id":"resp_native_compact","input":"continue"}""",
            "vendor/model",
            statelessUpstream: true,
            preserveNativeCompaction: false));
        Assert.Equal("opaque_compaction_not_portable", exception.Code);
        Assert.DoesNotContain("earlier conversation was compacted", exception.Message, StringComparison.Ordinal);

        var sameRouteReplay = store.PrepareRequest(
            sameRouteRequest,
            "codex/model",
            statelessUpstream: true,
            preserveNativeCompaction: true);
        using var sameRouteDocument = JsonDocument.Parse(sameRouteReplay);
        var input = sameRouteDocument.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(2, input.Length);
        Assert.Equal("compaction", input[0].GetProperty("type").GetString());
        Assert.Equal("gAAAAABnative", input[0].GetProperty("encrypted_content").GetString());
        Assert.Equal("continue", input[1].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Keeps_native_reasoning_untouched_on_the_same_codex_route()
    {
        var store = CreateStore();
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"hello"}""",
            Response("resp_native", "world"),
            streaming: false,
            "codex/model"));
        const string continuation = """{"model":"m","previous_response_id":"resp_native","input":[{"type":"reasoning","id":"r1","encrypted_content":"opaque-native-state"}]}""";

        Assert.Equal(continuation, store.PrepareRequest(
            continuation,
            "codex/model",
            statelessUpstream: false,
            preserveNativeCompaction: true));
    }

    [Fact]
    public void Portable_context_restores_first_party_tool_reasoning_only_for_its_route_and_partition()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":"find it"}""";
        const string response = """{"id":"resp_portable_tool","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"private-reasoning"},{"type":"function_call","id":"fc1","call_id":"call1","name":"lookup","arguments":"{}"}]}""";
        Assert.True(store.TryStorePortableCompleted(
            request,
            response,
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string continuation = """{"model":"m","previous_response_id":"resp_portable_tool","input":[{"type":"function_call_output","call_id":"call1","output":"result"}]}""";
        var sameRoute = store.PreparePortableRequest(continuation, "codex/model", "Bearer local-key", includeNativeToolReasoning: true);
        using var sameRoutePortable = JsonDocument.Parse(sameRoute.PortableRequestJson);
        using var sameRouteUpstream = JsonDocument.Parse(sameRoute.UpstreamRequestJson);
        Assert.False(sameRoutePortable.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.DoesNotContain("private-reasoning", sameRoute.PortableRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("reasoning", sameRoute.PortableRequestJson, StringComparison.Ordinal);
        Assert.Equal("reasoning", sameRouteUpstream.RootElement.GetProperty("input")[1].GetProperty("type").GetString());
        Assert.Equal("call1", sameRouteUpstream.RootElement.GetProperty("input")[2].GetProperty("call_id").GetString());

        var otherRoute = store.PreparePortableRequest(continuation, "vendor/model", "Bearer local-key", includeNativeToolReasoning: false);
        Assert.DoesNotContain("private-reasoning", otherRoute.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("encrypted_content", otherRoute.UpstreamRequestJson, StringComparison.Ordinal);

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest(continuation, "codex/model", "Bearer another-key", includeNativeToolReasoning: true));
        Assert.Equal("previous_response_unavailable", exception.Code);

        Assert.True(store.TryStorePortableCompleted(
            sameRoute.PortableRequestJson,
            """{"id":"resp_portable_after_tool","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"The result is ready."}]}]}""",
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));
        var laterTurn = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_portable_after_tool","input":"continue"}""",
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);
        using var laterUpstream = JsonDocument.Parse(laterTurn.UpstreamRequestJson);
        var laterInput = laterUpstream.RootElement.GetProperty("input");
        Assert.Equal("private-reasoning", laterInput[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", laterInput[2].GetProperty("type").GetString());
        Assert.Equal("function_call_output", laterInput[3].GetProperty("type").GetString());
    }

    [Fact]
    public void Portable_context_restores_one_reasoning_item_for_parallel_calls_when_only_later_result_returns()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"run both lookups"}""",
            """{"id":"resp_parallel_tool","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"parallel-private-state"},{"type":"function_call","id":"fc1","call_id":"call1","name":"lookup_a","arguments":"{}"},{"type":"function_call","id":"fc2","call_id":"call2","name":"lookup_b","arguments":"{}"}]}""",
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string continuation = """{"model":"m","previous_response_id":"resp_parallel_tool","input":[{"type":"function_call_output","call_id":"call2","output":"second result"}]}""";
        var prepared = store.PreparePortableRequest(
            continuation,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);
        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        using var portable = JsonDocument.Parse(prepared.PortableRequestJson);
        var upstreamInput = upstream.RootElement.GetProperty("input");

        Assert.Equal(1, upstreamInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "reasoning"));
        Assert.Equal("parallel-private-state", upstreamInput[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("call1", upstreamInput[2].GetProperty("call_id").GetString());
        Assert.Equal("call2", upstreamInput[3].GetProperty("call_id").GetString());
        Assert.DoesNotContain("parallel-private-state", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("reasoning", portable.RootElement.GetProperty("input").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_restores_distinct_reasoning_items_for_distinct_parallel_call_groups()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"run both tools"}""",
            """{"id":"resp_parallel_groups","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"state-one"},{"type":"function_call","id":"fc1","call_id":"call1","name":"lookup_a","arguments":"{}"},{"type":"reasoning","id":"r2","encrypted_content":"state-two"},{"type":"function_call","id":"fc2","call_id":"call2","name":"lookup_b","arguments":"{}"}]}""",
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string continuation = """{"model":"m","previous_response_id":"resp_parallel_groups","input":[{"type":"function_call_output","call_id":"call1","output":"first result"},{"type":"function_call_output","call_id":"call2","output":"second result"}]}""";
        var prepared = store.PreparePortableRequest(
            continuation,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);
        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");

        Assert.Equal("state-one", input[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("call1", input[2].GetProperty("call_id").GetString());
        Assert.Equal("state-two", input[3].GetProperty("encrypted_content").GetString());
        Assert.Equal("call2", input[4].GetProperty("call_id").GetString());
        Assert.Equal(2, input.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "reasoning"));
    }

    [Fact]
    public void Portable_context_resolves_verified_reasoning_for_full_input_tool_rounds()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"find it"}""",
            """{"id":"resp_full_tool","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"verified-state"},{"type":"function_call","id":"fc1","call_id":"call-full","name":"lookup","arguments":"{}"}]}""",
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string fullInput = """{"model":"m","input":[{"type":"reasoning","id":"client-copy","encrypted_content":"untrusted-client-copy"},{"type":"function_call","call_id":"call-full","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-full","output":"done"}]}""";
        var prepared = store.PreparePortableRequest(fullInput, "codex/model", "Bearer local-key", includeNativeToolReasoning: true);

        Assert.DoesNotContain("untrusted-client-copy", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("verified-state", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("verified-state", prepared.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_uses_client_reasoning_when_verified_sidecar_is_missing()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"find it"}""",
            """{"id":"resp_client_fallback","object":"response","status":"completed","output":[{"type":"function_call","id":"client-fc1","call_id":"call-client","name":"lookup","arguments":"{}"}]}""",
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"client-first-party-state"},{"type":"function_call","id":"client-fc1","call_id":"call-client","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-client","output":"done"}]}""";

        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal(3, input.GetArrayLength());
        Assert.Equal("reasoning", input[0].GetProperty("type").GetString());
        Assert.Equal("client-first-party-state", input[0].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", input[1].GetProperty("type").GetString());
        Assert.Equal("function_call_output", input[2].GetProperty("type").GetString());
        Assert.DoesNotContain("encrypted_content", prepared.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_restores_client_reasoning_once_for_parallel_calls()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"run both"}""",
            """{"id":"resp_client_parallel","object":"response","status":"completed","output":[{"type":"function_call","id":"fc1","call_id":"call-a","name":"lookup","arguments":"{}"},{"type":"function_call","id":"fc2","call_id":"call-b","name":"lookup","arguments":"{}"}]}""",
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"client-parallel-state"},{"type":"function_call","id":"fc1","call_id":"call-a","name":"lookup","arguments":"{}"},{"type":"function_call","id":"fc2","call_id":"call-b","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-a","output":"a"},{"type":"function_call_output","call_id":"call-b","output":"b"}]}""";

        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal(1, input.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "reasoning"));
        Assert.Equal("reasoning", input[0].GetProperty("type").GetString());
        Assert.Equal("call-a", input[1].GetProperty("call_id").GetString());
        Assert.Equal("call-b", input[2].GetProperty("call_id").GetString());
    }

    [Fact]
    public void Portable_context_does_not_forward_client_reasoning_to_third_party_route()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"client-first-party-state"},{"type":"function_call","id":"client-fc1","call_id":"call-client","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-client","output":"done"}]}""";

        var prepared = store.PreparePortableRequest(
            request,
            "vendor/model",
            "Bearer local-key",
            includeNativeToolReasoning: false);

        Assert.DoesNotContain("encrypted_content", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\":\"reasoning\"", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_replays_complete_foreign_function_round_without_reasoning()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"find it"}""",
            """{"id":"resp_other_route_tool","object":"response","status":"completed","output":[{"type":"function_call","id":"client-fc1","call_id":"call-client","name":"lookup","arguments":"{}"}]}""",
            streaming: false,
            "vendor/model",
            "Bearer local-key",
            captureNativeToolReasoning: false));

        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"client-first-party-state"},{"type":"function_call","id":"client-fc1","call_id":"call-client","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-client","output":"done"}]}""";
        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        Assert.DoesNotContain("encrypted_content", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("call_id", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_replays_complete_foreign_round_with_multiple_outputs_without_reasoning()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"find it"}""",
            """{"id":"resp_other_multi_output","object":"response","status":"completed","output":[{"type":"custom_tool_call","id":"ctc1","call_id":"call-owned","name":"exec","input":"{}"}]}""",
            streaming: false,
            "vendor/model",
            "Bearer local-key",
            captureNativeToolReasoning: false));

        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"foreign-state"},{"type":"custom_tool_call","id":"ctc1","call_id":"call-owned","name":"exec","input":"{}"},{"type":"custom_tool_call_output","call_id":"call-owned","output":"one"},{"type":"custom_tool_call_output","call_id":"call-owned","output":"two"}]}""";
        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        Assert.DoesNotContain("foreign-state", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Equal(2, upstream.RootElement.GetProperty("input").EnumerateArray()
            .Count(item => item.GetProperty("type").GetString() == "custom_tool_call_output"));
    }

    [Fact]
    public void Portable_context_does_not_assign_output_route_to_tool_calls_only_replayed_as_input()
    {
        var store = CreateStore();
        const string carriedHistory = """{"model":"m","input":[{"type":"function_call","id":"fc-carried","call_id":"call-carried","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-carried","output":"done"}]}""";
        const string completedResponse = """{"id":"resp_replayed_call","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""";
        Assert.True(store.TryStorePortableCompleted(
            carriedHistory,
            completedResponse,
            streaming: false,
            "vendor/model",
            "Bearer local-key",
            captureNativeToolReasoning: false));

        const string sourceRound = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"source-route-state"},{"type":"function_call","id":"fc-carried","call_id":"call-carried","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-carried","output":"done"}]}""";
        var prepared = store.PreparePortableRequest(
            sourceRound,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("source-route-state", input[0].GetProperty("encrypted_content").GetString());
    }

    [Fact]
    public void Portable_context_recovers_a_self_contained_first_party_round_after_restart()
    {
        // Empty store: this is the state after a Gateway restart or cache eviction.
        var store = CreateStore();
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"restart-native-state"},{"type":"function_call","id":"client-fc1","call_id":"call-restart","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-restart","output":"done"}]}""";

        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("reasoning", input[0].GetProperty("type").GetString());
        Assert.Equal("restart-native-state", input[0].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", input[1].GetProperty("type").GetString());
        Assert.Equal("function_call_output", input[2].GetProperty("type").GetString());
        Assert.DoesNotContain("encrypted_content", prepared.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_recovers_a_self_contained_custom_tool_round_after_restart()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"custom-native-state"},{"type":"custom_tool_call","id":"client-ctc1","call_id":"call-custom","name":"exec","input":"{}"},{"type":"custom_tool_call_output","call_id":"call-custom","output":"done"}]}""";

        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("reasoning", input[0].GetProperty("type").GetString());
        Assert.Equal("custom_tool_call", input[1].GetProperty("type").GetString());
        Assert.Equal("custom_tool_call_output", input[2].GetProperty("type").GetString());
    }

    [Fact]
    public void Portable_context_recovers_multiple_ordered_custom_outputs_with_interleaved_rounds()
    {
        var store = CreateStore();
        var input = new JsonArray
        {
            new JsonObject { ["type"] = "reasoning", ["id"] = "r-exec", ["encrypted_content"] = "exec-native-state" },
            new JsonObject { ["type"] = "custom_tool_call", ["id"] = "ctc-exec", ["call_id"] = "call-exec", ["name"] = "exec", ["input"] = "{}" },
            new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = "call-exec", ["output"] = "first" },
            new JsonObject
            {
                ["type"] = "custom_tool_call_output",
                ["call_id"] = "call-exec",
                ["output"] = new JsonArray
                {
                    new JsonObject { ["type"] = "input_text", ["text"] = "second-part" }
                }
            },
            new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = "call-exec", ["output"] = "third" },
            new JsonObject { ["type"] = "reasoning", ["id"] = "r-wait", ["encrypted_content"] = "wait-native-state" },
            new JsonObject { ["type"] = "function_call", ["id"] = "fc-wait", ["call_id"] = "call-wait", ["name"] = "wait", ["arguments"] = "{}" },
            new JsonObject { ["type"] = "function_call_output", ["call_id"] = "call-wait", ["output"] = "waited" },
            new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = "call-exec", ["output"] = "fourth" },
            new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = "call-exec", ["output"] = "fifth" }
        };

        var prepared = store.PreparePortableRequest(
            new JsonObject { ["model"] = "m", ["input"] = input }.ToJsonString(),
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var upstreamInput = upstream.RootElement.GetProperty("input");
        var customOutputs = upstreamInput.EnumerateArray()
            .Where(item => item.TryGetProperty("call_id", out var id) && id.GetString() == "call-exec" &&
                           item.GetProperty("type").GetString() == "custom_tool_call_output")
            .ToArray();
        Assert.Equal(5, customOutputs.Length);
        Assert.Equal("first", customOutputs[0].GetProperty("output").GetString());
        Assert.Equal("second-part", customOutputs[1].GetProperty("output")[0].GetProperty("text").GetString());
        Assert.Equal("third", customOutputs[2].GetProperty("output").GetString());
        Assert.Equal("fourth", customOutputs[3].GetProperty("output").GetString());
        Assert.Equal("fifth", customOutputs[4].GetProperty("output").GetString());

        var toolOrder = upstreamInput.EnumerateArray()
            .Where(item => item.TryGetProperty("type", out var type) && type.GetString() is
                "custom_tool_call" or "custom_tool_call_output" or "function_call" or "function_call_output")
            .Select(item => item.GetProperty("type").GetString() + ":" + item.GetProperty("call_id").GetString())
            .ToArray();
        Assert.Equal(new[]
        {
            "custom_tool_call:call-exec",
            "custom_tool_call_output:call-exec",
            "custom_tool_call_output:call-exec",
            "custom_tool_call_output:call-exec",
            "function_call:call-wait",
            "function_call_output:call-wait",
            "custom_tool_call_output:call-exec",
            "custom_tool_call_output:call-exec"
        }, toolOrder);
    }

    [Fact]
    public void Portable_context_recovers_multiple_ordered_function_outputs_after_restart()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"function-native-state"},{"type":"function_call","id":"client-fc1","call_id":"call-function","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call-function","output":"one"},{"type":"function_call_output","call_id":"call-function","output":"two"}]}""";

        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("function-native-state", input[0].GetProperty("encrypted_content").GetString());
        Assert.Equal(new[] { "one", "two" }, input.EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "function_call_output")
            .Select(item => item.GetProperty("output").GetString())
            .ToArray());
    }

    [Fact]
    public async Task Portable_context_rejects_an_incomplete_round_with_bounded_diagnostics()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"incomplete-state"},{"type":"custom_tool_call","id":"client-ctc1","call_id":"call-incomplete","name":"exec","input":"{}"},{"type":"function_call_output","call_id":"call-incomplete","output":"done"}]}""";
        var (_, diagnosticStore, session, _) = DiagnosticResponseTests.Fixture("/v1/responses", 409, "application/json");
        var previous = LLMGateway.Core.Diagnostics.DiagnosticExecution.Current;
        try
        {
            LLMGateway.Core.Diagnostics.DiagnosticExecution.Current = session;
            var exception = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
                request,
                "codex/model",
                "Bearer local-key",
                includeNativeToolReasoning: true));
            Assert.Equal("native_tool_context_unavailable", exception.Code);
            session.CaptureReplayRejected(request, exception);
            await session.SaveAsync();

            var record = Assert.Single(diagnosticStore.Records);
            Assert.Equal("native_reasoning_unverified", record.Configuration["replay.reject.reason"]);
            Assert.Equal("tool_round_mismatched_output", record.Configuration["replay.tool_round.reason"]);
            Assert.Equal("1", record.Configuration["replay.tool_round.call_index"]);
            Assert.Equal("1", record.Configuration["replay.tool_round.output_count"]);
            Assert.Equal("missing", record.Configuration["replay.native_reasoning_attachment"]);
            var serialized = JsonSerializer.Serialize(record);
            Assert.DoesNotContain("incomplete-state", serialized, StringComparison.Ordinal);
            Assert.DoesNotContain("call-incomplete", serialized, StringComparison.Ordinal);
        }
        finally { LLMGateway.Core.Diagnostics.DiagnosticExecution.Current = previous; }
    }

    [Fact]
    public void Portable_context_rejects_duplicate_tool_calls_after_restart()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"duplicate-state"},{"type":"custom_tool_call","id":"client-ctc1","call_id":"call-duplicate","name":"exec","input":"{}"},{"type":"custom_tool_call_output","call_id":"call-duplicate","output":"done"},{"type":"custom_tool_call","id":"client-ctc2","call_id":"call-duplicate","name":"exec","input":"{}"}]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true));

        Assert.Equal("native_tool_context_unavailable", exception.Code);
    }

    [Fact]
    public void Portable_context_replays_complete_foreign_custom_round_without_reasoning()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"find it"}""",
            """{"id":"resp_other_owned","object":"response","status":"completed","output":[{"type":"custom_tool_call","id":"ctc1","call_id":"call-owned","name":"exec","input":"{}"}]}""",
            streaming: false,
            "vendor/model",
            "Bearer local-key",
            captureNativeToolReasoning: false));

        const string request = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"owned-state"},{"type":"custom_tool_call","id":"ctc1","call_id":"call-owned","name":"exec","input":"{}"},{"type":"custom_tool_call_output","call_id":"call-owned","output":"done"}]}""";
        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        Assert.DoesNotContain("encrypted_content", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("call_id", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_keeps_output_tool_call_provenance_when_history_is_folded()
    {
        var store = new ResponsesConversationReplayStore(
            16,
            1024 * 1024,
            256 * 1024,
            2,
            TimeSpan.FromHours(1),
            () => DateTimeOffset.UtcNow);

        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"find it"}""",
            """{"id":"resp_fold_tool","object":"response","status":"completed","output":[{"type":"custom_tool_call","id":"ctc-fold","call_id":"call-fold","name":"exec","input":"{}"}]}""",
            streaming: false,
            "vendor/model",
            "Bearer local-key"));
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","previous_response_id":"resp_fold_tool","input":"tool result follows"}""",
            """{"id":"resp_fold_tool_result","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"received"}]}]}""",
            streaming: false,
            "vendor/model",
            "Bearer local-key"));
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","previous_response_id":"resp_fold_tool_result","input":"continue"}""",
            """{"id":"resp_fold_third","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"continued"}]}]}""",
            streaming: false,
            "vendor/model",
            "Bearer local-key"));

        const string sourceRound = """{"model":"m","input":[{"type":"reasoning","id":"client-r1","encrypted_content":"folded-source-state"},{"type":"custom_tool_call","id":"ctc-fold","call_id":"call-fold","name":"exec","input":"{}"},{"type":"custom_tool_call_output","call_id":"call-fold","output":"done"}]}""";
        var prepared = store.PreparePortableRequest(
            sourceRound,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        Assert.DoesNotContain("encrypted_content", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("call_id", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Uses_current_array_instructions_for_one_switch_but_does_not_inherit_them()
    {
        var store = CreateStore();
        const string request = """{"model":"m","instructions":[{"type":"message","role":"developer","content":[{"type":"input_text","text":"Follow the project rules."}]}],"input":"question"}""";
        Assert.True(store.TryStorePortableCompleted(
            request,
            Response("resp_instructions", "answer"),
            streaming: false,
            "gateway/oauth/gpt",
            "Bearer local-key"));

        var prepared = store.PreparePortableRequest(
            """{"model":"vendor/model","previous_response_id":"resp_instructions","instructions":[{"type":"message","role":"developer","content":[{"type":"input_text","text":"Follow the follow-up rules."}]}],"input":"follow-up"}""",
            "vendor/model/chat",
            "Bearer local-key",
            includeNativeToolReasoning: false);
        using var portable = JsonDocument.Parse(prepared.PortableRequestJson);
        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        Assert.False(portable.RootElement.TryGetProperty("instructions", out _));
        Assert.DoesNotContain("Follow the follow-up rules.", prepared.PortableRequestJson, StringComparison.Ordinal);
        var upstreamInput = upstream.RootElement.GetProperty("input");
        Assert.Equal("question", upstreamInput[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("developer", upstreamInput[0].GetProperty("role").GetString());
        Assert.Equal("Follow the follow-up rules.", upstreamInput[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("follow-up", upstreamInput[3].GetProperty("content")[0].GetProperty("text").GetString());

        Assert.True(store.TryStorePortableCompleted(
            prepared.PortableRequestJson,
            Response("resp_after_followup", "answer two"),
            streaming: false,
            "vendor/model/chat",
            "Bearer local-key"));
        var later = store.PreparePortableRequest(
            """{"model":"vendor/model","previous_response_id":"resp_after_followup","input":"later"}""",
            "vendor/model/chat",
            "Bearer local-key",
            includeNativeToolReasoning: false);
        Assert.DoesNotContain("Follow the follow-up rules.", later.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Follow the project rules.", later.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Keeps_explicit_input_system_and_developer_messages_in_portable_history()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":[{"type":"message","role":"developer","content":[{"type":"input_text","text":"Explicit project rules."}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"question"}]}]}""",
            Response("resp_explicit_rules", "answer"),
            streaming: false,
            "gateway/oauth/gpt",
            "Bearer local-key"));

        var prepared = store.PreparePortableRequest(
            """{"model":"vendor/model","previous_response_id":"resp_explicit_rules","input":"follow-up"}""",
            "vendor/model/chat",
            "Bearer local-key",
            includeNativeToolReasoning: false);

        Assert.Contains("Explicit project rules.", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.Contains("Explicit project rules.", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Fails_closed_for_missing_expired_and_evicted_history()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new ResponsesConversationReplayStore(1, 1024, 1024, 8, TimeSpan.FromMinutes(5), () => now);
        var first = """{"model":"m","input":"one"}""";
        Assert.True(store.TryStoreCompleted(first, Response("resp_1", "one"), false, "p/m"));
        Assert.False(store.TryStoreCompleted(
            """{"model":"m","previous_response_id":"resp_1","input":"two"}""",
            Response("resp_2", "two"), false, "p/m"));
        var retained = store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_1","input":"next"}""", "p/m", true);
        Assert.Contains("one", retained, StringComparison.Ordinal);
        Assert.DoesNotContain("two", retained, StringComparison.Ordinal);

        now += TimeSpan.FromMinutes(6);
        var expired = Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_1","input":"next"}""", "p/m", true));
        Assert.Equal("previous_response_unavailable", expired.Code);
    }

    [Fact]
    public void Does_not_share_response_history_between_local_api_key_partitions()
    {
        var store = CreateStore();
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"private question"}""",
            Response("resp_partitioned", "private answer"),
            streaming: false,
            "provider/model",
            "credential-a"));

        var exception = Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_partitioned","input":"continue"}""",
            "provider/model",
            statelessUpstream: true,
            "credential-b"));

        Assert.Equal("previous_response_unavailable", exception.Code);
        var sameCredential = store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_partitioned","input":"continue"}""",
            "provider/model",
            statelessUpstream: true,
            "credential-a");
        Assert.Contains("private answer", sameCredential, StringComparison.Ordinal);
    }

    [Fact]
    public void Captures_completed_streaming_response_and_skips_opaque_reasoning()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":"question"}""";
        const string stream = """
            data: {"type":"response.output_item.done","item":{"type":"reasoning","id":"r1","encrypted_content":"opaque"}}

            data: {"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}}

            data: {"type":"response.completed","response":{"id":"resp_stream","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"opaque"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]}}

            """;

        Assert.True(store.TryStoreCompleted(request, stream, streaming: true, "p/m"));
        var prepared = store.PrepareRequest("""{"model":"other","previous_response_id":"resp_stream","input":"next"}""", "other/m", true);
        using var json = JsonDocument.Parse(prepared);
        var content = json.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(3, content.Length);
        Assert.Equal("question", content[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("answer", content[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("next", content[2].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("encrypted_content", prepared, StringComparison.Ordinal);
    }

    [Fact]
    public void Captures_reasoning_and_tool_call_from_stream_when_terminal_output_is_empty()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":"find it"}""";
        const string stream = """
            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"type":"reasoning","id":"rs_stream","encrypted_content":"stream-private-state"}}

            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"type":"function_call","id":"fc_stream","call_id":"call_stream","name":"lookup","arguments":"{}"}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp_stream_tool","object":"response","status":"completed","output":[]}}

            """;

        Assert.True(store.TryStorePortableCompleted(
            request,
            stream,
            streaming: true,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        var prepared = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_stream_tool","input":[{"type":"function_call_output","call_id":"call_stream","output":"result"}]}""",
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("stream-private-state", input[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        Assert.Equal("call_stream", input[2].GetProperty("call_id").GetString());
        Assert.Equal("function_call_output", input[3].GetProperty("type").GetString());
    }

    [Fact]
    public void Stores_observed_stream_snapshot_with_the_same_output_items_as_the_raw_stream()
    {
        const string request = """{"model":"m","input":"find it"}""";
        const string streamedReasoning = """{"type":"reasoning","id":"rs_stream","encrypted_content":"stream-private-state"}""";
        const string streamedCall = """{"type":"function_call","id":"fc_stream","call_id":"call_stream","name":"lookup","arguments":"{}"}""";
        const string completedResponse = """{"id":"resp_snapshot","object":"response","status":"completed","output":[{"type":"function_call","id":"fc_stream","call_id":"call_stream","name":"lookup","arguments":"{}"}]}""";
        using var reasoningDocument = JsonDocument.Parse(streamedReasoning);
        using var callDocument = JsonDocument.Parse(streamedCall);
        using var responseDocument = JsonDocument.Parse(completedResponse);
        var snapshot = new ResponsesReplaySnapshot(
            responseDocument.RootElement.Clone(),
            [reasoningDocument.RootElement.Clone(), callDocument.RootElement.Clone()],
            Streaming: true);
        var store = CreateStore();

        Assert.True(store.TryStorePortableCompleted(
            request,
            snapshot,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        var prepared = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_snapshot","input":[{"type":"function_call_output","call_id":"call_stream","output":"result"}]}""",
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);
        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("stream-private-state", input[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        Assert.Equal("call_stream", input[2].GetProperty("call_id").GetString());
        Assert.Equal("function_call_output", input[3].GetProperty("type").GetString());
    }

    [Fact]
    public void Captures_stream_reasoning_when_terminal_output_only_keeps_tool_call()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":"find it"}""";
        const string stream = """
            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"type":"reasoning","id":"rs_stream","encrypted_content":"stream-private-state"}}

            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"type":"function_call","id":"fc_stream","call_id":"call_stream","name":"lookup","arguments":"{}"}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp_stream_partial","object":"response","status":"completed","output":[{"type":"function_call","id":"fc_stream","call_id":"call_stream","name":"lookup","arguments":"{}"}]}}

            """;

        Assert.True(store.TryStorePortableCompleted(
            request,
            stream,
            streaming: true,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        var prepared = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_stream_partial","input":[{"type":"function_call_output","call_id":"call_stream","output":"result"}]}""",
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("stream-private-state", input[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
    }

    [Fact]
    public void Captures_indexed_stream_reasoning_before_terminal_tool_call()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":"find it"}""";
        const string stream = """
            event: response.output_item.done
            data: {"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_indexed","encrypted_content":"indexed-private-state"}}

            event: response.output_item.done
            data: {"type":"response.output_item.done","output_index":1,"item":{"type":"function_call","id":"fc_indexed","call_id":"call_indexed","name":"lookup","arguments":"{}"}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp_indexed_partial","object":"response","status":"completed","output":[{"type":"function_call","id":"fc_indexed","call_id":"call_indexed","name":"lookup","arguments":"{}"}]}}

            """;

        Assert.True(store.TryStorePortableCompleted(
            request,
            stream,
            streaming: true,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        var prepared = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_indexed_partial","input":[{"type":"function_call_output","call_id":"call_indexed","output":"result"}]}""",
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("indexed-private-state", input[1].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        Assert.Equal("call_indexed", input[2].GetProperty("call_id").GetString());
    }

    [Fact]
    public void Portable_context_drops_hosted_search_and_reference_items_from_full_input()
    {
        var store = CreateStore();
        const string request = """
            {
              "model": "m",
              "input": [
                {"type":"message","role":"user","content":[{"type":"input_text","text":"question"}]},
                {"type":"item_reference","id":"ref_1"},
                {"type":"web_search_call","id":"ws_1","status":"completed","action":{"type":"search","query":"docs"}},
                {"type":"local_shell_call","call_id":"call_shell","action":{"type":"exec","command":["ls"]}},
                {"type":"local_shell_call_output","call_id":"call_shell","output":"file.txt"},
                {"type":"function_call","id":"fc_1","call_id":"call_1","name":"lookup","arguments":"{}"},
                {"type":"function_call_output","call_id":"call_1","output":"value"}
              ]
            }
            """;

        var prepared = store.PreparePortableRequest(
            request,
            "vendor/model",
            "Bearer local-key",
            includeNativeToolReasoning: false);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(3, input.Length);
        Assert.Equal("message", input[0].GetProperty("type").GetString());
        Assert.Equal("function_call", input[1].GetProperty("type").GetString());
        Assert.Equal("function_call_output", input[2].GetProperty("type").GetString());
        Assert.DoesNotContain("web_search_call", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("item_reference", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("local_shell_call", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_drops_tool_search_history_for_first_party_and_cross_route_requests()
    {
        var store = CreateStore();
        const string request = """
            {
              "model": "gpt-6.1-sol",
              "input": [
                {"type":"message","role":"user","content":[{"type":"input_text","text":"Find MCP tools."}]},
                {"type":"tool_search_call","call_id":"search-1","arguments":{"query":"mcp"}},
                {"type":"tool_search_output","call_id":"search-1","tools":[]},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"Continue."}]}
              ]
            }
            """;

        var firstParty = store.PreparePortableRequest(
            request,
            "codex-oauth/gpt-6.1-sol",
            "Bearer local-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true);
        var crossRoute = store.PreparePortableRequest(
            request,
            "vendor/model",
            "Bearer local-key",
            includeNativeToolReasoning: false,
            preserveNativeIfSameRoute: true);

        foreach (var prepared in new[] { firstParty, crossRoute })
        {
            using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
            var input = upstream.RootElement.GetProperty("input");
            Assert.Equal(2, input.GetArrayLength());
            Assert.DoesNotContain("tool_search_call", prepared.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("tool_search_output", prepared.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Contains("Find MCP tools.", prepared.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Contains("Continue.", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Native_full_input_drops_only_tool_search_state_and_keeps_verified_reasoning()
    {
        var store = CreateStore();
        Assert.True(store.TryStorePortableCompleted(
            """{"model":"m","input":"find it"}""",
            """{"id":"resp_tool_search","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"verified-state"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]}""",
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string request = """
            {
              "model": "gpt-6.1-sol",
              "input": [
                {"type":"message","role":"user","content":[{"type":"input_text","text":"Find MCP tools."}]},
                {"type":"reasoning","id":"r1","encrypted_content":"verified-state"},
                {"type":"tool_search_call","call_id":"search-1","arguments":{"query":"mcp"}},
                {"type":"tool_search_output","call_id":"search-1","tools":[]},
                {"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}
              ]
            }
            """;

        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal(3, input.GetArrayLength());
        Assert.Contains(input.EnumerateArray(), item =>
            item.GetProperty("type").GetString() == "reasoning" &&
            item.GetProperty("encrypted_content").GetString() == "verified-state");
        Assert.DoesNotContain("tool_search_call", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("tool_search_output", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_context_stores_hosted_search_turn_and_replays_visible_message()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":"find it"}""";
        const string response = """
            {
              "id": "resp_search",
              "object": "response",
              "status": "completed",
              "output": [
                {"type":"web_search_call","id":"ws_1","status":"completed","action":{"type":"search","query":"docs"}},
                {"type":"message","role":"assistant","content":[{"type":"output_text","text":"The docs say X."}]}
              ]
            }
            """;

        Assert.True(store.TryStorePortableCompleted(
            request,
            response,
            streaming: false,
            "codex/model",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        var prepared = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_search","input":"continue"}""",
            "vendor/model",
            "Bearer local-key",
            includeNativeToolReasoning: false);

        Assert.Contains("find it", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("The docs say X.", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("web_search_call", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Alternating_first_party_and_third_party_routes_keeps_semantic_history_stable()
    {
        const string partition = "Bearer local-key";
        const string codexRoute = "codex/route";
        const string geminiRoute = "antigravity/route";
        var store = CreateStore();

        var first = store.PreparePortableRequest(
            """{"model":"gpt","instructions":"FIRST ONLY","input":"turn one"}""",
            codexRoute,
            partition,
            includeNativeToolReasoning: true);
        Assert.True(store.TryStorePortableCompleted(
            first.PortableRequestJson,
            """{"id":"resp_switch_1","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"private-reasoning"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer one"}]}]}""",
            streaming: false,
            codexRoute,
            partition,
            captureNativeToolReasoning: true));

        var second = store.PreparePortableRequest(
            """{"model":"gemini","previous_response_id":"resp_switch_1","instructions":"SECOND CURRENT","input":"turn two"}""",
            geminiRoute,
            partition,
            includeNativeToolReasoning: false);
        using (var secondUpstream = JsonDocument.Parse(second.UpstreamRequestJson))
        {
            var input = secondUpstream.RootElement.GetProperty("input");
            Assert.Equal(4, input.GetArrayLength());
            Assert.DoesNotContain("private-reasoning", second.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("FIRST ONLY", second.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Contains("SECOND CURRENT", second.UpstreamRequestJson, StringComparison.Ordinal);
        }

        Assert.True(store.TryStorePortableCompleted(
            second.PortableRequestJson,
            Response("resp_switch_2", "answer two"),
            streaming: false,
            geminiRoute,
            partition));

        var third = store.PreparePortableRequest(
            """{"model":"gpt","previous_response_id":"resp_switch_2","instructions":"THIRD CURRENT","input":"turn three"}""",
            codexRoute,
            partition,
            includeNativeToolReasoning: true);
        using (var thirdUpstream = JsonDocument.Parse(third.UpstreamRequestJson))
        {
            var input = thirdUpstream.RootElement.GetProperty("input");
            Assert.Equal(6, input.GetArrayLength());
            Assert.DoesNotContain("SECOND CURRENT", third.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Contains("THIRD CURRENT", third.UpstreamRequestJson, StringComparison.Ordinal);
        }

        Assert.True(store.TryStorePortableCompleted(
            third.PortableRequestJson,
            Response("resp_switch_3", "answer three"),
            streaming: false,
            codexRoute,
            partition,
            captureNativeToolReasoning: true));

        var fourth = store.PreparePortableRequest(
            """{"model":"gemini","previous_response_id":"resp_switch_3","instructions":"FOURTH CURRENT","input":"turn four"}""",
            geminiRoute,
            partition,
            includeNativeToolReasoning: false);
        using (var fourthUpstream = JsonDocument.Parse(fourth.UpstreamRequestJson))
        {
            var input = fourthUpstream.RootElement.GetProperty("input");
            Assert.Equal(8, input.GetArrayLength());
            Assert.Equal("turn four", input[7].GetProperty("content")[0].GetProperty("text").GetString());
            Assert.DoesNotContain("FIRST ONLY", fourth.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("SECOND CURRENT", fourth.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("THIRD CURRENT", fourth.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Contains("FOURTH CURRENT", fourth.UpstreamRequestJson, StringComparison.Ordinal);
        }

        Assert.Equal(1, CountOccurrences(fourth.UpstreamRequestJson, "turn one"));
        Assert.Equal(1, CountOccurrences(fourth.UpstreamRequestJson, "answer one"));
        Assert.Equal(1, CountOccurrences(fourth.UpstreamRequestJson, "turn two"));
        Assert.Equal(1, CountOccurrences(fourth.UpstreamRequestJson, "answer two"));
        Assert.Equal(1, CountOccurrences(fourth.UpstreamRequestJson, "turn three"));
        Assert.Equal(1, CountOccurrences(fourth.UpstreamRequestJson, "answer three"));
        Assert.Equal(1, CountOccurrences(fourth.UpstreamRequestJson, "turn four"));
    }

    private static ResponsesConversationReplayStore CreateStore()
        => new(16, 1024 * 1024, 256 * 1024, 16, TimeSpan.FromHours(1), () => DateTimeOffset.UtcNow);

    [Fact]
    public void Scheduled_cleanup_removes_expired_replay_entries_without_changing_the_ttl()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new ResponsesConversationReplayStore(
            16,
            1024 * 1024,
            256 * 1024,
            16,
            TimeSpan.FromHours(1),
            () => now);
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"hello"}""",
            Response("resp_expiring", "answer"),
            streaming: false,
            "provider/model"));

        now = now.AddHours(1);

        Assert.Equal(1, store.CleanupExpiredEntries());
    }

    [Fact]
    public void Portable_snapshots_fold_history_at_the_chain_limit_without_losing_semantic_items()
    {
        var store = new ResponsesConversationReplayStore(16, 1024 * 1024, 256 * 1024, 3, TimeSpan.FromHours(1), () => DateTimeOffset.UtcNow);
        var first = store.PreparePortableRequest("""{"model":"m","input":"one"}""", "codex/model", "key", false);
        Assert.True(store.TryStorePortableCompleted(first, Response("resp-chain-1", "one"), false, "codex/model", "key"));

        PreparedResponsesContext current = first;
        for (var index = 2; index <= 4; index++)
        {
            current = store.PreparePortableRequest(
                $$"""{"model":"m","previous_response_id":"resp-chain-{{index - 1}}","input":"turn {{index}}"}""",
                "vendor/model", "key", false);
            Assert.True(store.TryStorePortableCompleted(current, Response($"resp-chain-{index}", $"answer {index}"), false, "vendor/model", "key"));
        }

        var folded = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp-chain-4","input":"overflow"}""",
            "vendor/model", "key", false);
        foreach (var marker in new[] { "one", "turn 2", "answer 2", "turn 3", "answer 3", "turn 4", "answer 4", "overflow" })
        {
            Assert.Contains(marker, folded.UpstreamRequestJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Portable_context_preserves_current_additional_tools_without_inheriting_them()
    {
        var store = CreateStore();
        const string request = """
            {
              "model": "m",
              "input": [
                {
                  "type": "additional_tools",
                  "role": "developer",
                  "tools": [
                    {"type":"namespace","name":"functions","tools":[
                      {"type":"custom","name":"exec","description":"Run code."},
                      {"type":"function","name":"wait","description":"Wait for code.","parameters":{"type":"object"}}
                    ]}
                  ]
                },
                {"type":"message","role":"user","content":[{"type":"input_text","text":"run it"}]}
              ]
            }
            """;

        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        using var portable = JsonDocument.Parse(prepared.PortableRequestJson);
        var upstreamInput = upstream.RootElement.GetProperty("input");
        var additionalTools = Assert.Single(upstreamInput.EnumerateArray(), item =>
            item.GetProperty("type").GetString() == "additional_tools");
        var namespaceTools = Assert.Single(additionalTools.GetProperty("tools").EnumerateArray());
        Assert.Equal("namespace", namespaceTools.GetProperty("type").GetString());
        Assert.Equal("functions", namespaceTools.GetProperty("name").GetString());
        Assert.Equal(2, namespaceTools.GetProperty("tools").GetArrayLength());
        Assert.False(upstream.RootElement.TryGetProperty("tools", out _));
        Assert.DoesNotContain("additional_tools", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("additional_tools", portable.RootElement.GetProperty("input").ToString(), StringComparison.Ordinal);

        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(
            prepared.UpstreamRequestJson,
            "upstream-model"));
        Assert.Equal(2, chat.RootElement.GetProperty("tools").GetArrayLength());

        Assert.True(store.TryStorePortableCompleted(
            prepared.PortableRequestJson,
            Response("resp_after_additional_tools", "done"),
            streaming: false,
            "codex/model",
            "Bearer local-key"));
        var later = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_after_additional_tools","input":"again"}""",
            "codex/model",
            "Bearer local-key",
            includeNativeToolReasoning: true);
        Assert.DoesNotContain("additional_tools", later.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Portable_snapshots_store_only_the_current_turn_suffix()
    {
        var store = new ResponsesConversationReplayStore(16, 65536, 4096, 8, TimeSpan.FromHours(1), () => DateTimeOffset.UtcNow);
        var firstInput = new string('a', 2200);
        var secondInput = new string('b', 2200);
        var firstRequest = JsonSerializer.Serialize(new { model = "m", input = firstInput });
        var first = store.PreparePortableRequest(firstRequest, "vendor/model", "key", false);
        Assert.True(store.TryStorePortableCompleted(first, Response("resp_incremental_1", "answer one"), false, "vendor/model", "key"));

        var secondRequest = JsonSerializer.Serialize(new
        {
            model = "m",
            previous_response_id = "resp_incremental_1",
            input = secondInput
        });
        var second = store.PreparePortableRequest(secondRequest, "vendor/model", "key", false);
        Assert.True(store.TryStorePortableCompleted(second, Response("resp_incremental_2", "answer two"), false, "vendor/model", "key"));

        var third = store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp_incremental_2","input":"turn three"}""", "vendor/model", "key", false);
        using var input = JsonDocument.Parse(third.UpstreamRequestJson);
        var items = input.RootElement.GetProperty("input");
        Assert.Equal(5, items.GetArrayLength());
        Assert.Equal(1, CountOccurrences(third.UpstreamRequestJson, firstInput));
        Assert.Equal(1, CountOccurrences(third.UpstreamRequestJson, secondInput));
        Assert.Equal(1, CountOccurrences(third.UpstreamRequestJson, "turn three"));
    }


    private static string Response(string id, string text)
        => $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{{text}}"}]}]}""";

    private static int CountOccurrences(string value, string search)
        => value.Split(search, StringSplitOptions.None).Length - 1;
    [Fact]
    public void Portable_context_preserves_custom_tool_calls_and_outputs_in_semantic_history()
    {
        var store = CreateStore();
        const string initial = """{"model":"m","input":"run custom tool"}""";
        const string responseWithCustomTool = """
            {
              "id": "resp_custom_tool",
              "object": "response",
              "status": "completed",
              "output": [
                {
                  "type": "custom_tool_call",
                  "id": "ctc_1",
                  "call_id": "call_3448586",
                  "name": "custom_editor",
                  "namespace": "editor_v1",
                  "input": "{\"action\":\"edit\"}"
                }
              ]
            }
            """;

        Assert.True(store.TryStorePortableCompleted(
            initial,
            responseWithCustomTool,
            streaming: false,
            "vendor/route",
            "Bearer local-key"));

        const string toolResultInput = """
            {
              "model": "m",
              "previous_response_id": "resp_custom_tool",
              "input": [
                {
                  "type": "custom_tool_call_output",
                  "call_id": "call_3448586",
                  "output": "{\"success\":true}"
                }
              ]
            }
            """;

        var prepared = store.PreparePortableRequest(
            toolResultInput,
            "another/route",
            "Bearer local-key",
            includeNativeToolReasoning: false);

        using var document = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = document.RootElement.GetProperty("input");

        Assert.Contains(input.EnumerateArray(), item =>
            item.GetProperty("type").GetString() == "custom_tool_call" &&
            item.GetProperty("call_id").GetString() == "call_3448586" &&
            item.GetProperty("namespace").GetString() == "editor_v1");

        Assert.Contains(input.EnumerateArray(), item =>
            item.GetProperty("type").GetString() == "custom_tool_call_output" &&
            item.GetProperty("call_id").GetString() == "call_3448586");
    }

    [Fact]
    public void Preserves_previous_response_id_when_same_first_party_route_requested()
    {
        var store = CreateStore();
        const string request = """{"model":"gpt-6.1-sol","input":"first prompt"}""";
        const string response = """{"id":"resp_first_party","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"response one"}]}]}""";
        Assert.True(store.TryStorePortableCompleted(
            request,
            response,
            streaming: false,
            "codex-oauth/gpt-6.1-sol",
            "Bearer local-key",
            captureNativeToolReasoning: true));

        const string continuation = """{"model":"gpt-6.1-sol","previous_response_id":"resp_first_party","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"second prompt"}]}]}""";

        // Same route with preserveNativeIfSameRoute: true
        var sameRoute = store.PreparePortableRequest(
            continuation,
            "codex-oauth/gpt-6.1-sol",
            "Bearer local-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true);

        using var upstreamDoc = JsonDocument.Parse(sameRoute.UpstreamRequestJson);
        var upstreamRoot = upstreamDoc.RootElement;
        Assert.True(upstreamRoot.TryGetProperty("previous_response_id", out var prevIdProp));
        Assert.Equal("resp_first_party", prevIdProp.GetString());
        // Input should not be expanded to include turn 1 history in upstream request
        var upstreamInput = upstreamRoot.GetProperty("input");
        Assert.Single(upstreamInput.EnumerateArray());

        // Portable request json still records expanded semantic state for future cross-model switches
        using var portableDoc = JsonDocument.Parse(sameRoute.PortableRequestJson);
        Assert.False(portableDoc.RootElement.TryGetProperty("previous_response_id", out _));

        // When switching to a different route, previous_response_id must be stripped and input expanded
        var differentRoute = store.PreparePortableRequest(
            continuation,
            "other-provider/other-model",
            "Bearer local-key",
            includeNativeToolReasoning: false,
            preserveNativeIfSameRoute: true);

        using var diffDoc = JsonDocument.Parse(differentRoute.UpstreamRequestJson);
        Assert.False(diffDoc.RootElement.TryGetProperty("previous_response_id", out _));
        var diffInput = diffDoc.RootElement.GetProperty("input");
        Assert.True(diffInput.GetArrayLength() > 1);
    }

    [Fact]
    public void PreparePortableRequest_AllowsSequentialClosedForeignToolRoundsSharingCallIdAndDisambiguatesUpstreamRequest()
    {
        var store = CreateStore();
        var vendorRequest = JsonSerializer.Serialize(new
        {
            model = "vendor/model",
            input = new object[]
            {
                new { type = "message", role = "user", content = "inspect files" }
            }
        });
        var vendorResponse = JsonSerializer.Serialize(new
        {
            id = "resp_vendor_dup_1",
            @object = "response",
            status = "completed",
            output = new object[]
            {
                new
                {
                    type = "reasoning",
                    id = "rs_vendor_1",
                    summary = new[] { new { type = "summary_text", text = "vendor reasoning" } },
                    encrypted_content = "enc_vendor_1"
                },
                new
                {
                    type = "function_call",
                    id = "fc_0",
                    call_id = "call_0",
                    name = "read_file",
                    arguments = "{\"path\":\"one.txt\"}"
                }
            }
        });
        Assert.True(store.TryStorePortableCompleted(
            vendorRequest, vendorResponse, streaming: false, "vendor/model", "Bearer client-key", captureNativeToolReasoning: true));

        var nativeRequest = JsonSerializer.Serialize(new
        {
            model = "openai/gpt-5",
            input = new object[]
            {
                new { type = "message", role = "user", content = "continue natively" }
            }
        });
        var nativeResponse = JsonSerializer.Serialize(new
        {
            id = "resp_native_1",
            @object = "response",
            status = "completed",
            output = new object[]
            {
                new
                {
                    type = "reasoning",
                    id = "rs_native_1",
                    summary = new[] { new { type = "summary_text", text = "native reasoning" } },
                    encrypted_content = "enc_native_1"
                },
                new
                {
                    type = "function_call",
                    id = "fc_native_1",
                    call_id = "call_native_1",
                    name = "read_file",
                    arguments = "{\"path\":\"native.txt\"}"
                }
            }
        });
        Assert.True(store.TryStorePortableCompleted(
            nativeRequest, nativeResponse, streaming: false, "openai/gpt-5", "Bearer client-key", captureNativeToolReasoning: true));

        static string BuildContinuation(bool includeFourthTurn)
        {
            var items = new List<object>
            {
                new { type = "message", role = "user", content = "start" },
                new
                {
                    type = "reasoning",
                    id = "rs_vendor_1",
                    summary = new[] { new { type = "summary_text", text = "vendor reasoning" } },
                    encrypted_content = "enc_vendor_1"
                },
                new { type = "function_call", id = "fc_0", call_id = "call_0", name = "read_file", arguments = "{\"path\":\"one.txt\"}" },
                new { type = "function_call_output", id = "fco_0", call_id = "call_0", output = "one" },
                new { type = "function_call", id = "call_0", call_id = "call_0", name = "read_file", arguments = "{\"path\":\"two.txt\"}" },
                new { type = "function_call_output", id = "call_0", call_id = "call_0", output = "two" },
                new { type = "function_call", id = "fc_0", call_id = "call_0", name = "read_file", arguments = "{\"path\":\"three.txt\"}" },
                new { type = "function_call_output", id = "fco_0", call_id = "call_0", output = "three" },
                new
                {
                    type = "reasoning",
                    id = "rs_native_1",
                    summary = new[] { new { type = "summary_text", text = "native reasoning" } },
                    encrypted_content = "enc_native_1"
                },
                new { type = "function_call", id = "fc_native_1", call_id = "call_native_1", name = "read_file", arguments = "{\"path\":\"native.txt\"}" },
                new { type = "function_call_output", id = "fco_native_1", call_id = "call_native_1", output = "native" }
            };
            if (includeFourthTurn)
            {
                items.Add(new { type = "function_call", id = "fc_after", call_id = "call_after", name = "read_file", arguments = "{\"path\":\"after.txt\"}" });
                items.Add(new { type = "function_call_output", id = "fco_after", call_id = "call_after", output = "after" });
            }

            return JsonSerializer.Serialize(new
            {
                model = "openai/gpt-5",
                store = false,
                input = items
            });
        }

        var firstTurn = BuildContinuation(includeFourthTurn: false);
        var prepared = store.PreparePortableRequest(
            firstTurn,
            "openai/gpt-5",
            "Bearer client-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true);

        Assert.True(prepared.IsPortable);
        Assert.Equal(6, CountOccurrences(prepared.PortableRequestJson, "\"call_id\":\"call_0\""));

        using var upstreamDoc = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var upstreamInput = upstreamDoc.RootElement.GetProperty("input").EnumerateArray().ToArray();

        var reasonings = upstreamInput.Where(item => item.GetProperty("type").GetString() == "reasoning").ToArray();
        Assert.Single(reasonings);
        Assert.Equal("enc_native_1", reasonings[0].GetProperty("encrypted_content").GetString());

        var functionCalls = upstreamInput.Where(item => item.GetProperty("type").GetString() == "function_call").ToArray();
        var functionOutputs = upstreamInput.Where(item => item.GetProperty("type").GetString() == "function_call_output").ToArray();
        Assert.Equal(4, functionCalls.Length);
        Assert.Equal(4, functionOutputs.Length);

        Assert.Equal("call_0", functionCalls[0].GetProperty("call_id").GetString());
        Assert.Equal("call_0", functionOutputs[0].GetProperty("call_id").GetString());
        Assert.NotEqual("call_0", functionCalls[1].GetProperty("call_id").GetString());
        Assert.Equal(functionCalls[1].GetProperty("call_id").GetString(), functionOutputs[1].GetProperty("call_id").GetString());
        Assert.NotEqual("call_0", functionCalls[2].GetProperty("call_id").GetString());
        Assert.NotEqual(functionCalls[1].GetProperty("call_id").GetString(), functionCalls[2].GetProperty("call_id").GetString());
        Assert.Equal(functionCalls[2].GetProperty("call_id").GetString(), functionOutputs[2].GetProperty("call_id").GetString());
        Assert.Equal("call_native_1", functionCalls[3].GetProperty("call_id").GetString());
        Assert.Equal("call_native_1", functionOutputs[3].GetProperty("call_id").GetString());

        Assert.Equal(4, functionCalls.Select(x => x.GetProperty("call_id").GetString()).Distinct(StringComparer.Ordinal).Count());
        var itemIds = upstreamInput.Where(x => x.TryGetProperty("id", out _)).Select(x => x.GetProperty("id").GetString()).ToArray();
        Assert.Equal(itemIds.Length, itemIds.Distinct(StringComparer.Ordinal).Count());

        var nextTurn = BuildContinuation(includeFourthTurn: true);
        var preparedNext = store.PreparePortableRequest(
            nextTurn,
            "openai/gpt-5",
            "Bearer client-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true);
        Assert.True(preparedNext.IsPortable);
        using var nextDoc = JsonDocument.Parse(preparedNext.UpstreamRequestJson);
        var nextCalls = nextDoc.RootElement.GetProperty("input").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "function_call")
            .ToArray();
        Assert.Equal(functionCalls[0].GetProperty("call_id").GetString(), nextCalls[0].GetProperty("call_id").GetString());
        Assert.Equal(functionCalls[1].GetProperty("call_id").GetString(), nextCalls[1].GetProperty("call_id").GetString());
        Assert.Equal(functionCalls[2].GetProperty("call_id").GetString(), nextCalls[2].GetProperty("call_id").GetString());

        var normalized = LLMGateway.Server.OAuth.CodexResponsesRequestNormalizer.Normalize(prepared.UpstreamRequestJson);
        using var normalizedDoc = JsonDocument.Parse(normalized);
        var normalizedFcIds = normalizedDoc.RootElement.GetProperty("input").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "function_call")
            .Select(item => item.GetProperty("id").GetString())
            .ToArray();
        Assert.Equal(4, normalizedFcIds.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void PreparePortableRequest_AllowsInterleavedMultiOutputSequentialForeignRoundsSharingCallId()
    {
        var store = CreateStore();
        var vendorRequest = JsonSerializer.Serialize(new
        {
            model = "vendor/model",
            input = new object[] { new { type = "message", role = "user", content = "start" } }
        });
        var vendorResponse = JsonSerializer.Serialize(new
        {
            id = "resp_vendor_custom_1",
            @object = "response",
            status = "completed",
            output = new object[]
            {
                new { type = "custom_tool_call", id = "ctc_0", call_id = "call_0", name = "shell", input = "ls" }
            }
        });
        Assert.True(store.TryStorePortableCompleted(
            vendorRequest, vendorResponse, streaming: false, "vendor/model", "Bearer client-key", captureNativeToolReasoning: true));

        var request = JsonSerializer.Serialize(new
        {
            model = "openai/gpt-5",
            store = false,
            input = new object[]
            {
                new { type = "message", role = "user", content = "start" },
                new { type = "custom_tool_call", id = "ctc_0", call_id = "call_0", name = "shell", input = "ls" },
                new { type = "function_call", id = "fc_other", call_id = "call_other", name = "echo", arguments = "{}" },
                new { type = "function_call_output", id = "fco_other", call_id = "call_other", output = "ok" },
                new { type = "custom_tool_call_output", id = "ctco_1", call_id = "call_0", output = "part1" },
                new { type = "custom_tool_call_output", id = "ctco_2", call_id = "call_0", output = "part2" },
                new { type = "custom_tool_call", id = "ctc_0", call_id = "call_0", name = "shell", input = "pwd" },
                new { type = "custom_tool_call_output", id = "ctco_3", call_id = "call_0", output = "/tmp" }
            }
        });

        var prepared = store.PreparePortableRequest(
            request,
            "openai/gpt-5",
            "Bearer client-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true);

        Assert.True(prepared.IsPortable);
        using var doc = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var items = doc.RootElement.GetProperty("input").EnumerateArray().ToArray();
        var customCalls = items.Where(x => x.GetProperty("type").GetString() == "custom_tool_call").ToArray();
        var customOutputs = items.Where(x => x.GetProperty("type").GetString() == "custom_tool_call_output").ToArray();
        Assert.Equal(2, customCalls.Length);
        Assert.Equal(3, customOutputs.Length);
        Assert.Equal("call_0", customCalls[0].GetProperty("call_id").GetString());
        Assert.Equal("call_0", customOutputs[0].GetProperty("call_id").GetString());
        Assert.Equal("call_0", customOutputs[1].GetProperty("call_id").GetString());
        var round2CallId = customCalls[1].GetProperty("call_id").GetString();
        Assert.NotEqual("call_0", round2CallId);
        Assert.Equal(round2CallId, customOutputs[2].GetProperty("call_id").GetString());
    }

    [Theory]
    [InlineData("overlapping_unclosed")]
    [InlineData("trailing_missing_output")]
    [InlineData("output_before_first_call")]
    [InlineData("mismatched_second_output")]
    [InlineData("incomplete_second_group")]
    public void PreparePortableRequest_RejectsMalformedSequentialForeignToolRoundsFailClosed(string scenario)
    {
        var store = CreateStore();
        var vendorRequest = JsonSerializer.Serialize(new
        {
            model = "vendor/model",
            input = new object[] { new { type = "message", role = "user", content = "start" } }
        });
        var vendorResponse = JsonSerializer.Serialize(new
        {
            id = "resp_vendor_bad_1",
            @object = "response",
            status = "completed",
            output = new object[]
            {
                new { type = "function_call", id = "fc_0", call_id = "call_0", name = "read_file", arguments = "{}" }
            }
        });
        Assert.True(store.TryStorePortableCompleted(
            vendorRequest, vendorResponse, streaming: false, "vendor/model", "Bearer client-key", captureNativeToolReasoning: true));

        if (scenario == "incomplete_second_group")
        {
            var vendorResponse2 = JsonSerializer.Serialize(new
            {
                id = "resp_vendor_bad_2",
                @object = "response",
                status = "completed",
                output = new object[]
                {
                    new { type = "function_call", id = "fc_0_2", call_id = "call_0", name = "read_file", arguments = "{}" },
                    new { type = "function_call", id = "fc_missing", call_id = "call_missing", name = "read_file", arguments = "{}" }
                }
            });
            Assert.True(store.TryStorePortableCompleted(
                vendorRequest, vendorResponse2, streaming: false, "vendor/model", "Bearer client-key", captureNativeToolReasoning: true));
        }

        object[] inputItems = scenario switch
        {
            "overlapping_unclosed" => new object[]
            {
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call", id = "fc_2", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "ok" }
            },
            "trailing_missing_output" => new object[]
            {
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "ok" },
                new { type = "function_call", id = "fc_2", call_id = "call_0", name = "read_file", arguments = "{}" }
            },
            "output_before_first_call" => new object[]
            {
                new { type = "function_call_output", id = "fco_0", call_id = "call_0", output = "stale" },
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "ok" }
            },
            "mismatched_second_output" => new object[]
            {
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "ok" },
                new { type = "custom_tool_call", id = "ctc_2", call_id = "call_0", name = "shell", input = "ls" },
                new { type = "function_call_output", id = "fco_2", call_id = "call_0", output = "wrong" }
            },
            "incomplete_second_group" => new object[]
            {
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "ok" },
                new { type = "function_call", id = "fc_2", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_2", call_id = "call_0", output = "ok2" },
                new { type = "function_call", id = "fc_missing", call_id = "call_missing", name = "read_file", arguments = "{}" }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var request = JsonSerializer.Serialize(new
        {
            model = "openai/gpt-5",
            store = false,
            input = inputItems
        });

        var ex = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            request,
            "openai/gpt-5",
            "Bearer client-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true));
        Assert.Equal("native_tool_context_unavailable", ex.Code);
    }

    [Fact]
    public void PreparePortableRequest_RejectsDuplicateCallIdsWhenSelectedAndForeignRoutesConflictOrNativeReasoningUncached()
    {
        var storeWithConflict = CreateStore();
        var dummyReq = JsonSerializer.Serialize(new { model = "m", input = new[] { new { type = "message", role = "user", content = "hi" } } });
        Assert.True(storeWithConflict.TryStorePortableCompleted(
            dummyReq,
            JsonSerializer.Serialize(new
            {
                id = "resp_vendor_conflict",
                @object = "response",
                status = "completed",
                output = new object[] { new { type = "function_call", id = "fc_v", call_id = "call_0", name = "read_file", arguments = "{}" } }
            }),
            streaming: false,
            "vendor/model",
            "Bearer client-key",
            captureNativeToolReasoning: true));
        Assert.True(storeWithConflict.TryStorePortableCompleted(
            dummyReq,
            JsonSerializer.Serialize(new
            {
                id = "resp_native_conflict",
                @object = "response",
                status = "completed",
                output = new object[] { new { type = "function_call", id = "fc_n", call_id = "call_0", name = "read_file", arguments = "{}" } }
            }),
            streaming: false,
            "openai/gpt-5",
            "Bearer client-key",
            captureNativeToolReasoning: true));

        var conflictRequest = JsonSerializer.Serialize(new
        {
            model = "openai/gpt-5",
            store = false,
            input = new object[]
            {
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "1" },
                new { type = "function_call", id = "fc_2", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_2", call_id = "call_0", output = "2" }
            }
        });

        var conflictEx = Assert.Throws<ProtocolAdapterException>(() => storeWithConflict.PreparePortableRequest(
            conflictRequest,
            "openai/gpt-5",
            "Bearer client-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true));
        Assert.Equal("native_tool_context_unavailable", conflictEx.Code);

        var emptyStoreAfterRestart = CreateStore();
        var uncachedNativeDup = JsonSerializer.Serialize(new
        {
            model = "openai/gpt-5",
            store = false,
            input = new object[]
            {
                new
                {
                    type = "reasoning",
                    id = "rs_opaque",
                    summary = Array.Empty<object>(),
                    encrypted_content = "enc_native_lost_on_restart"
                },
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "1" },
                new { type = "function_call", id = "fc_2", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_2", call_id = "call_0", output = "2" }
            }
        });

        var uncachedEx = Assert.Throws<ProtocolAdapterException>(() => emptyStoreAfterRestart.PreparePortableRequest(
            uncachedNativeDup,
            "openai/gpt-5",
            "Bearer native-key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true));
        Assert.Equal("native_tool_context_unavailable", uncachedEx.Code);
    }

    [Fact]
    public void DisambiguatorAndPreparePaths_DisambiguateSequentialCallIdsWithoutMutatingOpaqueReasoningCalls()
    {
        var rawWithOpaque = JsonSerializer.Serialize(new
        {
            model = "openai/gpt-5",
            input = new object[]
            {
                new
                {
                    type = "reasoning",
                    id = "rs_first_party",
                    summary = Array.Empty<object>(),
                    encrypted_content = "enc_keep_intact"
                },
                new { type = "function_call", id = "fc_opaque_1", call_id = "call_opaque", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_opaque_1", call_id = "call_opaque", output = "1" },
                new { type = "function_call", id = "fc_opaque_2", call_id = "call_opaque", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_opaque_2", call_id = "call_opaque", output = "2" },
                new { type = "message", role = "user", content = "clear boundary" },
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "1" },
                new { type = "function_call", id = "fc_2", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_2", call_id = "call_0", output = "2" }
            }
        });

        var directDisambiguated = ResponsesToolRoundDisambiguator.DisambiguateRequestJson(rawWithOpaque);
        using var directDoc = JsonDocument.Parse(directDisambiguated);
        var directCalls = directDoc.RootElement.GetProperty("input").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "function_call")
            .ToArray();
        Assert.Equal("call_opaque", directCalls[0].GetProperty("call_id").GetString());
        Assert.Equal("call_opaque", directCalls[1].GetProperty("call_id").GetString());
        Assert.Equal("call_0", directCalls[2].GetProperty("call_id").GetString());
        Assert.NotEqual("call_0", directCalls[3].GetProperty("call_id").GetString());

        var store = CreateStore();
        var fullInputRequest = JsonSerializer.Serialize(new
        {
            model = "deepseek/deepseek-v4.1",
            input = new object[]
            {
                new { type = "message", role = "user", content = "start" },
                new { type = "function_call", id = "fc_1", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_0", output = "1" },
                new { type = "function_call", id = "fc_2", call_id = "call_0", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_2", call_id = "call_0", output = "2" }
            }
        });

        var portableFull = store.PreparePortableRequest(
            fullInputRequest,
            "deepseek/deepseek-v4.1",
            "Bearer deepseek-key",
            includeNativeToolReasoning: false,
            preserveNativeIfSameRoute: true);
        Assert.True(portableFull.IsPortable);

        using var portableFullDoc = JsonDocument.Parse(portableFull.UpstreamRequestJson);
        var fullCalls = portableFullDoc.RootElement.GetProperty("input").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "function_call")
            .ToArray();
        Assert.Equal("call_0", fullCalls[0].GetProperty("call_id").GetString());
        Assert.NotEqual("call_0", fullCalls[1].GetProperty("call_id").GetString());

        var baseRequest = JsonSerializer.Serialize(new
        {
            model = "vendor/model",
            input = new object[]
            {
                new { type = "message", role = "user", content = "turn 1" },
                new { type = "function_call", id = "fc_a", call_id = "call_dup", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_a", call_id = "call_dup", output = "a" }
            }
        });
        var baseResponse = JsonSerializer.Serialize(new
        {
            id = "resp_prev_dup",
            @object = "response",
            status = "completed",
            output = new object[]
            {
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "done" } } }
            }
        });
        Assert.True(store.TryStoreCompleted(
            baseRequest, baseResponse, streaming: false, "vendor/model", "Bearer vendor-key", allowNativeOnlyItems: true));

        var expandedContinuation = JsonSerializer.Serialize(new
        {
            model = "vendor/model",
            previous_response_id = "resp_prev_dup",
            input = new object[]
            {
                new { type = "function_call", id = "fc_b", call_id = "call_dup", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_b", call_id = "call_dup", output = "b" }
            }
        });

        var preparedStateless = store.PrepareRequest(
            expandedContinuation, "vendor/model", statelessUpstream: true, conversationPartition: "Bearer vendor-key");
        using var statelessDoc = JsonDocument.Parse(preparedStateless);
        var statelessCalls = statelessDoc.RootElement.GetProperty("input").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "function_call")
            .ToArray();
        var statelessOutputs = statelessDoc.RootElement.GetProperty("input").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "function_call_output")
            .ToArray();
        Assert.Equal(2, statelessCalls.Length);
        Assert.Equal("call_dup", statelessCalls[0].GetProperty("call_id").GetString());
        Assert.NotEqual("call_dup", statelessCalls[1].GetProperty("call_id").GetString());
        Assert.Equal(statelessCalls[1].GetProperty("call_id").GetString(), statelessOutputs[1].GetProperty("call_id").GetString());

        var standaloneDup = JsonSerializer.Serialize(new
        {
            model = "vendor/model",
            input = new object[]
            {
                new { type = "function_call", id = "fc_1", call_id = "call_dup", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_1", call_id = "call_dup", output = "1" },
                new { type = "function_call", id = "fc_2", call_id = "call_dup", name = "read_file", arguments = "{}" },
                new { type = "function_call_output", id = "fco_2", call_id = "call_dup", output = "2" }
            }
        });
        var preparedStandalone = store.PrepareRequest(standaloneDup, "vendor/model", statelessUpstream: true);
        using var standaloneDoc = JsonDocument.Parse(preparedStandalone);
        var standaloneCalls = standaloneDoc.RootElement.GetProperty("input").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "function_call")
            .ToArray();
        Assert.Equal("call_dup", standaloneCalls[0].GetProperty("call_id").GetString());
        Assert.NotEqual("call_dup", standaloneCalls[1].GetProperty("call_id").GetString());
    }
}

