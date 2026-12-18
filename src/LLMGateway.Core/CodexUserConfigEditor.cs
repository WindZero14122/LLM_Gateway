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
    private const string ContextWindowSlot = SlotPrefix + "model_context_window";
    private const string AutoCompactSlot = SlotPrefix + "model_auto_compact_token_limit";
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
        "model_context_window",
        "model_auto_compact_token_limit",
    ];

    private static readonly Dictionary<string, string> SlotByKey = new(StringComparer.Ordinal)
    {
        ["model_provider"] = ProviderSlot,
        ["model_catalog_json"] = CatalogSlot,
        ["openai_base_url"] = OpenAiBaseUrlSlot,
        ["chatgpt_base_url"] = ChatGptBaseUrlSlot,
        ["model"] = ModelSlot,
        ["model_context_window"] = ContextWindowSlot,
        ["model_auto_compact_token_limit"] = AutoCompactSlot,
    };

    private static readonly HashSet<string> ManagedRootKeySet = new(ManagedRootKeys, StringComparer.Ordinal);
    private static readonly HashSet<string> NativeContextKeys = new(StringComparer.Ordinal)
    {
        "model_context_window",
        "model_auto_compact_token_limit",
    };

    // First provider-block revision. It is still accepted so a configuration
    // written by an earlier gateway build can always be restored.
    private static readonly string[] LegacyProviderHashes =
    [
        "0C57474BA0C9A034BD42E24E7BD523E3A156497F7A4B049C19103CD9BF9B826D",
    ];

    private static readonly Regex RootSetting = new(
        @"^\s*(?<key>model_provider|model_catalog_json|openai_base_url|chatgpt_base_url|model|model_context_window|model_auto_compact_token_limit|""model_provider""|""model_catalog_json""|""openai_base_url""|""chatgpt_base_url""|""model""|""model_context_window""|""model_auto_compact_token_limit""|'model_provider'|'model_catalog_json'|'openai_base_url'|'chatgpt_base_url'|'model'|'model_context_window'|'model_auto_compact_token_limit')\s*=",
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
            // The managed block is the only root content before the first
            // table. Scan lines outside it explicitly instead of truncating at
            // the block-adjacent table boundary.
            var outsideSettings = GetRootSettings(lines, lines.Count)
                .Where(item => item.Index < rootBlock.Start || item.Index > rootBlock.End)
                .ToArray();
            var legacyModel = outsideSettings.Where(item => item.Key == "model").ToArray();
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

            // Older blocks did not own these keys. Capture existing native
            // values before replacing them with stable restore anchors.
            foreach (var key in NativeContextKeys)
            {
                var matches = outsideSettings.Where(item => item.Key == key).ToArray();
                if (matches.Length > 1)
                    throw new InvalidOperationException("Duplicate Codex native context settings prevent safe integration.");
                if (matches.Length == 0) continue;
                if (priorSettings.ContainsKey(key))
                    throw new InvalidOperationException("Managed Codex native context settings were duplicated outside their managed block.");
                priorSettings[key] = matches[0].Line;
                lines[matches[0].Index] = SlotByKey[key];
                priorRoot = EncodePreviousRoot(priorSettings);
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

        // Root context overrides would mask the catalog for every routed model.
        // Leave the original values in restore metadata only.
        var rootLines = RenderRootBlock(priorRoot!, catalogPath, gatewayPort, selectedModelLine);
        rootInsertIndex = Math.Clamp(rootInsertIndex, 0, FirstTableIndex(lines));
        lines.InsertRange(rootInsertIndex, rootLines);

        var updated = Join(lines, newline, finalNewline);
        return gatewayCatalogJson is null ? updated : CodexSubagentConfigEditor.ReconcileCatalog(updated, gatewayCatalogJson);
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

    /// <summary>Previews a narrowly supported repair without touching the profile.</summary>
    public static bool TryRepairMissingContextWindowAnchor(string? configText, out string repaired)
    {
        repaired = string.Empty;
        if (configText is null) return false;
        try
        {
            var lines = Split(configText, out var newline, out var finalNewline);
            if (newline == "\r" || !string.Equals(Join(lines, newline, finalNewline), configText, StringComparison.Ordinal))
                return false;
            var blocks = FindBlocks(lines);
            if (blocks.Root is not { } root || blocks.Provider is not null) return false;
            var previousBase64 = ValidateRootBlock(lines, root);
            using var document = JsonDocument.Parse(Convert.FromBase64String(previousBase64));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                document.RootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() != 1))
                return false;
            var previous = DecodePreviousRoot(previousBase64);
            if (!IsCurrentRootShape(lines.Skip(root.Start + 3).Take(root.End - root.Start - 3).ToArray()) ||
                !previous.TryGetValue("model_context_window", out var previousWindow) ||
                previousWindow is null || previousWindow.Contains('\r') || previousWindow.Contains('\n') ||
                !Regex.IsMatch(previousWindow, @"^[ \t]*model_context_window[ \t]*=[ \t]*[1-9](?:_?[0-9])*[ \t]*(?:#[^\r\n]*)?$") ||
                ReadPositiveInteger(previousWindow, "model_context_window") is null)
                return false;

            EnsureNoManagedSettingsOutsideBlock(lines, root, previous);
            var slots = FindRootSlotIndices(lines);
            // Do not reinterpret unknown, scoped, duplicated, or malformed markers.
            if (slots.Count != lines.Count(static line => line.TrimStart().StartsWith(SlotPrefix.TrimEnd(), StringComparison.Ordinal)) ||
                slots.Count == 0 || slots.Any(index => index <= root.End ||
                    !SlotByKey.Values.Contains(lines[index], StringComparer.Ordinal) || lines[index] == ContextWindowSlot))
                return false;

            var insertionOffset = 0;
            for (var i = 0; i < slots[0]; i++)
                insertionOffset += lines[i].Length + newline.Length;
            var candidate = configText.Insert(insertionOffset, ContextWindowSlot + newline);
            lines.Insert(slots[0], ContextWindowSlot);
            ValidateRootSlots(lines, root, previous);
            if (Inspect(candidate) != CodexUserConfigStatus.Applied) return false;
            var restored = Split(Restore(candidate), out _, out _);
            var windows = GetRootSettings(restored, FirstTableIndex(restored)).Where(item => item.Key == "model_context_window").ToArray();
            if (windows.Length != 1 || windows[0].Line != previousWindow) return false;

            repaired = candidate;
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException or FormatException)
        {
            return false;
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

    /// <summary>Reads validated Gateway-owned references without exposing credentials.</summary>
    public static CodexManagedConfigReferences InspectManagedReferences(string? configText)
    {
        if (configText is null)
        {
            return new CodexManagedConfigReferences(null, null, null);
        }

        var lines = Split(configText, out _, out _);
        var rootBlock = FindBlocks(lines).Root;
        if (rootBlock is null || Inspect(configText) != CodexUserConfigStatus.Applied)
        {
            return new CodexManagedConfigReferences(null, null, null);
        }

        var catalogPath = ReadRootSetting(lines, rootBlock, "model_catalog_json");
        var selectedModel = ReadRootSetting(lines, rootBlock, "model");
        int? gatewayPort = null;
        var baseUrl = ReadRootSetting(lines, rootBlock, "openai_base_url");
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttp &&
            string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) &&
            uri.AbsolutePath == "/v1")
        {
            gatewayPort = uri.Port;
        }

        return new CodexManagedConfigReferences(catalogPath, gatewayPort, selectedModel);
    }

    private static string? ReadRootSetting(IReadOnlyList<string> lines, Block block, string key)
    {
        for (var index = block.Start + 3; index < block.End; index++)
        {
            if (IsSettingLine(lines[index], key))
            {
                return ReadTomlStringValue(lines[index], key);
            }
        }

        return null;
    }

    /// <summary>Reads the assigned or preserved root native context overrides.</summary>
    public static CodexUserConfigNativeContext ReadNativeContext(string configText)
    {
        ArgumentNullException.ThrowIfNull(configText);
        var lines = Split(configText, out _, out _);
        var rootBlock = FindBlocks(lines).Root;
        if (rootBlock is not null)
        {
            _ = ValidateRootBlock(lines, rootBlock);
            var values = FindRootSettingsNamed(lines, rootBlock.Start + 3, rootBlock.End, NativeContextKeys);
            var prior = DecodePreviousRoot(ValidateRootBlock(lines, rootBlock));
            var outside = GetRootSettings(lines, FirstTableIndex(lines))
                .Where(item => item.Index < rootBlock.Start || item.Index > rootBlock.End)
                .Where(item => NativeContextKeys.Contains(item.Key))
                .GroupBy(static item => item.Key, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);

            // A managed block written before native context ownership was added
            // may leave one user assignment per key outside the block. Return
            // that effective value without treating it as a second managed
            // assignment. Duplicates remain ambiguous and must not be repaired.
            foreach (var key in NativeContextKeys)
            {
                if (values.ContainsKey(key) || !outside.TryGetValue(key, out var matches)) continue;
                if (matches.Length != 1 || prior.ContainsKey(key))
                    throw new InvalidOperationException("Managed Codex native context settings were duplicated or ambiguous.");
                values[key] = matches[0].Line;
            }
            var result = new CodexUserConfigNativeContext(
                ReadPositiveInteger(values.GetValueOrDefault("model_context_window"), "model_context_window"),
                ReadPositiveInteger(values.GetValueOrDefault("model_auto_compact_token_limit"), "model_auto_compact_token_limit"),
                IsManaged: true);
            ValidateNativeContext(result);
            return result;
        }

        var rootSettings = GetRootSettings(lines, FirstTableIndex(lines));
        if (rootSettings.GroupBy(static item => item.Key, StringComparer.Ordinal).Any(static group => group.Count() > 1))
            throw new InvalidOperationException("Duplicate Codex root settings prevent safe context editing.");
        var native = new CodexUserConfigNativeContext(
            ReadPositiveInteger(rootSettings.FirstOrDefault(static item => item.Key == "model_context_window").Line, "model_context_window"),
            ReadPositiveInteger(rootSettings.FirstOrDefault(static item => item.Key == "model_auto_compact_token_limit").Line, "model_auto_compact_token_limit"),
            IsManaged: false);
        ValidateNativeContext(native);
        return native;
    }

    /// <summary>
    /// Removes a legacy Gateway-managed auto-compaction override while
    /// preserving the original line in the restore metadata for full Restore.
    /// </summary>
    public static string ApplyContextWindowOnly(string configText, int modelContextWindow)
    {
        if (modelContextWindow <= 0) throw new ArgumentOutOfRangeException(nameof(modelContextWindow));
        if (Inspect(configText) == CodexUserConfigStatus.Invalid)
            throw new InvalidOperationException("Codex root settings are invalid; native context values were not changed.");
        if (CodexSubagentConfigEditor.Inspect(configText).Status == CodexSubagentConfigStatus.Invalid)
            throw new InvalidOperationException("Codex subagent settings are invalid; native context values were not changed.");
        var lines = Split(configText, out var newline, out var finalNewline);
        var rootBlock = FindBlocks(lines).Root;
        if (rootBlock is null)
        {
            var rootEnd = FirstTableIndex(lines);
            var existing = GetRootSettings(lines, rootEnd)
                .SingleOrDefault(static item => item.Key == "model_context_window");
            if (existing.Line is not null)
                lines[existing.Index] = "model_context_window = " + modelContextWindow.ToString(System.Globalization.CultureInfo.InvariantCulture);
            else
                lines.Insert(rootEnd, "model_context_window = " + modelContextWindow.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Join(lines, newline, finalNewline);
        }

        var priorBase64 = ValidateRootBlock(lines, rootBlock);
        var prior = DecodePreviousRoot(priorBase64);
        var current = FindRootSettingsNamed(lines, rootBlock.Start + 3, rootBlock.End, NativeContextKeys);
        if (current.ContainsKey("model_context_window") && !prior.ContainsKey("model_context_window"))
            throw new InvalidOperationException("The managed context window cannot be changed without a preserved original value.");

        var settings = lines.Skip(rootBlock.Start + 3).Take(rootBlock.End - rootBlock.Start - 3).ToArray();
        var rebuilt = new List<string>();
        var contextWritten = false;
        foreach (var setting in settings)
        {
            var match = RootSetting.Match(setting);
            var key = match.Success ? NormalizeRootKey(match.Groups["key"].Value) : null;
            if (key == "model_context_window")
            {
                rebuilt.Add("model_context_window = " + modelContextWindow.ToString(System.Globalization.CultureInfo.InvariantCulture));
                contextWritten = true;
            }
            else if (key != "model_auto_compact_token_limit")
            {
                rebuilt.Add(setting);
            }
        }
        if (!contextWritten && prior.ContainsKey("model_context_window"))
            rebuilt.Add("model_context_window = " + modelContextWindow.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var newBlock = new List<string>
        {
            RootBegin,
            PreviousPrefix + priorBase64,
            RootHashPrefix + HashManagedRootSettings(rebuilt),
        };
        newBlock.AddRange(rebuilt);
        newBlock.Add(RootEnd);
        lines.RemoveRange(rootBlock.Start, rootBlock.Length);
        lines.InsertRange(rootBlock.Start, newBlock);
        return Join(lines, newline, finalNewline);
    }

    /// <summary>Removes only the Gateway-managed legacy auto-compaction override.</summary>
    public static string RemoveCompactOverride(string configText)
    {
        var lines = Split(configText, out var newline, out var finalNewline);
        var rootBlock = FindBlocks(lines).Root;
        if (rootBlock is null) return configText;
        var priorBase64 = ValidateRootBlock(lines, rootBlock);
        var settings = lines.Skip(rootBlock.Start + 3).Take(rootBlock.End - rootBlock.Start - 3).ToArray();
        var rebuilt = settings.Where(setting =>
        {
            var match = RootSetting.Match(setting);
            return !match.Success || NormalizeRootKey(match.Groups["key"].Value) != "model_auto_compact_token_limit";
        }).ToArray();
        if (rebuilt.Length == settings.Length) return configText;
        var block = new List<string> { RootBegin, PreviousPrefix + priorBase64, RootHashPrefix + HashManagedRootSettings(rebuilt) };
        block.AddRange(rebuilt);
        block.Add(RootEnd);
        lines.RemoveRange(rootBlock.Start, rootBlock.Length);
        lines.InsertRange(rootBlock.Start, block);
        return Join(lines, newline, finalNewline);
    }

    /// <summary>Removes or restores only the native context window override.</summary>
    public static string RemoveContextWindowOverride(string configText)
    {
        var lines = Split(configText, out var newline, out var finalNewline);
        var rootBlock = FindBlocks(lines).Root;
        if (rootBlock is null)
        {
            var existing = GetRootSettings(lines, FirstTableIndex(lines));
            var context = existing.Where(static item => item.Key == "model_context_window").ToArray();
            if (context.Length > 1)
                throw new InvalidOperationException("Duplicate Codex root settings prevent safe context editing.");
            if (context.Length == 0) return configText;
            lines[context[0].Index] = null!;
            lines.RemoveAll(static line => line is null);
            return Join(lines, newline, finalNewline);
        }

        var priorBase64 = ValidateRootBlock(lines, rootBlock);
        var prior = DecodePreviousRoot(priorBase64);
        var settings = lines.Skip(rootBlock.Start + 3).Take(rootBlock.End - rootBlock.Start - 3).ToArray();
        var rebuilt = new List<string>();
        var contextHandled = false;
        foreach (var setting in settings)
        {
            var match = RootSetting.Match(setting);
            var key = match.Success ? NormalizeRootKey(match.Groups["key"].Value) : null;
            if (key != "model_context_window")
            {
                rebuilt.Add(setting);
                continue;
            }
            contextHandled = true;
            if (prior.TryGetValue("model_context_window", out var preserved) && preserved is not null)
                rebuilt.Add(preserved);
        }
        if (!contextHandled && prior.TryGetValue("model_context_window", out var preservedWindow) && preservedWindow is not null)
            rebuilt.Add(preservedWindow);

        var block = new List<string> { RootBegin, PreviousPrefix + priorBase64, RootHashPrefix + HashManagedRootSettings(rebuilt) };
        block.AddRange(rebuilt);
        block.Add(RootEnd);
        lines.RemoveRange(rootBlock.Start, rootBlock.Length);
        lines.InsertRange(rootBlock.Start, block);
        return Join(lines, newline, finalNewline);
    }

    private static void ValidateNativeContext(CodexUserConfigNativeContext context)
    {
        // Codex may normalize or replace the configured compact limit at
        // runtime. Reading the user's root file must not reject it solely
        // because the two independent user values do not share this relation.
    }

    /// <summary>
    /// Replaces the requested native root context assignments. Managed
    /// integrations retain their existing recovery metadata; disconnected
    /// profiles preserve every other line and original key spelling.
    /// </summary>
    public static string ApplyNativeContext(
        string? configText,
        int? modelContextWindow,
        int? autoCompactTokenLimit)
    {
        if (modelContextWindow is <= 0) throw new ArgumentOutOfRangeException(nameof(modelContextWindow));
        if (autoCompactTokenLimit is <= 0) throw new ArgumentOutOfRangeException(nameof(autoCompactTokenLimit));
        if (modelContextWindow is not null && autoCompactTokenLimit > modelContextWindow)
            throw new ArgumentException("The auto-compaction limit cannot exceed the model context window.", nameof(autoCompactTokenLimit));

        var text = configText ?? string.Empty;
        var lines = Split(text, out var newline, out var finalNewline);
        var rootBlock = FindBlocks(lines).Root;
        if (rootBlock is not null)
        {
            var priorBase64 = ValidateRootBlock(lines, rootBlock);
            var prior = DecodePreviousRoot(priorBase64);
            var current = FindRootSettingsNamed(lines, rootBlock.Start + 3, rootBlock.End, NativeContextKeys);
            if (current.ContainsKey("model_context_window") && modelContextWindow is null &&
                !prior.ContainsKey("model_context_window"))
                throw new InvalidOperationException("The managed context window cannot be removed without a preserved original value.");
            var settings = lines.Skip(rootBlock.Start + 3).Take(rootBlock.End - rootBlock.Start - 3).ToArray();
            var replacements = new Dictionary<string, string?>(StringComparer.Ordinal);
            replacements["model_context_window"] = modelContextWindow is { } contextWindow
                ? "model_context_window = " + contextWindow.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : prior.GetValueOrDefault("model_context_window");
            if (autoCompactTokenLimit is { } compactLimit)
                replacements["model_auto_compact_token_limit"] = "model_auto_compact_token_limit = " + compactLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);

            var rebuilt = new List<string>();
            foreach (var setting in settings)
            {
                var match = RootSetting.Match(setting);
                var key = match.Success ? NormalizeRootKey(match.Groups["key"].Value) : null;
                if (key is not null && replacements.TryGetValue(key, out var replacement))
                {
                    if (replacement is not null) rebuilt.Add(replacement);
                    replacements.Remove(key);
                }
                else
                {
                    rebuilt.Add(setting);
                }
            }
            foreach (var key in replacements.Keys)
            {
                if (replacements.TryGetValue(key, out var replacement) && replacement is not null)
                    rebuilt.Add(replacement);
            }

            var newBlock = new List<string>
            {
                RootBegin,
                PreviousPrefix + priorBase64,
                RootHashPrefix + HashManagedRootSettings(rebuilt),
            };
            newBlock.AddRange(rebuilt);
            newBlock.Add(RootEnd);
            lines.RemoveRange(rootBlock.Start, rootBlock.Length);
            lines.InsertRange(rootBlock.Start, newBlock);
            return Join(lines, newline, finalNewline);
        }

        var rootEnd = FirstTableIndex(lines);
        var existing = GetRootSettings(lines, rootEnd);
        if (existing.GroupBy(static item => item.Key, StringComparer.Ordinal).Any(static group => group.Count() > 1))
            throw new InvalidOperationException("Duplicate Codex root settings prevent safe context editing.");
        var byKey = existing.ToDictionary(static item => item.Key, StringComparer.Ordinal);
        foreach (var replacement in new (string Key, int? Value)[]
                 {
                     ("model_context_window", modelContextWindow),
                     ("model_auto_compact_token_limit", autoCompactTokenLimit),
                 })
        {
            if (byKey.TryGetValue(replacement.Key, out var current))
            {
                if (replacement.Value is { } value)
                    lines[current.Index] = replacement.Key + " = " + value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                else
                    lines[current.Index] = null!;
            }
            else if (replacement.Value is { } value)
            {
                lines.Insert(rootEnd++, replacement.Key + " = " + value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        lines.RemoveAll(static line => line is null);
        return Join(lines, newline, finalNewline);
    }

    private static List<string> RenderRootBlock(
        string previousBase64,
        string catalogPath,
        int gatewayPort,
        string? selectedModelLine)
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

    private static bool IsCurrentRootShape(IReadOnlyList<string> settings)
    {
        if (settings.Count < 3) return false;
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
        var outside = GetRootSettings(lines, lines.Count).Where(item => item.Index < block.Start || item.Index > block.End).ToArray();
        var managedSettings = lines.Skip(block.Start + 3).Take(block.End - block.Start - 3).ToArray();
        var scopedOutside = outside.Where(item => item.Index < FirstTableIndex(lines)).ToArray();
        var hasLegacyModelOutside = !managedSettings.Any(line => IsSettingLine(line, "model")) &&
                                    !previous.ContainsKey("model") &&
                                    FindRootSlotIndices(lines).All(index => lines[index] != ModelSlot) &&
                                    scopedOutside.Count(item => item.Key == "model") == 1;
        var legacyContextKeysOutside = scopedOutside
            .Where(item => NativeContextKeys.Contains(item.Key))
            .GroupBy(static item => item.Key, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);
        foreach (var item in scopedOutside)
        {
            if (item.Key == "model" && hasLegacyModelOutside)
                continue;
            // Older managed blocks did not own native context keys. A single
            // outside assignment is a legacy user value and can be absorbed
            // when the block is refreshed.
            if (NativeContextKeys.Contains(item.Key) &&
                !managedSettings.Any(line => IsSettingLine(line, item.Key)) &&
                !previous.ContainsKey(item.Key) &&
                FindRootSlotIndices(lines).All(index => lines[index] != SlotByKey[item.Key]) &&
                legacyContextKeysOutside[item.Key].Length == 1)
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

    private static int? ReadPositiveInteger(string? line, string expectedKey)
    {
        if (line is null) return null;
        var match = RootSetting.Match(line);
        if (!match.Success || NormalizeRootKey(match.Groups["key"].Value) != expectedKey) return null;
        var value = line[match.Length..].TrimStart();
        var comment = value.IndexOf('#');
        if (comment >= 0) value = value[..comment].TrimEnd();
        return int.TryParse(value.Replace("_", string.Empty, StringComparison.Ordinal),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw new InvalidOperationException($"Codex {expectedKey} must be a positive integer when set.");
    }

    private static string EncodePreviousRoot(IReadOnlyDictionary<string, string?> previous) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(previous));

    private static string? ResolveCatalogModelSlug(string selectedModel, string catalogJson)
    {
        try
        {
            return CodexModelIdAlias.ResolveCatalogSlug(selectedModel, catalogJson);
        }
        catch (JsonException)
        {
            return null;
        }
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

    private static Dictionary<string, string?> FindRootSettingsNamed(
        IReadOnlyList<string> lines,
        int start,
        int end,
        IReadOnlySet<string> keys)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in GetRootSettings(lines, end)
                     .Where(item => item.Index >= start && keys.Contains(item.Key)))
        {
            if (!result.TryAdd(item.Key, item.Line))
                throw new InvalidOperationException("Duplicate Codex native context settings prevent safe editing.");
        }
        return result;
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

public sealed record CodexManagedConfigReferences(
    string? CatalogPath,
    int? GatewayPort,
    string? SelectedModel);

public enum CodexUserConfigStatus
{
    NotApplied,
    Applied,
    Invalid,
}

/// <summary>Native root context overrides, or null when Codex uses model defaults.</summary>
public sealed record CodexUserConfigNativeContext(
    int? ModelContextWindow,
    int? AutoCompactTokenLimit,
    bool IsManaged);
