using System.Text;
using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Server;

/// <summary>
/// Rewrites a completed compaction turn into the exact shape Codex requires: one
/// <c>{"type":"compaction"}</c> output item and nothing else.
/// </summary>
internal static class CodexCompactionRelay
{
    internal sealed record ReplayPayload(string ResponsePayload, bool Streaming);

    /// <summary>
    /// Builds the downstream body for a compaction turn whose upstream answer has
    /// already been collected in <paramref name="upstreamResponseBody"/>.
    /// </summary>
    internal static bool TryBuild(
        string upstreamResponseBody,
        bool upstreamStreaming,
        bool downstreamStreaming,
        string publicModelId,
        out ReplayPayload payload,
        out string errorMessage,
        IReadOnlyList<string>? exactRecentUserMessages = null,
        IReadOnlyList<CodexCompactionText.PortableCheckpoint>? priorCheckpoints = null)
        => TryBuild(upstreamResponseBody, upstreamStreaming, downstreamStreaming, publicModelId,
            out payload, out errorMessage, out _, out _, exactRecentUserMessages, priorCheckpoints);

    internal static bool TryBuild(
        string upstreamResponseBody,
        bool upstreamStreaming,
        bool downstreamStreaming,
        string publicModelId,
        out ReplayPayload payload,
        out string errorMessage,
        out string errorCode,
        out CodexCompactionText.CheckpointBudgetDiagnostic? budgetDiagnostic,
        IReadOnlyList<string>? exactRecentUserMessages = null,
        IReadOnlyList<CodexCompactionText.PortableCheckpoint>? priorCheckpoints = null)
    {
        errorCode = "compaction_summary_unavailable";
        budgetDiagnostic = null;
        if (!CodexCompaction.IsSuccessfulSummarizerResponse(upstreamResponseBody, upstreamStreaming))
        {
            payload = null!;
            errorMessage = "The upstream model did not complete the compaction summary.";
            return false;
        }

        var summary = CodexCompaction.ExtractAssistantText(upstreamResponseBody, upstreamStreaming).Trim();
        if (summary.Length == 0)
        {
            payload = null!;
            errorMessage = "The upstream model returned no compaction summary.";
            return false;
        }

        var summaryBytes = Encoding.UTF8.GetByteCount(summary);
        if (summaryBytes > CodexCompactionText.MaxCheckpointJsonBytes)
        {
            payload = null!;
            errorMessage = "The upstream compaction summary exceeds the safe size limit; no checkpoint was created.";
            errorCode = "compaction_checkpoint_too_large";
            budgetDiagnostic = new CodexCompactionText.CheckpointBudgetDiagnostic(
                "model_summary_parse", summaryBytes, CodexCompactionText.MaxCheckpointJsonBytes,
                null, null, null, null, null, null);
            return false;
        }

        var prior = priorCheckpoints?.ToArray() ?? [];
        var recent = exactRecentUserMessages?.ToArray() ?? [];
        string encodedCheckpoint;
        if (CodexCompactionText.TryParseModelCheckpoint(summary, out var checkpoint, out budgetDiagnostic))
        {
            if (!CodexCompactionText.TryMergeAndEncode(checkpoint, prior, recent,
                    out encodedCheckpoint, out errorMessage, out budgetDiagnostic))
            {
                payload = null!;
                if (budgetDiagnostic is not null) errorCode = "compaction_checkpoint_too_large";
                return false;
            }
        }
        else if (LooksLikeStructuredJson(summary))
        {
            payload = null!;
            errorMessage = "The upstream model did not return a valid structured context checkpoint.";
            if (budgetDiagnostic is not null) errorCode = "compaction_checkpoint_too_large";
            return false;
        }
        else
        {
            // Keep unstructured summarizers working, while carrying the new summary,
            // previous typed facts, and raw recent messages forward as unverified facts.
            if (prior.Length > 0 || recent.Length > 0)
            {
                var legacyCheckpoint = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [],
                    [new CodexCompactionText.CheckpointFact(summary, "assistant", "legacy_summary")]);
                if (!CodexCompactionText.TryMergeAndEncode(legacyCheckpoint, prior, recent,
                        out encodedCheckpoint, out errorMessage, out budgetDiagnostic))
                {
                    payload = null!;
                    if (budgetDiagnostic is not null) errorCode = "compaction_checkpoint_too_large";
                    return false;
                }
            }
            else
            {
                // Compatibility path for legacy callers that do not provide replay context.
                encodedCheckpoint = CodexCompactionText.Encode(summary);
            }
        }

        var responseId = "resp_compact_" + Guid.NewGuid().ToString("N");
        // Codex requires exactly one compaction item on the turn.
        var compactionItem = new JsonObject
        {
            ["type"] = "compaction",
            ["id"] = "cmp_" + Guid.NewGuid().ToString("N"),
            ["encrypted_content"] = encodedCheckpoint,
        };
        var response = BuildResponseObject(responseId, publicModelId, compactionItem, upstreamResponseBody, upstreamStreaming);

        payload = downstreamStreaming
            ? new ReplayPayload(BuildStream(response), Streaming: true)
            : new ReplayPayload(response.ToJsonString(), Streaming: false);

        if (Environment.GetEnvironmentVariable("LLMGATEWAY_COMPACTION_PROBE") == "1")
        {
            Console.WriteLine($"[compaction-probe] downstream payload = {payload.ResponsePayload}");
        }

        errorMessage = string.Empty;
        return true;
    }

    internal static void CaptureBudgetDiagnostic(CodexCompactionText.CheckpointBudgetDiagnostic? diagnostic)
    {
        if (diagnostic is null) return;
        var session = Diagnostics.DiagnosticSession.Current;
        if (session is null) return;

        var failureStage = diagnostic.Stage switch
        {
            "checkpoint_merge" => "compaction_checkpoint_merge",
            "model_summary_parse" => "compaction_model_summary",
            _ => "compaction_checkpoint",
        };
        session.Fail(StatusCodes.Status502BadGateway, "compaction_checkpoint_too_large", failureStage);
        session.Set("compaction_checkpoint.stage", diagnostic.Stage);
        session.Set("compaction_checkpoint.json_utf8_bytes", diagnostic.JsonBytes);
        session.Set("compaction_checkpoint.max_json_utf8_bytes", diagnostic.MaxJsonBytes);
        CaptureSection(session, "constraints", diagnostic.Constraints);
        CaptureSection(session, "decisions", diagnostic.Decisions);
        CaptureSection(session, "completed", diagnostic.Completed);
        CaptureSection(session, "open_items", diagnostic.OpenItems);
        CaptureSection(session, "evidence", diagnostic.Evidence);
        CaptureSection(session, "recent_context", diagnostic.RecentContext);
    }

    private static void CaptureSection(
        Diagnostics.DiagnosticSession session,
        string name,
        CodexCompactionText.CheckpointSectionBudget? section)
    {
        if (section is null) return;
        session.Set($"compaction_checkpoint.{name}.count", section.Count);
        session.Set($"compaction_checkpoint.{name}.json_utf8_bytes", section.JsonBytes);
    }

    private static bool LooksLikeStructuredJson(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{')) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException)
        {
            // Malformed object-shaped JSON is not re-labeled as legacy narrative.
            return true;
        }
    }

    /// <summary>
    /// Codex collects the compaction item from the completed response, so the
    /// stream needs the item and the terminal event; no text deltas are emitted
    /// because the summary itself is not the assistant's answer.
    /// </summary>
    private static string BuildStream(JsonObject response)
    {
        var builder = new StringBuilder();
        AppendEvent(builder, "response.created", new JsonObject
        {
            ["type"] = "response.created",
            ["response"] = CompactStatus(response, "in_progress"),
        });
        AppendEvent(builder, "response.output_item.done", new JsonObject
        {
            ["type"] = "response.output_item.done",
            ["response_id"] = response["id"]!.GetValue<string>(),
            ["output_index"] = 0,
            ["item"] = response["output"]![0]!.DeepClone(),
        });
        AppendEvent(builder, "response.completed", new JsonObject
        {
            ["type"] = "response.completed",
            ["response"] = response,
        });
        return builder.ToString();
    }

    private static JsonObject CompactStatus(JsonObject response, string status)
    {
        var copy = (JsonObject)response.DeepClone();
        copy["status"] = status;
        copy["output"] = new JsonArray();
        return copy;
    }

    private static void AppendEvent(StringBuilder builder, string name, JsonObject payload)
    {
        builder.Append("event: ").Append(name).Append('\n');
        builder.Append("data: ").Append(payload.ToJsonString()).Append("\n\n");
    }

    private static JsonObject BuildResponseObject(
        string responseId,
        string publicModelId,
        JsonObject compactionItem,
        string upstreamResponseBody,
        bool upstreamStreaming)
    {
        var response = new JsonObject
        {
            ["id"] = responseId,
            ["object"] = "response",
            ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["status"] = "completed",
            ["model"] = publicModelId,
            ["output"] = new JsonArray { compactionItem },
        };

        // Codex's response parser requires all three usage counters on the
        // completed response, so the upstream names are translated and any
        // counter it omitted is zero-filled.
        response["usage"] = CodexCompaction.ExtractUsage(upstreamResponseBody, upstreamStreaming);

        return response;
    }
}
