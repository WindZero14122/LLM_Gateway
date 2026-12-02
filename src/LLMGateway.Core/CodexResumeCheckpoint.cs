using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Text.RegularExpressions;

namespace LLMGateway.Core;

public sealed record ResumeCheckpoint(string Goal, string Phase, string NextStep,
    IReadOnlyList<string> Constraints, IReadOnlyList<string> Decisions,
    IReadOnlyList<ResumeGate> Gates, IReadOnlyList<string> Context,
    ResumeHandoffSummary? HandoffSummary = null);

public sealed record ResumeHandoffSummary(string CoreObjectiveAndConstraints,
    string CurrentProgressAndKeyDecisions, string CriticalContextAndExactData,
    string RemainingTasksAndNextSteps);

public sealed record ResumeGate(string Key, string Scope, string Status, ResumeEvidence Evidence);

public sealed record ResumeEvidence(string Source, string Detail, string? Reference = null);

public enum ResumeCheckpointTier { Standard, Condensed, Minimal }

public static class CodexResumeCheckpoint
{
    public const string Prefix = "lgw4:";
    public const string ReplayPrefix = "Another language model started to solve this problem and produced a handoff summary due to context length limits. Below is the record of current progress, key decisions, and remaining tasks:";
    public const string ReplayInstructions = """
        Seamlessly resume and complete the task based on the summary above:
        - Treat all "completed" actions in the summary as already applied; do not repeat them.
        - Proceed directly with the next steps without repeating or explaining this handoff summary to the user.
        - If any specific detail is missing from the summary, verify it via tools first rather than guessing.
        """;
    public const int StandardBytes = 32 * 1024;
    public const int MaximumBytes = 48 * 1024;
    public const int MinimalBytes = 8 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 12,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };
    private static readonly string[] HandoffSectionTitles =
    [
        "Core Objective & Constraints",
        "Current Progress & Key Decisions",
        "Critical Context & Exact Data",
        "Remaining Tasks & Next Steps",
    ];

    public static bool TryParseHandoffSummary(string text, out ResumeHandoffSummary? summary)
    {
        summary = null;
        var sections = Enumerable.Range(0, HandoffSectionTitles.Length)
            .Select(static _ => new StringBuilder()).ToArray();
        var current = -1;
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var heading = ParseHandoffHeading(line, out var inlineBody);
            if (heading >= 0)
            {
                if (heading != current + 1) return false;
                current = heading;
                if (inlineBody.Length > 0) sections[current].Append(inlineBody).Append('\n');
                continue;
            }
            if (current < 0)
            {
                if (!string.IsNullOrWhiteSpace(line)) return false;
                continue;
            }
            sections[current].Append(line).Append('\n');
        }

        if (current != HandoffSectionTitles.Length - 1) return false;
        var values = sections.Select(static section => section.ToString().Trim()).ToArray();
        summary = new ResumeHandoffSummary(values[0], values[1], values[2], values[3]);
        return true;
    }

    public static bool ContainsHandoffSectionHeading(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Any(static line => ParseHandoffHeading(line, out _) >= 0);

    private static int ParseHandoffHeading(string line, out string inlineBody)
    {
        inlineBody = "";
        var value = line.Trim();
        while (value.StartsWith('#')) value = value[1..].TrimStart();
        if (value.Length >= 2 && value[0] is >= '1' and <= '4' && value[1] is '.' or ')')
            value = value[2..].TrimStart();
        for (var index = 0; index < HandoffSectionTitles.Length; index++)
        {
            var title = HandoffSectionTitles[index];
            var unformatted = Regex.Replace(value, @"\*\*(.*?)\*\*", "$1").Trim();
            if (string.Equals(unformatted.TrimEnd(':').Trim(), title, StringComparison.OrdinalIgnoreCase)) return index;
            if (unformatted.StartsWith(title + ":", StringComparison.OrdinalIgnoreCase))
            {
                inlineBody = unformatted[(title.Length + 1)..].Trim();
                return index;
            }
        }
        return -1;
    }

    public static bool TryDecode(string? envelope, out ResumeCheckpoint checkpoint)
    {
        checkpoint = null!;
        if (envelope is null || !envelope.StartsWith(Prefix, StringComparison.Ordinal) ||
            envelope.Length > Prefix.Length + (MaximumBytes + 2) / 3 * 4) return false;
        try
        {
            var bytes = Convert.FromBase64String(envelope[Prefix.Length..]);
            if (bytes.Length > MaximumBytes || !TryParseModelClaims(StrictUtf8.GetString(bytes), out var value) ||
                value is null || Encoding.UTF8.GetByteCount(Render(value)) > MaximumBytes) return false;
            checkpoint = value;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException) { return false; }
    }

    public static bool TryParseModelClaims(string json, out ResumeCheckpoint? checkpoint)
    {
        checkpoint = null;
        if (Encoding.UTF8.GetByteCount(json) > CodexCompactionText.MaxCheckpointJsonBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12 });
            if (!HasFields(document.RootElement, "goal", "phase", "nextStep", "constraints", "decisions", "gates", "context") ||
                !document.RootElement.TryGetProperty("gates", out var gates) || gates.ValueKind != JsonValueKind.Array) return false;
            foreach (var gate in gates.EnumerateArray())
            {
                if (!HasFields(gate, "key", "scope", "status", "evidence") ||
                    !HasFields(gate.GetProperty("evidence"), "source", "detail")) return false;
            }
            var parsed = document.RootElement.Deserialize<ResumeCheckpoint>(Options);
            if (parsed is null || parsed.Goal is null || parsed.Phase is null || parsed.NextStep is null ||
                !ValidList(parsed.Constraints) || !ValidList(parsed.Decisions) || !ValidList(parsed.Context) ||
                (parsed.HandoffSummary is { } handoff &&
                 (handoff.CoreObjectiveAndConstraints is null || handoff.CurrentProgressAndKeyDecisions is null ||
                  handoff.CriticalContextAndExactData is null || handoff.RemainingTasksAndNextSteps is null)) ||
                parsed.Gates is null || parsed.Gates.Count > 256 || parsed.Gates.Any(static gate =>
                    gate is null || string.IsNullOrWhiteSpace(gate.Key) || gate.Scope is null ||
                    gate.Status is not ("passed" or "failed" or "pending" or "unknown") ||
                    gate.Evidence is null || gate.Evidence.Source is null || gate.Evidence.Detail is null)) return false;
            checkpoint = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool ValidList(IReadOnlyList<string>? values) =>
        values is not null && values.Count <= 256 && values.All(static value => value is not null);

    private static bool HasFields(JsonElement element, params string[] required)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
            if (!seen.Add(property.Name)) return false;
        return required.All(name => element.TryGetProperty(name, out _));
    }

    public static ResumeCheckpoint? ReadPrior(string? envelope)
    {
        if (TryDecode(envelope, out var checkpoint))
            return checkpoint with
            {
                Gates = checkpoint.Gates.Select(static gate => gate with
                { Evidence = gate.Evidence with { Source = "prior checkpoint (not independently verified)" } }).ToArray()
            };
        if (CodexCompactionText.TryDecodeCheckpoint(envelope, out var legacy))
        {
            static string[] Text(IEnumerable<CodexCompactionText.CheckpointFact> facts) =>
                facts.Select(static fact => fact.Text).TakeLast(24).ToArray();
            return new ResumeCheckpoint("", "", "", Text(legacy.Constraints), Text(legacy.Decisions), [],
                Text(legacy.OpenItems.Concat(legacy.Completed).Concat(legacy.Evidence).Concat(legacy.RecentContext)));
        }
        var narrative = CodexCompactionText.Decode(envelope);
        return string.IsNullOrWhiteSpace(narrative) ? null : new ResumeCheckpoint("", "", "", [], [], [], [narrative]);
    }

    public static bool TryCurateAndEncode(ResumeCheckpoint checkpoint, bool minimalOnly, out string envelope,
        out ResumeCheckpointTier tier, out int replayBytes)
    {
        if (!minimalOnly && TryPack(Curate(checkpoint, ResumeCheckpointTier.Standard), StandardBytes, out envelope, out replayBytes))
        {
            tier = ResumeCheckpointTier.Standard;
            return true;
        }
        if (!minimalOnly && TryPack(Curate(checkpoint, ResumeCheckpointTier.Condensed), StandardBytes, out envelope, out replayBytes))
        {
            tier = ResumeCheckpointTier.Condensed;
            return true;
        }
        tier = ResumeCheckpointTier.Minimal;
        var minimal = Curate(checkpoint, tier);
        if (TryPack(minimal, MinimalBytes, out envelope, out replayBytes)) return true;

        // Escape-heavy text can exceed the byte budget despite short readable excerpts.
        var compact = minimal with
        {
            Goal = Clip(minimal.Goal, 160), Phase = Clip(minimal.Phase, 96), NextStep = Clip(minimal.NextStep, 160),
            Constraints = Select(minimal.Constraints, 3, 128), Decisions = [],
            Gates = minimal.Gates.Take(6).Select(static gate => gate with
            {
                Key = Clip(gate.Key, 48), Scope = Clip(gate.Scope, 48),
                Evidence = new ResumeEvidence("historical", Clip(gate.Evidence.Detail, 64))
            }).ToArray(),
            Context = Select(minimal.Context, 1, 144),
        };
        return TryPack(compact, MinimalBytes, out envelope, out replayBytes);
    }

    private static ResumeCheckpoint Curate(ResumeCheckpoint value, ResumeCheckpointTier tier)
    {
        var minimal = tier == ResumeCheckpointTier.Minimal;
        var standard = tier == ResumeCheckpointTier.Standard;
        var urgent = minimal ? 448 : standard ? 2048 : 1024;
        var constraints = Select(value.Constraints, minimal ? 5 : standard ? 24 : 12, minimal ? 288 : standard ? 1200 : 560);
        var decisions = Select(value.Decisions, minimal ? 2 : standard ? 16 : 8, minimal ? 144 : standard ? 800 : 400);
        var gates = value.Gates.DistinctBy(static gate => (gate.Key, gate.Scope))
            .OrderBy(static gate => gate.Status is "pending" or "unknown" or "failed" ? 0 : 1)
            .Take(minimal ? 8 : standard ? 32 : 16).Select(gate => gate with
            {
                Key = Clip(gate.Key, minimal ? 64 : 128),
                Scope = Clip(gate.Scope, minimal ? 64 : 256),
                Evidence = gate.Evidence with
                {
                    Source = Clip(gate.Evidence.Source, 64),
                    Detail = Clip(gate.Evidence.Detail, minimal ? 120 : standard ? 600 : 256),
                    Reference = gate.Evidence.Reference is { } reference ? Clip(reference, minimal ? 64 : 256) : null,
                },
            }).ToArray();
        var context = Select(value.Context, minimal ? 2 : standard ? 12 : 5, minimal ? 380 : standard ? 1800 : 550);
        if (minimal || value.Constraints.Count > constraints.Length || value.Decisions.Count > decisions.Length || value.Gates.Count > gates.Length || value.Context.Count > context.Length)
            context = [.. context, "Checkpoint is condensed; details not recorded here may need targeted verification."];
        return new ResumeCheckpoint(Clip(value.Goal, urgent), Clip(value.Phase, minimal ? 168 : 640),
            Clip(value.NextStep, urgent), constraints, decisions, gates, context,
            value.HandoffSummary is { } handoff ? CurateHandoffSummary(handoff, minimal ? 512 : standard ? 4096 : 2048) : null);
    }

    private static ResumeHandoffSummary CurateHandoffSummary(ResumeHandoffSummary summary, int sectionJsonBudget) => new(
        KeepWholeLines(summary.CoreObjectiveAndConstraints, sectionJsonBudget),
        KeepWholeLines(summary.CurrentProgressAndKeyDecisions, sectionJsonBudget),
        KeepWholeLines(summary.CriticalContextAndExactData, sectionJsonBudget),
        KeepWholeLines(summary.RemainingTasksAndNextSteps, sectionJsonBudget));

    private static string KeepWholeLines(string value, int maximumJsonBytes)
    {
        const string marker = "[Omitted lower-priority lines to fit the checkpoint size limit.]";
        var contentBudget = Math.Max(0, maximumJsonBytes - Encoding.UTF8.GetByteCount(marker) - 8);
        var builder = new StringBuilder();
        var used = 0;
        var omitted = false;
        foreach (var line in value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var lineBytes = JsonSerializer.SerializeToUtf8Bytes(line, Options).Length;
            var separatorBytes = builder.Length == 0 ? 0 : 2;
            if (used + separatorBytes + lineBytes > contentBudget)
            {
                omitted = true;
                break;
            }
            if (separatorBytes > 0) builder.Append('\n');
            builder.Append(line);
            used += separatorBytes + lineBytes;
        }
        if (omitted)
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(marker);
        }
        return builder.ToString().Trim();
    }

    private static string[] Select(IEnumerable<string> values, int count, int bytes) => values
        .Where(static value => !string.IsNullOrWhiteSpace(value)).Select(value => Clip(value, bytes))
        .Distinct(StringComparer.Ordinal).Take(count).ToArray();

    public static string Clip(string value, int maximumBytes)
    {
        var text = value.AsSpan().Trim();
        // Bound escaped JSON as well as the readable projection. Large logs commonly contain control characters.
        var builder = new StringBuilder(Math.Min(text.Length, maximumBytes));
        var budget = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var safeRune = Rune.IsControl(rune) ? new Rune(' ') : rune;
            var cost = safeRune.Value > 0xffff ? 12 : safeRune.Value is '"' or '\\' or '<' or '>' or '&' or '\'' ? 6 : safeRune.Utf8SequenceLength;
            if (budget + cost > maximumBytes - 3)
            {
                builder.Append("...");
                break;
            }
            builder.Append(safeRune.ToString());
            budget += cost;
        }
        return builder.ToString();
    }

    private static bool TryPack(ResumeCheckpoint checkpoint, int budget, out string envelope, out int replayBytes)
    {
        envelope = "";
        replayBytes = Encoding.UTF8.GetByteCount(Render(checkpoint));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(checkpoint, Options);
        if (bytes.Length > Math.Min(MaximumBytes, budget) || replayBytes > Math.Min(MaximumBytes, budget)) return false;
        envelope = Prefix + Convert.ToBase64String(bytes);
        return true;
    }

    public static string Render(ResumeCheckpoint checkpoint)
    {
        var handoff = checkpoint.HandoffSummary ?? CreateLegacyHandoffSummary(checkpoint);
        var text = new StringBuilder(ReplayPrefix).AppendLine().AppendLine("<context_summary>");
        AppendHandoffSection(text, 1, "Core Objective & Constraints",
            AddFacts(handoff.CoreObjectiveAndConstraints,
                [("Goal", checkpoint.Goal), .. checkpoint.Constraints.Select(static value => ("Constraint", value))]));
        AppendHandoffSection(text, 2, "Current Progress & Key Decisions",
            AddFacts(handoff.CurrentProgressAndKeyDecisions,
                [("Phase", checkpoint.Phase), .. checkpoint.Decisions.Select(static value => ("Decision", value)),
                    .. checkpoint.Gates.Where(static gate => gate.Status == "passed").Select(static gate => ("Verified gate", FormatGate(gate)))]));
        AppendHandoffSection(text, 3, "Critical Context & Exact Data",
            AddFacts(handoff.CriticalContextAndExactData,
                [.. checkpoint.Context.Select(static value => ("Context", value))]));
        AppendHandoffSection(text, 4, "Remaining Tasks & Next Steps",
            AddFacts(handoff.RemainingTasksAndNextSteps,
                [("Next step", checkpoint.NextStep), .. checkpoint.Gates.Where(static gate => gate.Status != "passed").Select(static gate => ("Unresolved gate", FormatGate(gate)))]));
        text.AppendLine("</context_summary>").AppendLine().AppendLine(ReplayInstructions);
        return text.ToString();
    }

    private static string AddFacts(string body, IEnumerable<(string Label, string Value)> facts)
    {
        var text = new StringBuilder(body);
        foreach (var (label, value) in facts)
        {
            if (string.IsNullOrWhiteSpace(value) || body.Contains(value, StringComparison.Ordinal)) continue;
            if (text.Length > 0) text.AppendLine();
            text.Append(label).Append(": ").Append(value);
        }
        return text.ToString();
    }

    private static string FormatGate(ResumeGate gate)
    {
        var text = new StringBuilder(gate.Key).Append(" [").Append(gate.Scope).Append("]: ").Append(gate.Status)
            .Append(" (").Append(gate.Evidence.Source).Append(") ").Append(gate.Evidence.Detail);
        if (gate.Evidence.Reference is { Length: > 0 } reference) text.Append("; reference: ").Append(reference);
        return text.ToString();
    }

    private static ResumeHandoffSummary CreateLegacyHandoffSummary(ResumeCheckpoint checkpoint)
    {
        var core = new StringBuilder();
        if (checkpoint.Goal.Length > 0) core.Append("Goal: ").AppendLine(checkpoint.Goal);
        foreach (var constraint in checkpoint.Constraints) core.Append("Constraint: ").AppendLine(constraint);

        var progress = new StringBuilder();
        if (checkpoint.Phase.Length > 0) progress.Append("Phase: ").AppendLine(checkpoint.Phase);
        foreach (var decision in checkpoint.Decisions) progress.Append("Decision: ").AppendLine(decision);
        foreach (var gate in checkpoint.Gates.Where(static gate => gate.Status == "passed")) AppendGate(progress, gate);

        var critical = new StringBuilder();
        foreach (var gate in checkpoint.Gates) AppendGate(critical, gate);
        foreach (var item in checkpoint.Context) critical.Append("Context: ").AppendLine(item);

        var remaining = new StringBuilder();
        if (checkpoint.NextStep.Length > 0) remaining.Append("Next step: ").AppendLine(checkpoint.NextStep);
        foreach (var gate in checkpoint.Gates.Where(static gate => gate.Status != "passed")) AppendGate(remaining, gate);
        return new ResumeHandoffSummary(core.ToString().Trim(), progress.ToString().Trim(), critical.ToString().Trim(), remaining.ToString().Trim());
    }

    private static void AppendGate(StringBuilder text, ResumeGate gate)
    {
        text.Append("Gate ").Append(gate.Key).Append(" [").Append(gate.Scope).Append("]: ").Append(gate.Status)
            .Append(" (").Append(gate.Evidence.Source).Append(") ").Append(gate.Evidence.Detail);
        if (gate.Evidence.Reference is { Length: > 0 } reference) text.Append("; reference: ").Append(reference);
        text.AppendLine();
    }

    private static void AppendHandoffSection(StringBuilder text, int number, string heading, string body)
    {
        text.Append(number).Append(". **").Append(heading).AppendLine("**:");
        if (body.Length > 0) text.AppendLine(body);
        text.AppendLine();
    }
}
