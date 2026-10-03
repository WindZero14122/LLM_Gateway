using System.Text;
using System.Text.RegularExpressions;

namespace LLMGateway.Core.Integrations;

/// <summary>Updates reasoning effort declarations in an existing DSH profile without reserializing YAML.</summary>
public static class DshReasoningEffortSynchronizer
{
    private static readonly string[] WireEfforts = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>
    /// Updates matching model entries. <see cref="DshReasoningEffortUpdate.Changes"/> contains only entries
    /// whose YAML content changed; matching entries already in sync are omitted.
    /// </summary>
    public static DshReasoningEffortUpdate Update(
        string yamlText,
        string providerId,
        IReadOnlyList<DshReasoningEffortModel> gatewayModels)
    {
        ArgumentNullException.ThrowIfNull(yamlText);
        ArgumentNullException.ThrowIfNull(providerId);
        ArgumentNullException.ThrowIfNull(gatewayModels);

        var lines = SplitLines(yamlText);
        var rootItems = FindRootItems(lines);
        var pluginItems = rootItems.Where(item => ReadItemId(lines[item], 0) == "llm-pi-ai").ToArray();
        if (pluginItems.Length == 0)
            return new DshReasoningEffortUpdate(yamlText, Array.Empty<DshReasoningEffortChange>());
        if (pluginItems.Length > 1)
            throw Invalid("The llm-pi-ai profile entry is ambiguous.");

        var pluginStart = pluginItems[0];
        var pluginEnd = FindItemEnd(lines, pluginStart, rootItems, lines.Count);
        var config = FindMappingChild(lines, pluginStart, pluginEnd, "config", 0);
        if (config < 0)
            return new DshReasoningEffortUpdate(yamlText, Array.Empty<DshReasoningEffortChange>());
        var configIndent = Indent(lines[config]);
        var configEnd = FindBlockEnd(lines, config, pluginEnd, configIndent);
        var providers = FindMappingChild(lines, config, configEnd, "providers", configIndent);
        if (providers < 0)
            return new DshReasoningEffortUpdate(yamlText, Array.Empty<DshReasoningEffortChange>());
        var providersIndent = Indent(lines[providers]);
        var providersEnd = FindBlockEnd(lines, providers, configEnd, providersIndent);
        var provider = FindMappingChild(lines, providers, providersEnd, providerId, providersIndent);
        if (provider < 0)
            return new DshReasoningEffortUpdate(yamlText, Array.Empty<DshReasoningEffortChange>());

        var providerIndent = Indent(lines[provider]);
        var providerEnd = FindBlockEnd(lines, provider, providersEnd, providerIndent);
        var modelsHeader = FindMappingChild(lines, provider, providerEnd, "models", providerIndent);
        if (modelsHeader < 0 || !IsEmptyMappingValue(lines[modelsHeader]))
            throw Invalid("The target provider models block is missing or malformed.");

        var entries = ParseModels(lines, modelsHeader, providerEnd);
        var desired = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var model in gatewayModels)
        {
            if (model is null || string.IsNullOrEmpty(model.PublicModelId))
                continue;
            desired[model.PublicModelId] = NormalizeEfforts(model.ReasoningEfforts);
        }

        var matches = entries.Where(entry => desired.ContainsKey(entry.Id)).ToArray();
        foreach (var group in matches.GroupBy(static entry => entry.Id, StringComparer.Ordinal))
        {
            if (group.Count() > 1)
                throw Invalid($"Model id '{group.Key}' occurs more than once in the target provider.");
        }
        if (matches.Length == 0)
            return new DshReasoningEffortUpdate(yamlText, Array.Empty<DshReasoningEffortChange>());

        var edits = new List<Edit>();
        var changes = new List<DshReasoningEffortChange>();
        var newline = DetectNewline(yamlText);
        foreach (var entry in matches)
        {
            var wanted = desired[entry.Id];
            var current = ReadReasoningEfforts(lines, entry);
            if (current is not null && current.SequenceEqual(wanted, StringComparer.Ordinal))
                continue;

            var updatedText = wanted.Length == 0 ? "false" : string.Join("/", wanted);
            var previousText = current is null ? "未声明" : current.Length == 0 ? "false" : string.Join("/", current);
            changes.Add(new DshReasoningEffortChange(entry.Id, previousText, updatedText));

            if (entry.ReasoningLine >= 0)
            {
                var end = entry.ReasoningEnd;
                var indent = Indent(lines[entry.ReasoningLine]);
                var keepsNewline = end > entry.ReasoningLine && lines[end - 1].HasNewline;
                var replacement = FormatBlock(indent, wanted, newline, keepsNewline);
                edits.Add(new Edit(entry.ReasoningLine, end, replacement));
            }
            else
            {
                var insertAt = entry.End;
                var indent = entry.PropertyIndent;
                var needsLeadingNewline = insertAt == lines.Count && lines.Count > 0 && !lines[^1].HasNewline;
                var keepsFinalNewline = insertAt < lines.Count || yamlText.EndsWith(newline, StringComparison.Ordinal);
                var replacement = (needsLeadingNewline ? newline : string.Empty) + FormatBlock(indent, wanted, newline, keepsFinalNewline);
                edits.Add(new Edit(insertAt, insertAt, replacement));
            }
        }

        if (edits.Count == 0)
            return new DshReasoningEffortUpdate(yamlText, Array.Empty<DshReasoningEffortChange>());

        var output = new StringBuilder(yamlText.Length + edits.Sum(static edit => edit.Replacement.Length));
        var cursor = 0;
        foreach (var edit in edits.OrderBy(static edit => edit.Start))
        {
            var startOffset = edit.Start < lines.Count ? lines[edit.Start].Start : yamlText.Length;
            var endOffset = edit.End < lines.Count ? lines[edit.End].Start : yamlText.Length;
            output.Append(yamlText, cursor, startOffset - cursor);
            output.Append(edit.Replacement);
            cursor = endOffset;
        }
        output.Append(yamlText, cursor, yamlText.Length - cursor);
        return new DshReasoningEffortUpdate(output.ToString(), changes.AsReadOnly());
    }

    private static List<ModelEntry> ParseModels(IReadOnlyList<Line> lines, int header, int providerEnd)
    {
        var headerIndent = Indent(lines[header]);
        var end = FindBlockEnd(lines, header, providerEnd, headerIndent);
        var itemIndent = -1;
        for (var i = header + 1; i < end; i++)
        {
            if (IsIgnorable(lines[i].Content))
                continue;
            var indent = Indent(lines[i]);
            if (indent <= headerIndent)
                throw Invalid("The target provider models block is malformed.");
            itemIndent = itemIndent < 0 ? indent : Math.Min(itemIndent, indent);
        }
        if (itemIndent < 0)
            throw Invalid("The target provider models block is empty or unreadable.");

        var result = new List<ModelEntry>();
        for (var i = header + 1; i < end; i++)
        {
            if (IsIgnorable(lines[i].Content) || Indent(lines[i]) != itemIndent)
                continue;
            var content = lines[i].Content[itemIndent..];
            if (!content.StartsWith("-", StringComparison.Ordinal) || (content.Length > 1 && !char.IsWhiteSpace(content[1])))
                throw Invalid("The target provider models block contains a non-sequence entry.");
            var itemEnd = end;
            for (var j = i + 1; j < end; j++)
            {
                if (!IsIgnorable(lines[j].Content) && Indent(lines[j]) == itemIndent &&
                    lines[j].Content[itemIndent..].StartsWith("-", StringComparison.Ordinal))
                {
                    itemEnd = j;
                    break;
                }
            }

            var id = ReadItemId(lines[i], itemIndent);
            if (id is null)
                throw Invalid("A model sequence entry has no readable id.");
            var propertyIndent = FindDirectChildIndent(lines, i + 1, itemEnd, itemIndent);
            if (propertyIndent < 0)
                propertyIndent = itemIndent + 2;
            var reasoningLine = FindDirectProperty(lines, i + 1, itemEnd, "reasoningEfforts", propertyIndent);
            var reasoningEnd = reasoningLine < 0 ? -1 : FindBlockEnd(lines, reasoningLine, itemEnd, propertyIndent);
            result.Add(new ModelEntry(id, i, itemEnd, itemIndent, propertyIndent, reasoningLine, reasoningEnd));
            i = itemEnd - 1;
        }
        if (result.Count == 0)
            throw Invalid("The target provider models block contains no readable model entries.");
        return result;
    }

    private static string[]? ReadReasoningEfforts(IReadOnlyList<Line> lines, ModelEntry entry)
    {
        if (entry.ReasoningLine < 0)
            return null;
        var line = lines[entry.ReasoningLine];
        if (!TryParseKeyValue(line.Content, out _, out var value, out _))
            throw Invalid("A model reasoningEfforts declaration is malformed.");
        if (value == "false")
            return [];
        if (value.Length != 0)
            throw Invalid("A model reasoningEfforts declaration has an unsupported scalar value.");

        var keys = new List<string>();
        for (var i = entry.ReasoningLine + 1; i < entry.ReasoningEnd; i++)
        {
            if (IsIgnorable(lines[i].Content))
                continue;
            if (Indent(lines[i]) <= Indent(line))
                continue;
            if (!TryParseKeyValue(lines[i].Content, out var key, out var mappedValue, out _) ||
                !WireEfforts.Contains(key, StringComparer.Ordinal) || mappedValue != key)
                throw Invalid("A model reasoningEfforts mapping is malformed.");
            keys.Add(key);
        }
        if (keys.Count != keys.Distinct(StringComparer.Ordinal).Count())
            throw Invalid("A model reasoningEfforts mapping contains duplicate keys.");
        if (keys.Count == 0)
            throw Invalid("A model reasoningEfforts mapping is empty and unreadable.");
        return keys.ToArray();
    }

    private static string[] NormalizeEfforts(IReadOnlyList<ReasoningEffort> efforts)
    {
        ArgumentNullException.ThrowIfNull(efforts);
        var selected = efforts.Where(static effort => effort is not (ReasoningEffort.None or ReasoningEffort.Minimal))
            .Select(static effort => effort switch
            {
                ReasoningEffort.Low => "low",
                ReasoningEffort.Medium => "medium",
                ReasoningEffort.High => "high",
                ReasoningEffort.XHigh => "xhigh",
                ReasoningEffort.Max => "max",
                _ => throw Invalid("An unknown reasoning effort was supplied.")
            }).ToHashSet(StringComparer.Ordinal);
        return WireEfforts.Where(selected.Contains).ToArray();
    }

    private static string FormatBlock(int indent, IReadOnlyList<string> efforts, string newline, bool endsWithNewline)
    {
        var prefix = new string(' ', indent);
        if (efforts.Count == 0)
            return prefix + "reasoningEfforts: false" + (endsWithNewline ? newline : string.Empty);
        var childPrefix = new string(' ', indent + 2);
        return prefix + "reasoningEfforts:" + newline + string.Join(newline,
            efforts.Select(effort => $"{childPrefix}{effort}: {effort}")) + (endsWithNewline ? newline : string.Empty);
    }

    private static int FindMappingChild(IReadOnlyList<Line> lines, int parent, int parentEnd, string key, int parentIndent)
    {
        var directIndent = FindDirectChildIndent(lines, parent + 1, parentEnd, parentIndent);
        if (directIndent < 0)
            return -1;
        var found = -1;
        for (var i = parent + 1; i < parentEnd; i++)
        {
            if (Indent(lines[i]) != directIndent || !TryParseKeyValue(lines[i].Content, out var candidate, out _, out _) || candidate != key)
                continue;
            if (found >= 0)
                throw Invalid($"The '{key}' mapping is ambiguous.");
            found = i;
        }
        return found;
    }

    private static int FindDirectProperty(IReadOnlyList<Line> lines, int start, int end, string key, int indent)
    {
        var found = -1;
        for (var i = start; i < end; i++)
        {
            if (Indent(lines[i]) != indent || !TryParseKeyValue(lines[i].Content, out var candidate, out _, out _) || candidate != key)
                continue;
            if (found >= 0)
                throw Invalid($"The '{key}' model property is ambiguous.");
            found = i;
        }
        return found;
    }

    private static int FindDirectChildIndent(IReadOnlyList<Line> lines, int start, int end, int parentIndent)
    {
        var indent = int.MaxValue;
        for (var i = start; i < end; i++)
        {
            if (IsIgnorable(lines[i].Content))
                continue;
            var current = Indent(lines[i]);
            if (current > parentIndent)
                indent = Math.Min(indent, current);
        }
        return indent == int.MaxValue ? -1 : indent;
    }

    private static int FindBlockEnd(IReadOnlyList<Line> lines, int header, int limit, int indent)
    {
        for (var i = header + 1; i < limit; i++)
        {
            if (!IsIgnorable(lines[i].Content) && Indent(lines[i]) <= indent)
                return i;
        }
        return limit;
    }

    private static List<int> FindRootItems(IReadOnlyList<Line> lines)
    {
        var items = new List<int>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (Indent(lines[i]) == 0 && lines[i].Content.StartsWith("-", StringComparison.Ordinal) &&
                (lines[i].Content.Length == 1 || char.IsWhiteSpace(lines[i].Content[1])))
                items.Add(i);
        }
        return items;
    }

    private static int FindItemEnd(IReadOnlyList<Line> lines, int start, IReadOnlyList<int> starts, int fallback)
    {
        for (var i = 0; i < starts.Count; i++)
            if (starts[i] == start && i + 1 < starts.Count)
                return starts[i + 1];
        return fallback;
    }

    private static string? ReadItemId(Line line, int itemIndent)
    {
        var content = line.Content[itemIndent..].TrimStart();
        if (!content.StartsWith("-", StringComparison.Ordinal))
            return null;
        content = content[1..].TrimStart();
        return TryParseKeyValue(content, out var key, out var value, out _) && key == "id" && value.Length > 0
            ? ParseScalar(value)
            : null;
    }

    private static bool TryParseKeyValue(string content, out string key, out string value, out int colon)
    {
        var trimmed = content.TrimStart();
        var quote = '\0';
        colon = -1;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (quote != '\0')
            {
                if (c == quote && (quote != '\'' || i + 1 >= trimmed.Length || trimmed[i + 1] != '\'')) quote = '\0';
                else if (quote == '\'' && c == '\'' && i + 1 < trimmed.Length && trimmed[i + 1] == '\'') i++;
                continue;
            }
            if (c is '\'' or '"') { quote = c; continue; }
            if (c == ':') { colon = i; break; }
        }
        if (colon < 0) { key = value = string.Empty; return false; }
        key = ParseScalar(trimmed[..colon].Trim());
        value = StripComment(trimmed[(colon + 1)..].Trim());
        return key.Length > 0;
    }

    private static string ParseScalar(string value)
    {
        value = StripComment(value.Trim());
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return Regex.Unescape(value[1..^1]);
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        return value;
    }

    private static string StripComment(string value)
    {
        var single = false;
        var doubleQuoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\'' && !doubleQuoted) single = !single;
            else if (value[i] == '"' && !single && (i == 0 || value[i - 1] != '\\')) doubleQuoted = !doubleQuoted;
            else if (value[i] == '#' && !single && !doubleQuoted && (i == 0 || char.IsWhiteSpace(value[i - 1])))
                return value[..i].TrimEnd();
        }
        return value;
    }

    private static bool IsEmptyMappingValue(Line line) =>
        TryParseKeyValue(line.Content, out _, out var value, out _) && value.Length == 0;

    private static bool IsIgnorable(string content) => string.IsNullOrWhiteSpace(content) || content.TrimStart().StartsWith('#');
    private static int Indent(Line line) => line.Content.Length - line.Content.TrimStart(' ').Length;
    private static InvalidDataException Invalid(string message) => new(message);

    private static string DetectNewline(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static List<Line> SplitLines(string text)
    {
        var lines = new List<Line>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n')) continue;
            var contentEnd = i;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            lines.Add(new Line(start, text[start..contentEnd], true));
            start = i + 1;
        }
        if (start < text.Length)
            lines.Add(new Line(start, text[start..], false));
        return lines;
    }

    private sealed record Line(int Start, string Content, bool HasNewline);
    private sealed record ModelEntry(string Id, int Start, int End, int ItemIndent, int PropertyIndent, int ReasoningLine, int ReasoningEnd);
    private sealed record Edit(int Start, int End, string Replacement);
}
