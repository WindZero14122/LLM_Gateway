using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLMGateway.Core;

public enum CodexSubagentConfigStatus
{
    NotApplied,
    Applied,
    Invalid,
}

/// <summary>
/// Target specification for Codex subagent settings managed by the Gateway.
/// </summary>
public sealed record CodexSubagentTarget(
    bool FollowMainAgent,
    string? ModelSlug = null,
    string? ReasoningEffort = null,
    bool? ModelFollowsMain = null,
    bool? ReasoningFollowsMain = null,
    string? NativeModelSlug = null,
    string? NativeReasoningEffort = null)
{
    public bool FollowMainModel => ModelFollowsMain ?? (FollowMainAgent || string.IsNullOrWhiteSpace(ModelSlug));
        // Omitting effort means Codex uses the model default. Only a model that
        // follows the parent can inherit the parent reasoning policy.
    public bool FollowMainReasoning => ReasoningFollowsMain ?? FollowMainAgent;
    public string? EffectiveReasoningEffort =>
        ReasoningEffort is null or "auto" ? null : ReasoningEffort;
}

/// <summary>
/// Inspection result of the [agents] section in Codex config.toml.
/// </summary>
public sealed record CodexSubagentConfigInspection(
    CodexSubagentConfigStatus Status,
    bool IsFollowingMain,
    string? ManagedModelSlug,
    string? ManagedReasoningEffort,
    string? PriorModel,
    string? PriorReasoningEffort,
    string? ExistingModel,
    string? ExistingReasoningEffort,
    bool HasExternalOverride,
    string? ExternalModelValue)
{
    public bool ModelFollowsMain { get; init; }
    public bool ReasoningFollowsMain { get; init; }
}

/// <summary>
/// Reversible, line-preserving editor for the [agents] Codex settings the Gateway
/// integration owns. Preserves unrelated settings, custom agent configurations,
/// comments, and slot positions without rewriting global config history.
/// </summary>
public static class CodexSubagentConfigEditor
{
    public const string AgentsBegin = "# BEGIN LLM Gateway Codex subagent settings v1";
    public const string AgentsEnd = "# END LLM Gateway Codex subagent settings v1";
    public const string PreviousPrefix = "# llm-gateway-previous-subagent-base64: ";
    public const string HashPrefix = "# llm-gateway-subagent-sha256: ";
    public const string SlotPrefix = "# llm-gateway-prior-subagent-slot: ";
    public const string ModelSlot = SlotPrefix + "default_subagent_model";
    public const string EffortSlot = SlotPrefix + "default_subagent_reasoning_effort";

    private static readonly Regex TableHeader = new(@"^\s*\[{1,2}[^\]]+\]{1,2}\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AgentsTableHeader = new(@"^\s*\[\s*(?:agents|""agents""|'agents')\s*\]\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SubagentSetting = new(
        @"^\s*(?<key>default_subagent_model|default_subagent_reasoning_effort|""default_subagent_model""|""default_subagent_reasoning_effort""|'default_subagent_model'|'default_subagent_reasoning_effort')\s*=",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Repairs only intact Gateway-managed selections, preserving restore metadata and effort.</summary>
    public static string ReconcileCatalog(string configText, string catalogJson)
    {
        var inspection = Inspect(configText);
        if (inspection.Status != CodexSubagentConfigStatus.Applied || inspection.IsFollowingMain ||
            inspection.ManagedModelSlug is not { } current)
            return configText;
        var slug = CodexModelIdAlias.ResolveCatalogSlug(current, catalogJson);
        return slug is null || string.Equals(slug, current, StringComparison.Ordinal)
            ? configText
            : Apply(configText, new CodexSubagentTarget(false, slug, inspection.ManagedReasoningEffort));
    }

    public static string Apply(string? configText, CodexSubagentTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.FollowMainModel && string.IsNullOrWhiteSpace(target.ModelSlug))
            throw new ArgumentException("A model is required when the model does not follow the main agent.", nameof(target));
        var text = configText ?? string.Empty;
        var lines = CodexTomlUtility.Split(text, out var newline, out var finalNewline);

        var tableIndices = FindAgentsTableIndices(lines);
        if (tableIndices.Count > 1)
        {
            throw new InvalidOperationException("Duplicate Codex [agents] tables prevent safe integration.");
        }

        if (tableIndices.Count == 0)
        {
            var initialPrevious = new PreviousSubagentSettings(
                target.NativeModelSlug is not null
                    ? (string.IsNullOrWhiteSpace(target.NativeModelSlug) ? null : $"default_subagent_model = \"{target.NativeModelSlug}\"")
                    : null,
                target.NativeReasoningEffort is not null
                    ? (string.IsNullOrWhiteSpace(target.NativeReasoningEffort) || target.NativeReasoningEffort is "auto" or "follow-main" ? null : $"default_subagent_reasoning_effort = \"{target.NativeReasoningEffort}\"")
                    : null,
                CreatedAgentsTable: true);
            var initialPreviousBase64 = EncodePrevious(initialPrevious);
            var initialBlock = RenderManagedBlock(initialPreviousBase64, target);

            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.Add(string.Empty);
            }
            lines.Add("[agents]");
            lines.AddRange(initialBlock);
            return CodexTomlUtility.Join(lines, newline, finalNewline);
        }

        var tableIndex = tableIndices[0];
        var tableEnd = FindTableEndIndex(lines, tableIndex);
        var existingBlock = FindSubagentBlock(lines, tableIndex + 1, tableEnd);

        string resolvedPreviousBase64;
        if (existingBlock is not null)
        {
            resolvedPreviousBase64 = ValidateSubagentBlock(lines, existingBlock.Start, existingBlock.End);
            EnsureNoSubagentSettingsOutsideBlock(lines, tableIndex + 1, tableEnd, existingBlock.Start, existingBlock.End);
            if (target.NativeModelSlug is not null || target.NativeReasoningEffort is not null)
            {
                var prev = DecodePrevious(resolvedPreviousBase64);
                resolvedPreviousBase64 = EncodePrevious(prev with
                {
                    DefaultSubagentModelLine = target.NativeModelSlug is not null
                        ? (string.IsNullOrWhiteSpace(target.NativeModelSlug) ? null : $"default_subagent_model = \"{target.NativeModelSlug}\"")
                        : prev.DefaultSubagentModelLine,
                    DefaultSubagentReasoningEffortLine = target.NativeReasoningEffort is not null
                        ? (string.IsNullOrWhiteSpace(target.NativeReasoningEffort) || target.NativeReasoningEffort is "auto" or "follow-main" ? null : $"default_subagent_reasoning_effort = \"{target.NativeReasoningEffort}\"")
                        : prev.DefaultSubagentReasoningEffortLine
                });
            }
            lines.RemoveRange(existingBlock.Start, existingBlock.Length);
            tableEnd -= existingBlock.Length;
        }
        else
        {
            if (FindSubagentSlotIndices(lines, tableIndex + 1, tableEnd).Count > 0)
            {
                throw new InvalidOperationException("Reserved Codex subagent integration anchors already exist outside a managed block.");
            }

            var settings = GetSubagentSettings(lines, tableIndex + 1, tableEnd);
            if (settings.GroupBy(static s => s.Key, StringComparer.Ordinal).Any(static g => g.Count() > 1))
            {
                throw new InvalidOperationException("Duplicate Codex subagent settings in [agents] prevent safe integration.");
            }

            var modelSetting = settings.FirstOrDefault(static s => s.Key == "default_subagent_model");
            var effortSetting = settings.FirstOrDefault(static s => s.Key == "default_subagent_reasoning_effort");

            var previous = new PreviousSubagentSettings(
                target.NativeModelSlug is not null
                    ? (string.IsNullOrWhiteSpace(target.NativeModelSlug) ? null : $"default_subagent_model = \"{target.NativeModelSlug}\"")
                    : modelSetting?.Line,
                target.NativeReasoningEffort is not null
                    ? (string.IsNullOrWhiteSpace(target.NativeReasoningEffort) || target.NativeReasoningEffort is "auto" or "follow-main" ? null : $"default_subagent_reasoning_effort = \"{target.NativeReasoningEffort}\"")
                    : effortSetting?.Line,
                CreatedAgentsTable: false);
            resolvedPreviousBase64 = EncodePrevious(previous);

            if (modelSetting is not null)
            {
                lines[modelSetting.Index] = ModelSlot;
            }
            else if (target.NativeModelSlug is not null && !string.IsNullOrWhiteSpace(target.NativeModelSlug))
            {
                lines.Insert(tableIndex + 1, ModelSlot);
                tableEnd++;
            }
            if (effortSetting is not null)
            {
                lines[effortSetting.Index] = EffortSlot;
            }
            else if (target.NativeReasoningEffort is not null && !string.IsNullOrWhiteSpace(target.NativeReasoningEffort) && target.NativeReasoningEffort is not ("auto" or "follow-main"))
            {
                lines.Insert(tableIndex + 1, EffortSlot);
                tableEnd++;
            }
        }

        var newManagedBlock = RenderManagedBlock(resolvedPreviousBase64, target);
        lines.InsertRange(tableIndex + 1, newManagedBlock);

        return CodexTomlUtility.Join(lines, newline, finalNewline);
    }

    public static string Restore(string configText)
    {
        ArgumentNullException.ThrowIfNull(configText);
        var lines = CodexTomlUtility.Split(configText, out var newline, out var finalNewline);

        var tableIndices = FindAgentsTableIndices(lines);
        if (tableIndices.Count != 1)
        {
            throw new InvalidOperationException("The [agents] table was not found or is ambiguous; there is nothing safe to restore.");
        }

        var tableIndex = tableIndices[0];
        var tableEnd = FindTableEndIndex(lines, tableIndex);

        var block = FindSubagentBlock(lines, tableIndex + 1, tableEnd);
        if (block is null)
        {
            throw new InvalidOperationException("The managed Codex subagent settings must exist before restoration.");
        }

        var previousBase64 = ValidateSubagentBlock(lines, block.Start, block.End);
        var previous = DecodePrevious(previousBase64);

        lines.RemoveRange(block.Start, block.Length);
        tableEnd -= block.Length;

        var slots = FindSubagentSlotIndices(lines, tableIndex + 1, tableEnd);
        var restoredModelSlot = false;
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            var idx = slots[i];
            var slotLine = lines[idx];
            if (slotLine == ModelSlot)
            {
                if (previous.DefaultSubagentModelLine is not null)
                {
                    lines[idx] = previous.DefaultSubagentModelLine;
                    restoredModelSlot = true;
                }
                else
                    lines.RemoveAt(idx);
            }
            else if (slotLine == EffortSlot)
            {
                if (previous.DefaultSubagentReasoningEffortLine is not null)
                    lines[idx] = previous.DefaultSubagentReasoningEffortLine;
                else
                    lines.RemoveAt(idx);
            }
        }

        if (previous.DefaultSubagentModelLine is not null && !restoredModelSlot)
        {
            lines.Insert(tableIndex + 1, previous.DefaultSubagentModelLine);
        }

        if (previous.CreatedAgentsTable)
        {
            var currentTableEnd = FindTableEndIndex(lines, tableIndex);
            var hasOtherSettings = false;
            for (var idx = tableIndex + 1; idx < currentTableEnd; idx++)
            {
                var trimmed = lines[idx].Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
                {
                    hasOtherSettings = true;
                    break;
                }
            }

            if (!hasOtherSettings)
            {
                lines.RemoveRange(tableIndex, currentTableEnd - tableIndex);
                while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
                {
                    lines.RemoveAt(lines.Count - 1);
                }
            }
        }

        return CodexTomlUtility.Join(lines, newline, finalNewline);
    }

    public static CodexSubagentConfigInspection Inspect(string? configText)
    {
        if (string.IsNullOrWhiteSpace(configText))
        {
            return new CodexSubagentConfigInspection(
                CodexSubagentConfigStatus.NotApplied,
                IsFollowingMain: false,
                ManagedModelSlug: null,
                ManagedReasoningEffort: null,
                PriorModel: null,
                PriorReasoningEffort: null,
                ExistingModel: null,
                ExistingReasoningEffort: null,
                HasExternalOverride: false,
                ExternalModelValue: null);
        }

        try
        {
            var lines = CodexTomlUtility.Split(configText, out _, out _);
            var tableIndices = FindAgentsTableIndices(lines);
            if (tableIndices.Count > 1)
            {
                return new CodexSubagentConfigInspection(
                    CodexSubagentConfigStatus.Invalid,
                    false, null, null, null, null, null, null, false, null);
            }

            if (tableIndices.Count == 0)
            {
                return new CodexSubagentConfigInspection(
                    CodexSubagentConfigStatus.NotApplied,
                    false, null, null, null, null, null, null, false, null);
            }

            var tableIndex = tableIndices[0];
            var tableEnd = FindTableEndIndex(lines, tableIndex);
            var block = FindSubagentBlock(lines, tableIndex + 1, tableEnd);

            if (block is null)
            {
                var settings = GetSubagentSettings(lines, tableIndex + 1, tableEnd);
                var existingModelLine = settings.FirstOrDefault(static s => s.Key == "default_subagent_model")?.Line;
                var existingEffortLine = settings.FirstOrDefault(static s => s.Key == "default_subagent_reasoning_effort")?.Line;

                var existingModel = existingModelLine is null ? null : CodexTomlUtility.ReadTomlStringValue(existingModelLine, SubagentSetting, "default_subagent_model");
                var existingEffort = existingEffortLine is null ? null : CodexTomlUtility.ReadTomlStringValue(existingEffortLine, SubagentSetting, "default_subagent_reasoning_effort");

                return new CodexSubagentConfigInspection(
                    CodexSubagentConfigStatus.NotApplied,
                    IsFollowingMain: false,
                    ManagedModelSlug: null,
                    ManagedReasoningEffort: null,
                    PriorModel: null,
                    PriorReasoningEffort: null,
                    ExistingModel: existingModel,
                    ExistingReasoningEffort: existingEffort,
                    HasExternalOverride: false,
                    ExternalModelValue: null);
            }

            string previousBase64;
            try
            {
                previousBase64 = ValidateSubagentBlock(lines, block.Start, block.End);
            }
            catch
            {
                return new CodexSubagentConfigInspection(
                    CodexSubagentConfigStatus.Invalid,
                    false, null, null, null, null, null, null, false, null);
            }

            var previous = DecodePrevious(previousBase64);
            var priorModel = previous.DefaultSubagentModelLine is null ? null : CodexTomlUtility.ReadTomlStringValue(previous.DefaultSubagentModelLine, SubagentSetting, "default_subagent_model");
            var priorEffort = previous.DefaultSubagentReasoningEffortLine is null ? null : CodexTomlUtility.ReadTomlStringValue(previous.DefaultSubagentReasoningEffortLine, SubagentSetting, "default_subagent_reasoning_effort");

            string? managedModel = null;
            string? managedEffort = null;
            for (var i = block.Start + 3; i < block.End; i++)
            {
                if (IsSettingLine(lines[i], "default_subagent_model"))
                {
                    managedModel = CodexTomlUtility.ReadTomlStringValue(lines[i], SubagentSetting, "default_subagent_model");
                }
                else if (IsSettingLine(lines[i], "default_subagent_reasoning_effort"))
                {
                    managedEffort = CodexTomlUtility.ReadTomlStringValue(lines[i], SubagentSetting, "default_subagent_reasoning_effort");
                }
            }

            var isFollowingMain = managedModel is null && managedEffort is null;

            var outside = GetSubagentSettings(lines, tableIndex + 1, tableEnd)
                .Where(s => s.Index < block.Start || s.Index > block.End)
                .ToArray();

            var hasOverride = false;
            string? externalModel = null;
            var extModelSetting = outside.FirstOrDefault(static s => s.Key == "default_subagent_model");
            if (extModelSetting is not null)
            {
                hasOverride = true;
                externalModel = CodexTomlUtility.ReadTomlStringValue(extModelSetting.Line, SubagentSetting, "default_subagent_model");
            }

            return new CodexSubagentConfigInspection(
                CodexSubagentConfigStatus.Applied,
                IsFollowingMain: isFollowingMain,
                ManagedModelSlug: managedModel,
                ManagedReasoningEffort: managedEffort,
                PriorModel: priorModel,
                PriorReasoningEffort: priorEffort,
                ExistingModel: null,
                ExistingReasoningEffort: null,
                HasExternalOverride: hasOverride,
                ExternalModelValue: externalModel)
            {
                ModelFollowsMain = managedModel is null,
                ReasoningFollowsMain = isFollowingMain,
            };
        }
        catch
        {
            return new CodexSubagentConfigInspection(
                CodexSubagentConfigStatus.Invalid,
                false, null, null, null, null, null, null, false, null);
        }
    }

    private static List<string> RenderManagedBlock(string previousBase64, CodexSubagentTarget target)
    {
        var settings = new List<string>();
        if (!target.FollowMainModel && !string.IsNullOrWhiteSpace(target.ModelSlug))
        {
            settings.Add("default_subagent_model = " + CodexTomlUtility.QuoteTomlString(target.ModelSlug));
        }
        if (!target.FollowMainReasoning && target.EffectiveReasoningEffort is { } effort)
            settings.Add("default_subagent_reasoning_effort = " + CodexTomlUtility.QuoteTomlString(effort));

        var hash = CodexTomlUtility.HashLines(settings);
        return
        [
            AgentsBegin,
            PreviousPrefix + previousBase64,
            HashPrefix + hash,
            .. settings,
            AgentsEnd,
        ];
    }

    private static string ValidateSubagentBlock(IReadOnlyList<string> lines, int start, int end)
    {
        if (end - start < 3 || lines[start] != AgentsBegin || lines[end] != AgentsEnd)
        {
            throw new InvalidOperationException("The managed Codex subagent block is malformed.");
        }

        var metadataLine = lines[start + 1];
        if (!metadataLine.StartsWith(PreviousPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The managed Codex subagent metadata is missing.");
        }

        var hashLine = lines[start + 2];
        if (!hashLine.StartsWith(HashPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The managed Codex subagent integrity marker is missing.");
        }

        var settings = lines.Skip(start + 3).Take(end - start - 3).ToArray();
        foreach (var setting in settings)
        {
            if (!IsSettingLine(setting, "default_subagent_model") &&
                !IsSettingLine(setting, "default_subagent_reasoning_effort"))
            {
                throw new InvalidOperationException("Unexpected setting inside managed Codex subagent block.");
            }
        }

        var recordedHash = hashLine[HashPrefix.Length..];
        var actualHash = CodexTomlUtility.HashLines(settings);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(recordedHash), Encoding.ASCII.GetBytes(actualHash)))
        {
            throw new InvalidOperationException("The managed Codex subagent settings were externally edited.");
        }

        return metadataLine[PreviousPrefix.Length..];
    }

    private static void EnsureNoSubagentSettingsOutsideBlock(
        IReadOnlyList<string> lines,
        int tableStart,
        int tableEnd,
        int blockStart,
        int blockEnd)
    {
        var outside = GetSubagentSettings(lines, tableStart, tableEnd)
            .Where(item => item.Index < blockStart || item.Index > blockEnd)
            .ToArray();
        if (outside.Length > 0)
        {
            throw new InvalidOperationException("Managed Codex subagent settings were duplicated outside their managed block.");
        }
    }

    private static List<int> FindAgentsTableIndices(IReadOnlyList<string> lines)
    {
        var result = new List<int>();
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0 && AgentsTableHeader.IsMatch(lines[i]))
            {
                result.Add(i);
            }
            CodexTomlUtility.ScanTomlLine(lines[i], ref multiline, ref arrayDepth);
        }
        CodexTomlUtility.EnsureClosedTomlDocument(multiline, arrayDepth);
        return result;
    }

    private static int FindTableEndIndex(IReadOnlyList<string> lines, int tableStartIndex)
    {
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var i = tableStartIndex + 1; i < lines.Count; i++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0 && TableHeader.IsMatch(lines[i]))
            {
                return i;
            }
            CodexTomlUtility.ScanTomlLine(lines[i], ref multiline, ref arrayDepth);
        }
        CodexTomlUtility.EnsureClosedTomlDocument(multiline, arrayDepth);
        return lines.Count;
    }

    private static SubagentBlock? FindSubagentBlock(IReadOnlyList<string> lines, int start, int end)
    {
        var starts = new List<int>();
        var ends = new List<int>();
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var i = start; i < end; i++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0)
            {
                if (lines[i] == AgentsBegin) starts.Add(i);
                if (lines[i] == AgentsEnd) ends.Add(i);
            }
            CodexTomlUtility.ScanTomlLine(lines[i], ref multiline, ref arrayDepth);
        }
        CodexTomlUtility.EnsureClosedTomlDocument(multiline, arrayDepth);
        if (starts.Count == 0 && ends.Count == 0) return null;
        if (starts.Count != 1 || ends.Count != 1 || starts[0] >= ends[0])
        {
            throw new InvalidOperationException("Managed Codex subagent configuration markers are ambiguous.");
        }
        return new SubagentBlock(starts[0], ends[0]);
    }

    private static List<int> FindSubagentSlotIndices(IReadOnlyList<string> lines, int start, int end)
    {
        var result = new List<int>();
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var i = start; i < end; i++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0 && lines[i].StartsWith(SlotPrefix, StringComparison.Ordinal))
            {
                result.Add(i);
            }
            CodexTomlUtility.ScanTomlLine(lines[i], ref multiline, ref arrayDepth);
        }
        CodexTomlUtility.EnsureClosedTomlDocument(multiline, arrayDepth);
        return result;
    }

    private static List<SettingEntry> GetSubagentSettings(IReadOnlyList<string> lines, int start, int end)
    {
        var list = new List<SettingEntry>();
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var i = start; i < end; i++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0)
            {
                var match = SubagentSetting.Match(lines[i]);
                if (match.Success)
                {
                    list.Add(new SettingEntry(i, CodexTomlUtility.NormalizeKey(match.Groups["key"].Value), lines[i]));
                }
            }
            CodexTomlUtility.ScanTomlLine(lines[i], ref multiline, ref arrayDepth);
        }
        CodexTomlUtility.EnsureClosedTomlDocument(multiline, arrayDepth);
        return list;
    }

    private static bool IsSettingLine(string line, string expectedKey) =>
        SubagentSetting.Match(line) is { Success: true } match && CodexTomlUtility.NormalizeKey(match.Groups["key"].Value) == expectedKey;

    private static string EncodePrevious(PreviousSubagentSettings previous) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(previous));

    private static PreviousSubagentSettings DecodePrevious(string base64)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            var result = JsonSerializer.Deserialize<PreviousSubagentSettings>(bytes);
            if (result is null)
            {
                throw new InvalidOperationException("The managed Codex subagent metadata is invalid.");
            }
            return result;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new InvalidOperationException("The managed Codex subagent metadata is invalid.", exception);
        }
    }

    private sealed record SettingEntry(int Index, string Key, string Line);

    private sealed record SubagentBlock(int Start, int End)
    {
        public int Length => End - Start + 1;
    }

    private sealed record PreviousSubagentSettings(
        string? DefaultSubagentModelLine,
        string? DefaultSubagentReasoningEffortLine,
        bool CreatedAgentsTable);
}
