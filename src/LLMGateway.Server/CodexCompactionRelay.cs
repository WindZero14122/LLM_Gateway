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
        out string errorMessage)
    {
        var summary = CodexCompaction.ExtractAssistantText(upstreamResponseBody, upstreamStreaming).Trim();
        if (summary.Length == 0)
        {
            payload = new ReplayPayload(string.Empty, downstreamStreaming);
            errorMessage = "The upstream model returned no compaction summary.";
            return false;
        }

        var responseId = "resp_compact_" + Guid.NewGuid().ToString("N");
        // Codex requires exactly one compaction item on the turn.
        var compactionItem = new JsonObject
        {
            ["type"] = "compaction",
            ["id"] = "cmp_" + Guid.NewGuid().ToString("N"),
            ["encrypted_content"] = CodexCompactionText.Encode(summary),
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
