using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLMGateway.Core;

/// <summary>Reversible, line-preserving editor for the two root Codex settings and one provider table.</summary>
public static class CodexUserConfigEditor
{
    private const string RootBegin = "# BEGIN LLM Gateway Codex root settings v1";
    private const string RootEnd = "# END LLM Gateway Codex root settings v1";
    private const string ProviderBegin = "# BEGIN LLM Gateway Codex provider v1";
    private const string ProviderEnd = "# END LLM Gateway Codex provider v1";
    private const string PreviousPrefix = "# llm-gateway-previous-root-base64: ";
    private const string RootHashPrefix = "# llm-gateway-root-sha256: ";
    private const string ProviderHashPrefix = "# llm-gateway-provider-sha256: ";
    private const string ProviderSlot = "# llm-gateway-prior-root-slot: model_provider";
    private const string CatalogSlot = "# llm-gateway-prior-root-slot: model_catalog_json";
    // First provider-block revision. It is still accepted so a configuration
    // written by an earlier gateway build can always be restored.
    private static readonly string[] LegacyProviderHashes =
    [
        "0C57474BA0C9A034BD42E24E7BD523E3A156497F7A4B049C19103CD9BF9B826D",
    ];
    private const string AuthCommand = "powershell.exe";
    private const int AuthRefreshIntervalMilliseconds = 600_000;
    private const int AuthTimeoutMilliseconds = 30_000;
    private static readonly Regex RootSetting = new(@"^\s*(?<key>model_provider|model_catalog_json|""model_provider""|""model_catalog_json""|'model_provider'|'model_catalog_json')\s*=", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TableHeader = new(@"^\s*\[{1,2}[^\]]+\]{1,2}\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GatewayTable = new(@"^\s*\[\s*model_providers\s*\.\s*(?:llm_gateway|""llm_gateway""|'llm_gateway')\s*(?:\.\s*auth)?\s*\]\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Apply(string? configText, string catalogPath, int gatewayPort, string authScriptPath)
    {
        if (string.IsNullOrWhiteSpace(catalogPath)) throw new ArgumentException("A local model catalog path is required.", nameof(catalogPath));
        if (string.IsNullOrWhiteSpace(authScriptPath)) throw new ArgumentException("An authentication script path is required.", nameof(authScriptPath));
        if (gatewayPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(gatewayPort));

        var text = configText ?? string.Empty;
        var lines = Split(text, out var newline, out var finalNewline);
        var markers = FindBlocks(lines);
        if ((markers.Root is null) != (markers.Provider is null))
            throw new InvalidOperationException("Only one managed Codex block remains; safe repair is ambiguous.");
        var rootBlock = markers.Root;

        string? priorRoot = null;
        var rootInsertIndex = FirstTableIndex(lines);
        if (rootBlock is not null)
        {
            priorRoot = ValidateRootBlock(lines, rootBlock);
            EnsureNoRootSettingsOutsideBlock(lines, rootBlock);
            ValidateRootSlots(lines, rootBlock, DecodePreviousRoot(priorRoot));
            rootInsertIndex = rootBlock.Start;
            lines.RemoveRange(rootBlock.Start, rootBlock.Length);
        }
        else
        {
            if (FindRootSlotIndices(lines).Count > 0)
                throw new InvalidOperationException("Reserved Codex integration anchors already exist outside a managed block.");
            var tableIndex = FirstTableIndex(lines);
            var rootSettings = GetRootSettings(lines, tableIndex);
            if (rootSettings.GroupBy(static setting => setting.Key, StringComparer.Ordinal).Any(static group => group.Count() > 1))
                throw new InvalidOperationException("Duplicate Codex root settings prevent safe integration.");

            var previous = new PreviousRootSettings(
                FindRootSettingLine(rootSettings, "model_provider"),
                FindRootSettingLine(rootSettings, "model_catalog_json"),
                finalNewline);
            priorRoot = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(previous));
            if (rootSettings.Count > 0)
                rootInsertIndex = rootSettings.Min(static item => item.Index);
            foreach (var item in rootSettings)
                lines[item.Index] = item.Key == "model_provider" ? ProviderSlot : CatalogSlot;
        }

        var providerBlock = FindBlocks(lines).Provider;
        if (providerBlock is not null)
        {
            ValidateProviderBlock(lines, providerBlock);
            lines.RemoveRange(providerBlock.Start, providerBlock.Length);
        }
        else if (ContainsGatewayTable(lines))
        {
            throw new InvalidOperationException("A foreign llm_gateway provider table already exists.");
        }

        var rootLines = RenderRootBlock(priorRoot!, catalogPath);
        rootInsertIndex = Math.Clamp(rootInsertIndex, 0, FirstTableIndex(lines));
        lines.InsertRange(rootInsertIndex, rootLines);

        var providerLines = RenderProviderBlock(gatewayPort, authScriptPath);
        lines.AddRange(providerLines);

        return Join(lines, newline, finalNewline);
    }

    public static string Restore(string configText)
    {
        ArgumentNullException.ThrowIfNull(configText);
        var lines = Split(configText, out var newline, out var finalNewline);
        var blocks = FindBlocks(lines);
        if (blocks.Root is null || blocks.Provider is null)
            throw new InvalidOperationException("Both managed Codex blocks must exist before restoration.");
        if (blocks.Provider.Start <= blocks.Root.End)
            throw new InvalidOperationException("The managed Codex blocks are out of order.");

        var providerWasAtEnd = blocks.Provider.End == lines.Count - 1;
        var previousRoot = ValidateRootBlock(lines, blocks.Root);
        ValidateProviderBlock(lines, blocks.Provider);
        EnsureNoRootSettingsOutsideBlock(lines, blocks.Root);
        var previous = DecodePreviousRoot(previousRoot);
        ValidateRootSlots(lines, blocks.Root, previous);

        // Delete the later block first so the earlier block's indices remain valid.
        var root = blocks.Root;
        var provider = blocks.Provider;
        var slots = FindRootSlotIndices(lines);
        foreach (var index in slots)
        {
            if (lines[index] == ProviderSlot && previous.ModelProviderLine is not null)
                lines[index] = previous.ModelProviderLine;
            else if (lines[index] == CatalogSlot && previous.ModelCatalogJsonLine is not null)
                lines[index] = previous.ModelCatalogJsonLine;
        }
        lines.RemoveRange(provider.Start, provider.Length);
        lines.RemoveRange(root.Start, root.Length);

        return Join(lines, newline, providerWasAtEnd ? previous.OriginalFinalNewline : finalNewline);
    }

    public static CodexUserConfigStatus Inspect(string? configText)
    {
        if (configText is null) return CodexUserConfigStatus.NotApplied;
        var lines = Split(configText, out _, out _);
        try
        {
            var blocks = FindBlocks(lines);
            if (blocks.Root is null && blocks.Provider is null) return CodexUserConfigStatus.NotApplied;
            if (blocks.Root is null || blocks.Provider is null) return CodexUserConfigStatus.Invalid;
            ValidateRootBlock(lines, blocks.Root);
            ValidateProviderBlock(lines, blocks.Provider);
            EnsureNoRootSettingsOutsideBlock(lines, blocks.Root);
            ValidateRootSlots(lines, blocks.Root, DecodePreviousRoot(ValidateRootBlock(lines, blocks.Root)));
            return CodexUserConfigStatus.Applied;
        }
        catch (InvalidOperationException)
        {
            return CodexUserConfigStatus.Invalid;
        }
    }

    public static string QuoteTomlString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (character < 0x20 || character == 0x7f) builder.Append("\\u").Append(((int)character).ToString("x4"));
                    else builder.Append(character);
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    private static List<string> RenderRootBlock(string previousBase64, string catalogPath)
    {
        var settings = new[]
        {
            "model_provider = \"llm_gateway\"",
            "model_catalog_json = " + QuoteTomlString(catalogPath),
        };
        return
        [
            RootBegin,
            PreviousPrefix + previousBase64,
            RootHashPrefix + HashLines(settings),
            .. settings,
            RootEnd,
        ];
    }

    private static List<string> RenderProviderBlock(int gatewayPort, string scriptPath)
    {
        var body = new List<string>
        {
            string.Empty,
            "[model_providers.llm_gateway]",
            "name = \"LLM Gateway\"",
            "base_url = " + QuoteTomlString($"http://127.0.0.1:{gatewayPort}/v1"),
            "wire_api = \"responses\"",
            "[model_providers.llm_gateway.auth]",
            "command = " + QuoteTomlString(AuthCommand),
            "args = [" + string.Join(", ", BuildAuthArguments(scriptPath).Select(QuoteTomlString)) + "]",
            // The credential command must start a process, so keep the bearer
            // token cached instead of re-running it for every request.
            "refresh_interval_ms = " + AuthRefreshIntervalMilliseconds,
            "timeout_ms = " + AuthTimeoutMilliseconds,
        };
        return [ProviderBegin, ProviderHashPrefix + HashLines(body), .. body, ProviderEnd];
    }

    private static List<string> BuildAuthArguments(string scriptPath) =>
    [
        "-NoLogo",
        "-NoProfile",
        "-NonInteractive",
        "-ExecutionPolicy",
        "Bypass",
        "-File",
        scriptPath,
    ];

    private static string ValidateRootBlock(IReadOnlyList<string> lines, Block block)
    {
        if (block.Length < 6 || lines[block.Start] != RootBegin || lines[block.End] != RootEnd || block.Start >= FirstTableIndex(lines))
            throw new InvalidOperationException("The managed Codex root block is malformed.");
        var metadata = lines[block.Start + 1];
        if (!metadata.StartsWith(PreviousPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("The managed Codex root block metadata is missing.");
        var hashLine = lines[block.Start + 2];
        if (!hashLine.StartsWith(RootHashPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("The managed Codex root block integrity marker is missing.");
        var settings = lines.Skip(block.Start + 3).Take(block.End - block.Start - 3).ToArray();
        if (settings.Length != 2 || !settings[0].StartsWith("model_provider =", StringComparison.Ordinal) || !settings[1].StartsWith("model_catalog_json =", StringComparison.Ordinal))
            throw new InvalidOperationException("The managed Codex root settings were externally edited.");
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(hashLine[RootHashPrefix.Length..]),
                Encoding.ASCII.GetBytes(HashLines(settings))))
            throw new InvalidOperationException("The managed Codex root settings were externally edited.");
        _ = DecodePreviousRoot(metadata[PreviousPrefix.Length..]);
        return metadata[PreviousPrefix.Length..];
    }

    private static void ValidateProviderBlock(IReadOnlyList<string> lines, Block block)
    {
        if (block.Length < 4 || lines[block.Start] != ProviderBegin || lines[block.End] != ProviderEnd)
            throw new InvalidOperationException("The managed Codex provider block is malformed.");
        var hashLine = lines[block.Start + 1];
        if (!hashLine.StartsWith(ProviderHashPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("The managed Codex provider integrity marker is missing.");
        var body = lines.Skip(block.Start + 2).Take(block.End - block.Start - 2).ToArray();
        if (body.Length < 2 || body[0].Length != 0 || !GatewayTable.IsMatch(body[1]) || !body.Any(static line => line.StartsWith("command =", StringComparison.Ordinal)))
            throw new InvalidOperationException("The managed Codex provider settings were externally edited.");
        var recordedHash = hashLine[ProviderHashPrefix.Length..];
        var matchesCurrentRevision = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(recordedHash),
            Encoding.ASCII.GetBytes(HashLines(body)));
        // A block written by an earlier gateway build carries that revision's
        // recorded hash. It is still intact, so restoring it stays safe.
        var matchesLegacyRevision = LegacyProviderHashes.Contains(recordedHash, StringComparer.OrdinalIgnoreCase);
        if (!matchesCurrentRevision && !matchesLegacyRevision)
            throw new InvalidOperationException("The managed Codex provider settings were externally edited.");
    }

    private static PreviousRootSettings DecodePreviousRoot(string base64)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            var previous = JsonSerializer.Deserialize<PreviousRootSettings>(bytes);
            if (previous is null ||
                (previous.ModelProviderLine is not null && !IsSettingLine(previous.ModelProviderLine, "model_provider")) ||
                (previous.ModelCatalogJsonLine is not null && !IsSettingLine(previous.ModelCatalogJsonLine, "model_catalog_json")))
                throw new InvalidOperationException("The managed Codex root metadata is invalid.");
            return previous;
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("The managed Codex root metadata is invalid.", exception);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The managed Codex root metadata is invalid.", exception);
        }
    }

    private static bool IsSettingLine(string line, string expectedKey) =>
        RootSetting.Match(line) is { Success: true } match && NormalizeRootKey(match.Groups["key"].Value) == expectedKey;

    private static void EnsureNoRootSettingsOutsideBlock(IReadOnlyList<string> lines, Block block)
    {
        var rootEnd = FirstTableIndex(lines);
        var outside = GetRootSettings(lines, rootEnd).Where(item => item.Index < block.Start || item.Index > block.End).ToArray();
        if (outside.Length > 0) throw new InvalidOperationException("Managed Codex root settings were duplicated outside their managed block.");
    }

    private static void ValidateRootSlots(IReadOnlyList<string> lines, Block rootBlock, PreviousRootSettings previous)
    {
        var slots = FindRootSlotIndices(lines);
        var providerSlots = slots.Count(index => lines[index] == ProviderSlot);
        var catalogSlots = slots.Count(index => lines[index] == CatalogSlot);
        if (providerSlots != (previous.ModelProviderLine is null ? 0 : 1) ||
            catalogSlots != (previous.ModelCatalogJsonLine is null ? 0 : 1) ||
            slots.Any(index => index >= rootBlock.Start && index <= rootBlock.End))
            throw new InvalidOperationException("The preserved Codex root setting anchors are ambiguous or were edited.");
    }

    private static List<int> FindRootSlotIndices(IReadOnlyList<string> lines)
    {
        var result = new List<int>();
        var rootEnd = FirstTableIndex(lines);
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var index = 0; index < rootEnd; index++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0 && (lines[index] == ProviderSlot || lines[index] == CatalogSlot))
                result.Add(index);
            ScanTomlLine(lines[index], ref multiline, ref arrayDepth);
        }
        return result;
    }

    private static List<(int Index, string Key, string Line)> GetRootSettings(IReadOnlyList<string> lines, int end)
    {
        var settings = new List<(int Index, string Key, string Line)>();
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var index = 0; index < end; index++)
        {
            var line = lines[index];
            if (multiline == MultilineString.None && arrayDepth == 0)
            {
                var match = RootSetting.Match(line);
                if (match.Success) settings.Add((index, NormalizeRootKey(match.Groups["key"].Value), line));
            }
            ScanTomlLine(line, ref multiline, ref arrayDepth);
        }
        EnsureClosedTomlDocument(multiline, arrayDepth);
        return settings;
    }

    private static string NormalizeRootKey(string key) => key.Trim('"', '\'');

    private static string? FindRootSettingLine(IReadOnlyList<(int Index, string Key, string Line)> settings, string key) =>
        settings.Where(item => item.Key == key).Select(static item => item.Line).FirstOrDefault();

    private static (Block? Root, Block? Provider) FindBlocks(IReadOnlyList<string> lines)
    {
        var root = FindBlock(lines, RootBegin, RootEnd);
        var provider = FindBlock(lines, ProviderBegin, ProviderEnd);
        return (root, provider);
    }

    private static Block? FindBlock(IReadOnlyList<string> lines, string begin, string end)
    {
        var starts = new List<int>();
        var ends = new List<int>();
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var index = 0; index < lines.Count; index++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0)
            {
                if (lines[index] == begin) starts.Add(index);
                if (lines[index] == end) ends.Add(index);
            }
            ScanTomlLine(lines[index], ref multiline, ref arrayDepth);
        }
        EnsureClosedTomlDocument(multiline, arrayDepth);
        if (starts.Count == 0 && ends.Count == 0) return null;
        if (starts.Count != 1 || ends.Count != 1 || starts[0] >= ends[0])
            throw new InvalidOperationException("Managed Codex configuration markers are ambiguous.");
        return new Block(starts[0], ends[0]);
    }

    private static bool ContainsGatewayTable(IReadOnlyList<string> lines)
    {
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        foreach (var line in lines)
        {
            if (multiline == MultilineString.None && arrayDepth == 0 && GatewayTable.IsMatch(line)) return true;
            ScanTomlLine(line, ref multiline, ref arrayDepth);
        }
        EnsureClosedTomlDocument(multiline, arrayDepth);
        return false;
    }

    private static int FirstTableIndex(IReadOnlyList<string> lines)
    {
        var multiline = MultilineString.None;
        var arrayDepth = 0;
        for (var index = 0; index < lines.Count; index++)
        {
            if (multiline == MultilineString.None && arrayDepth == 0 && TableHeader.IsMatch(lines[index])) return index;
            ScanTomlLine(lines[index], ref multiline, ref arrayDepth);
        }
        EnsureClosedTomlDocument(multiline, arrayDepth);
        return lines.Count;
    }

    private static void ScanTomlLine(string line, ref MultilineString multiline, ref int arrayDepth)
    {
        for (var index = 0; index < line.Length;)
        {
            if (multiline != MultilineString.None)
            {
                var delimiter = multiline == MultilineString.Basic ? "\"\"\"" : "'''";
                if (line.AsSpan(index).StartsWith(delimiter, StringComparison.Ordinal))
                {
                    if (multiline == MultilineString.Basic && IsEscaped(line, index))
                    {
                        index += 3;
                        continue;
                    }
                    if (HasLongQuoteRun(line, index, delimiter[0]))
                        throw new InvalidOperationException("A complex TOML multiline delimiter prevents safe Codex config editing.");
                    multiline = MultilineString.None;
                    index += 3;
                    continue;
                }
                index++;
                continue;
            }

            var current = line[index];
            if (current == '#') return;
            if (current is '"' or '\'')
            {
                var delimiter = current == '"' ? "\"\"\"" : "'''";
                if (line.AsSpan(index).StartsWith(delimiter, StringComparison.Ordinal))
                {
                    multiline = current == '"' ? MultilineString.Basic : MultilineString.Literal;
                    index += 3;
                    continue;
                }

                var start = index++;
                var closed = false;
                while (index < line.Length)
                {
                    if (current == '"' && line[index] == '\\')
                    {
                        index = Math.Min(line.Length, index + 2);
                        continue;
                    }
                    if (line[index++] == current)
                    {
                        closed = true;
                        break;
                    }
                }
                if (!closed)
                    throw new InvalidOperationException($"An unterminated TOML string on line {start + 1} prevents safe Codex config editing.");
                continue;
            }
            if (current == '[') arrayDepth++;
            else if (current == ']')
            {
                arrayDepth--;
                if (arrayDepth < 0)
                    throw new InvalidOperationException("An unbalanced TOML array prevents safe Codex config editing.");
            }
            index++;
        }
    }

    private static void EnsureClosedTomlDocument(MultilineString multiline, int arrayDepth)
    {
        if (multiline != MultilineString.None || arrayDepth != 0)
            throw new InvalidOperationException("An unterminated TOML string or array prevents safe Codex config editing.");
    }

    private static bool IsEscaped(string line, int quoteIndex)
    {
        var backslashes = 0;
        for (var index = quoteIndex - 1; index >= 0 && line[index] == '\\'; index--) backslashes++;
        return (backslashes & 1) != 0;
    }

    private static bool HasLongQuoteRun(string line, int start, char quote)
    {
        var end = start;
        while (end < line.Length && line[end] == quote) end++;
        return end - start > 3;
    }

    private static string HashLines(IEnumerable<string> lines) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));

    private static List<string> Split(string text, out string newline, out bool finalNewline)
    {
        var hasCrLf = text.Contains("\r\n", StringComparison.Ordinal);
        var withoutCrLf = text.Replace("\r\n", string.Empty, StringComparison.Ordinal);
        var hasBareLf = withoutCrLf.Contains('\n');
        var hasBareCr = withoutCrLf.Contains('\r');
        if ((hasCrLf && (hasBareLf || hasBareCr)) || (hasBareLf && hasBareCr))
            throw new InvalidOperationException("Mixed TOML line endings prevent safe Codex config editing.");
        newline = hasCrLf
            ? "\r\n"
            : text.Contains('\r') ? "\r" : "\n";
        finalNewline = text.EndsWith('\n') || text.EndsWith('\r');
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').ToList();
        if (finalNewline && lines.Count > 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static string Join(IEnumerable<string> lines, string newline, bool finalNewline) =>
        string.Join(newline, lines) + (finalNewline ? newline : string.Empty);

    private sealed record Block(int Start, int End)
    {
        public int Length => End - Start + 1;
    }

    private sealed record PreviousRootSettings(string? ModelProviderLine, string? ModelCatalogJsonLine, bool OriginalFinalNewline);

    private enum MultilineString
    {
        None,
        Basic,
        Literal,
    }
}

public enum CodexUserConfigStatus
{
    NotApplied,
    Applied,
    Invalid,
}
