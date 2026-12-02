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
    public void Recent_context_rolls_across_many_compactions_without_evicting_constraints()
    {
        var pin = new CodexCompactionText.CheckpointFact("Keep the API", "user", "active");
        var state = new CodexCompactionText.PortableCheckpoint(2, [pin], [], [], [], [], []);
        for (var turn = 0; turn < 100; turn++)
        {
            var current = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);
            Assert.True(CodexCompactionText.TryMergePriorFacts(current, [state], [$"request {turn}"], out var next, out _));
            state = next;
        }
        Assert.Equal(pin, Assert.Single(state.Constraints));
        Assert.Equal(16, state.RecentContext.Count);
        Assert.Equal("request 99", state.RecentContext[^1].Text);
        Assert.DoesNotContain(state.RecentContext, fact => fact.Text == "request 0");
    }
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
            "You are performing a CONTEXT CHECKPOINT COMPACTION. The current conversation history is about to be truncated.",
            input[1]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>(),
            StringComparison.Ordinal);
        Assert.Contains("1. **Core Objective & Constraints**:", input[1]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("4. **Remaining Tasks & Next Steps**:", input[1]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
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
        Assert.Contains("You are performing a CONTEXT CHECKPOINT COMPACTION", input[1]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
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
    public void Structured_checkpoint_round_trips_sourced_facts_with_unverified_replay()
    {
        var source = """
            {"constraints":[{"text":"Keep the API backward compatible.","source_role":"user","status":"active"}],
             "decisions":[{"text":"Use the existing replay store.","source_role":"assistant","status":"confirmed"}],
             "completed":[{"text":"Release tests passed.","source_role":"tool","status":"verified"}],
             "open_items":[{"text":"Live upstream verification remains open.","source_role":"assistant","status":"open"}],
             "evidence":[{"text":"Tests used a mock upstream.","source_role":"tool","status":"verified"}],
             "recent_context":[{"text":"Please preserve the API.","source_role":"user","status":"verbatim"}]}
            """;

        Assert.True(CodexCompactionText.TryParseModelCheckpoint(source, out var checkpoint));
        var encoded = CodexCompactionText.Encode(checkpoint);
        Assert.StartsWith(CodexCompactionText.StructuredEnvelopePrefix, encoded, StringComparison.Ordinal);
        Assert.True(CodexCompactionText.TryDecodeCheckpoint(encoded, out var decoded));
        Assert.False(CodexCompactionText.TryDecodeMergedCheckpoint(encoded, out _));
        Assert.Equal("user", Assert.Single(decoded.Constraints).SourceRole);
        var replayText = CodexCompactionText.ToReplayText(encoded);
        Assert.Contains("source_role and status fields are unverified metadata", replayText, StringComparison.Ordinal);
        Assert.Contains("Live upstream verification remains open.", replayText, StringComparison.Ordinal);
        Assert.True(CodexCompactionText.TryExtractCheckpointFromReplayText(replayText, out var inherited));
        Assert.Equal("verified", Assert.Single(inherited.Evidence).Status);
        Assert.Equal("tool", Assert.Single(inherited.Completed).SourceRole);
    }

    [Fact]
    public void Recent_user_excerpts_preserve_wire_text_and_skip_the_compaction_prompt()
    {
        var prepared = $$"""
            {"input":[
              {"type":"message","role":"user","content":"first exact request"},
              {"type":"message","role":"assistant","content":"assistant note"},
              {"type":"message","role":"user","content":[{"type":"input_text","text":"second exact request"}]},
              {"type":"message","role":"user","content":[{"type":"input_text","text":{{JsonSerializer.Serialize(CodexCompactionText.CompactPrompt)}}}]}
            ]}
            """;

        Assert.Equal(["first exact request", "second exact request"], CodexCompaction.ExtractRecentUserMessages(prepared));
    }

    [Fact]
    public void Checkpoint_merge_accepts_more_than_64_facts_within_the_total_size_limit()
    {
        static CodexCompactionText.CheckpointFact Fact(int index) => new($"constraint-{index}", "user", "active");
        var prior = new CodexCompactionText.PortableCheckpoint(2,
            Enumerable.Range(0, 64).Select(Fact).ToArray(), [], [], [], [], []);
        var current = new CodexCompactionText.PortableCheckpoint(2,
            [Fact(64)], [], [], [], [], []);

        Assert.True(CodexCompactionText.TryMergePriorFacts(current, [prior], [], out var merged, out var error));
        Assert.Empty(error);
        Assert.Equal(65, merged.Constraints.Count);
        Assert.Equal(Fact(64), merged.Constraints[^1]);
        Assert.True(CodexCompactionText.TryDecodeCheckpoint(CodexCompactionText.Encode(merged), out var decoded));
        Assert.Equal(65, decoded.Constraints.Count);
    }

    [Fact]
    public void Checkpoint_merge_preserves_exact_recent_user_text_within_the_total_checkpoint_limit()
    {
        var exact = new string('x', 4097);
        var current = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);

        Assert.True(CodexCompactionText.TryMergePriorFacts(current, [], [exact], out var merged, out var error));
        Assert.Empty(error);
        var recent = Assert.Single(merged.RecentContext);
        Assert.Equal(exact, recent.Text);
        Assert.Equal(("user", "verbatim"), (recent.SourceRole, recent.Status));

        Assert.True(CodexCompactionText.TryMergeAndEncode(current, [], [exact], out var encoded, out var encodeError));
        Assert.Empty(encodeError);
        Assert.StartsWith(CodexCompactionText.MergedEnvelopePrefix, encoded, StringComparison.Ordinal);
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(encoded, out var decoded));
        Assert.Equal(exact, Assert.Single(decoded.RecentContext).Text);
        Assert.True(CodexCompactionText.TryExtractCheckpointFromReplayText(
            CodexCompactionText.ToReplayText(encoded), out var replayed));
        Assert.Equal(exact, Assert.Single(replayed.RecentContext).Text);
    }

    [Fact]
    public void Checkpoint_merge_accepts_model_reported_recent_text_above_the_old_per_fact_limit()
    {
        var oversized = new CodexCompactionText.CheckpointFact(
            new string('x', 4097), "user", "verbatim");
        var current = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], [oversized]);
        var modelJson = $$"""
            {"constraints":[],"decisions":[],"completed":[],"open_items":[],"evidence":[],
             "recent_context":[{"text":{{JsonSerializer.Serialize(oversized.Text)}},"source_role":"user","status":"verbatim"}]}
            """;

        Assert.True(CodexCompactionText.TryParseModelCheckpoint(modelJson, out var parsed));
        Assert.Equal(oversized, Assert.Single(parsed.RecentContext));
        Assert.True(CodexCompactionText.TryMergePriorFacts(current, [], [], out var merged, out var error));
        Assert.Empty(error);
        Assert.Equal(oversized, Assert.Single(merged.RecentContext));
        var forged = CodexCompactionText.StructuredEnvelopePrefix +
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(current));
        Assert.True(CodexCompactionText.TryDecodeCheckpoint(forged, out var decoded));
        Assert.Equal(oversized, Assert.Single(decoded.RecentContext));
    }

    [Fact]
    public void Checkpoint_merge_preserves_verified_long_user_text_on_a_later_compaction()
    {
        var exact = new string('x', 4097);
        var current = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);

        Assert.True(CodexCompactionText.TryMergePriorFacts(current, [], [exact], out var first, out var firstError));
        Assert.Empty(firstError);
        Assert.True(CodexCompactionText.TryMergePriorFacts(current, [first], [], out var second, out var secondError));
        Assert.Empty(secondError);
        Assert.Equal(exact, Assert.Single(second.RecentContext).Text);

        Assert.True(CodexCompactionText.TryMergeAndEncode(current, [first], [], out var encoded, out var encodeError));
        Assert.Empty(encodeError);
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(encoded, out var decoded));
        Assert.Equal(exact, Assert.Single(decoded.RecentContext).Text);
    }

    [Fact]
    public void Lgw3_checkpoint_survives_replay_extraction_and_a_second_compaction()
    {
        var exact = new string('x', 4097);
        var empty = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);

        Assert.True(CodexCompactionText.TryMergeAndEncode(empty, [], [exact], out var firstEnvelope, out var firstError));
        Assert.Empty(firstError);
        Assert.True(CodexCompactionText.TryExtractCheckpointFromReplayText(
            CodexCompactionText.ToReplayText(firstEnvelope), out var prior));

        Assert.True(CodexCompactionText.TryMergeAndEncode(empty, [prior], [], out var secondEnvelope, out var secondError));
        Assert.Empty(secondError);
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(secondEnvelope, out var second));
        Assert.Equal(exact, Assert.Single(second.RecentContext).Text);
    }

    [Fact]
    public void Checkpoint_merge_accepts_long_non_recent_facts_within_the_total_limit()
    {
        var oversized = new CodexCompactionText.CheckpointFact(new string('x', 4097), "user", "active");
        var current = new CodexCompactionText.PortableCheckpoint(2, [oversized], [], [], [], [], []);
        var modelJson = $$"""
            {"constraints":[{"text":{{JsonSerializer.Serialize(oversized.Text)}},"source_role":"user","status":"active"}],
             "decisions":[],"completed":[],"open_items":[],"evidence":[],"recent_context":[]}
            """;

        Assert.True(CodexCompactionText.TryParseModelCheckpoint(modelJson, out var parsed));
        Assert.Equal(oversized, Assert.Single(parsed.Constraints));
        Assert.True(CodexCompactionText.TryMergeAndEncode(current, [], [], out var encoded, out var error));
        Assert.Empty(error);
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(encoded, out var decoded));
        Assert.Equal(oversized, Assert.Single(decoded.Constraints));
    }

    [Fact]
    public void Checkpoint_merge_preserves_a_large_non_recent_fact_across_replay()
    {
        var large = new CodexCompactionText.CheckpointFact(new string('x', 64 * 1024), "tool", "verified");
        var current = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [large], []);

        Assert.True(CodexCompactionText.TryMergeAndEncode(current, [], ["next request"], out var encoded, out var error));
        Assert.Empty(error);
        Assert.True(CodexCompactionText.TryExtractCheckpointFromReplayText(
            CodexCompactionText.ToReplayText(encoded), out var replayed));
        Assert.Equal(large, Assert.Single(replayed.Evidence));
        Assert.Equal("next request", Assert.Single(replayed.RecentContext).Text);
    }

    [Fact]
    public void Lgw3_checkpoints_above_128_kib_survive_decode_replay_and_recompression()
    {
        var prior = new CodexCompactionText.PortableCheckpoint(2,
            [
                new(new string('a', 70 * 1024), "user", "active"),
                new(new string('b', 70 * 1024), "assistant", "confirmed"),
            ], [], [], [], [], []);
        var empty = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);

        Assert.True(CodexCompactionText.TryMergeAndEncode(empty, [prior], [], out var encoded, out var error), error);
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(encoded, out var decoded));
        var replay = CodexCompactionText.ToReplayText(encoded);
        Assert.True(CodexCompactionText.TryExtractCheckpointFromReplayText(replay, out var extracted));
        Assert.True(CodexCompactionText.TryMergeAndEncode(empty, [extracted], ["continue after checkpoint"],
            out var recompressed, out var recompressError), recompressError);

        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(recompressed, out var finalCheckpoint));
        Assert.Equal(2, finalCheckpoint.Constraints.Count);
        Assert.Equal(70 * 1024, finalCheckpoint.Constraints[0].Text.Length);
        Assert.Equal("continue after checkpoint", Assert.Single(finalCheckpoint.RecentContext).Text);
        Assert.True(Encoding.UTF8.GetByteCount(replay) > CodexCompactionText.MaxCheckpointJsonBytes);
        Assert.True(Encoding.UTF8.GetByteCount(replay) < CodexCompactionText.MaxMergedCheckpointJsonBytes + 4096);
        Assert.Equal("legacy lgw1 summary", CodexCompactionText.Decode(CodexCompactionText.Encode("legacy lgw1 summary")));
    }

    [Fact]
    public void Merged_checkpoint_budget_accepts_exactly_one_mib_and_rejects_one_byte_over()
    {
        static CodexCompactionText.PortableCheckpoint WithText(string text)
            => new(2, [new(text, "user", "active")], [], [], [], [], []);
        static int JsonBytes(CodexCompactionText.PortableCheckpoint checkpoint)
            => JsonSerializer.SerializeToUtf8Bytes(checkpoint, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length;

        var oneCharacter = WithText("x");
        var exactTextLength = CodexCompactionText.MaxMergedCheckpointJsonBytes - JsonBytes(oneCharacter) + 1;
        var exact = WithText(new string('x', exactTextLength));
        Assert.Equal(CodexCompactionText.MaxMergedCheckpointJsonBytes, JsonBytes(exact));

        var empty = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);
        Assert.True(CodexCompactionText.TryMergeAndEncode(exact, [], [], out var exactEnvelope, out var exactError), exactError);
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(exactEnvelope, out var exactDecoded));
        Assert.Equal(exactTextLength, Assert.Single(exactDecoded.Constraints).Text.Length);
        Assert.True(CodexCompactionText.TryExtractCheckpointFromReplayText(
            CodexCompactionText.ToReplayText(exactEnvelope), out var replayedExact));
        Assert.True(CodexCompactionText.TryMergeAndEncode(empty, [replayedExact], [],
            out var recompressedExact, out var recompressExactError), recompressExactError);
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(recompressedExact, out var decodedRecompressed));
        Assert.Equal(exactTextLength, Assert.Single(decodedRecompressed.Constraints).Text.Length);

        var tooLarge = WithText(new string('x', exactTextLength + 1));
        Assert.False(CodexCompactionText.TryMergeAndEncode(tooLarge, [], [],
            out var rejectedEnvelope, out var error, out var diagnostic));
        Assert.Empty(rejectedEnvelope);
        Assert.Contains("exceeds the safe size limit", error, StringComparison.Ordinal);
        Assert.NotNull(diagnostic);
        Assert.Equal("checkpoint_merge", diagnostic.Stage);
        Assert.Equal(CodexCompactionText.MaxMergedCheckpointJsonBytes + 1, diagnostic.JsonBytes);
        Assert.Equal(CodexCompactionText.MaxMergedCheckpointJsonBytes, diagnostic.MaxJsonBytes);
        Assert.Equal(1, diagnostic.Constraints!.Count);
        Assert.DoesNotContain(new string('x', 20), JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => CodexCompactionText.Encode(tooLarge));
    }

    [Fact]
    public void Checkpoint_json_keeps_cjk_compact_and_escapes_html_sensitive_characters()
    {
        var sensitive = new string('汉', 30 * 1024) + " <tag>&'\" \\ slash\nline\ttab\0nul\u0001control";
        var checkpoint = new CodexCompactionText.PortableCheckpoint(2,
            [new(sensitive, "user", "active")], [], [], [], [], []);

        var envelope = CodexCompactionText.Encode(checkpoint);
        Assert.True(Convert.FromBase64String(envelope[CodexCompactionText.StructuredEnvelopePrefix.Length..]).Length <=
            CodexCompactionText.MaxCheckpointJsonBytes);
        Assert.True(CodexCompactionText.TryDecodeCheckpoint(envelope, out var decoded));
        Assert.Equal(sensitive, Assert.Single(decoded.Constraints).Text);

        var serialized = Encoding.UTF8.GetString(
            Convert.FromBase64String(envelope[CodexCompactionText.StructuredEnvelopePrefix.Length..]));
        Assert.Contains(sensitive[..100], serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u6c49", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<tag>", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain('\0', serialized);
        Assert.Contains("\\n", serialized, StringComparison.Ordinal);
        Assert.Contains("\\t", serialized, StringComparison.Ordinal);
        Assert.Contains("\\u0001", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Model_summary_over_128_kib_is_rejected_with_size_only_diagnostics()
    {
        var text = "MODEL_SUMMARY_PRIVATE_" + new string('x', CodexCompactionText.MaxCheckpointJsonBytes);
        var modelJson = $$"""
            {"constraints":[{"text":{{JsonSerializer.Serialize(text)}},"source_role":"user","status":"active"}],
             "decisions":[],"completed":[],"open_items":[],"evidence":[],"recent_context":[]}
            """;

        Assert.False(CodexCompactionText.TryParseModelCheckpoint(modelJson, out _, out var diagnostic));
        Assert.NotNull(diagnostic);
        Assert.Equal("model_summary_parse", diagnostic.Stage);
        Assert.True(diagnostic.JsonBytes > CodexCompactionText.MaxCheckpointJsonBytes);
        Assert.Equal(CodexCompactionText.MaxCheckpointJsonBytes, diagnostic.MaxJsonBytes);
        Assert.Null(diagnostic.Constraints);
        Assert.DoesNotContain("MODEL_SUMMARY_PRIVATE", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);

        var response = JsonSerializer.Serialize(new
        {
            id = "resp_oversized_model_summary",
            @object = "response",
            status = "completed",
            output = new[]
            {
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text } } }
            }
        });
        Assert.False(CodexCompactionRelay.TryBuild(response, false, false, "m",
            out _, out _, out var errorCode, out var relayDiagnostic));
        Assert.Equal("compaction_checkpoint_too_large", errorCode);
        Assert.Equal("model_summary_parse", relayDiagnostic!.Stage);
    }

    [Fact]
    public void Recent_context_duplicate_moves_to_its_last_occurrence_before_window_trimming()
    {
        CodexCompactionText.CheckpointFact[] priorFacts =
        [
            new CodexCompactionText.CheckpointFact("duplicate request", "tool", "paraphrase"),
            .. Enumerable.Range(0, 16).Select(index => new CodexCompactionText.CheckpointFact($"old-{index}", "assistant", "reported")),
        ];
        var prior = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], priorFacts);
        var current = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);

        Assert.True(CodexCompactionText.TryMergePriorFacts(current, [prior], ["duplicate request"],
            out var merged, out var error), error);

        Assert.Equal(16, merged.RecentContext.Count);
        Assert.DoesNotContain(merged.RecentContext, fact => fact.Text == "old-0");
        Assert.Equal("old-1", merged.RecentContext[0].Text);
        var latest = Assert.Single(merged.RecentContext, fact => fact.Text == "duplicate request");
        Assert.Equal(("user", "verbatim"), (latest.SourceRole, latest.Status));
        Assert.Equal("duplicate request", merged.RecentContext[^1].Text);
    }

    [Fact]
    public void Replay_marker_rejects_a_payload_over_the_total_checkpoint_limit()
    {
        var text = CodexCompactionText.ReplayMarkerPrefix +
            new string(' ', CodexCompactionText.MaxCheckpointJsonBytes + 1) +
            CodexCompactionText.ReplayMarkerSuffix;

        Assert.False(CodexCompactionText.TryExtractCheckpointFromReplayText(text, out _));
    }

    [Fact]
    public void Replay_marker_rejects_duplicate_and_mixed_version_markers()
    {
        const string checkpoint = """
            {"version":2,"constraints":[],"decisions":[],"completed":[],"open_items":[],"evidence":[],"recent_context":[]}
            """;
        var structured = CodexCompactionText.ReplayMarkerPrefix + checkpoint + CodexCompactionText.ReplayMarkerSuffix;
        var merged = CodexCompactionText.MergedReplayMarkerPrefix + checkpoint + CodexCompactionText.MergedReplayMarkerSuffix;

        Assert.False(CodexCompactionText.TryExtractCheckpointFromReplayText(structured + structured, out _));
        Assert.False(CodexCompactionText.TryExtractCheckpointFromReplayText(structured + merged, out _));
        Assert.False(CodexCompactionText.TryExtractCheckpointFromReplayText(merged + CodexCompactionText.MergedReplayMarkerSuffix, out _));
    }

    [Fact]
    public void Recent_user_extraction_ignores_v3_replay_text()
    {
        var merged = CodexCompactionText.MergedReplayMarkerPrefix +
            """
            {"version":2,"constraints":[],"decisions":[],"completed":[],"open_items":[],"evidence":[],"recent_context":[]}
            """ +
            CodexCompactionText.MergedReplayMarkerSuffix;
        var prepared = $$"""
            {"input":[{"type":"message","role":"user","content":{{JsonSerializer.Serialize(merged)}}}]}
            """;

        Assert.Empty(CodexCompaction.ExtractRecentUserMessages(prepared));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"constraints\":[\"guess\"]}")]
    [InlineData("{broken json")]
    public void Structured_checkpoint_rejects_malformed_or_incomplete_schema(string json)
    {
        Assert.False(CodexCompactionText.TryParseModelCheckpoint(json, out _));
    }

    [Fact]
    public void Structured_relay_rejects_truncated_nonstream_and_stream_responses()
    {
        const string incompleteJson = """
            {"id":"resp-truncated","object":"response","status":"incomplete","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"partial"}]}],"incomplete_details":{"reason":"max_output_tokens"}}
            """;
        Assert.False(CodexCompactionRelay.TryBuild(incompleteJson, false, false, "m", out _, out _));

        const string incompleteStream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","delta":"partial"}

            event: response.incomplete
            data: {"type":"response.incomplete","response":{"status":"incomplete"}}

            """;
        Assert.False(CodexCompactionRelay.TryBuild(incompleteStream, true, true, "m", out _, out _));
    }

    [Fact]
    public void Relay_preserves_legacy_text_but_rejects_object_shaped_invalid_checkpoint()
    {
        const string legacy = """
            {"id":"resp-legacy","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Legacy summary."}]}]}
            """;
        Assert.True(CodexCompactionRelay.TryBuild(legacy, false, false, "m", out var payload, out _));
        var item = Assert.Single(CompactionItems(payload!.ResponsePayload, false))!;
        Assert.StartsWith(CodexCompactionText.EnvelopePrefix, item["encrypted_content"]!.GetValue<string>(), StringComparison.Ordinal);

        const string malformed = """
            {"id":"resp-bad","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"constraints\": []}"}]}]}
            """;
        Assert.False(CodexCompactionRelay.TryBuild(malformed, false, false, "m", out _, out _));
    }

    [Fact]
    public void Legacy_summary_fallback_retains_prior_checkpoint_and_recent_user_excerpt()
    {
        var priorJson = """
            {"constraints":[{"text":"Keep compatibility with the first-party route.","source_role":"user","status":"active"}],
             "decisions":[],"completed":[],"open_items":[],"evidence":[],
             "recent_context":[{"text":"First turn exact request.","source_role":"user","status":"verbatim"}]}
            """;
        Assert.True(CodexCompactionText.TryParseModelCheckpoint(priorJson, out var prior));
        const string legacy = """
            {"id":"resp-legacy","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Second turn narrative summary."}]}]}
            """;

        Assert.True(CodexCompactionRelay.TryBuild(legacy, false, false, "m", out var payload, out _,
            ["Keep this exact requirement."], [prior]));
        var item = Assert.Single(CompactionItems(payload!.ResponsePayload, false))!;
        var encryptedContent = item["encrypted_content"]!.GetValue<string>();
        Assert.StartsWith(CodexCompactionText.MergedEnvelopePrefix, encryptedContent, StringComparison.Ordinal);
        Assert.True(CodexCompactionText.TryExtractCheckpointFromReplayText(CodexCompactionText.ToReplayText(encryptedContent), out var merged));
        Assert.Contains(merged.Constraints, fact => fact.Text == "Keep compatibility with the first-party route.");
        Assert.Contains(merged.RecentContext, fact => fact.Text == "First turn exact request.");
        Assert.Contains(merged.RecentContext, fact => fact.Text == "Keep this exact requirement." && fact.Status == "verbatim");
        Assert.Contains(merged.RecentContext, fact => fact.Text == "Second turn narrative summary." && fact.Status == "legacy_summary");
    }

    [Fact]
    public void Legacy_summary_above_the_old_fact_budget_is_preserved()
    {
        var oversizedSummary = new string('x', 4097);
        var response = new JsonObject
        {
            ["id"] = "resp-long-summary",
            ["object"] = "response",
            ["status"] = "completed",
            ["output"] = new JsonArray(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = oversizedSummary })
            })
        }.ToJsonString();

        Assert.True(CodexCompactionRelay.TryBuild(response, false, false, "m", out var payload, out var error,
            ["exact recent request"]));
        Assert.Empty(error);
        var item = Assert.Single(CompactionItems(payload!.ResponsePayload, false))!;
        Assert.True(CodexCompactionText.TryDecodeMergedCheckpoint(item["encrypted_content"]!.GetValue<string>(), out var checkpoint));
        Assert.Contains(checkpoint.RecentContext, fact => fact is { Status: "legacy_summary", Text: var text } && text == oversizedSummary);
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
