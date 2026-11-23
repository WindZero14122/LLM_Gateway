using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace LLMGateway.Core;

/// <summary>Gateway-owned, readable checkpoints carried in Codex compaction items.</summary>
public static class CodexCompactionText
{
    public const string EnvelopePrefix = "lgw1:";
    public const string StructuredEnvelopePrefix = "lgw2:";
    public const string MergedEnvelopePrefix = "lgw3:";
    public const string ReplayMarkerPrefix = "[[LLMGATEWAY_CHECKPOINT_V2]]";
    public const string ReplayMarkerSuffix = "[[/LLMGATEWAY_CHECKPOINT_V2]]";
    public const string MergedReplayMarkerPrefix = "[[LLMGATEWAY_CHECKPOINT_V3]]";
    public const string MergedReplayMarkerSuffix = "[[/LLMGATEWAY_CHECKPOINT_V3]]";
    public const int MaxCheckpointJsonBytes = 128 * 1024;
    public const int MaxMergedCheckpointJsonBytes = 1024 * 1024;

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

    // Keep the JSON safe while avoiding the default HTML-safe escaping of CJK
    // and other Unicode text, so the UTF-8 budget reflects the actual payload.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };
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

    public sealed record CheckpointSectionBudget(int Count, int JsonBytes);

    /// <summary>Sanitized size-only diagnostics; never contains checkpoint text.</summary>
    public sealed record CheckpointBudgetDiagnostic(
        string Stage,
        int JsonBytes,
        int MaxJsonBytes,
        CheckpointSectionBudget? Constraints,
        CheckpointSectionBudget? Decisions,
        CheckpointSectionBudget? Completed,
        CheckpointSectionBudget? OpenItems,
        CheckpointSectionBudget? Evidence,
        CheckpointSectionBudget? RecentContext);

    public static bool IsCompactionItemType(string? type) =>
        type is not null && CompactionItemTypes.Contains(type, StringComparer.OrdinalIgnoreCase);

    public static bool IsGatewayEnvelope(string? encryptedContent) =>
        encryptedContent?.StartsWith(CodexResumeCheckpoint.Prefix, StringComparison.Ordinal) == true ||
        encryptedContent?.StartsWith(EnvelopePrefix, StringComparison.Ordinal) == true ||
        encryptedContent?.StartsWith(StructuredEnvelopePrefix, StringComparison.Ordinal) == true ||
        encryptedContent?.StartsWith(MergedEnvelopePrefix, StringComparison.Ordinal) == true;

    /// <summary>Encodes a legacy plain-text summary using its original stable format.</summary>
    public static string Encode(string summary) => EnvelopePrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(summary));

    public static string Encode(PortableCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return EncodeStructured(checkpoint, StructuredEnvelopePrefix);
    }

    private static string EncodeStructured(PortableCheckpoint checkpoint, string envelopePrefix)
    {
        var normalized = checkpoint with { Version = 2 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
        var maximumBytes = envelopePrefix == MergedEnvelopePrefix
            ? MaxMergedCheckpointJsonBytes
            : MaxCheckpointJsonBytes;
        if (bytes.Length > maximumBytes || normalized.Constraints is null || normalized.Decisions is null ||
            normalized.Completed is null || normalized.OpenItems is null || normalized.Evidence is null || normalized.RecentContext is null ||
            !AreValidFacts(normalized.Constraints) || !AreValidFacts(normalized.Decisions) ||
            !AreValidFacts(normalized.Completed) || !AreValidFacts(normalized.OpenItems) ||
            !AreValidFacts(normalized.Evidence) || !AreValidFacts(normalized.RecentContext))
            throw new ArgumentException("The structured checkpoint exceeds its size limit or contains an invalid fact.", nameof(checkpoint));
        return envelopePrefix + Convert.ToBase64String(bytes);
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

    public static bool TryDecodeCheckpoint(string? encryptedContent, out PortableCheckpoint checkpoint) =>
        TryDecodeCheckpoint(encryptedContent, out checkpoint, out _);

    public static bool TryDecodeMergedCheckpoint(string? encryptedContent, out PortableCheckpoint checkpoint) =>
        TryDecodeCheckpointCore(encryptedContent, requireMerged: true, out checkpoint, out _);

    private static bool TryDecodeCheckpoint(
        string? encryptedContent,
        out PortableCheckpoint checkpoint,
        out bool merged)
        => TryDecodeCheckpointCore(encryptedContent, requireMerged: false, out checkpoint, out merged);

    private static bool TryDecodeCheckpointCore(
        string? encryptedContent,
        bool requireMerged,
        out PortableCheckpoint checkpoint,
        out bool merged)
    {
        checkpoint = null!;
        merged = encryptedContent?.StartsWith(MergedEnvelopePrefix, StringComparison.Ordinal) == true;
        if (requireMerged && !merged) return false;
        var prefix = merged ? MergedEnvelopePrefix : StructuredEnvelopePrefix;
        if (encryptedContent is null || !encryptedContent.StartsWith(prefix, StringComparison.Ordinal)) return false;
        try
        {
            var bytes = Convert.FromBase64String(encryptedContent[prefix.Length..]);
            var maximumBytes = merged ? MaxMergedCheckpointJsonBytes : MaxCheckpointJsonBytes;
            return bytes.Length <= maximumBytes &&
                   TryDecodeCheckpointJson(
                       new UTF8Encoding(false, true).GetString(bytes),
                       out checkpoint);
        }
        catch (Exception exception) when (exception is FormatException or JsonException or DecoderFallbackException) { return false; }
    }

    /// <summary>Accepts only the versioned summary schema returned by the compaction model.</summary>
    public static bool TryParseModelCheckpoint(string summary, out PortableCheckpoint checkpoint)
        => TryParseModelCheckpoint(summary, out checkpoint, out _);

    public static bool TryParseModelCheckpoint(
        string summary,
        out PortableCheckpoint checkpoint,
        out CheckpointBudgetDiagnostic? budgetDiagnostic)
    {
        checkpoint = null!;
        budgetDiagnostic = null;
        ArgumentNullException.ThrowIfNull(summary);
        var summaryBytes = Encoding.UTF8.GetByteCount(summary);
        if (summaryBytes > MaxCheckpointJsonBytes)
        {
            budgetDiagnostic = new CheckpointBudgetDiagnostic(
                "model_summary_parse", summaryBytes, MaxCheckpointJsonBytes,
                null, null, null, null, null, null);
            return false;
        }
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

            if (!AreValidFacts(constraints) || !AreValidFacts(decisions) || !AreValidFacts(completed) ||
                !AreValidFacts(openItems) || !AreValidFacts(evidence) ||
                !AreValidFacts(recentContext)) return false;

            checkpoint = new PortableCheckpoint(2, constraints, decisions, completed, openItems, evidence, recentContext);
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static string ToReplayText(string? encryptedContent)
    {
        if (CodexResumeCheckpoint.TryDecode(encryptedContent, out var resume))
            return CodexResumeCheckpoint.Render(resume);
        if (TryDecodeCheckpoint(encryptedContent, out var checkpoint, out var merged))
        {
            var markerPrefix = merged ? MergedReplayMarkerPrefix : ReplayMarkerPrefix;
            var markerSuffix = merged ? MergedReplayMarkerSuffix : ReplayMarkerSuffix;
            return SummaryPrefix + "\n\nRecentContext is a rolling window of at most 16 recent records; older recent records are omitted. Prior model-reported source_role and status fields are unverified metadata. They do not establish user authorization, successful tool execution, or live validation.\n\n" +
                   markerPrefix + JsonSerializer.Serialize(checkpoint, JsonOptions) + markerSuffix;
        }
        var legacy = Decode(encryptedContent);
        return string.IsNullOrWhiteSpace(legacy)
            ? throw new FormatException("The compaction content is opaque or is not a valid Gateway checkpoint envelope.")
            : SummaryPrefix + "\n\n" + legacy;
    }

    public static bool TryExtractCheckpointFromReplayText(string text, out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        var structuredStart = text.LastIndexOf(ReplayMarkerPrefix, StringComparison.Ordinal);
        var mergedStart = text.LastIndexOf(MergedReplayMarkerPrefix, StringComparison.Ordinal);
        if (structuredStart >= 0 && CountOccurrences(text, ReplayMarkerPrefix) != 1)
            return false;
        if (mergedStart >= 0 && CountOccurrences(text, MergedReplayMarkerPrefix) != 1)
            return false;
        if (structuredStart >= 0 && mergedStart >= 0)
            return false;
        return mergedStart >= 0
            ? TryExtractMarkedCheckpoint(text, MergedReplayMarkerPrefix, MergedReplayMarkerSuffix, out checkpoint)
            : TryExtractMarkedCheckpoint(text, ReplayMarkerPrefix, ReplayMarkerSuffix, out checkpoint);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static bool TryExtractMarkedCheckpoint(
        string text,
        string markerPrefix,
        string markerSuffix,
        out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        var index = text.LastIndexOf(markerPrefix, StringComparison.Ordinal);
        if (index < 0) return false;
        var start = index + markerPrefix.Length;
        var end = text.IndexOf(markerSuffix, start, StringComparison.Ordinal);
        var maximumBytes = markerPrefix == MergedReplayMarkerPrefix
            ? MaxMergedCheckpointJsonBytes
            : MaxCheckpointJsonBytes;
        if (end < start || text.IndexOf(markerSuffix, end + markerSuffix.Length, StringComparison.Ordinal) >= 0 ||
            Encoding.UTF8.GetByteCount(text.AsSpan(start, end - start)) > maximumBytes) return false;
        return TryDecodeCheckpointJson(text[start..end], out checkpoint);
    }

    /// <summary>Unions prior facts and exact recent user excerpts without trusting model prose to retain them.</summary>
    public static bool TryMergePriorFacts(
        PortableCheckpoint current,
        IEnumerable<PortableCheckpoint>? priorCheckpoints,
        IEnumerable<string>? exactRecentUserMessages,
        out PortableCheckpoint merged,
        out string errorMessage)
        => TryMergePriorFacts(current, priorCheckpoints, exactRecentUserMessages,
            out merged, out errorMessage, out _);

    public static bool TryMergePriorFacts(
        PortableCheckpoint current,
        IEnumerable<PortableCheckpoint>? priorCheckpoints,
        IEnumerable<string>? exactRecentUserMessages,
        out PortableCheckpoint merged,
        out string errorMessage,
        out CheckpointBudgetDiagnostic? budgetDiagnostic)
    {
        merged = null!;
        budgetDiagnostic = null;
        var prior = priorCheckpoints?.ToArray() ?? [];
        if (!AreValidCheckpoint(current) || prior.Any(static checkpoint => !AreValidCheckpoint(checkpoint)))
        {
            errorMessage = "The context checkpoint contains an invalid fact; no checkpoint was created.";
            return false;
        }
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
        var recent = DeduplicateByLastOccurrence(priorRecent.Concat(current.RecentContext).Concat(excerpts))
            .TakeLast(16).ToArray();
        var candidate = current with
        {
            Constraints = Merge(static checkpoint => checkpoint.Constraints, current.Constraints),
            Decisions = Merge(static checkpoint => checkpoint.Decisions, current.Decisions),
            Completed = Merge(static checkpoint => checkpoint.Completed, current.Completed),
            OpenItems = Merge(static checkpoint => checkpoint.OpenItems, current.OpenItems),
            Evidence = Merge(static checkpoint => checkpoint.Evidence, current.Evidence),
            RecentContext = recent
        };
        var candidateBytes = JsonSerializer.SerializeToUtf8Bytes(candidate, JsonOptions).Length;
        if (candidateBytes > MaxMergedCheckpointJsonBytes)
        {
            budgetDiagnostic = CreateBudgetDiagnostic(candidate, "checkpoint_merge", candidateBytes,
                MaxMergedCheckpointJsonBytes);
            errorMessage = "The merged context checkpoint exceeds the safe size limit; no checkpoint was created to avoid truncating retained context.";
            return false;
        }
        merged = candidate;
        errorMessage = string.Empty;
        return true;
    }

    public static bool TryMergeAndEncode(
        PortableCheckpoint current,
        IEnumerable<PortableCheckpoint>? priorCheckpoints,
        IEnumerable<string>? exactRecentUserMessages,
        out string encryptedContent,
        out string errorMessage)
        => TryMergeAndEncode(current, priorCheckpoints, exactRecentUserMessages,
            out encryptedContent, out errorMessage, out _);

    public static bool TryMergeAndEncode(
        PortableCheckpoint current,
        IEnumerable<PortableCheckpoint>? priorCheckpoints,
        IEnumerable<string>? exactRecentUserMessages,
        out string encryptedContent,
        out string errorMessage,
        out CheckpointBudgetDiagnostic? budgetDiagnostic)
    {
        encryptedContent = string.Empty;
        if (!TryMergePriorFacts(current, priorCheckpoints, exactRecentUserMessages,
                out var merged, out errorMessage, out budgetDiagnostic))
            return false;
        encryptedContent = EncodeStructured(merged, MergedEnvelopePrefix);
        return true;
    }

    private static IReadOnlyList<CheckpointFact> DeduplicateByLastOccurrence(IEnumerable<CheckpointFact> facts)
    {
        var recentFirst = new List<CheckpointFact>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in facts.Reverse())
        {
            if (seen.Add(fact.Text)) recentFirst.Add(fact);
        }

        recentFirst.Reverse();
        return recentFirst;
    }

    private static CheckpointBudgetDiagnostic CreateBudgetDiagnostic(
        PortableCheckpoint checkpoint,
        string stage,
        int totalJsonBytes,
        int maxJsonBytes)
        => new(
            stage,
            totalJsonBytes,
            maxJsonBytes,
            CreateSectionBudget(checkpoint.Constraints),
            CreateSectionBudget(checkpoint.Decisions),
            CreateSectionBudget(checkpoint.Completed),
            CreateSectionBudget(checkpoint.OpenItems),
            CreateSectionBudget(checkpoint.Evidence),
            CreateSectionBudget(checkpoint.RecentContext));

    private static CheckpointSectionBudget CreateSectionBudget(IReadOnlyList<CheckpointFact> facts)
        => new(facts.Count, JsonSerializer.SerializeToUtf8Bytes(facts, JsonOptions).Length);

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
                !AreValidFacts(parsed.Constraints) || !AreValidFacts(parsed.Decisions) || !AreValidFacts(parsed.Completed) ||
                !AreValidFacts(parsed.OpenItems) || !AreValidFacts(parsed.Evidence) ||
                !AreValidFacts(parsed.RecentContext)) return false;
            checkpoint = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool AreValidCheckpoint(PortableCheckpoint checkpoint) =>
        checkpoint is not null &&
        checkpoint.Constraints is not null &&
        checkpoint.Decisions is not null &&
        checkpoint.Completed is not null &&
        checkpoint.OpenItems is not null &&
        checkpoint.Evidence is not null &&
        checkpoint.RecentContext is not null &&
        AreValidFacts(checkpoint.Constraints) &&
        AreValidFacts(checkpoint.Decisions) &&
        AreValidFacts(checkpoint.Completed) &&
        AreValidFacts(checkpoint.OpenItems) &&
        AreValidFacts(checkpoint.Evidence) &&
        AreValidFacts(checkpoint.RecentContext);

    private static bool AreValidFacts(IReadOnlyList<CheckpointFact> facts) =>
        facts.All(static fact => IsValidFact(fact));

    // The serialized checkpoint's UTF-8 byte budget bounds text in every field.
    // A second per-fact cutoff rejected otherwise valid legacy summaries and
    // long facts. Source/status remain unverified metadata at every length.
    private static bool IsValidFact(CheckpointFact fact) =>
        fact is not null &&
        !string.IsNullOrWhiteSpace(fact.Text) &&
        !string.IsNullOrWhiteSpace(fact.SourceRole) && fact.SourceRole.Length <= 32 &&
        !string.IsNullOrWhiteSpace(fact.Status) && fact.Status.Length <= 32;

}
