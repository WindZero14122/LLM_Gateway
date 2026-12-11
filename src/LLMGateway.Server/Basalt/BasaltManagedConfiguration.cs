using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Server.Basalt;

public enum BasaltPendingModelChange { Added, Modified, Removed }

public sealed record BasaltPendingModel(string Alias, string FileName, int? Context, BasaltPendingModelChange Change);

public sealed record BasaltManagedConfiguration(string ExecutablePath, string ConfigurationJson, string? ActiveModelAlias = null, bool? UseModelConfiguration = null, string? MigratedEngineScopesJson = null)
{
    public const int NewModelContextTokens = 128_000;

    public const string InitialJson = """
        {
          "version": 2,
          "server": {},
          "engine": {},
          "models": []
        }
        """;

    public const string InitialProfilesJson = """
        {
          "version": 2,
          "server": {},
          "engine": { "max-context": 128000 },
          "models": []
        }
        """;

    // Transport, credentials, file serving, logging and extra process execution are owned by Gateway.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "port", "api-key", "api-key-file", "open", "python", "config", "engine-bin", "mock-engine", "script",
        "allowed-host", "cors-origin", "image-dir", "image-url-host", "image-remote-only", "debug", "request-lines",
        "totals-file", "totals-reset"
    };

    /// <summary>Legacy settings combined engine defaults with model overrides. Migrate the effective
    /// model settings to an independent profile without changing which values will be used.</summary>
    public BasaltManagedConfiguration NormalizeProfiles()
    {
        if (UseModelConfiguration is not null || !TryReadDraft(ConfigurationJson, out var root))
            return this;
        var engine = root["engine"]!.AsObject();
        var models = root["models"]!.AsArray();
        var scopes = new JsonObject();
        foreach (var entry in models.OfType<JsonObject>())
        {
            var inherited = new JsonObject();
            foreach (var (key, value) in engine)
            {
                if (!entry.Any(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)))
                {
                    entry[key] = value?.DeepClone();
                    inherited[key] = value?.DeepClone();
                }
            }
            // Fill for display, but keep the permissive engine scope of legacy inherited
            // values at deployment. A model may legally ignore a shared engine flag.
            if (inherited.Count > 0)
                scopes[entry["alias"]!.GetValue<string>()] = inherited;
        }
        // In the old combined format each model could supply the slots. The new
        // provider-only profile needs its own minimum if it turns the KV pool off.
        if (engine["kv-pool"] is JsonValue pool && pool.TryGetValue<bool>(out var pooled) && !pooled &&
            !engine.Any(pair => string.Equals(pair.Key, "max-running", StringComparison.OrdinalIgnoreCase)) &&
            models.Count > 0)
            engine["max-running"] = 2;
        return this with
        {
            ConfigurationJson = root.ToJsonString(),
            UseModelConfiguration = models.Count > 0,
            MigratedEngineScopesJson = scopes.Count > 0 ? scopes.ToJsonString() : null
        };
    }

    public static string? RenameMigratedEngineScope(string? serialized, string previousAlias, string? nextAlias)
    {
        if (serialized is null || JsonNode.Parse(serialized) is not JsonObject scopes) return serialized;
        var key = FindAliasKey(scopes, previousAlias);
        if (key is null) return serialized;
        var inherited = scopes[key]?.DeepClone();
        scopes.Remove(key);
        if (nextAlias is not null) scopes[nextAlias] = inherited;
        return scopes.Count > 0 ? scopes.ToJsonString() : null;
    }

    private static string? FindAliasKey(JsonObject scopes, string alias)
        => scopes.Select(item => item.Key).FirstOrDefault(key => string.Equals(key, alias, StringComparison.OrdinalIgnoreCase));

    private JsonObject ExtractLegacyEngineScope(JsonObject row)
    {
        var result = new JsonObject();
        if (MigratedEngineScopesJson is null || JsonNode.Parse(MigratedEngineScopesJson) is not JsonObject scopes)
            return result;
        var key = FindAliasKey(scopes, row["alias"]!.GetValue<string>());
        if (key is null || scopes[key] is not JsonObject inherited)
            return result;
        foreach (var (name, original) in inherited)
        {
            if (name is "model" or "alias" || !row.ContainsKey(name) || !JsonNode.DeepEquals(row[name], original)) continue;
            result[name] = row[name]?.DeepClone();
            row.Remove(name);
        }
        return result;
    }

    public static void CopyProviderParametersToModel(JsonObject root, JsonObject entry)
    {
        var provider = root["engine"]!.AsObject().DeepClone().AsObject();
        foreach (var key in entry.Select(pair => pair.Key).Where(key => key is not ("model" or "alias")).ToArray())
            entry.Remove(key);
        foreach (var (key, value) in provider)
        {
            if (key is not ("model" or "alias"))
                entry[key] = value?.DeepClone();
        }
    }

    internal void ValidateSavedProfiles()
        => BasaltParameterValidation.Validate(ReadDraft(ConfigurationJson), independentProfiles: UseModelConfiguration is not null);


    public JsonObject CreateLaunchConfiguration(int port, bool checkFiles = true)
    {
        if (port is < 1024 or > 65535)
            throw new ArgumentException("Basalt port must be 1024–65535.");
        if (!Path.IsPathFullyQualified(ExecutablePath) || !string.Equals(Path.GetFileName(ExecutablePath), "basalt.exe", StringComparison.OrdinalIgnoreCase) ||
            (checkFiles && !File.Exists(ExecutablePath)))
            throw new ArgumentException("Select the installed basalt.exe.");
        var root = ReadDraft(ConfigurationJson, requireModel: true, checkFiles: false);
        if (!string.IsNullOrWhiteSpace(ActiveModelAlias))
        {
            var activeEntry = root["models"]!.AsArray()
                .OfType<JsonObject>()
                .FirstOrDefault(entry => string.Equals(entry["alias"]?.GetValue<string>(), ActiveModelAlias, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("Select an active model to launch.");
            root["models"] = new JsonArray(activeEntry.DeepClone());
        }
        if (UseModelConfiguration == true)
        {
            var rows = root["models"]!.AsArray();
            if (MigratedEngineScopesJson is not null && rows.Count > 1)
                throw new ArgumentException("Select one active Basalt model to deploy its independent configuration.");
            root["engine"] = rows.Count == 1 ? ExtractLegacyEngineScope(rows[0]!.AsObject()) : new JsonObject();
        }
        else if (UseModelConfiguration == false)
        {
            foreach (var entry in root["models"]!.AsArray().OfType<JsonObject>())
            {
                foreach (var key in entry.Select(pair => pair.Key).Where(key => key is not ("model" or "alias")).ToArray())
                    entry.Remove(key);
            }
        }
        BasaltParameterValidation.Validate(root);
        if (checkFiles)
        {
            foreach (var node in root["models"]!.AsArray())
            {
                var model = node?["model"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(model) || !File.Exists(model))
                    throw new ArgumentException("Select an existing absolute .basalt model file for each alias.");
            }
        }
        var server = root["server"]!.AsObject();
        server["host"] = "127.0.0.1";
        server["port"] = port;
        server["image-remote-only"] = true;
        server["totals-file"] = "none";
        return root;
    }

    public static JsonObject ReadDraft(string json, bool requireModel = false, bool checkFiles = false)
    {
        if (json.Length > 262_144)
            throw new ArgumentException("Basalt configuration is too large.");

        if (JsonNode.Parse(json) is not JsonObject root || root.Any(p => p.Key is not ("version" or "server" or "engine" or "models")) ||
            root["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != 2 ||
            root["models"] is not JsonArray models || models.Count > 24 || (requireModel && models.Count == 0))
            throw new ArgumentException("Use Basalt configuration version 2 and select 1–24 models.");

        var server = GetBlock(root, "server");
        var engine = GetBlock(root, "engine");
        ValidateBlock(server);
        ValidateBlock(engine);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in models)
        {
            if (node is not JsonObject entry)
                throw new ArgumentException("Each Basalt model must be an object.");
            ValidateBlock(entry);
            if (entry["alias"] is not JsonValue aliasValue || !aliasValue.TryGetValue<string>(out var alias) ||
                string.IsNullOrWhiteSpace(alias) || alias.Length > 128 || alias.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ||
                !aliases.Add(alias))
                throw new ArgumentException("Each model needs a unique alias (letters, digits, hyphen, underscore or dot).");
            if (entry["model"] is not JsonValue modelValue || !modelValue.TryGetValue<string>(out var model) ||
                !Path.IsPathFullyQualified(model) || !Path.GetExtension(model).Equals(".basalt", StringComparison.OrdinalIgnoreCase) ||
                (checkFiles && !File.Exists(model)))
                throw new ArgumentException("Select an existing absolute .basalt model file for each alias.");
        }

        return root;
    }

    public static bool TryReadDraft(string json, out JsonObject draft)
    {
        try { draft = ReadDraft(json); return true; }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            draft = null!;
            return false;
        }
    }

    public static IReadOnlyList<BasaltPendingModel> ListPendingModels(
        string savedJson, string appliedJson, IEnumerable<string> registeredAliases)
    {
        if (!TryReadDraft(savedJson, out var saved)) return [];

        var registered = registeredAliases.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var applied = TryReadDraft(appliedJson, out var appliedRoot)
            ? appliedRoot["models"]!.AsArray().ToDictionary(
                entry => entry!["alias"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<BasaltPendingModel>();
        var savedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in saved["models"]!.AsArray())
        {
            var entry = node!.AsObject();
            var alias = entry["alias"]!.GetValue<string>();
            savedAliases.Add(alias);
            var wasApplied = applied.TryGetValue(alias, out var old);
            if (registered.Contains(alias) && wasApplied && JsonNode.DeepEquals(entry, old))
                continue;
            pending.Add(Describe(alias, entry, wasApplied ? BasaltPendingModelChange.Modified : BasaltPendingModelChange.Added));
        }

        foreach (var (alias, entry) in applied)
            if (registered.Contains(alias) && !savedAliases.Contains(alias))
                pending.Add(Describe(alias, entry!.AsObject(), BasaltPendingModelChange.Removed));

        return pending;

        static BasaltPendingModel Describe(string alias, JsonObject entry, BasaltPendingModelChange change)
        {
            var path = entry["model"]!.GetValue<string>();
            var context = entry["max-context"] is JsonValue value && value.TryGetValue<int>(out var limit) && limit > 0
                ? limit : (int?)null;
            return new(alias, Path.GetFileName(path), context, change);
        }
    }

    public static bool RemoveDraftModel(JsonObject draft, string alias)
    {
        var models = draft["models"]!.AsArray();
        for (int i = 0; i < models.Count; i++)
        {
            if (!string.Equals(models[i]!["alias"]!.GetValue<string>(), alias, StringComparison.OrdinalIgnoreCase)) continue;
            models.RemoveAt(i);
            return true;
        }
        return false;
    }

    public static bool AddDraftModel(JsonObject draft, string path, bool inheritGlobalSettings = true)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".basalt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select an absolute .basalt model file.");

        var models = draft["models"]!.AsArray();
        if (models.Count >= 24)
            throw new ArgumentException("At most 24 Basalt models can be configured.");
        var stem = new string(Path.GetFileNameWithoutExtension(path).ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').Take(96).ToArray());
        if (stem.Length == 0) stem = "model";
        var aliases = models.Select(row => row!["alias"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var alias = stem;
        for (var suffix = 2; aliases.Contains(alias); suffix++) alias = stem + "-" + suffix;
        var entry = new JsonObject { ["alias"] = alias, ["model"] = path };
        var defaults = inheritGlobalSettings ? draft : ReadDraft(InitialJson);
        if (!HasGlobalSetting(defaults, "max-context"))
            entry["max-context"] = NewModelContextTokens;
        var filled = FillStarterDefaults(defaults, entry);
        models.Add(entry);
        return filled;
    }

    public static bool FillStarterDefaults(JsonObject draft, JsonObject entry)
    {
        var path = entry["model"]!.GetValue<string>();
        var stem = Path.GetFileNameWithoutExtension(path);
        const string family = "qwen4-35b-a3b";
        if (!stem.StartsWith(family, StringComparison.OrdinalIgnoreCase) ||
            (stem.Length > family.Length && stem[family.Length] is not ('-' or '_' or '.')))
            return false;

        var changed = false;
        Put("max-context", 8192);
        Put("max-running", 1);
        Put("kv", "int8");
        Put("spec", 0);
        return changed;

        void Put(string name, JsonNode value)
        {
            if (entry.ContainsKey(name) || HasGlobalSetting(draft, name))
                return;
            entry[name] = value;
            changed = true;
        }
    }

    private static bool HasGlobalSetting(JsonObject draft, string name)
        => draft["engine"]!.AsObject().ContainsKey(name) || draft["server"]!.AsObject().ContainsKey(name);

    private static JsonObject GetBlock(JsonObject root, string name)
    {
        if (!root.ContainsKey(name))
            root[name] = new JsonObject();
        return root[name] as JsonObject ?? throw new ArgumentException($"'{name}' must be an object.");
    }

    private static void ValidateBlock(JsonObject block)
    {
        foreach (var (name, value) in block)
        {
            if (Reserved.Contains(name) || name.Length is < 1 or > 80 || !char.IsAsciiLetterLower(name[0]) ||
                name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
                throw new ArgumentException("Configuration contains a reserved or invalid Basalt setting.");
            if (value is JsonValue scalar ? !IsScalar(scalar) :
                value is not JsonArray array || array.Count > 64 || array.Any(x => x is not JsonValue v || !IsScalar(v)))
                throw new ArgumentException("Basalt settings use scalar values or short lists.");
        }
    }

    private static bool IsScalar(JsonValue value)
        => !value.TryGetValue<string>(out var text) || !text.TrimStart().StartsWith("--", StringComparison.Ordinal);

    public static bool MatchesEndpoint(string url, int port) => BasaltProvider.TryGetPort(url, out var parsed) && parsed == port;
}
