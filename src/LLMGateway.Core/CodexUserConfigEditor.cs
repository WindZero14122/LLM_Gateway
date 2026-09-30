using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLMGateway.Core;

/// <summary>
/// Reversible, line-preserving editor for the root Codex settings the Gateway
/// integration owns. Codex routes every provider through its built-in
/// <c>openai</c> provider, whose endpoint the <c>openai_base_url</c> key
/// redirects to the Gateway, so the user's ChatGPT login stays intact.
/// </summary>
public static class CodexUserConfigEditor
{
    private const string RootBegin = "# BEGIN LLM Gateway Codex root settings v1";
    private const string RootEnd = "# END LLM Gateway Codex root settings v1";
    private const string ProviderBegin = "# BEGIN LLM Gateway Codex provider v1";
    private const string ProviderEnd = "# END LLM Gateway Codex provider v1";
    private const string PreviousPrefix = "# llm-gateway-previous-root-base64: ";
    private const string RootHashPrefix = "# llm-gateway-root-sha256: ";
    private const string ProviderHashPrefix = "# llm-gateway-provider-sha256: ";
    private const string SlotPrefix = "# llm-gateway-prior-root-slot: ";
    private const string ProviderSlot = SlotPrefix + "model_provider";
    private const string CatalogSlot = SlotPrefix + "model_catalog_json";
    private const string OpenAiBaseUrlSlot = SlotPrefix + "openai_base_url";
    private const string ChatGptBaseUrlSlot = SlotPrefix + "chatgpt_base_url";
    private const string ModelSlot = SlotPrefix + "model";
    private const string ProviderId = "openai";

    /// <summary>
    /// Root keys this integration owns. Each one is replaced while applied and
    /// restored to its original line afterwards.
    /// </summary>
    private static readonly string[] ManagedRootKeys =
    [
        "model_provider",
        "model_catalog_json",
        "openai_base_url",
        "model",
    ];

    private static readonly Dictionary<string, string> SlotByKey = new(StringComparer.Ordinal)
    {
        ["model_provider"] = ProviderSlot,
        ["model_catalog_json"] = CatalogSlot,
        ["openai_base_url"] = OpenAiBaseUrlSlot,
        ["chatgpt_base_url"] = ChatGptBaseUrlSlot,
        ["model"] = ModelSlot,
    };

    private static readonly HashSet<string> ManagedRootKeySet = new(ManagedRootKeys, StringComparer.Ordinal);

    // First provider-block revision. It is still accepted so a configuration
    // written by an earlier gateway build can always be restored.
    private static readonly string[] LegacyProviderHashes =
    [
        "0C57474BA0C9A034BD42E24E7BD523E3A156497F7A4B049C19103CD9BF9B826D",
    ];

    private static readonly Regex RootSetting = new(
        @"^\s*(?<key>model_provider|model_catalog_json|openai_base_url|chatgpt_base_url|model|""model_provider""|""model_catalog_json""|""openai_base_url""|""chatgpt_base_url""|""model""|'model_provider'|'model_catalog_json'|'openai_base_url'|'chatgpt_base_url'|'model')\s*=",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TableHeader = new(@"^\s*\[{1,2}[^\]]+\]{1,2}\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GatewayTable = new(@"^\s*\[\s*model_providers\s*\.\s*(?:llm_gateway|""llm_gateway""|'llm_gateway')\s*(?:\.\s*auth)?\s*\]\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Apply(
        string? configText,
        string catalogPath,
        int gatewayPort,
        string authScriptPath,
        string? gatewayCatalogJson = null)
    {
        if (string.IsNullOrWhiteSpace(catalogPath)) throw new ArgumentException("A local model catalog path is required.", nameof(catalogPath));
        if (string.IsNullOrWhiteSpace(authScriptPath)) throw new ArgumentException("An authentication script path is required.", nameof(authScriptPath));
        if (gatewayPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(gatewayPort));

        var text = configText ?? string.Empty;
        var lines = Split(text, out var newline, out var finalNewline);
        var rootBlock = FindBlocks(lines).Root;

        string? priorRoot = null;
        string? selectedModel = null;
        string? selectedModelLine = null;
        var rootInsertIndex = FirstTableIndex(lines);
        if (rootBlock is not null)
        {
            priorRoot = ValidateRootBlock(lines, rootBlock);
            var priorSettings = DecodePreviousRoot(priorRoot);
            selectedModelLine = FindModelSettingLine(lines, rootBlock.Start + 3, rootBlock.End);
            selectedModel = selectedModelLine is null ? null : ReadTomlStringValue(selectedModelLine, "model");
            var legacyModel = GetRootSettings(lines, FirstTableIndex(lines))
                .Where(item => item.Key == "model" && (item.Index < rootBlock.Start || item.Index > rootBlock.End))
                .ToArray();
            if (legacyModel.Length > 1)
                throw new InvalidOperationException("Duplicate Codex model settings prevent safe integration.");
            if (legacyModel.Length == 1)
            {
                selectedModelLine ??= legacyModel[0].Line;
                selectedModel ??= ReadTomlStringValue(legacyModel[0].Line, "model");
                if (!priorSettings.ContainsKey("model"))
                {
                    priorSettings["model"] = legacyModel[0].Line;
                    lines[legacyModel[0].Index] = ModelSlot;
                    priorRoot = EncodePreviousRoot(priorSettings);
                }
            }

            EnsureNoManagedSettingsOutsideBlock(lines, rootBlock, priorSettings);
            lines.RemoveRange(rootBlock.Start, rootBlock.Length);
            rootInsertIndex = rootBlock.Start;
        }
        else
        {
            if (FindRootSlotIndices(lines).Count > 0)
                throw new InvalidOperationException("Reserved Codex integration anchors already exist outside a managed block.");
            var tableIndex = FirstTableIndex(lines);
            var rootSettings = GetRootSettings(lines, tableIndex);
            if (rootSettings.GroupBy(static setting => setting.Key, StringComparer.Ordinal).Any(static group => group.Count() > 1))
                throw new InvalidOperationException("Duplicate Codex root settings prevent safe integration.");

            var previous = rootSettings.ToDictionary(
                static item => item.Key,
                static item => (string?)item.Line,
                StringComparer.Ordinal);
            selectedModel = rootSettings.FirstOrDefault(static item => item.Key == "model") is { Line: { } modelLine }
                ? ReadTomlStringValue(modelLine, "model")
                : null;
            selectedModelLine = rootSettings.FirstOrDefault(static item => item.Key == "model") is { Line: { } originalModelLine }
                ? originalModelLine
                : null;
            priorRoot = EncodePreviousRoot(previous);
            if (rootSettings.Count > 0)
                rootInsertIndex = rootSettings.Min(static item => item.Index);
            foreach (var item in rootSettings)
                lines[item.Index] = SlotByKey[item.Key];
        }

        // Earlier revisions added a dedicated provider table. The built-in
        // openai provider cannot be overridden, so a stale table would make
        // Codex refuse to load the configuration at all.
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

        if (selectedModel is not null && gatewayCatalogJson is not null &&
            ResolveCatalogModelSlug(selectedModel, gatewayCatalogJson) is { } catalogSlug)
        {
            selectedModel = catalogSlug;
            selectedModelLine = "model = " + QuoteTomlString(catalogSlug);
        }

        var rootLines = RenderRootBlock(priorRoot!, catalogPath, gatewayPort, selectedModelLine);
        rootInsertIndex = Math.Clamp(rootInsertIndex, 0, FirstTableIndex(lines));
        lines.InsertRange(rootInsertIndex, rootLines);

        return Join(lines, newline, finalNewline);
    }

    public static string Restore(string configText)
    {
        ArgumentNullException.ThrowIfNull(configText);
        var lines = Split(configText, out var newline, out var finalNewline);
        var blocks = FindBlocks(lines);
        if (blocks.Root is null)
            throw new InvalidOperationException("The managed Codex root settings must exist before restoration.");
        if (blocks.Provider is not null && blocks.Provider.Start <= blocks.Root.End)
            throw new InvalidOperationException("The managed Codex blocks are out of order.");

        var providerWasAtEnd = blocks.Provider is not null && blocks.Provider.End == lines.Count - 1;
        var previousRoot = ValidateRootBlock(lines, blocks.Root);
        if (blocks.Provider is not null) ValidateProviderBlock(lines, blocks.Provider);
        EnsureNoManagedSettingsOutsideBlock(lines, blocks.Root, DecodePreviousRoot(previousRoot));
        var previous = DecodePreviousRoot(previousRoot);

        var root = blocks.Root;
        if (blocks.Provider is { } provider) lines.RemoveRange(provider.Start, provider.Length);

        // Anchors are comments that stand in for the original root lines, so
        // the key comes from the anchor itself rather than a settings match.
        foreach (var index in FindRootSlotIndices(lines))
        {
            var key = lines[index][SlotPrefix.Length..].Trim();
            if (previous.TryGetValue(key, out var original) && original is not null)
                lines[index] = original;
            else
                lines[index] = null!;
        }

        lines.RemoveRange(root.Start, root.Length);
        lines.RemoveAll(static line => line is null);

        return Join(lines, newline, providerWasAtEnd ? finalNewline : finalNewline);
    }

    public static CodexUserConfigStatus Inspect(string? configText)
    {
        if (configText is null) return CodexUserConfigStatus.NotApplied;
        var lines = Split(configText, out _, out _);
        try
        {
            var blocks = FindBlocks(lines);
            if (blocks.Root is null && blocks.Provider is null) return CodexUserConfigStatus.NotApplied;
            if (blocks.Root is null) return CodexUserConfigStatus.Invalid;
            var previousRoot = ValidateRootBlock(lines, blocks.Root);
            if (blocks.Provider is not null) ValidateProviderBlock(lines, blocks.Provider);
            EnsureNoManagedSettingsOutsideBlock(lines, blocks.Root, DecodePreviousRoot(previousRoot));
            ValidateRootSlots(lines, blocks.Root, DecodePreviousRoot(previousRoot));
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

    public static int ReadManagedGatewayPort(string configText)
    {
        ArgumentNullException.ThrowIfNull(configText);
        var lines = Split(configText, out _, out _);
        var block = FindBlocks(lines).Root ?? throw new InvalidOperationException("The managed Codex root settings must exist before refreshing the model selection.");
        _ = ValidateRootBlock(lines, block);
        for (var index = block.Start + 3; index < block.End; index++)
        {
            if (!IsSettingLine(lines[index], "openai_base_url")) continue;
            var value = ReadTomlStringValue(lines[index], "openai_base_url");
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" &&
                uri.AbsolutePath == "/v1" && uri.Port is >= 1 and <= 65535)
                return uri.Port;
        }
        throw new InvalidOperationException("The managed Codex Gateway URL is invalid.");
    }

    private static List<string> RenderRootBlock(string previousBase64, string catalogPath, int gatewayPort, string? selectedModelLine)
    {
        var settings = new List<string>
        {
            "model_provider = " + QuoteTomlString(ProviderId),
            "model_catalog_json = " + QuoteTomlString(catalogPath),
            "openai_base_url = " + QuoteTomlString($"http://127.0.0.1:{gatewayPort}/v1"),
        };
        if (selectedModelLine is not null)
            settings.Add(selectedModelLine);
        return
        [
            RootBegin,
            PreviousPrefix + previousBase64,
            RootHashPrefix + HashManagedRootSettings(settings),
            .. settings,
            RootEnd,
        ];
    }

    private static string ValidateRootBlock(IReadOnlyList<string> lines, Block block)
    {
        if (block.Length < 5 || lines[block.Start] != RootBegin || lines[block.End] != RootEnd || block.Start >= FirstTableIndex(lines))
            throw new InvalidOperationException("The managed Codex root block is malformed.");
        var metadata = lines[block.Start + 1];
        if (!metadata.StartsWith(PreviousPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("The managed Codex root block metadata is missing.");
        var hashLine = lines[block.Start + 2];
        if (!hashLine.StartsWith(RootHashPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("The managed Codex root block integrity marker is missing.");
        var settings = lines.Skip(block.Start + 3).Take(block.End - block.Start - 3).ToArray();
        if (!IsCurrentRootShape(settings) && !IsLegacyRootShape(settings))
            throw new InvalidOperationException("The managed Codex root settings were externally edited.");
        if (!IsRootBlockIntact(hashLine[RootHashPrefix.Length..], settings, metadata[PreviousPrefix.Length..]))
            throw new InvalidOperationException("The managed Codex root settings were externally edited.");
        _ = DecodePreviousRoot(metadata[PreviousPrefix.Length..]);
        return metadata[PreviousPrefix.Length..];
    }

    private static bool IsCurrentRootShape(IReadOnlyList<string> settings)
    {
        if (settings.Count is not (3 or 4)) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var setting in settings)
        {
            var match = RootSetting.Match(setting);
            if (!match.Success) return false;
            var key = NormalizeRootKey(match.Groups["key"].Value);
            if (!ManagedRootKeySet.Contains(key) || !seen.Add(key)) return false;
        }

        return seen.Contains("model_provider") && seen.Contains("model_catalog_json") && seen.Contains("openai_base_url");
    }

    private static bool IsLegacyRootShape(IReadOnlyList<string> settings)
    {
        if (settings.Count is not (2 or 3)) return false;
        if (!IsSettingLine(settings[0], "model_provider") || !IsSettingLine(settings[1], "model_catalog_json")) return false;
        return settings.Count == 2 || IsSettingLine(settings[2], "model_provider");
    }

    private static bool IsRootBlockIntact(string recordedHash, IReadOnlyList<string> settings, string metadataBase64)
    {
        if (CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(recordedHash),
                Encoding.ASCII.GetBytes(HashManagedRootSettings(settings))))
        {
            return true;
        }

        // Older revisions sealed one of two extra inputs into the recorded
        // hash. Accept them so an existing integration stays inspectable and
        // restorable instead of being reported as externally edited.
        return CryptographicOperations.FixedTimeEquals(
                   Encoding.ASCII.GetBytes(recordedHash),
                   Encoding.ASCII.GetBytes(HashLines([.. settings, metadataBase64]))) ||
               CryptographicOperations.FixedTimeEquals(
                   Encoding.ASCII.GetBytes(recordedHash),
                   Encoding.ASCII.GetBytes(HashLines([.. settings, ProviderId])));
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

    private static Dictionary<string, string?> DecodePreviousRoot(string base64)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            var text = Encoding.UTF8.GetString(bytes);
            // The first revision wrote explicit PascalCase fields; the current
            // one writes the managed key map directly.
            var previous = text.Contains("ModelProviderLine", StringComparison.Ordinal)
                ? DecodeLegacyPreviousRoot(bytes)
                : JsonSerializer.Deserialize<Dictionary<string, string?>>(bytes);
            if (previous is null || previous.Keys.Any(key => !ManagedRootKeySet.Contains(key)))
                throw new InvalidOperationException("The managed Codex root metadata is invalid.");
            foreach (var pair in previous)
            {
                if (pair.Value is not null && !IsSettingLine(pair.Value, pair.Key))
                    throw new InvalidOperationException("The managed Codex root metadata is invalid.");
            }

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

    /// <summary>
    /// Reads the metadata written by the first root-block revision, whose JSON
    /// named the two preserved lines explicitly, into the current key map.
    /// </summary>
    private static Dictionary<string, string?>? DecodeLegacyPreviousRoot(byte[] bytes)
    {
        var legacy = JsonSerializer.Deserialize<LegacyPreviousRootSettings>(bytes);
        if (legacy is null) return null;
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["model_provider"] = legacy.ModelProviderLine,
            ["model_catalog_json"] = legacy.ModelCatalogJsonLine,
        };
    }

    private sealed record LegacyPreviousRootSettings(
        string? ModelProviderLine,
        string? ModelCatalogJsonLine,
        bool OriginalFinalNewline);

    private static bool IsSettingLine(string line, string expectedKey) =>
        RootSetting.Match(line) is { Success: true } match && NormalizeRootKey(match.Groups["key"].Value) == expectedKey;

    private static void EnsureNoManagedSettingsOutsideBlock(
        IReadOnlyList<string> lines,
        Block block,
        IReadOnlyDictionary<string, string?> previous)
    {
        var rootEnd = FirstTableIndex(lines);
        var outside = GetRootSettings(lines, rootEnd).Where(item => item.Index < block.Start || item.Index > block.End).ToArray();
        var managedSettings = lines.Skip(block.Start + 3).Take(block.End - block.Start - 3).ToArray();
        var hasLegacyModelOutside = !managedSettings.Any(line => IsSettingLine(line, "model")) &&
                                    !previous.ContainsKey("model") &&
                                    FindRootSlotIndices(lines).All(index => lines[index] != ModelSlot) &&
                                    outside.Count(item => item.Key == "model") == 1;
        foreach (var item in outside)
        {
            if (item.Key == "model" && hasLegacyModelOutside)
                continue;
            throw new InvalidOperationException("Managed Codex root settings were duplicated outside their managed block.");
        }
    }

    private static string? FindModelSettingLine(IReadOnlyList<string> lines, int start, int end)
    {
        for (var index = start; index < end; index++)
        {
            var match = RootSetting.Match(lines[index]);
            if (match.Success && NormalizeRootKey(match.Groups["key"].Value) == "model")
                return lines[index];
        }
        return null;
    }

    private static string? ReadTomlStringValue(string line, string expectedKey)
    {
        var match = RootSetting.Match(line);
        if (!match.Success || NormalizeRootKey(match.Groups["key"].Value) != expectedKey) return null;
        var value = line[(match.Length)..].TrimStart();
        if (value.Length < 2) return null;
        if (value[0] == '\'')
        {
            var closing = value.IndexOf('\'', 1);
            if (closing <= 0) return null;
            var suffix = value[(closing + 1)..].TrimStart();
            return suffix.Length == 0 || suffix.StartsWith('#') ? value[1..closing] : null;
        }
        if (value[0] != '"') return null;
        var escaped = false;
        for (var index = 1; index < value.Length; index++)
        {
            if (value[index] == '"' && !escaped)
            {
                var suffix = value[(index + 1)..].TrimStart();
                if (suffix.Length > 0 && !suffix.StartsWith('#')) return null;
                try { return JsonSerializer.Deserialize<string>(value[..(index + 1)]); }
                catch (JsonException) { return null; }
            }
            if (value[index] == '\\' && !escaped) escaped = true;
            else escaped = false;
        }
        return null;
    }

    private static string EncodePreviousRoot(IReadOnlyDictionary<string, string?> previous) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(previous));

    private static string? ResolveCatalogModelSlug(string selectedModel, string catalogJson)
    {
        try
        {
            using var document = JsonDocument.Parse(catalogJson);
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object ||
                    !model.TryGetProperty("slug", out var slug) || slug.ValueKind != JsonValueKind.String ||
                    !model.TryGetProperty("display_name", out var displayName) || displayName.ValueKind != JsonValueKind.String)
                    continue;
                var display = displayName.GetString();
                var modelSlug = slug.GetString();
                if (display is not null && modelSlug is not null &&
                    string.Equals(display, selectedModel, StringComparison.Ordinal) &&
                    string.Equals(modelSlug, CodexModelIdAlias.ToSlug(display), StringComparison.Ordinal))
                    return modelSlug;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return null;
    }

    private static void ValidateRootSlots(IReadOnlyList<string> lines, Block rootBlock, Dictionary<string, string?> previous)
    {
        var slots = FindRootSlotIndices(lines);
        var rootSettings = lines.Skip(rootBlock.Start + 3).Take(rootBlock.End - rootBlock.Start - 3).ToArray();
        if (IsLegacyRootShape(rootSettings))
        {
            foreach (var key in ManagedRootKeys.Where(static key => key != "model"))
            {
                var expected = previous.TryGetValue(key, out var previousLine) && previousLine is not null ? 1 : 0;
                if (slots.Count(index => lines[index] == SlotByKey[key]) != expected)
                    throw new InvalidOperationException("The preserved Codex root setting anchors are ambiguous or were edited.");
            }
            var legacyModelSlots = slots.Count(index => lines[index] == ModelSlot);
            var legacyModelLines = GetRootSettings(lines, FirstTableIndex(lines)).Count(item => item.Key == "model");
            var hasPreviousModel = previous.TryGetValue("model", out var previousModel) && previousModel is not null;
            if (legacyModelLines > 1 ||
                (hasPreviousModel && legacyModelSlots != 1) ||
                (!hasPreviousModel && (legacyModelSlots > 1 || (legacyModelSlots == 1 && legacyModelLines != 1))))
                throw new InvalidOperationException("The preserved Codex root setting anchors are ambiguous or were edited.");
            return;
        }

        foreach (var key in ManagedRootKeys)
        {
            var expected = previous.TryGetValue(key, out var line) && line is not null ? 1 : 0;
            var actual = slots.Count(index => lines[index] == SlotByKey[key]);
            if (actual != expected)
                throw new InvalidOperationException("The preserved Codex root setting anchors are ambiguous or were edited.");
        }

        if (slots.Any(index => index >= rootBlock.Start && index <= rootBlock.End))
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
            if (multiline == MultilineString.None && arrayDepth == 0 &&
                (lines[index].StartsWith(SlotPrefix, StringComparison.Ordinal)))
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

    // Codex may update its selected model in place while the integration is
    // active. Protect the Gateway-owned routing settings, not that user choice.
    private static string HashManagedRootSettings(IEnumerable<string> settings) =>
        HashLines(settings.Where(static line => !IsSettingLine(line, "model")));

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
