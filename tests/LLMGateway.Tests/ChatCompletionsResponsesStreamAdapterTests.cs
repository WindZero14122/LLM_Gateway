using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Tests;

public sealed class ChatCompletionsResponsesStreamAdapterTests
{
    [Theory]
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    public void Empty_finish_does_not_drop_text_or_authorize_completion(string reason, bool finalStop)
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true, collectTrailingUsage: true);
        var events = new List<ServerSentEvent>();
        foreach (var text in new[] { "", "DS", "H_WORKBUDDY", "_OK" })
            events.AddRange(adapter.Convert(new ServerSentEvent(JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text }, finish_reason = reason } } }))));
        Assert.False(adapter.HasTrustedFinish);
        if (finalStop) events.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":8,"total_tokens":18}}""")));
        events.AddRange(adapter.Complete());
        Assert.Equal("DSH_WORKBUDDY_OK", string.Concat(events.Where(e => e.Event == "response.output_text.delta").Select(e => JsonDocument.Parse(e.Data).RootElement.GetProperty("delta").GetString())));
        Assert.Single(events, e => e.Event == (finalStop ? "response.completed" : "response.failed"));
        if (finalStop)
        {
            using var terminal = JsonDocument.Parse(events.Single(e => e.Event == "response.completed").Data);
            Assert.Equal("DSH_WORKBUDDY_OK", terminal.RootElement.GetProperty("response").GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        }
        else Assert.DoesNotContain(events, e => e.Event == "response.completed");
    }

    [Fact]
    public void Trailing_usage_is_included_in_the_single_completed_event()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true, collectTrailingUsage: true);
        _ = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}"));
        var finish = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}"));
        Assert.DoesNotContain(finish, item => item.Event == "response.completed");
        var events = adapter.Convert(new ServerSentEvent("{\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"total_tokens\":12,\"prompt_tokens_details\":{\"cached_tokens\":6}}}"));
        var terminal = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(terminal.Data);
        var usage = json.RootElement.GetProperty("response").GetProperty("usage");
        Assert.Equal(10, usage.GetProperty("input_tokens").GetInt64());
        Assert.Equal(6, usage.GetProperty("input_tokens_details").GetProperty("cached_tokens").GetInt64());
        Assert.Empty(adapter.Convert(new ServerSentEvent("[DONE]")));
        Assert.Empty(adapter.Complete());
    }

    [Theory]
    [InlineData("stop", "response.completed")]
    [InlineData("length", "response.incomplete")]
    [InlineData("content_filter", "response.incomplete")]
    public void Finish_reason_is_preserved_when_no_usage_chunk_arrives(string reason, string expected)
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true, collectTrailingUsage: true);
        _ = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"content\":\"partial\"},\"finish_reason\":\"" + reason + "\"}]}"));
        var terminal = Assert.Single(adapter.Complete(), item => item.Event == expected);
        if (expected == "response.incomplete") Assert.Contains(reason, terminal.Data, StringComparison.Ordinal);
        Assert.Empty(adapter.Complete());
    }

    [Fact]
    public void Chat_text_chunks_become_responses_delta_and_completed_events()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"id\":\"chatcmpl_1\",\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"hello\"},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}")))
            .ToArray();

        Assert.Contains(events, item => item.Event == "response.output_text.delta");
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        Assert.Equal("completed", json.RootElement.GetProperty("response").GetProperty("status").GetString());
        Assert.Contains("hello", completed.Data, StringComparison.Ordinal);
        var response = json.RootElement.GetProperty("response");
        var content = response.GetProperty("output")[0].GetProperty("content")[0];
        Assert.Equal("output_text", content.GetProperty("type").GetString());
        Assert.Equal("hello", content.GetProperty("text").GetString());
        using var roundTrip = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesToChatCompletions(response.GetRawText(), "public-model"));
        Assert.Equal("hello", roundTrip.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public void Message_item_id_uses_msg_prefix_and_stays_stable_when_upstream_response_id_changes()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("""{"id":"resp-upstream-1","choices":[{"delta":{"content":"hello"},"finish_reason":null}]}""")))
            .Concat(adapter.Convert(new ServerSentEvent("""{"id":"resp-upstream-2","choices":[{"delta":{"content":" world"},"finish_reason":null}]}""")))
            .Concat(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"stop"}]}""")))
            .ToArray();

        var added = Assert.Single(events, item => item.Event == "response.output_item.added");
        using var addedJson = JsonDocument.Parse(added.Data);
        var messageId = addedJson.RootElement.GetProperty("item").GetProperty("id").GetString();
        Assert.StartsWith("msg_", messageId, StringComparison.Ordinal);

        var deltas = events.Where(item => item.Event == "response.output_text.delta")
            .Select(item =>
            {
                using var json = JsonDocument.Parse(item.Data);
                return json.RootElement.GetProperty("item_id").GetString();
            })
            .ToArray();
        Assert.Equal(new[] { messageId, messageId }, deltas);

        var messageDone = Assert.Single(events, item => item.Event == "response.output_item.done" && item.Data.Contains("\"message\"", StringComparison.Ordinal));
        using var doneJson = JsonDocument.Parse(messageDone.Data);
        Assert.Equal(messageId, doneJson.RootElement.GetProperty("item").GetProperty("id").GetString());

        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var completedJson = JsonDocument.Parse(completed.Data);
        Assert.Equal("resp-upstream-2", completedJson.RootElement.GetProperty("response").GetProperty("id").GetString());
        Assert.Equal(messageId, completedJson.RootElement.GetProperty("response").GetProperty("output")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void Trusted_finish_is_required_for_Antigravity_done_and_eof()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true);
        _ = adapter.Start();
        _ = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"content":"partial"},"finish_reason":null}]}"""));

        var failed = adapter.Convert(new ServerSentEvent("[DONE]"));

        var terminal = Assert.Single(failed, item => item.Event == "response.failed");
        using var json = JsonDocument.Parse(terminal.Data);
        Assert.Equal("upstream_stream_incomplete", json.RootElement.GetProperty("response").GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(adapter.Complete());

        var eofAdapter = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true);
        _ = eofAdapter.Start();
        var eof = eofAdapter.Complete();
        Assert.Equal("response.failed", Assert.Single(eof).Event);
    }

    [Fact]
    public void Trusted_finish_completes_without_done_and_incomplete_reasons_stay_incomplete()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true);
        var events = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}"""));
        Assert.Contains(events, item => item.Event == "response.completed");
        Assert.Empty(adapter.Convert(new ServerSentEvent("[DONE]")));

        var limited = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true);
        var incompleteEvents = limited.Convert(new ServerSentEvent("""{"choices":[{"delta":{"content":"partial"},"finish_reason":"length"}]}"""));
        var incomplete = Assert.Single(incompleteEvents, item => item.Event == "response.incomplete");
        using var json = JsonDocument.Parse(incomplete.Data);
        var response = json.RootElement.GetProperty("response");
        Assert.Equal("incomplete", response.GetProperty("status").GetString());
        Assert.Equal("length", response.GetProperty("incomplete_details").GetProperty("reason").GetString());
    }

    [Fact]
    public void Antigravity_multiple_tool_chunks_wait_for_finish_reason()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m", requireTrustedFinish: true);
        _ = adapter.Start();
        var first = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"first"}}]},"finish_reason":null}]}"""));
        var second = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":1,"id":"call_b","function":{"name":"second"}}]},"finish_reason":null}]}"""));

        Assert.DoesNotContain(first.Concat(second), item => item.Event is "response.completed" or "response.failed");
        var final = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""));
        Assert.Contains(final, item => item.Event == "response.completed");
    }

    [Fact]
    public void Chat_sse_with_null_error_preserves_text_delta_and_usage()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("""
                {"id":"chatcmpl_null_error","error":null,"choices":[{"delta":{"role":"assistant","content":"hello"},"finish_reason":null}]}
                """)))
            .Concat(adapter.Convert(new ServerSentEvent("""
                {"error":null,"choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}
                """)))
            .Concat(adapter.Convert(new ServerSentEvent("""
                {"error":null,"choices":[{"delta":{},"finish_reason":"stop"}]}
                """)))
            .ToArray();

        Assert.False(adapter.HasError);
        Assert.Contains(events, item => item.Event == "response.output_text.delta" && item.Data.Contains("hello", StringComparison.Ordinal));
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var response = json.RootElement.GetProperty("response");
        Assert.Equal("completed", response.GetProperty("status").GetString());
        Assert.Equal(3, response.GetProperty("usage").GetProperty("input_tokens").GetInt32());
        Assert.Equal(2, response.GetProperty("usage").GetProperty("output_tokens").GetInt32());
        Assert.Equal(5, response.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public void Array_content_parts_become_an_assistant_message()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("""
                {"choices":[{"delta":{"role":"assistant","content":[{"type":"text","text":"{\"outcome\":\"allow\"}"}]},"finish_reason":null}]}
                """)))
            .Concat(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"stop"}]}""")))
            .ToArray();

        var messageDone = Assert.Single(events, item => item.Event == "response.output_item.done" && item.Data.Contains("\"message\"", StringComparison.Ordinal));
        using var messageDoneJson = JsonDocument.Parse(messageDone.Data);
        Assert.Equal("{\"outcome\":\"allow\"}", messageDoneJson.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        var messageId = messageDoneJson.RootElement.GetProperty("item").GetProperty("id").GetString();
        Assert.StartsWith("msg_", messageId, StringComparison.Ordinal);

        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var message = Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal(messageId, message.GetProperty("id").GetString());
        Assert.Equal("message", message.GetProperty("type").GetString());
        Assert.Equal("{\"outcome\":\"allow\"}", message.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Reasoning_only_review_response_still_carries_an_assistant_message()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model", failEmptyCompletion: true);
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("""
                {"choices":[{"delta":{"role":"assistant","reasoning_content":"{\"outcome\":\"allow\"}"},"finish_reason":null}]}
                """)))
            .Concat(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"stop"}]}""")))
            .ToArray();

        var messageDone = Assert.Single(events, item => item.Event == "response.output_item.done" && item.Data.Contains("\"message\"", StringComparison.Ordinal));
        using var messageDoneJson = JsonDocument.Parse(messageDone.Data);
        Assert.Equal("{\"outcome\":\"allow\"}", messageDoneJson.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());

        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var message = Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal("{\"outcome\":\"allow\"}", message.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Empty_successful_turn_does_not_claim_completion_without_output()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model", failEmptyCompletion: true);
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"stop"}]}""")))
            .ToArray();

        Assert.True(adapter.HasError);
        var failed = Assert.Single(events, item => item.Event == "response.failed");
        Assert.Contains("without text or a tool call", failed.Data, StringComparison.Ordinal);
    }

    [Fact]
    public void Tool_finish_without_a_tool_item_fails_without_a_completion()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""));

        Assert.True(adapter.HasError);
        var failed = Assert.Single(events, item => item.Event == "response.failed");
        Assert.Contains("without a tool item", failed.Data, StringComparison.Ordinal);
        Assert.DoesNotContain(events, item => item.Event == "response.completed");
        Assert.Empty(adapter.Complete());
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    public void Incomplete_tool_finish_keeps_tools_in_progress_without_item_done(string reason)
    {
        var names = new ResponsesToolNameMap();
        names.Add(null, "exec_command", isCustom: false);
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model", names);
        var events = adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_partial","function":{"name":"exec_command","arguments":"{\"cmd\":"}}]},"finish_reason":null}]}"""));
        events = events.Concat(adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{},"finish_reason":""" + JsonSerializer.Serialize(reason) + """}]}"""))).ToArray();

        Assert.False(adapter.HasError);
        var incomplete = Assert.Single(events, item => item.Event == "response.incomplete");
        Assert.DoesNotContain(events, item => item.Event == "response.function_call_arguments.done");
        Assert.DoesNotContain(events, item => item.Event == "response.output_item.done");
        using var json = JsonDocument.Parse(incomplete.Data);
        var call = Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal("in_progress", call.GetProperty("status").GetString());
    }

    [Fact]
    public void Completed_function_finish_with_partial_arguments_fails_before_item_done()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_partial","function":{"name":"exec_command","arguments":"{\"cmd\":\"echo hi\""}}]},"finish_reason":"tool_calls"}]}"""));

        Assert.True(adapter.HasError);
        Assert.Single(events, item => item.Event == "response.failed");
        Assert.DoesNotContain(events, item => item.Event == "response.function_call_arguments.done");
        Assert.DoesNotContain(events, item => item.Event == "response.output_item.done");
        Assert.DoesNotContain(events, item => item.Event == "response.completed");
    }

    [Fact]
    public void Empty_tool_arguments_still_complete()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_empty","function":{"name":"lookup"}}]},"finish_reason":"tool_calls"}]}"""));

        Assert.False(adapter.HasError);
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var call = Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal(string.Empty, call.GetProperty("arguments").GetString());
    }

    [Fact]
    public void Normal_tool_finish_accepts_complete_non_object_json_arguments()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_array","function":{"name":"legacy_tool","arguments":"[1]"}}]},"finish_reason":"tool_calls"}]}"""));

        Assert.False(adapter.HasError);
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var call = Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal("[1]", call.GetProperty("arguments").GetString());
    }

    [Fact]
    public void Normal_custom_tool_finish_accepts_freeform_input()
    {
        var names = new ResponsesToolNameMap();
        names.Add(null, "exec", isCustom: true);
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model", names);
        var events = adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_custom","function":{"name":"gateway_tool_0","arguments":"loose text"}}]},"finish_reason":"tool_calls"}]}"""));

        Assert.False(adapter.HasError);
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var call = Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal("custom_tool_call", call.GetProperty("type").GetString());
        Assert.Equal("loose text", call.GetProperty("input").GetString());
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    public void Incomplete_tool_finish_does_not_complete_valid_tool_arguments(string reason)
    {
        var names = new ResponsesToolNameMap();
        names.Add(null, "exec_command", isCustom: false);
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model", names);
        var events = adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_valid","function":{"name":"exec_command","arguments":"{\"cmd\":\"echo hi\"}"}}]},"finish_reason":""" + JsonSerializer.Serialize(reason) + """}]}"""));

        Assert.False(adapter.HasError);
        var incomplete = Assert.Single(events, item => item.Event == "response.incomplete");
        Assert.DoesNotContain(events, item => item.Event == "response.function_call_arguments.done");
        Assert.DoesNotContain(events, item => item.Event == "response.output_item.done");
        using var json = JsonDocument.Parse(incomplete.Data);
        var call = Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal("in_progress", call.GetProperty("status").GetString());
        Assert.Equal(reason, json.RootElement.GetProperty("response").GetProperty("incomplete_details").GetProperty("reason").GetString());
    }

    [Fact]
    public void Incomplete_custom_tool_does_not_publish_or_parse_its_input()
    {
        var names = new ResponsesToolNameMap();
        names.Add(null, "exec", isCustom: true);
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model", names);
        var events = adapter.Convert(new ServerSentEvent(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_custom","function":{"name":"gateway_tool_0","arguments":"loose text"}}]},"finish_reason":"content_filter"}]}"""));

        Assert.False(adapter.HasError);
        var incomplete = Assert.Single(events, item => item.Event == "response.incomplete");
        Assert.DoesNotContain(events, item => item.Event == "response.output_item.done");
        using var json = JsonDocument.Parse(incomplete.Data);
        Assert.Equal("in_progress", Assert.Single(json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray()).GetProperty("status").GetString());
    }

    [Fact]
    public void Length_text_response_remains_incomplete()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"content":"partial text"},"finish_reason":"length"}]}"""));

        Assert.False(adapter.HasError);
        var incomplete = Assert.Single(events, item => item.Event == "response.incomplete");
        using var json = JsonDocument.Parse(incomplete.Data);
        Assert.Equal("length", json.RootElement.GetProperty("response").GetProperty("incomplete_details").GetProperty("reason").GetString());
    }

    [Fact]
    public void Chat_sse_with_non_null_error_emits_failed_response()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Convert(new ServerSentEvent("""
            {"error":{"message":"upstream failed","type":"server_error"},"choices":[]}
            """));

        Assert.True(adapter.HasError);
        var failed = Assert.Single(events, item => item.Event == "response.failed");
        using var json = JsonDocument.Parse(failed.Data);
        var response = json.RootElement.GetProperty("response");
        Assert.Equal("failed", response.GetProperty("status").GetString());
        Assert.Equal("upstream failed", response.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void Chat_function_chunks_become_responses_function_events()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        _ = adapter.Start();
        var added = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"lookup\"}}]},\"finish_reason\":null}]}"));
        var delta = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"id\\\":1}\"}}]},\"finish_reason\":null}]}"));

        Assert.DoesNotContain(added, item => item.Event == "response.output_item.added");
        Assert.Contains(delta, item => item.Event == "response.output_item.added");
        Assert.Contains(delta, item => item.Event == "response.function_call_arguments.delta");
    }

    [Fact]
    public void Chat_function_thought_signature_is_preserved_on_the_responses_item()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("gemini-3-pro");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_signed","type":"function","extra_content":{"google":{"thought_signature":"AQIDBA=="}},"function":{"name":"glob","arguments":"{}"}}]},"finish_reason":null}]}""")))
            .Concat(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""")))
            .ToArray();

        var added = Assert.Single(events, item => item.Event == "response.output_item.added");
        using var addedJson = JsonDocument.Parse(added.Data);
        Assert.Equal("AQIDBA==", addedJson.RootElement.GetProperty("item").GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());

        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var completedJson = JsonDocument.Parse(completed.Data);
        var call = Assert.Single(completedJson.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.Equal("AQIDBA==", call.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
    }

    [Fact]
    public void A_tool_call_turn_carries_no_empty_assistant_message()
    {
        // DeepSeek and SiliconFlow open their stream with `content: null`, which
        // used to register an empty message item ahead of the function call; the
        // first-party platform never returns that shape.
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":null},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"exec_command\",\"arguments\":\"{\\\"cmd\\\":\\\"echo hi\\\"}\"}}]},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}")))
            .ToArray();

        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var output = json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray().ToArray();

        var call = Assert.Single(output);
        Assert.Equal("function_call", call.GetProperty("type").GetString());
        Assert.Equal("exec_command", call.GetProperty("name").GetString());
        Assert.DoesNotContain(events, item => item.Event == "response.output_text.delta");
    }

    [Fact]
    public void Text_before_a_tool_call_still_registers_one_message_item()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"content\":\"thinking out loud\"},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"exec_command\"}}]},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}")))
            .ToArray();

        Assert.Equal(1, events.Count(item => item.Event == "response.output_item.added" && item.Data.Contains("\"message\"", StringComparison.Ordinal)));
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var kinds = json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray()
            .Select(item => item.GetProperty("type").GetString())
            .ToArray();
        Assert.Equal(new[] { "message", "function_call" }, kinds);
        Assert.Contains("thinking out loud", completed.Data, StringComparison.Ordinal);
    }

    [Fact]
    public void Split_tool_name_is_not_published_empty_and_namespace_is_restored()
    {
        var names = new ResponsesToolNameMap();
        names.Add("multi_agent_v1", "spawn_agent", false);
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model", names);
        _ = adapter.Start();
        var first = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\"}]},\"finish_reason\":null}]}"));
        Assert.DoesNotContain(first, item => item.Event == "response.output_item.added");

        var second = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"gateway_tool_0\",\"arguments\":\"{}\"}}]},\"finish_reason\":null}]}"));
        var added = Assert.Single(second, item => item.Event == "response.output_item.added");
        using var addedJson = JsonDocument.Parse(added.Data);
        var item = addedJson.RootElement.GetProperty("item");
        Assert.Equal("spawn_agent", item.GetProperty("name").GetString());
        Assert.Equal("multi_agent_v1", item.GetProperty("namespace").GetString());

        var finished = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}"));
        Assert.Contains(finished, e => e.Event == "response.function_call_arguments.done");
        Assert.Contains(finished, e => e.Event == "response.output_item.done");
    }

    [Fact]
    public void Interleaved_tool_calls_keep_their_own_output_indices()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m");
        _ = adapter.Start();
        _ = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"function\":{\"name\":\"a\"}},{\"index\":1,\"id\":\"call_b\",\"function\":{\"name\":\"b\"}}]},\"finish_reason\":null}]}"));
        var deltas = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{}\"}},{\"index\":1,\"function\":{\"arguments\":\"{}\"}}]},\"finish_reason\":null}]}"));
        var indices = deltas.Where(e => e.Event == "response.function_call_arguments.delta")
            .Select(e => JsonDocument.Parse(e.Data).RootElement.GetProperty("output_index").GetInt32()).ToArray();
        Assert.Equal(new[] { 0, 1 }, indices);
    }

    [Fact]
    public void Fragmented_alias_never_publishes_an_incomplete_tool_name()
    {
        var names = new ResponsesToolNameMap();
        var tool = names.Add("workspace", "lookup", isCustom: false);
        Assert.Equal("gateway_tool_0", tool.ChatName);
        var adapter = new ChatCompletionsResponsesStreamAdapter("model", names);

        var first = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_lookup","function":{"name":"gateway_"}}]}}]}"""));
        Assert.DoesNotContain(first, item => item.Event == "response.output_item.added");
        var second = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"tool_0","arguments":"{}"}}]}}]}"""));
        var final = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""));
        foreach (var item in new[]
                 {
                     Assert.Single(second, item => item.Event == "response.output_item.added"),
                     Assert.Single(final, item => item.Event == "response.output_item.done")
                 })
        {
            using var document = JsonDocument.Parse(item.Data);
            var call = document.RootElement.GetProperty("item");
            Assert.Equal("lookup", call.GetProperty("name").GetString());
            Assert.Equal("workspace", call.GetProperty("namespace").GetString());
            Assert.Equal("call_lookup", call.GetProperty("call_id").GetString());
        }
    }

    [Fact]
    public void Text_events_keep_the_message_index_when_a_tool_was_emitted_first()
    {
        var names = new ResponsesToolNameMap();
        names.Add(null, "lookup", isCustom: false);
        var adapter = new ChatCompletionsResponsesStreamAdapter("model", names);
        var tool = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_lookup","function":{"name":"lookup","arguments":"{}"}}]}}]}"""));
        var text = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"content":"text follows tool"}}]}"""));
        var final = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""));

        using var toolAdded = JsonDocument.Parse(Assert.Single(tool, item => item.Event == "response.output_item.added").Data);
        Assert.Equal(0, toolAdded.RootElement.GetProperty("output_index").GetInt32());
        using var messageAdded = JsonDocument.Parse(Assert.Single(text, item => item.Event == "response.output_item.added").Data);
        using var messageDelta = JsonDocument.Parse(Assert.Single(text, item => item.Event == "response.output_text.delta").Data);
        using var messageDone = JsonDocument.Parse(Assert.Single(final,
            item => item.Event == "response.output_item.done" && item.Data.Contains("text follows tool", StringComparison.Ordinal)).Data);
        foreach (var message in new[] { messageAdded, messageDelta, messageDone })
            Assert.Equal(1, message.RootElement.GetProperty("output_index").GetInt32());
    }

    [Fact]
    public void Tool_call_waits_for_id_even_if_name_arrives_first()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("m");
        _ = adapter.Start();
        var first = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"lookup\"}}]},\"finish_reason\":null}]}"));
        Assert.DoesNotContain(first, e => e.Event == "response.output_item.added");
        var second = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"arguments\":\"{}\"}}]},\"finish_reason\":null}]}"));
        var added = Assert.Single(second, e => e.Event == "response.output_item.added");
        Assert.Contains("\"call_id\":\"call_1\"", added.Data, StringComparison.Ordinal);
    }
    [Fact]
    public void Chat_function_tool_call_emits_fc_item_id_while_keeping_original_call_id()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1580296\",\"function\":{\"name\":\"exec_command\",\"arguments\":\"{}\"}}]},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}")))
            .ToArray();

        var added = Assert.Single(events, item => item.Event == "response.output_item.added");
        using var addedJson = JsonDocument.Parse(added.Data);
        var item = addedJson.RootElement.GetProperty("item");
        Assert.StartsWith("fc_", item.GetProperty("id").GetString()!);
        Assert.Equal("call_1580296", item.GetProperty("call_id").GetString());

        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var completedJson = JsonDocument.Parse(completed.Data);
        var call = Assert.Single(completedJson.RootElement.GetProperty("response").GetProperty("output").EnumerateArray());
        Assert.StartsWith("fc_", call.GetProperty("id").GetString()!);
        Assert.Equal("call_1580296", call.GetProperty("call_id").GetString());
    }
}
