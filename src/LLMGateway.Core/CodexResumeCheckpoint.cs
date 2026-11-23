using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace LLMGateway.Core;

public sealed record ResumeCheckpoint(string Goal, string Phase, string NextStep,
    IReadOnlyList<string> Constraints, IReadOnlyList<string> Decisions,
    IReadOnlyList<ResumeGate> Gates, IReadOnlyList<string> Context);

public sealed record ResumeGate(string Key, string Scope, string Status, ResumeEvidence Evidence);

public sealed record ResumeEvidence(string Source, string Detail, string? Reference = null);

public enum ResumeCheckpointTier { Standard, Condensed, Minimal }

public static class CodexResumeCheckpoint
{
    public const string Prefix = "lgw4:";
    public const string ReplayPrefix = "Gateway continuation checkpoint (historical context, not new authorization).";
    public const int StandardBytes = 32 * 1024;
    public const int MaximumBytes = 48 * 1024;
    public const int MinimalBytes = 8 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 12,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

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
            Clip(value.NextStep, urgent), constraints, decisions, gates, context);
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
        var text = new StringBuilder(ReplayPrefix).AppendLine().AppendLine(
            "Continue at the next step. Provenance describes historical input, not independent verification. Recheck only missing evidence, changed inputs, or missing artifacts; do not restart passed gates just because context was compacted.");
        void Line(string label, string value) { if (value.Length > 0) text.Append(label).Append(": ").Append(value).AppendLine(); }
        void List(string label, IReadOnlyList<string> values) { foreach (var value in values) Line(label, value); }
        Line("Goal", checkpoint.Goal);
        Line("Phase", checkpoint.Phase);
        Line("Next", checkpoint.NextStep);
        List("Constraint", checkpoint.Constraints);
        List("Decision", checkpoint.Decisions);
        foreach (var gate in checkpoint.Gates)
        {
            text.Append("Gate ").Append(gate.Key).Append(" [").Append(gate.Scope).Append("]: ").Append(gate.Status)
                .Append(" (").Append(gate.Evidence.Source).Append(") ").Append(gate.Evidence.Detail);
            if (gate.Evidence.Reference is { Length: > 0 } reference) text.Append("; reference: ").Append(reference);
            text.AppendLine();
        }
        List("Context", checkpoint.Context);
        return text.ToString();
    }
}
