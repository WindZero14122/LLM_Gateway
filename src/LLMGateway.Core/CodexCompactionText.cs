using System.Text;
using System.Text.Json;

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
    public const int MaxStructuredFactCharacters = 4096;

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
        encryptedContent?.StartsWith(StructuredEnvelopePrefix, StringComparison.Ordinal) == true ||
        encryptedContent?.StartsWith(MergedEnvelopePrefix, StringComparison.Ordinal) == true;

    /// <summary>Encodes a legacy plain-text summary using its original stable format.</summary>
    public static string Encode(string summary) => EnvelopePrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(summary));

    public static string Encode(PortableCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return EncodeStructured(checkpoint, StructuredEnvelopePrefix, allowPersistedVerbatim: false);
    }

    private static string EncodeStructured(
        PortableCheckpoint checkpoint,
        string envelopePrefix,
        bool allowPersistedVerbatim)
    {
        var normalized = checkpoint with { Version = 2 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
        if (bytes.Length > MaxCheckpointJsonBytes || normalized.Constraints is null || normalized.Decisions is null ||
            normalized.Completed is null || normalized.OpenItems is null || normalized.Evidence is null || normalized.RecentContext is null ||
            !AreBoundedFacts(normalized.Constraints) || !AreBoundedFacts(normalized.Decisions) ||
            !AreBoundedFacts(normalized.Completed) || !AreBoundedFacts(normalized.OpenItems) ||
            !AreBoundedFacts(normalized.Evidence) ||
            (allowPersistedVerbatim
                ? !AreBoundedPersistedRecentFacts(normalized.RecentContext)
                : !AreBoundedFacts(normalized.RecentContext)))
            throw new ArgumentException("The structured checkpoint exceeds its validated size or fact limits.", nameof(checkpoint));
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
        TryDecodeCheckpoint(encryptedContent, allowPersistedVerbatim: false, out checkpoint, out _);

    public static bool TryDecodeMergedCheckpoint(string? encryptedContent, out PortableCheckpoint checkpoint) =>
        TryDecodeCheckpointCore(encryptedContent, allowPersistedVerbatim: true, requireMerged: true, out checkpoint, out _);

    private static bool TryDecodeCheckpoint(
        string? encryptedContent,
        bool allowPersistedVerbatim,
        out PortableCheckpoint checkpoint,
        out bool merged)
        => TryDecodeCheckpointCore(encryptedContent, allowPersistedVerbatim, requireMerged: false, out checkpoint, out merged);

    private static bool TryDecodeCheckpointCore(
        string? encryptedContent,
        bool allowPersistedVerbatim,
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
            return bytes.Length <= MaxCheckpointJsonBytes &&
                   TryDecodeCheckpointJson(
                       new UTF8Encoding(false, true).GetString(bytes),
                       merged && allowPersistedVerbatim,
                       out checkpoint);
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

            if (!AreBoundedFacts(constraints) || !AreBoundedFacts(decisions) || !AreBoundedFacts(completed) ||
                !AreBoundedFacts(openItems) || !AreBoundedFacts(evidence) ||
                !AreBoundedFacts(recentContext)) return false;

            checkpoint = new PortableCheckpoint(2, constraints, decisions, completed, openItems, evidence, recentContext);
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static string ToReplayText(string? encryptedContent)
    {
        if (TryDecodeCheckpoint(encryptedContent, allowPersistedVerbatim: true, out var checkpoint, out var merged))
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
            ? TryExtractMarkedCheckpoint(text, MergedReplayMarkerPrefix, MergedReplayMarkerSuffix, merged: true, out checkpoint)
            : TryExtractMarkedCheckpoint(text, ReplayMarkerPrefix, ReplayMarkerSuffix, merged: false, out checkpoint);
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
        bool merged,
        out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        var index = text.LastIndexOf(markerPrefix, StringComparison.Ordinal);
        if (index < 0) return false;
        var start = index + markerPrefix.Length;
        var end = text.IndexOf(markerSuffix, start, StringComparison.Ordinal);
        if (end < start || text.IndexOf(markerSuffix, end + markerSuffix.Length, StringComparison.Ordinal) >= 0 ||
            Encoding.UTF8.GetByteCount(text.AsSpan(start, end - start)) > MaxCheckpointJsonBytes) return false;
        return TryDecodeCheckpointJson(text[start..end], merged, out checkpoint);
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
        if (!AreBoundedModelCheckpoint(current) ||
            prior.Any(static checkpoint => !AreBoundedPersistedCheckpoint(checkpoint)))
        {
            errorMessage = "The merged context checkpoint exceeds the safe fact limit; no checkpoint was created to avoid dropping retained context.";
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
        var trustedVerbatimTexts = GetTrustedVerbatimTexts(prior, exactRecentUserMessages);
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
        if (!AreBoundedFacts(candidate.Constraints) || !AreBoundedFacts(candidate.Decisions) ||
            !AreBoundedFacts(candidate.Completed) || !AreBoundedFacts(candidate.OpenItems) ||
            !AreBoundedFacts(candidate.Evidence) || !AreBoundedMergedRecentFacts(candidate.RecentContext, trustedVerbatimTexts))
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

    public static bool TryMergeAndEncode(
        PortableCheckpoint current,
        IEnumerable<PortableCheckpoint>? priorCheckpoints,
        IEnumerable<string>? exactRecentUserMessages,
        out string encryptedContent,
        out string errorMessage)
    {
        encryptedContent = string.Empty;
        if (!TryMergePriorFacts(current, priorCheckpoints, exactRecentUserMessages, out var merged, out errorMessage))
            return false;
        encryptedContent = EncodeStructured(merged, MergedEnvelopePrefix, allowPersistedVerbatim: true);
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

    private static bool TryDecodeCheckpointJson(string json, bool allowPersistedVerbatim, out PortableCheckpoint checkpoint)
    {
        checkpoint = null!;
        try
        {
            var parsed = JsonSerializer.Deserialize<PortableCheckpoint>(json, JsonOptions);
            if (parsed is null || parsed.Version != 2 || parsed.Constraints is null || parsed.Decisions is null ||
                parsed.Completed is null || parsed.OpenItems is null || parsed.Evidence is null || parsed.RecentContext is null ||
                !AreBoundedFacts(parsed.Constraints) || !AreBoundedFacts(parsed.Decisions) || !AreBoundedFacts(parsed.Completed) ||
                !AreBoundedFacts(parsed.OpenItems) || !AreBoundedFacts(parsed.Evidence) ||
                (allowPersistedVerbatim
                    ? !AreBoundedPersistedRecentFacts(parsed.RecentContext)
                    : !AreBoundedFacts(parsed.RecentContext))) return false;
            checkpoint = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool AreBoundedModelCheckpoint(PortableCheckpoint checkpoint) =>
        AreBoundedCheckpointCore(checkpoint, allowPersistedVerbatim: false);

    private static bool AreBoundedPersistedCheckpoint(PortableCheckpoint checkpoint) =>
        AreBoundedCheckpointCore(checkpoint, allowPersistedVerbatim: true);

    private static bool AreBoundedCheckpointCore(PortableCheckpoint checkpoint, bool allowPersistedVerbatim) =>
        checkpoint is not null &&
        checkpoint.Constraints is not null &&
        checkpoint.Decisions is not null &&
        checkpoint.Completed is not null &&
        checkpoint.OpenItems is not null &&
        checkpoint.Evidence is not null &&
        checkpoint.RecentContext is not null &&
        AreBoundedFacts(checkpoint.Constraints) &&
        AreBoundedFacts(checkpoint.Decisions) &&
        AreBoundedFacts(checkpoint.Completed) &&
        AreBoundedFacts(checkpoint.OpenItems) &&
        AreBoundedFacts(checkpoint.Evidence) &&
        (allowPersistedVerbatim
            ? AreBoundedPersistedRecentFacts(checkpoint.RecentContext)
            : AreBoundedFacts(checkpoint.RecentContext));

    private static bool AreBoundedMergedRecentFacts(
        IReadOnlyList<CheckpointFact> facts,
        IReadOnlySet<string> trustedVerbatimTexts) =>
        facts.All(fact => IsBoundedFact(fact,
            trustedVerbatimTexts.Contains(fact.Text)
                ? MaxCheckpointJsonBytes
                : MaxStructuredFactCharacters));

    private static bool AreBoundedPersistedRecentFacts(IReadOnlyList<CheckpointFact> facts) =>
        facts.All(fact => IsBoundedFact(fact,
            fact is { SourceRole: "user", Status: "verbatim" }
                ? MaxCheckpointJsonBytes
                : MaxStructuredFactCharacters));

    private static IReadOnlySet<string> GetTrustedVerbatimTexts(
        IEnumerable<PortableCheckpoint> priorCheckpoints,
        IEnumerable<string>? exactRecentUserMessages) =>
        priorCheckpoints.SelectMany(static checkpoint => checkpoint.RecentContext)
            .Where(static fact => fact is { SourceRole: "user", Status: "verbatim" })
            .Select(static fact => fact.Text)
            .Concat((exactRecentUserMessages ?? []).Where(static text => !string.IsNullOrWhiteSpace(text)).TakeLast(4))
            .ToHashSet(StringComparer.Ordinal);

    // Persisted exact wire-user text is preserved verbatim. Only the merge path
    // can grant the larger bound, and only after matching the external trusted set.

    private static bool AreBoundedFacts(IReadOnlyList<CheckpointFact> facts) =>
        facts.All(static fact => IsBoundedFact(fact, MaxStructuredFactCharacters));

    private static bool IsBoundedFact(CheckpointFact fact, int maxCharacters) =>
        fact is not null &&
        !string.IsNullOrWhiteSpace(fact.Text) && fact.Text.Length <= maxCharacters &&
        !string.IsNullOrWhiteSpace(fact.SourceRole) && fact.SourceRole.Length <= 32 &&
        !string.IsNullOrWhiteSpace(fact.Status) && fact.Status.Length <= 32;

}
