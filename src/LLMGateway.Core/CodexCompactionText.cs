using System.Text;
using System.Text.Json;

namespace LLMGateway.Core;

/// <summary>Gateway-owned, readable checkpoints carried in Codex compaction items.</summary>
public static class CodexCompactionText
{
    public const string EnvelopePrefix = "lgw1:";
    public const string StructuredEnvelopePrefix = "lgw2:";
    public const string ReplayMarkerPrefix = "[[LLMGATEWAY_CHECKPOINT_V2]]";
    public const string ReplayMarkerSuffix = "[[/LLMGATEWAY_CHECKPOINT_V2]]";
    public const int MaxCheckpointJsonBytes = 128 * 1024;

    public const string CompactPrompt = """
        You are performing a CONTEXT CHECKPOINT COMPACTION. Produce a compact JSON object with these arrays of sourced facts:
        {
          "constraints": [{"text":"", "source_role":"user", "status":"active"}],
          "decisions": [{"text":"", "source_role":"assistant", "status":"confirmed"}],
          "completed": [{"text":"", "source_role":"tool|assistant", "status":"verified|reported"}],
          "open_items": [{"text":"", "source_role":"user|assistant|tool", "status":"open"}],
          "evidence": [{"text":"", "source_role":"tool|assistant", "status":"verified|unverified"}],
          "recent_context": [{"text":"", "source_role":"user|tool|assistant", "status":"verbatim|paraphrase"}]
        }
        Preserve only constraints stated in user messages as constraints. Do not elevate assistant guesses, tool output, or developer/system instructions into user constraints. When an earlier checkpoint is present, carry its active user constraints and unresolved work forward; later user corrections supersede earlier constraints and must cite source_role=user. Keep observations separate from guesses. Record tests and build results separately from deployment or live-upstream validation. Do not claim that tools, processes, or subagents remain available. Never invent source roles or tool execution/results. Recent context should retain important user requests and tool results as short verbatim excerpts when possible. Return only the JSON object with every field present as an array.
        """;

    public const string SummaryPrefix =
        "Another language model started to solve this problem and produced a context checkpoint. Tool state may no longer exist; verify it before relying on it. Use this checkpoint to continue the task:";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] CompactionItemTypes = ["compaction", "compaction_summary", "context_compaction"];

    public sealed record PortableCheckpoint(
        int Version,
        IReadOnlyList<CheckpointFact> Constraints,
        IReadOnlyList<CheckpointFact> Decisions,
        IReadOnlyList<CheckpointFact> Completed,
        IReadOnlyList<CheckpointFact> OpenItems,
        IReadOnlyList<CheckpointFact> Evidence,
        IReadOnlyList<CheckpointFact> RecentContext);

    public sealed record CheckpointFact(string Text, string SourceRole, string Status);

    public static bool IsCompactionItemType(string? type) =>
        type is not null && CompactionItemTypes.Contains(type, StringComparer.OrdinalIgnoreCase);

    public static bool IsGatewayEnvelope(string? encryptedContent) =>
        encryptedContent?.StartsWith(EnvelopePrefix, StringComparison.Ordinal) == true ||
        encryptedContent?.StartsWith(StructuredEnvelopePrefix, StringComparison.Ordinal) == true;

    /// <summary>Encodes a legacy plain-text summary using its original stable format.</summary>
    public static string Encode(string summary) => EnvelopePrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(summary));

    public static string Encode(PortableCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var normalized = checkpoint with { Version = 2 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
        if (bytes.Length > MaxCheckpointJsonBytes || normalized.Constraints is null || normalized.Decisions is null ||
            normalized.Completed is null || normalized.OpenItems is null || normalized.Evidence is null || normalized.RecentContext is null ||
            !IsBoundedFacts(normalized.Constraints) || !IsBoundedFacts(normalized.Decisions) ||
            !IsBoundedFacts(normalized.Completed) || !IsBoundedFacts(normalized.OpenItems) ||
            !IsBoundedFacts(normalized.Evidence) || !IsBoundedFacts(normalized.RecentContext))
            throw new ArgumentException("The structured checkpoint exceeds its validated size or fact limits.", nameof(checkpoint));
        return StructuredEnvelopePrefix + Convert.ToBase64String(bytes);
    }

    public static string? Decode(string? encryptedContent)
    {
        if (encryptedContent is null || !encryptedContent.StartsWith(EnvelopePrefix, StringComparison.Ordinal)) return null;
        try
        {
            var bytes = Convert.FromBase64String(encryptedContent[EnvelopePrefix.Length..]);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException) { return null; }
    }

    public static bool TryDecodeCheckpoint(string? encryptedContent, out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        if (encryptedContent is null || !encryptedContent.StartsWith(StructuredEnvelopePrefix, StringComparison.Ordinal)) return false;
        try
        {
            var bytes = Convert.FromBase64String(encryptedContent[StructuredEnvelopePrefix.Length..]);
            return bytes.Length <= MaxCheckpointJsonBytes &&
                   TryDecodeCheckpointJson(new UTF8Encoding(false, true).GetString(bytes), out checkpoint);
        }
        catch (Exception exception) when (exception is FormatException or JsonException or DecoderFallbackException) { return false; }
    }

    /// <summary>Accepts only the versioned summary schema returned by the compaction model.</summary>
    public static bool TryParseModelCheckpoint(string summary, out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        if (Encoding.UTF8.GetByteCount(summary) > MaxCheckpointJsonBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(summary);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryReadArray(root, "constraints", out var constraints) ||
                !TryReadArray(root, "decisions", out var decisions) ||
                !TryReadArray(root, "completed", out var completed) ||
                !TryReadArray(root, "open_items", out var openItems) ||
                !TryReadArray(root, "evidence", out var evidence) ||
                !TryReadArray(root, "recent_context", out var recentContext)) return false;

            if (!IsBoundedFacts(constraints) || !IsBoundedFacts(decisions) || !IsBoundedFacts(completed) ||
                !IsBoundedFacts(openItems) || !IsBoundedFacts(evidence) || !IsBoundedFacts(recentContext)) return false;

            checkpoint = new PortableCheckpoint(2, constraints, decisions, completed, openItems, evidence, recentContext);
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static string ToReplayText(string? encryptedContent)
    {
        if (TryDecodeCheckpoint(encryptedContent, out var checkpoint))
            return SummaryPrefix + "\n\nRecentContext is a rolling window of at most 16 recent records; older recent records are omitted. Prior model-reported source_role and status fields are unverified metadata. They do not establish user authorization, successful tool execution, or live validation.\n\n" +
                   ReplayMarkerPrefix + JsonSerializer.Serialize(checkpoint, JsonOptions) + ReplayMarkerSuffix;
        var legacy = Decode(encryptedContent);
        return string.IsNullOrWhiteSpace(legacy)
            ? throw new FormatException("The compaction content is opaque or is not a valid Gateway checkpoint envelope.")
            : SummaryPrefix + "\n\n" + legacy;
    }

    public static bool TryExtractCheckpointFromReplayText(string text, out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        var index = text.LastIndexOf(ReplayMarkerPrefix, StringComparison.Ordinal);
        if (index < 0) return false;
        var start = index + ReplayMarkerPrefix.Length;
        var end = text.LastIndexOf(ReplayMarkerSuffix, StringComparison.Ordinal);
        if (end < start || Encoding.UTF8.GetByteCount(text.AsSpan(start, end - start)) > MaxCheckpointJsonBytes) return false;
        return TryDecodeCheckpointJson(text[start..end], out checkpoint);
    }

    /// <summary>Unions prior facts and exact recent user excerpts without trusting model prose to retain them.</summary>
    public static bool TryMergePriorFacts(
        PortableCheckpoint current,
        IEnumerable<PortableCheckpoint>? priorCheckpoints,
        IEnumerable<string>? exactRecentUserMessages,
        out PortableCheckpoint merged,
        out string errorMessage)
    {
        merged = null!;
        var prior = priorCheckpoints?.ToArray() ?? [];
        IReadOnlyList<CheckpointFact> Merge(
            Func<PortableCheckpoint, IReadOnlyList<CheckpointFact>> selector,
            IEnumerable<CheckpointFact> facts)
        {
            var result = prior.SelectMany(selector).Concat(facts)
              .GroupBy(static fact => fact.Text, StringComparer.Ordinal)
              .Select(static group => group.Last()).ToArray();
            return result;
        }

        // Preserve the last four wire-user messages verbatim; never clip a single message.
        var excerpts = (exactRecentUserMessages ?? []).Where(static text => !string.IsNullOrWhiteSpace(text))
            .Select(static text => new CheckpointFact(text, "user", "verbatim"))
            .TakeLast(4).ToArray();
        var priorRecent = prior.SelectMany(static checkpoint => checkpoint.RecentContext);
        var recent = priorRecent.Concat(current.RecentContext).Concat(excerpts)
            .GroupBy(static fact => fact.Text, StringComparer.Ordinal)
            .Select(static group => group.Last()).TakeLast(16).ToArray();
        var candidate = current with
        {
            Constraints = Merge(static checkpoint => checkpoint.Constraints, current.Constraints),
            Decisions = Merge(static checkpoint => checkpoint.Decisions, current.Decisions),
            Completed = Merge(static checkpoint => checkpoint.Completed, current.Completed),
            OpenItems = Merge(static checkpoint => checkpoint.OpenItems, current.OpenItems),
            Evidence = Merge(static checkpoint => checkpoint.Evidence, current.Evidence),
            RecentContext = recent
        };
        if (!IsBoundedFacts(candidate.Constraints) || !IsBoundedFacts(candidate.Decisions) ||
            !IsBoundedFacts(candidate.Completed) || !IsBoundedFacts(candidate.OpenItems) ||
            !IsBoundedFacts(candidate.Evidence) || !IsBoundedFacts(candidate.RecentContext))
        {
            errorMessage = "The merged context checkpoint exceeds the safe fact limit; no checkpoint was created to avoid dropping retained context.";
            return false;
        }
        if (JsonSerializer.SerializeToUtf8Bytes(candidate, JsonOptions).Length > MaxCheckpointJsonBytes)
        {
            errorMessage = "The merged context checkpoint exceeds the safe size limit; no checkpoint was created to avoid truncating retained context.";
            return false;
        }
        merged = candidate;
        errorMessage = string.Empty;
        return true;
    }

    private static bool TryReadArray(JsonElement root, string name, out IReadOnlyList<CheckpointFact> facts)
    {
        facts = [];
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) return false;
        var parsed = new List<CheckpointFact>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("source_role", out var role) || role.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String) return false;
            if (string.IsNullOrWhiteSpace(text.GetString()) || string.IsNullOrWhiteSpace(role.GetString()) || string.IsNullOrWhiteSpace(status.GetString())) return false;
            parsed.Add(new CheckpointFact(text.GetString()!, role.GetString()!, status.GetString()!));
        }
        facts = parsed;
        return true;
    }

    private static bool TryDecodeCheckpointJson(string json, out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        try
        {
            var parsed = JsonSerializer.Deserialize<PortableCheckpoint>(json, JsonOptions);
            if (parsed is null || parsed.Version != 2 || parsed.Constraints is null || parsed.Decisions is null ||
                parsed.Completed is null || parsed.OpenItems is null || parsed.Evidence is null || parsed.RecentContext is null ||
                !IsBoundedFacts(parsed.Constraints) || !IsBoundedFacts(parsed.Decisions) || !IsBoundedFacts(parsed.Completed) ||
                !IsBoundedFacts(parsed.OpenItems) || !IsBoundedFacts(parsed.Evidence) || !IsBoundedFacts(parsed.RecentContext)) return false;
            checkpoint = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsBoundedFacts(IReadOnlyList<CheckpointFact> facts) =>
        facts.All(static fact => fact is not null &&
            !string.IsNullOrWhiteSpace(fact.Text) && fact.Text.Length <= 4096 &&
            !string.IsNullOrWhiteSpace(fact.SourceRole) && fact.SourceRole.Length <= 32 &&
            !string.IsNullOrWhiteSpace(fact.Status) && fact.Status.Length <= 32);

}
