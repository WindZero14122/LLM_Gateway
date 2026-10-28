using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;
using Xunit;

namespace LLMGateway.Tests;

/// <summary>
/// Codex remote compaction v2 on a third-party route: the Gateway summarizes with
/// the routed model, mints the single compaction item Codex requires, and decodes
/// it back into a user message when the client replays it.
/// </summary>
public sealed class CodexCompactionTests
{
    private const string CompactionTurn = """
        {
          "model":"DeepSeek/DeepSeek-V4.1-Flash",
          "instructions":"be brief",
          "input":[
            {"type":"message","role":"user","content":[{"type":"input_text","text":"do the thing"}]},
            {"type":"compaction_trigger"}
          ],
          "tools":[{"type":"function","name":"exec_command","parameters":{"type":"object"}}],
          "tool_choice":"auto",
          "parallel_tool_calls":true,
          "text":{"format":{"type":"json_schema","name":"s","schema":{"type":"object"}}},
          "stream":true,
          "store":false,
          "client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"compaction\",\"compaction\":{\"trigger\":\"auto\",\"implementation\":\"responses_compaction_v2\"}}"}
        }
        """;

    [Fact]
    public void IsCompactionTurn_recognizes_the_trigger_item()
    {
        Assert.True(CodexCompaction.IsCompactionTurn(CompactionTurn));
        Assert.True(CodexCompaction.IsCompactionTurn("""
            {"model":"m","input":[{"type":"message","role":"user","content":"hi"},{"type":"compaction_trigger"}]}
            """));
    }

    [Fact]
    public void IsCompactionTurn_recognizes_the_turn_metadata_without_the_trigger()
    {
        Assert.True(CodexCompaction.IsCompactionTurn("""
            {"model":"m","input":"hi","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"compaction\"}"}}
            """));
    }

    [Fact]
    public void IsCompactionTurn_ignores_an_ordinary_turn()
    {
        Assert.False(CodexCompaction.IsCompactionTurn("""
            {"model":"m","input":"hi","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\"}"}}
            """));
        Assert.False(CodexCompaction.IsCompactionTurn("{\"model\":\"m\",\"input\":\"hi\"}"));
    }

    [Fact]
    public void PrepareUpstreamRequest_turns_the_turn_into_a_plain_summarizer_call()
    {
        var prepared = JsonNode.Parse(CodexCompaction.PrepareUpstreamRequest(CompactionTurn))!.AsObject();

        Assert.False(prepared["stream"]!.GetValue<bool>());
        Assert.False(prepared.ContainsKey("tools"));
        Assert.False(prepared.ContainsKey("tool_choice"));
        Assert.False(prepared.ContainsKey("parallel_tool_calls"));
        Assert.False(prepared.ContainsKey("text"));
        Assert.False(prepared.ContainsKey("client_metadata"));
        Assert.Equal("be brief", prepared["instructions"]!.GetValue<string>());

        var input = prepared["input"]!.AsArray();
        Assert.Equal(2, input.Count);
        Assert.Equal("message", input[0]!["type"]!.GetValue<string>());
        Assert.Contains(
            "CONTEXT CHECKPOINT COMPACTION",
            input[1]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void PrepareUpstreamRequest_can_force_streaming_for_first_party_summary_collection()
    {
        var prepared = JsonNode.Parse(CodexCompaction.PrepareUpstreamRequest(CompactionTurn, forceStreaming: true))!.AsObject();

        Assert.True(prepared["stream"]!.GetValue<bool>());
        Assert.False(prepared.ContainsKey("tools"));
    }

    [Fact]
    public void PrepareUpstreamRequest_appends_the_prompt_when_metadata_marks_string_input_as_compaction()
    {
        const string request = """{"model":"m","input":"summarize this conversation","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"compaction\"}"}}""";

        var prepared = JsonNode.Parse(CodexCompaction.PrepareUpstreamRequest(request))!.AsObject();
        var input = prepared["input"]!.AsArray();

        Assert.Equal(2, input.Count);
        Assert.Equal("summarize this conversation", input[0]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>());
        Assert.Contains("CONTEXT CHECKPOINT COMPACTION", input[1]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_summarizer_responses_are_not_eligible_for_compaction_relay()
    {
        Assert.False(CodexCompaction.IsSuccessfulSummarizerResponse(
            """{"status":"failed","error":{"message":"upstream rejected the request"},"output":[]}""",
            streaming: false));
        Assert.False(CodexCompaction.IsSuccessfulSummarizerResponse(
            "event: response.failed\ndata: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\"}}\n\n",
            streaming: true));
        Assert.False(CodexCompaction.IsSuccessfulSummarizerResponse(
            "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n",
            streaming: true));
        Assert.False(CodexCompaction.IsSuccessfulSummarizerResponse(
            "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\nevent: response.failed\ndata: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\"}}\n\n",
            streaming: true));
        Assert.False(CodexCompaction.IsSuccessfulSummarizerResponse(
            "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"incomplete\"}}\n\n",
            streaming: true));
        Assert.False(CodexCompaction.IsSuccessfulSummarizerResponse(
            """{"error":null,"output":[]}""",
            streaming: false));
        Assert.True(CodexCompaction.IsSuccessfulSummarizerResponse(
            "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n",
            streaming: true));
        Assert.True(CodexCompaction.IsSuccessfulSummarizerResponse(
            """{"status":"completed","error":null,"output":[]}""",
            streaming: false));
    }

    [Theory]
    [InlineData("error")]
    [InlineData("response.incomplete")]
    [InlineData("response.failed")]
    public void Rejects_stream_errors_even_when_they_arrive_after_response_completed(string terminalType)
    {
        var completedData = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new { status = "completed" },
        });
        var terminalData = JsonSerializer.Serialize(new
        {
            type = terminalType,
            response = new { status = "failed" },
        });
        var stream = $"event: response.completed\ndata: {completedData}\n\nevent: {terminalType}\ndata: {terminalData}\n\n";

        Assert.False(CodexCompaction.IsSuccessfulSummarizerResponse(stream, streaming: true));
    }

    [Fact]
    public void Summaries_round_trip_through_the_gateway_envelope()
    {
        const string summary = "Progress: built the thing. Next: test it.";

        var encoded = CodexCompactionText.Encode(summary);

        Assert.StartsWith(CodexCompactionText.EnvelopePrefix, encoded, StringComparison.Ordinal);
        Assert.Equal(summary, CodexCompactionText.Decode(encoded));

        var replayText = CodexCompactionText.ToReplayText(encoded);
        Assert.Contains(summary, replayText, StringComparison.Ordinal);
        Assert.StartsWith(CodexCompactionText.SummaryPrefix, replayText, StringComparison.Ordinal);
    }

    [Fact]
    public void To_replay_text_rejects_opaque_or_malformed_compaction_content()
    {
        const string openAiBlob = "gAAAAABqtrgoxwbaJOYhXn2V-ELcQseJN3_LF-kXM";

        Assert.Null(CodexCompactionText.Decode(openAiBlob));
        Assert.Throws<FormatException>(() => CodexCompactionText.ToReplayText(openAiBlob));
        Assert.Throws<FormatException>(() => CodexCompactionText.ToReplayText("lgw1:not-base64"));
    }

    [Fact]
    public void Responses_request_forwards_a_replayed_summary_to_the_routed_model()
    {
        // Regression: a compaction item arriving in the request itself (rather
        // than through history expansion) was treated as droppable state, so the
        // routed model silently lost the compacted history.
        const string summary = "SUMMARY-SENTINEL: stored PASSCODE-ZEBRA-88.";
        var envelope = "lgw1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(summary));

        var request = new JsonObject
        {
            ["model"] = "m",
            ["input"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "user",
                    ["content"] = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = "keep going" } },
                },
                new JsonObject { ["type"] = "compaction", ["id"] = "cmp_1", ["encrypted_content"] = envelope },
            },
        };

        using var document = JsonDocument.Parse(
            OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request.ToJsonString(), "m"));
        var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();

        Assert.Equal(2, messages.Length);
        var summaryMessage = messages[1];
        Assert.Equal("user", summaryMessage.GetProperty("role").GetString());
        var text = summaryMessage.GetProperty("content").GetString()!;
        Assert.Contains(summary, text, StringComparison.Ordinal);
        Assert.StartsWith(CodexCompactionText.SummaryPrefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain(CodexCompactionText.EnvelopePrefix, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Protocol_adapter_rejects_an_opaque_compaction_instead_of_fabricating_history()
    {
        var request = new JsonObject
        {
            ["model"] = "m",
            ["input"] = new JsonArray
            {
                new JsonObject { ["type"] = "compaction", ["id"] = "cmp_1", ["encrypted_content"] = "gAAAAABqtrgoxwbaJOYhXn2V" },
            },
        };

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request.ToJsonString(), "m"));
        Assert.Equal("opaque_compaction_not_portable", exception.Code);
    }

    [Fact]
    public void Build_emits_exactly_one_compaction_item_for_a_streaming_turn()
    {
        const string upstream = """
            {"id":"chatcmpl-1","object":"response","status":"completed","model":"deepseek","output":[
              {"type":"message","id":"m1","role":"assistant","content":[{"type":"output_text","text":"  Handoff summary text.  "}]}
            ],"usage":{"prompt_tokens":40,"completion_tokens":2,"total_tokens":42}}
            """;

        Assert.True(CodexCompactionRelay.TryBuild(
            upstream, upstreamStreaming: false, downstreamStreaming: true, publicModelId: "DeepSeek/DeepSeek-V4.1-Flash",
            out var payload, out var error), error);
        Assert.NotNull(payload);

        Assert.True(payload.Streaming);
        Assert.Contains("event: response.completed", payload.ResponsePayload, StringComparison.Ordinal);

        var item = Assert.Single(CompactionItems(payload.ResponsePayload, streaming: true));
        Assert.Equal("Handoff summary text.", CodexCompactionText.Decode(item["encrypted_content"]!.GetValue<string>()));
        Assert.NotNull(item["id"]);

        // Codex's response parser rejects a completed event whose usage omits any
        // of the three token counters.
        using var completed = JsonDocument.Parse(CompletedEventData(payload.ResponsePayload));
        var usage = completed.RootElement.GetProperty("response").GetProperty("usage");
        Assert.Equal(40, usage.GetProperty("input_tokens").GetInt64());
        Assert.Equal(2, usage.GetProperty("output_tokens").GetInt64());
        Assert.Equal(42, usage.GetProperty("total_tokens").GetInt64());
    }

    [Fact]
    public void Build_zero_fills_a_usage_counter_the_upstream_omitted()
    {
        const string upstream = """
            {"id":"chatcmpl-1","object":"response","status":"completed","output":[
              {"type":"message","id":"m1","role":"assistant","content":[{"type":"output_text","text":"Summary"}]}
            ],"usage":{"total_tokens":9}}
            """;

        Assert.True(CodexCompactionRelay.TryBuild(
            upstream, upstreamStreaming: false, downstreamStreaming: true, publicModelId: "m",
            out var payload, out var error), error);
        Assert.NotNull(payload);

        using var completed = JsonDocument.Parse(CompletedEventData(payload.ResponsePayload));
        var usage = completed.RootElement.GetProperty("response").GetProperty("usage");
        Assert.Equal(0, usage.GetProperty("input_tokens").GetInt64());
        Assert.Equal(0, usage.GetProperty("output_tokens").GetInt64());
        Assert.Equal(9, usage.GetProperty("total_tokens").GetInt64());
    }

    [Fact]
    public void Build_emits_exactly_one_compaction_item_for_a_unary_turn()
    {
        const string upstream = """
            {"id":"resp-1","object":"response","status":"completed","model":"deepseek","output":[
              {"type":"message","id":"m1","role":"assistant","content":[{"type":"output_text","text":"Summary A"}]},
              {"type":"message","id":"m2","role":"assistant","content":[{"type":"output_text","text":"and B"}]}
            ]}
            """;

        Assert.True(CodexCompactionRelay.TryBuild(
            upstream, upstreamStreaming: false, downstreamStreaming: false, publicModelId: "m",
            out var payload, out var error), error);
        Assert.NotNull(payload);

        Assert.False(payload.Streaming);
        var item = Assert.Single(CompactionItems(payload.ResponsePayload, streaming: false));
        Assert.Equal("Summary Aand B", CodexCompactionText.Decode(item["encrypted_content"]!.GetValue<string>()));
    }

    [Fact]
    public void Build_collects_text_from_a_streamed_upstream_answer()
    {
        const string upstream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","delta":"Part one. "}

            event: response.output_text.delta
            data: {"type":"response.output_text.delta","delta":"Part two."}

            event: response.completed
            data: {"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":5,"output_tokens":2,"total_tokens":7}}}

            """;

        Assert.True(CodexCompactionRelay.TryBuild(
            upstream, upstreamStreaming: true, downstreamStreaming: true, publicModelId: "m",
            out var payload, out var error), error);
        Assert.NotNull(payload);

        var item = Assert.Single(CompactionItems(payload.ResponsePayload, streaming: true));
        Assert.Equal("Part one. Part two.", CodexCompactionText.Decode(item["encrypted_content"]!.GetValue<string>()));
    }

    [Fact]
    public void Build_refuses_an_empty_summary_so_codex_never_sees_zero_compaction_items()
    {
        const string upstream = """
            {"id":"resp-1","object":"response","status":"completed","output":[{"type":"message","id":"m1","role":"assistant","content":[]}]}
            """;

        Assert.False(CodexCompactionRelay.TryBuild(
            upstream, upstreamStreaming: false, downstreamStreaming: true, publicModelId: "m",
            out var payload, out var error));

        Assert.Null(payload);
        Assert.Contains("no compaction summary", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_turns_a_compaction_item_back_into_a_readable_user_message()
    {
        var item = new JsonObject
        {
            ["type"] = "compaction",
            ["id"] = "cmp_seeded",
            ["encrypted_content"] = CodexCompactionText.Encode("Compacted history: step 1 done."),
        };

        var request = new JsonObject
        {
            ["model"] = "m",
            ["previous_response_id"] = "resp_previous",
            ["input"] = new JsonArray { new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = "keep going" } } } },
            ["stream"] = true,
        };

        // Seed the replay store with the previous turn so expansion has history.
        var store = new ResponsesConversationReplayStore();
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"first"}]}]}""",
            """{"id":"resp_previous","object":"response","status":"completed","output":[{"type":"message","id":"m1","role":"assistant","content":[{"type":"output_text","text":"ok"}]}]}""",
            streaming: false,
            routeKey: "route"));

        request["input"]!.AsArray().Add(item.DeepClone());
        var prepared = store.PrepareRequest(request.ToJsonString(), "route", statelessUpstream: true);

        var preparedJson = JsonNode.Parse(prepared)!.AsObject();
        var texts = preparedJson["input"]!.AsArray()
            .Select(node => node?["content"] is JsonArray content && content.Count > 0 ? content[0]?["text"]?.GetValue<string>() : null)
            .Where(text => text is not null)
            .ToArray();

        Assert.Contains(texts, text => text!.Contains("Compacted history: step 1 done.", StringComparison.Ordinal));
        Assert.Contains(texts, text => text!.StartsWith(CodexCompactionText.SummaryPrefix, StringComparison.Ordinal));
    }

    private static string CompletedEventData(string stream)
    {
        foreach (var line in stream.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = trimmed["data:".Length..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.TryGetProperty("type", out var type) && type.GetString() == "response.completed")
            {
                return data;
            }
        }

        throw new InvalidOperationException("The stream carried no response.completed event.");
    }

    private static JsonArray CompactionItems(string responsePayload, bool streaming)
    {
        if (!streaming)
        {
            using var document = JsonDocument.Parse(responsePayload);
            return JsonNode.Parse(document.RootElement.GetProperty("output").GetRawText())!.AsArray()
                .Where(item => item?["type"]?.GetValue<string>() == "compaction")
                .Aggregate(new JsonArray(), (array, node) =>
                {
                    array.Add(node!.DeepClone());
                    return array;
                });
        }

        var items = new JsonArray();
        foreach (var line in responsePayload.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = trimmed["data:".Length..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            var node = JsonNode.Parse(data);
            if (node?["type"]?.GetValue<string>() != "response.completed") continue;
            foreach (var candidate in node["response"]!["output"]!.AsArray())
            {
                if (candidate?["type"]?.GetValue<string>() == "compaction")
                {
                    items.Add(candidate.DeepClone());
                }
            }
        }

        return items;
    }
}
