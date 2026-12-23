using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Server.Basalt;
using LLMGateway.Server;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class BasaltManagedProviderTests
{
    private static readonly string Root = Path.GetFullPath(Path.GetTempPath());
    private static JsonObject Setup()
        => new()
        {
            ["version"] = 2,
            ["server"] = new JsonObject {},
            ["engine"] = new JsonObject { ["gpu"] = 0, ["idle-unload"] = 120 },
            ["models"] = new JsonArray(new JsonObject
            {
                ["alias"] = "qwen4",
                ["model"] = Path.Combine(Root, "weights.basalt"),
                ["max-context"] = 262144
            })
        };

    private static BasaltManagedConfiguration Config(JsonObject root) =>
        new(Path.Combine(Root, "basalt.exe"), root.ToJsonString());

    [Fact]
    public void DeploymentSourceUsesExactlyOneIndependentProfile()
    {
        var root = Setup();
        var model = root["models"]![0]!;
        root["engine"]!["max-context"] = 131072;
        root["engine"]!["kv"] = "int8";
        model["kv"] = "fp16";
        model["spec"] = 4;
        var config = Config(root) with { ActiveModelAlias = "qwen4" };

        var providerLaunch = (config with { UseModelConfiguration = false })
            .CreateLaunchConfiguration(18082, checkFiles: false);
        Assert.Equal(131072, providerLaunch["engine"]!["max-context"]!.GetValue<int>());
        Assert.Equal("int8", providerLaunch["engine"]!["kv"]!.GetValue<string>());
        Assert.Equal("qwen4", providerLaunch["models"]![0]!["alias"]!.GetValue<string>());
        Assert.Equal(model["model"]!.GetValue<string>(), providerLaunch["models"]![0]!["model"]!.GetValue<string>());
        Assert.Null(providerLaunch["models"]![0]!["kv"]);
        Assert.Null(providerLaunch["models"]![0]!["spec"]);

        var modelLaunch = (config with { UseModelConfiguration = true })
            .CreateLaunchConfiguration(18082, checkFiles: false);
        Assert.Empty(modelLaunch["engine"]!.AsObject());
        Assert.Equal(262144, modelLaunch["models"]![0]!["max-context"]!.GetValue<int>());
        Assert.Equal("fp16", modelLaunch["models"]![0]!["kv"]!.GetValue<string>());
        Assert.Equal(4, modelLaunch["models"]![0]!["spec"]!.GetValue<int>());
        Assert.Equal(131072, root["engine"]!["max-context"]!.GetValue<int>());
    }

    [Fact]
    public void LegacyProfileMigrationPreservesEffectiveParametersAndIsIdempotent()
    {
        var root = Setup();
        root["engine"]!["kv"] = "int8";
        root["engine"]!["max-context"] = 128_000;
        root["models"]![0]!["spec"] = 8;
        var old = Config(root) with { ActiveModelAlias = "qwen4" };
        var migrated = old.NormalizeProfiles();

        Assert.True(migrated.UseModelConfiguration);
        Assert.Equal(migrated, migrated.NormalizeProfiles());
        var original = old.CreateLaunchConfiguration(18082, checkFiles: false);
        var next = migrated.CreateLaunchConfiguration(18082, checkFiles: false);
        var effective = original["engine"]!.DeepClone().AsObject();
        foreach (var (key, value) in original["models"]![0]!.AsObject())
            effective[key] = value?.DeepClone();
        var migratedEffective = next["engine"]!.DeepClone().AsObject();
        foreach (var (key, value) in next["models"]![0]!.AsObject())
            migratedEffective[key] = value?.DeepClone();
        Assert.True(JsonNode.DeepEquals(effective, migratedEffective));
        Assert.Equal("int8", next["engine"]!["kv"]!.GetValue<string>());
        Assert.Null(next["models"]![0]!["kv"]); // optional shared flags must not become strict model flags
        Assert.Equal(8, next["models"]![0]!["spec"]!.GetValue<int>());
        Assert.Equal(128_000, BasaltManagedConfiguration.ReadDraft(migrated.ConfigurationJson)
            ["engine"]!["max-context"]!.GetValue<int>());
    }

    [Fact]
    public void LegacyEngineScopeIsIndependentOfEditsAndSurvivesModelRename()
    {
        var root = Setup();
        root["engine"]!["ple-io"] = "direct";
        var normalized = Config(root).NormalizeProfiles();
        var profiles = BasaltManagedConfiguration.ReadDraft(normalized.ConfigurationJson);
        profiles["models"]![0]!["alias"] = "renamed";
        profiles["engine"]!["ple-io"] = "ram";
        var edited = normalized with
        {
            ConfigurationJson = profiles.ToJsonString(),
            ActiveModelAlias = "renamed",
            MigratedEngineScopesJson = BasaltManagedConfiguration.RenameMigratedEngineScope(
                normalized.MigratedEngineScopesJson, "qwen4", "renamed")
        };
        var launch = edited.CreateLaunchConfiguration(18082, checkFiles: false);
        Assert.Equal("direct", launch["engine"]!["ple-io"]!.GetValue<string>());
        Assert.Null(launch["models"]![0]!["ple-io"]);

        profiles["models"]![0]!["ple-io"] = "ram";
        launch = (edited with { ConfigurationJson = profiles.ToJsonString() })
            .CreateLaunchConfiguration(18082, checkFiles: false);
        Assert.Null(launch["engine"]!["ple-io"]);
        Assert.Equal("ram", launch["models"]![0]!["ple-io"]!.GetValue<string>());
    }

    [Fact]
    public void CopyFromProviderIsOneTimeAndKeepsModelIdentity()
    {
        var root = Setup();
        var row = root["models"]![0]!.AsObject();
        var path = row["model"]!.GetValue<string>();
        row["spec"] = 8;
        root["engine"]!["max-context"] = 131072;
        root["engine"]!["gpu"] = new JsonArray(JsonValue.Create(0));

        BasaltManagedConfiguration.CopyProviderParametersToModel(root, row);
        Assert.Equal("qwen4", row["alias"]!.GetValue<string>());
        Assert.Equal(path, row["model"]!.GetValue<string>());
        Assert.Null(row["spec"]);
        Assert.Equal(131072, row["max-context"]!.GetValue<int>());
        root["engine"]!["max-context"] = 65536;
        root["engine"]!["gpu"]![0] = 1;
        Assert.Equal(131072, row["max-context"]!.GetValue<int>());
        Assert.Equal(0, row["gpu"]![0]!.GetValue<int>());
    }

    [Fact]
    public void AddingASeparateModelProfilePrefillsWithoutInheritingProviderValues()
    {
        var root = BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialProfilesJson);
        root["engine"]!["kv"] = "fp16";
        root["engine"]!["max-context"] = 65536;
        BasaltManagedConfiguration.AddDraftModel(root, Path.Combine(Root, "Qwen4-35B-A3B.basalt"),
            inheritGlobalSettings: false);
        Assert.Equal("int8", root["models"]![0]!["kv"]!.GetValue<string>());
        Assert.Equal(128_000, root["models"]![0]!["max-context"]!.GetValue<int>());
        Assert.Equal("fp16", root["engine"]!["kv"]!.GetValue<string>());
    }

    [Fact]
    public async Task SavedProfilesSupersedeLegacyFileWithoutDeletingIt()
    {
        var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway.Tests", folder);
        var providerId = "provider-" + Guid.NewGuid().ToString("N");
        try
        {
            var legacyFile = directories.GetFilePath(Path.Combine("basalt-managed", providerId, "setup-draft.json"));
            Directory.CreateDirectory(Path.GetDirectoryName(legacyFile)!);
            var old = Config(Setup());
            await File.WriteAllTextAsync(legacyFile, System.Text.Json.JsonSerializer.Serialize(old));
            Assert.Equal(old, await BasaltProcessManager.ReadSetupDraftAsync(directories, providerId));

            var migrated = old.NormalizeProfiles() with { UseModelConfiguration = false };
            await BasaltProcessManager.SaveSetupDraftAsync(directories, providerId, migrated);
            Assert.Equal(migrated, await BasaltProcessManager.ReadSetupDraftAsync(directories, providerId));
            Assert.Equal(old, System.Text.Json.JsonSerializer.Deserialize<BasaltManagedConfiguration>(
                await File.ReadAllTextAsync(legacyFile)));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }


    [Theory]
    [InlineData("engine", "max-context", "-1")]
    [InlineData("engine", "max-context", "\"wrong\"")]
    [InlineData("engine", "idle-unload", "-1")]
    [InlineData("server", "max-context", "131072")]
    [InlineData("engine", "gpu", "[0,0]")]
    [InlineData("engine", "max-Context", "0")]
    [InlineData("engine", "kv", "\"bogus\"")]
    [InlineData("engine", "spec", "129")]
    [InlineData("engine", "gpu", "\"0,0\"")]
    [InlineData("engine", "vision", "\"sideways\"")]
    [InlineData("engine", "drafter", "\"invalid\"")]
    [InlineData("engine", "adapt-decay", "1.2")]
    [InlineData("engine", "resident-experts", "\"true\"")]
    [InlineData("model", "max-running", "1.5")]
    [InlineData("model", "max-running", "65")]
    public void InvalidSettingsKeepTheDraftReadableButCannotLaunch(string scope, string name, string json)
    {
        var root = Setup();
        var block = scope == "model" ? root["models"]![0]!.AsObject() : root[scope]!.AsObject();
        block[name] = JsonNode.Parse(json);
        Assert.True(BasaltManagedConfiguration.TryReadDraft(root.ToJsonString(), out _));
        var error = Assert.Throws<BasaltParameterException>(() =>
            Config(root).CreateLaunchConfiguration(18082, checkFiles: false));
        Assert.Contains((scope == "model" ? "models[0]" : scope) + "." + name.ToLowerInvariant(), error.Message);
        Assert.DoesNotContain("bogus", error.Message);
    }

    [Fact]
    public void ExplicitlyDisablingKvPoolRequiresAtLeastTwoEffectiveSlots()
    {
        var root = Setup();
        root["engine"]!["kv-pool"] = false;
        root["engine"]!["max-running"] = 2;
        _ = Config(root).CreateLaunchConfiguration(18082, checkFiles: false);
        root["models"]![0]!["max-running"] = 1;
        Assert.Contains("models[0].kv-pool", Assert.Throws<BasaltParameterException>(() =>
            Config(root).CreateLaunchConfiguration(18082, checkFiles: false)).Message);
    }

    [Fact]
    public void MultiGpuConfigRequiresModeAndMatchingPositiveShares()
    {
        var root = Setup();
        var engine = root["engine"]!;
        engine["gpu"] = new JsonArray(JsonValue.Create(0), JsonValue.Create(1));
        Assert.Contains("gpu-mode", Assert.Throws<BasaltParameterException>(() =>
            Config(root).CreateLaunchConfiguration(18082, checkFiles: false)).Message);
        engine["gpu-mode"] = "peer";
        engine["gpu-share"] = "3,0";
        Assert.Contains("gpu-share", Assert.Throws<BasaltParameterException>(() =>
            Config(root).CreateLaunchConfiguration(18082, checkFiles: false)).Message);
        engine["gpu-share"] = "3,1";
        _ = Config(root).CreateLaunchConfiguration(18082, checkFiles: false);
        engine.AsObject().Remove("gpu-share");
        engine["gpu"] = 0;
        Assert.Contains("gpu-mode", Assert.Throws<BasaltParameterException>(() =>
            Config(root).CreateLaunchConfiguration(18082, checkFiles: false)).Message);
    }

    [Fact]
    public void BasaltNativeEquivalentLegacyOptionSpellingsRemainValid()
    {
        var root = Setup();
        root["engine"]!["gpu"] = " all ";
        root["engine"]!["kv"] = "INT8";
        root["engine"]!["drafter"] = "MTP";
        root["engine"]!["ple-io"] = "Direct";
        root["models"]![0]!["reasoning-effort"] = "High";
        root["models"]![0]!["vision"] = "Dynamic";
        root["models"]![0]!["max-running"] = "2";
        _ = Config(root).CreateLaunchConfiguration(18082, checkFiles: false);
    }

    [Fact]
    public void ServerSectionSettingsPassThroughWhileForcedBoundaryKeysStayProtected()
    {
        var root = Setup();
        root["server"]!["lazy"] = true;
        root["server"]!["more-samplers"] = "on";
        root["server"]!["gbnf-grammar"] = "on";
        root["server"]!["max-payload-mib"] = 64;
        var launch = Config(root).CreateLaunchConfiguration(18082, checkFiles: false);
        Assert.True(launch["server"]!["lazy"]!.GetValue<bool>());
        Assert.Equal("on", launch["server"]!["more-samplers"]!.GetValue<string>());
        Assert.Equal("on", launch["server"]!["gbnf-grammar"]!.GetValue<string>());
        Assert.Equal(64, launch["server"]!["max-payload-mib"]!.GetValue<int>());
        Assert.Equal("127.0.0.1", launch["server"]!["host"]!.GetValue<string>());
        Assert.Equal(18082, launch["server"]!["port"]!.GetValue<int>());
        Assert.True(launch["server"]!["image-remote-only"]!.GetValue<bool>());
        Assert.Equal("none", launch["server"]!["totals-file"]!.GetValue<string>());
    }

    [Fact]
    public void FillStarterDefaultsDoesNotSetStale8KContextOnBlankEntry()
    {
        var root = BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialJson);
        var entry = new JsonObject
        {
            ["alias"] = "qwen4-35b-a3b",
            ["model"] = Path.Combine(Root, "Qwen4-35B-A3B.basalt")
        };
        Assert.True(BasaltManagedConfiguration.FillStarterDefaults(root, entry));
        Assert.False(entry.ContainsKey("max-context"));
        Assert.Equal(1, entry["max-running"]!.GetValue<int>());
        Assert.Equal("int8", entry["kv"]!.GetValue<string>());
        Assert.Equal(0, entry["spec"]!.GetValue<int>());
    }


    [Fact]
    public void StandardQwen4ProfilePreservesExactContextAndAdvancedTuning()
    {
        var root = Setup();
        var entry = root["models"]![0]!;
        entry["max-context"] = 131072;
        entry["max-running"] = 1;
        entry["fit-max-tokens"] = true;
        entry["reasoning-effort"] = "low";
        var engine = root["engine"]!;
        engine["kv"] = "int8";
        engine["drafter"] = "mtp";
        engine["spec"] = 8;
        engine["vram-reserve-mib"] = 896;
        engine["adapt-decay"] = 0.85;
        var launch = Config(root).CreateLaunchConfiguration(18082, checkFiles: false);
        Assert.Equal(131072, launch["models"]![0]!["max-context"]!.GetValue<int>());
        Assert.Equal(8, launch["engine"]!["spec"]!.GetValue<int>());
        Assert.Equal(0.85, launch["engine"]!["adapt-decay"]!.GetValue<double>());
    }


    [Fact]
    public void KnownModelGetsConservativeStarterParameters()
    {
        var root = BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialJson);
        var path = Path.Combine(Root, "Qwen4-35B-A3B-NVFP4.basalt");
        Assert.True(BasaltManagedConfiguration.AddDraftModel(root, path));
        var launch = Config(root).CreateLaunchConfiguration(18082, checkFiles: false);
        var entry = launch["models"]![0]!.AsObject();
        Assert.Equal(path, entry["model"]!.GetValue<string>());
        Assert.Equal(128_000, entry["max-context"]!.GetValue<int>());
        Assert.Equal(1, entry["max-running"]!.GetValue<int>());
        Assert.Equal("int8", entry["kv"]!.GetValue<string>());
        Assert.Equal(0, entry["spec"]!.GetValue<int>());
    }

    [Fact]
    public void StarterParametersFillOnlyMissingValuesIncludingInheritedSettings()
    {
        var root = Setup();
        var entry = root["models"]![0]!.AsObject();
        entry["model"] = Path.Combine(Root, "Qwen4-35B-A3B.basalt");
        entry["spec"] = 8;
        root["engine"]!["kv"] = "fp16";
        Assert.True(BasaltManagedConfiguration.FillStarterDefaults(root, entry));
        Assert.Equal(262144, entry["max-context"]!.GetValue<int>());
        Assert.Equal(8, entry["spec"]!.GetValue<int>());
        Assert.Equal(1, entry["max-running"]!.GetValue<int>());
        Assert.False(entry.ContainsKey("kv"));
        Assert.Equal("fp16", root["engine"]!["kv"]!.GetValue<string>());
        Assert.False(BasaltManagedConfiguration.FillStarterDefaults(root, entry));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("qwen4-35b-a3bvariant")]
    public void UnrecognizedModelsDefaultTo128KKeepOtherDefaultsAndUseUniqueAliases(string stem)
    {
        var root = BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialJson);
        var path = Path.Combine(Root, stem + ".basalt");
        Assert.False(BasaltManagedConfiguration.AddDraftModel(root, path));
        Assert.False(BasaltManagedConfiguration.AddDraftModel(root, path));
        var rows = root["models"]!.AsArray();
        Assert.Equal(stem + "-2", rows[1]!["alias"]!.GetValue<string>());
        Assert.All(rows, row =>
        {
            Assert.Equal(3, row!.AsObject().Count);
            Assert.Equal(128_000, row["max-context"]!.GetValue<int>());
        });
        Assert.Contains(ModelContextWindowTiers.Options, tier => tier.TokenCount == BasaltManagedConfiguration.NewModelContextTokens);
    }

    [Theory]
    [InlineData("engine")]
    [InlineData("server")]
    public void NewModelsInheritExplicitGlobalContextWithoutTouchingExistingModelValues(string scope)
    {
        var root = Setup();
        root[scope]!["max-context"] = 32768;
        Assert.True(BasaltManagedConfiguration.AddDraftModel(root, Path.Combine(Root, "Qwen4-35B-A3B.basalt")));
        Assert.False(BasaltManagedConfiguration.AddDraftModel(root, Path.Combine(Root, "other.basalt")));
        var rows = root["models"]!.AsArray();
        Assert.Equal(262144, rows[0]!["max-context"]!.GetValue<int>());
        Assert.All(rows.Skip(1), row => Assert.False(row!.AsObject().ContainsKey("max-context")));
        Assert.Equal(32768, root[scope]!["max-context"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"version\":2,\"models\":{}}")]
    [InlineData("{\"version\":2,\"models\":[false]}")]
    [InlineData("{\"version\":2,\"server\":{\"port\":18082},\"models\":[]}")]
    public void InvalidDraftIsRejectedButTheCanonicalBlankDraftCanAcceptAModel(string broken)
    {
        Assert.False(BasaltManagedConfiguration.TryReadDraft(broken, out _));
        Assert.True(BasaltManagedConfiguration.TryReadDraft(BasaltManagedConfiguration.InitialJson, out var recovered));
        BasaltManagedConfiguration.AddDraftModel(recovered, Path.Combine(Root, "weights.basalt"));
        Assert.Single(recovered["models"]!.AsArray());
    }

    [Fact]
    public void SavedCandidatesAppearBeforeRegistrationAndDisappearAfterSync()
    {
        var empty = BasaltManagedConfiguration.InitialJson;
        var saved = BasaltManagedConfiguration.ReadDraft(empty);
        BasaltManagedConfiguration.AddDraftModel(saved, Path.Combine(Root, "Qwen4-35B-A3B.basalt"));
        var json = saved.ToJsonString();

        var pending = Assert.Single(BasaltManagedConfiguration.ListPendingModels(json, empty, []));
        Assert.Equal("qwen4-35b-a3b", pending.Alias);
        Assert.Equal(BasaltPendingModelChange.Added, pending.Change);
        Assert.Equal("Qwen4-35B-A3B.basalt", pending.FileName);
        Assert.Equal(128_000, pending.Context);
        Assert.Single(BasaltManagedConfiguration.ListPendingModels(json, json, []));
        Assert.Empty(BasaltManagedConfiguration.ListPendingModels(json, json, ["QWEN4-35B-A3B"]));

        saved["models"]![0]!["max-context"] = 16384;
        var changed = Assert.Single(BasaltManagedConfiguration.ListPendingModels(
            saved.ToJsonString(), json, ["qwen4-35b-a3b"]));
        Assert.Equal(16384, changed.Context);
        Assert.Equal(BasaltPendingModelChange.Modified, changed.Change);
        Assert.Empty(BasaltManagedConfiguration.ListPendingModels("{", json, []));
    }

    [Fact]
    public void RemovingAnAppliedModelShowsPendingRemovalOnlyForRegisteredAliases()
    {
        var applied = Setup().ToJsonString();
        var empty = BasaltManagedConfiguration.InitialJson;
        var removed = Assert.Single(BasaltManagedConfiguration.ListPendingModels(empty, applied, ["QWEN4"]));
        Assert.Equal("qwen4", removed.Alias);
        Assert.Equal("weights.basalt", removed.FileName);
        Assert.Equal(BasaltPendingModelChange.Removed, removed.Change);
        Assert.Empty(BasaltManagedConfiguration.ListPendingModels(empty, applied, []));
    }

    [Fact]
    public async Task SavedDraftCanBeReadWithoutStartingTheGateway()
    {
        var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway.Tests", folder);
        var providerId = "provider-" + Guid.NewGuid().ToString("N");
        var otherId = "provider-" + Guid.NewGuid().ToString("N");
        try
        {
            var path = directories.GetFilePath(Path.Combine("basalt-managed", providerId, "settings.json"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var original = Config(Setup());
            await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(original));

            Assert.Equal(original, await BasaltProcessManager.ReadConfigurationAsync(directories, providerId));
            Assert.Null(await BasaltProcessManager.ReadConfigurationAsync(directories, otherId));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                BasaltProcessManager.ReadConfigurationAsync(directories, "../outside"));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task FileSelectionsPersistWithoutLaunchAndDoNotReplaceAppliedSettings()
    {
        var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway.Tests", folder);
        var providerId = "provider-" + Guid.NewGuid().ToString("N");
        var otherId = "provider-" + Guid.NewGuid().ToString("N");
        try
        {
            var exe = Path.Combine(Root, "basalt.exe");
            var first = new BasaltManagedConfiguration(exe, BasaltManagedConfiguration.InitialJson);
            await BasaltProcessManager.SaveSetupDraftAsync(directories, providerId, first);
            Assert.Equal(first, await BasaltProcessManager.ReadSetupDraftAsync(directories, providerId));
            Assert.Null(await BasaltProcessManager.ReadConfigurationAsync(directories, providerId));

            var applied = Config(Setup());
            var appliedPath = directories.GetFilePath(Path.Combine("basalt-managed", providerId, "settings.json"));
            await File.WriteAllTextAsync(appliedPath, System.Text.Json.JsonSerializer.Serialize(applied));
            var picked = BasaltManagedConfiguration.ReadDraft(first.ConfigurationJson);
            BasaltManagedConfiguration.AddDraftModel(picked, Path.Combine(Root, "Qwen4-35B-A3B.basalt"));
            var second = new BasaltManagedConfiguration(exe, picked.ToJsonString());
            await BasaltProcessManager.SaveSetupDraftAsync(directories, providerId, second);

            var reopened = new LocalAppDataDirectoryProvider("LLMGateway.Tests", folder);
            Assert.Equal(second, await BasaltProcessManager.ReadSetupDraftAsync(reopened, providerId));
            Assert.Equal(applied, await BasaltProcessManager.ReadConfigurationAsync(reopened, providerId));
            Assert.Null(await BasaltProcessManager.ReadSetupDraftAsync(reopened, otherId));

            picked["models"]![0]!["spec"] = -1;
            var invalid = second with { ConfigurationJson = picked.ToJsonString() };
            var failed = await Assert.ThrowsAsync<BasaltParameterException>(() =>
                BasaltProcessManager.SaveSetupDraftAsync(reopened, providerId, invalid));
            Assert.Contains("models[0].spec", failed.Message);

            await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
                BasaltProcessManager.SaveSetupDraftAsync(reopened, providerId, second with { ConfigurationJson = "{" }));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                BasaltProcessManager.SaveSetupDraftAsync(reopened, "../outside", second));
            Assert.Equal(second, await BasaltProcessManager.ReadSetupDraftAsync(reopened, providerId));
            Assert.Equal(applied, await BasaltProcessManager.ReadConfigurationAsync(reopened, providerId));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task RemovingOneSavedCandidateDoesNotDeleteItsFileOrOtherModels()
    {
        var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var directories = new LocalAppDataDirectoryProvider("LLMGateway.Tests", folder);
        var providerId = "provider-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(folder, "first.basalt");
        var other = Path.Combine(folder, "other.basalt");
        try
        {
            await File.WriteAllTextAsync(path, "synthetic");
            var draft = BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialJson);
            BasaltManagedConfiguration.AddDraftModel(draft, path);
            BasaltManagedConfiguration.AddDraftModel(draft, other);
            var initial = new BasaltManagedConfiguration("", draft.ToJsonString());
            await BasaltProcessManager.SaveSetupDraftAsync(directories, providerId, initial);

            Assert.True(BasaltManagedConfiguration.RemoveDraftModel(draft, "FIRST"));
            Assert.False(BasaltManagedConfiguration.RemoveDraftModel(draft, "first"));
            var changed = initial with { ConfigurationJson = draft.ToJsonString() };
            await BasaltProcessManager.SaveSetupDraftAsync(directories, providerId, changed);

            var saved = await BasaltProcessManager.ReadSetupDraftAsync(directories, providerId);
            Assert.NotNull(saved);
            Assert.Equal("other", Assert.Single(BasaltManagedConfiguration.ListPendingModels(
                saved.ConfigurationJson, BasaltManagedConfiguration.InitialJson, [])).Alias);
            Assert.Equal("synthetic", await File.ReadAllTextAsync(path));
            Assert.Null(await BasaltProcessManager.ReadConfigurationAsync(directories, providerId));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void LaunchConfigPreservesEngineAndModelKnobsAndForcesSafeLoopback()
    {
        var result = Config(Setup()).CreateLaunchConfiguration(18082, checkFiles: false);
        Assert.Equal("127.0.0.1", result["server"]!["host"]!.GetValue<string>());
        Assert.Equal(18082, result["server"]!["port"]!.GetValue<int>());
        Assert.True(result["server"]!["image-remote-only"]!.GetValue<bool>());
        Assert.Equal(0, result["engine"]!["gpu"]!.GetValue<int>());
        Assert.Equal(262144, result["models"]![0]!["max-context"]!.GetValue<int>());
        var model = new ProviderModel("id", "provider", "qwen4",
            contextWindowTokens: ModelContextWindowTiers.ResolveStored(262144, ProviderKind.Basalt), preserveContextWindow: true);
        Assert.Equal(262144, model.ContextWindowTokens);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("api-key-file")]
    [InlineData("image-dir")]
    [InlineData("image-url-host")]
    [InlineData("image-remote-only")]
    [InlineData("debug")]
    [InlineData("request-lines")]
    public void ReservedOptionsCannotOverrideManagedBoundary(string name)
    {
        var root = Setup();
        root["engine"]![name] = "override";
        Assert.Throws<ArgumentException>(() => Config(root).CreateLaunchConfiguration(18082, checkFiles: false));
    }

    [Theory]
    [InlineData("https://127.0.0.1:18082/v1")]
    [InlineData("http://127.0.0.1:18082/other")]
    [InlineData("http://127.0.0.1:18082/v1?q=x")]
    [InlineData("http://name@127.0.0.1:18082/v1")]
    [InlineData("http://localhost:18082/v1")]
    [InlineData("http://example.org:18082/v1")]
    public void RejectsNonManagedEndpoints(string endpoint)
        => Assert.False(BasaltManagedConfiguration.MatchesEndpoint(endpoint, 18082));

    [Fact]
    public void RejectsDuplicateAliasesAndMissingModelPaths()
    {
        var root = Setup();
        root["models"]!.AsArray().Add(root["models"]![0]!.DeepClone());
        Assert.Throws<ArgumentException>(() => Config(root).CreateLaunchConfiguration(18082, checkFiles: false));
        root["models"]!.AsArray().RemoveAt(1);
        root["models"]![0]!["model"] = "relative.basalt";
        Assert.Throws<ArgumentException>(() => Config(root).CreateLaunchConfiguration(18082, checkFiles: false));
    }
    [Fact]
    public async Task DispatchWithoutOwnedInstanceFailsClosedBeforeReadingCredentials()
    {
        var root = new LocalAppDataDirectoryProvider("LLMGateway.Tests", Path.Combine(Root, Guid.NewGuid().ToString("N")));
        var repository = new SqliteGatewayConfigurationRepository(root);
        var protector = new WindowsDpapiSecretProtector();
        await using var manager = new BasaltProcessManager(root, repository, protector);
        var validator = new StoredProviderCredentialDispatchValidator(repository, protector, manager);
        var result = await validator.ValidateAsync(ProviderKind.Basalt, "provider-test", null, "secret",
            BasaltProvider.BaseUrl(18082), UpstreamProtocol.ChatCompletions, null);
        Assert.Equal("basalt_managed_instance_not_running", result);
    }

    [Fact]
    public void PositionalFlagValuesCannotSmuggleAnOverride()
    {
        var root = Setup();
        root["engine"]!["expert-profile"] = "--image-dir";
        Assert.Throws<ArgumentException>(() => Config(root).CreateLaunchConfiguration(18082, checkFiles: false));
    }

    [Fact]
    public async Task LaunchConfigWithActiveModelAliasOnlyIncludesTheSelectedModelAndChecksItsFile()
    {
        var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var exeFile = Path.Combine(folder, "basalt.exe");
        var activeFile = Path.Combine(folder, "active.basalt");
        var inactiveMissingFile = Path.Combine(folder, "inactive-missing.basalt");
        try
        {
            await File.WriteAllTextAsync(exeFile, "exe");
            await File.WriteAllTextAsync(activeFile, "weights");
            var root = BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialJson);
            BasaltManagedConfiguration.AddDraftModel(root, activeFile);
            BasaltManagedConfiguration.AddDraftModel(root, inactiveMissingFile);

            var activeConfig = new BasaltManagedConfiguration(
                exeFile,
                root.ToJsonString(),
                ActiveModelAlias: "ACTIVE");

            var launch = activeConfig.CreateLaunchConfiguration(18082, checkFiles: true);
            var launchedModels = launch["models"]!.AsArray();
            var launched = Assert.Single(launchedModels)!.AsObject();
            Assert.Equal("active", launched["alias"]!.GetValue<string>());
            Assert.Equal(activeFile, launched["model"]!.GetValue<string>());

            var unknownConfig = activeConfig with { ActiveModelAlias = "nonexistent" };
            Assert.Throws<ArgumentException>(() => unknownConfig.CreateLaunchConfiguration(18082, checkFiles: false));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void CatalogCoversAllDocumentedBasaltParametersWithoutReservedOrDuplicates()
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "host", "port", "api-key", "api-key-file", "open", "python", "config", "engine-bin",
            "mock-engine", "script", "allowed-host", "cors-origin", "image-dir", "image-url-host",
            "image-remote-only", "debug", "request-lines", "totals-file", "totals-reset"
        };
        var highFrequency = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "max-context", "gpu", "gpu-mode", "gpu-share", "kv", "vision", "max-running", "spec"
        };

        var engineSpecs = BasaltParameterCatalog.EngineLowFrequencyGroups.SelectMany(g => g.Parameters).ToArray();
        var serverSpecs = BasaltParameterCatalog.ServerGroups.SelectMany(g => g.Parameters).ToArray();
        Assert.Equal(100, engineSpecs.Length);
        Assert.Equal(22, serverSpecs.Length);

        var engineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in engineSpecs)
        {
            Assert.Equal(BasaltParameterScope.EngineOrModel, spec.Scope);
            Assert.False(string.IsNullOrWhiteSpace(spec.Label), spec.Key);
            Assert.False(string.IsNullOrWhiteSpace(spec.Description), spec.Key);
            Assert.DoesNotContain(spec.Key, reserved);
            Assert.DoesNotContain(spec.Key, highFrequency);
            Assert.True(engineKeys.Add(spec.Key), $"Duplicate engine key: {spec.Key}");
        }

        var serverKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in serverSpecs)
        {
            Assert.Equal(BasaltParameterScope.Server, spec.Scope);
            Assert.False(string.IsNullOrWhiteSpace(spec.Label), spec.Key);
            Assert.False(string.IsNullOrWhiteSpace(spec.Description), spec.Key);
            Assert.DoesNotContain(spec.Key, reserved);
            Assert.True(serverKeys.Add(spec.Key), $"Duplicate server key: {spec.Key}");
            Assert.DoesNotContain(spec.Key, engineKeys);
        }

        Assert.Equal(9, BasaltParameterCatalog.HighFrequencyDescriptions.Count);
        foreach (var (key, desc) in BasaltParameterCatalog.HighFrequencyDescriptions)
        {
            Assert.False(string.IsNullOrWhiteSpace(desc), key);
            Assert.DoesNotContain(key, reserved);
        }
    }

    [Fact]
    public void CatalogSampleValuesRoundTripAndPassBasaltValidation()
    {
        var root = Setup();
        var engine = root["engine"]!.AsObject();
        var server = root["server"]!.AsObject();

        foreach (var spec in BasaltParameterCatalog.EngineLowFrequencyGroups.SelectMany(g => g.Parameters))
        {
            var (text, number) = SampleInput(spec);
            Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(spec, "engine", text, number, out var node, out var error),
                $"{spec.Key} failed codec: {error}");
            Assert.NotNull(node);
            BasaltParameterValueCodec.SetProperty(engine, spec.Key, node!);
        }

        foreach (var spec in BasaltParameterCatalog.ServerGroups.SelectMany(g => g.Parameters))
        {
            var (text, number) = SampleInput(spec);
            Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(spec, "server", text, number, out var node, out var error),
                $"{spec.Key} failed codec: {error}");
            Assert.NotNull(node);
            BasaltParameterValueCodec.SetProperty(server, spec.Key, node!);
        }

        Assert.True(BasaltManagedConfiguration.TryReadDraft(root.ToJsonString(), out _));
        var launch = Config(root).CreateLaunchConfiguration(18082, checkFiles: false);

        foreach (var spec in BasaltParameterCatalog.EngineLowFrequencyGroups.SelectMany(g => g.Parameters))
            Assert.NotNull(launch["engine"]![spec.Key]);
        foreach (var spec in BasaltParameterCatalog.ServerGroups.SelectMany(g => g.Parameters))
            Assert.NotNull(launch["server"]![spec.Key]);

        static (string Text, double Number) SampleInput(BasaltParameterSpec spec)
        {
            if (spec.Key == "kv-pool") return ("true", double.NaN);
            if (spec.Key == "vram-reserve-mib") return ("", 512);
            if (spec.Key == "video-max-tokens") return ("", 8192);
            if (spec.Key == "vram-segment-mib") return ("", 512);
            if (spec.Key == "penalty-last-n") return ("", 64);
            if (spec.Key == "route-tail-skip") return ("3", double.NaN);
            if (spec.Key == "route-prior") return ("1.5", double.NaN);
            if (spec.Key == "relaxed-drafting") return ("0.8", double.NaN);
            if (spec.Key == "answer-room") return ("auto", double.NaN);
            if (spec.Key == "prefill") return ("auto:16384", double.NaN);
            if (spec.Key == "expert-cache") return ("auto", double.NaN);
            if (spec.Key == "top-p") return ("", 0.95);
            if (spec.Key == "min-p") return ("", 0.05);
            if (spec.Key == "repetition-penalty") return ("", 1.05);
            if (spec.Key == "adapt-decay") return ("", 0.85);
            if (spec.Key == "prefill-cpu-share") return ("", 0.6);
            if (spec.Key == "xtc-threshold") return ("", 0.1);
            if (spec.Key is "tfs" or "typical" or "top-a" or "xtc-probability") return ("", 0.5);
            return spec.Kind switch
            {
                BasaltParameterControlKind.Choice => (spec.Choices!.First(c => c.Value.Length > 0).Value, double.NaN),
                BasaltParameterControlKind.IntChoice => (spec.Choices!.First(c => c.Value.Length > 0).Value, double.NaN),
                BasaltParameterControlKind.TriBool => ("true", double.NaN),
                BasaltParameterControlKind.Integer => ("", Math.Max(spec.Min ?? 1, 1)),
                BasaltParameterControlKind.Decimal => ("", Math.Max(spec.Min ?? 0.5, 0.5)),
                BasaltParameterControlKind.Text => ("sample-value", double.NaN),
                BasaltParameterControlKind.AutoOrInt => ("auto", double.NaN),
                BasaltParameterControlKind.BoolOrNumber => ("true", double.NaN),
                BasaltParameterControlKind.GpuShare => ("3,1", double.NaN),
                _ => throw new ArgumentOutOfRangeException(nameof(spec))
            };
        }
    }

    [Fact]
    public void ParameterValueCodecHandlesEdgeCasesAndRejectsInvalidInputs()
    {
        var autoOrInt = new BasaltParameterSpec("prefill", "", "", BasaltParameterControlKind.AutoOrInt, BasaltParameterScope.EngineOrModel, Min: 1);
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(autoOrInt, "engine", "auto", double.NaN, out var autoNode, out _));
        Assert.Equal("auto", autoNode!.GetValue<string>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(autoOrInt, "engine", "auto:16384", double.NaN, out var autoPreset, out _));
        Assert.Equal("auto:16384", autoPreset!.GetValue<string>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(autoOrInt, "engine", "2048", double.NaN, out var intNode, out _));
        Assert.Equal(2048, intNode!.GetValue<int>());
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(autoOrInt, "engine", "--bad", double.NaN, out _, out _));
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(autoOrInt, "engine", "0", double.NaN, out _, out _));

        var boolOrNum = new BasaltParameterSpec("relaxed-drafting", "", "", BasaltParameterControlKind.BoolOrNumber, BasaltParameterScope.EngineOrModel, Min: 0, Max: 1);
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(boolOrNum, "engine", "true", double.NaN, out var boolNode, out _));
        Assert.True(boolNode!.GetValue<bool>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(boolOrNum, "engine", "false", double.NaN, out var falseNode, out _));
        Assert.False(falseNode!.GetValue<bool>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(boolOrNum, "engine", "0.75", double.NaN, out var dblNode, out _));
        Assert.Equal(0.75, dblNode!.GetValue<double>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(boolOrNum, "engine", "all", double.NaN, out var textNode, out _));
        Assert.Equal("all", textNode!.GetValue<string>());
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(boolOrNum, "engine", "1.5", double.NaN, out _, out _));
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(boolOrNum, "engine", "--bad", double.NaN, out _, out _));

        var intChoice = new BasaltParameterSpec("draft-experts", "", "", BasaltParameterControlKind.IntChoice, BasaltParameterScope.EngineOrModel);
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(intChoice, "engine", "32", double.NaN, out var ic32, out _));
        Assert.Equal(32, ic32!.GetValue<int>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(intChoice, "engine", "0", double.NaN, out var ic0, out _));
        Assert.Equal(0, ic0!.GetValue<int>());

        var triBool = new BasaltParameterSpec("lazy", "", "", BasaltParameterControlKind.TriBool, BasaltParameterScope.Server);
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(triBool, "server", "true", double.NaN, out var tbT, out _));
        Assert.True(tbT!.GetValue<bool>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(triBool, "server", "false", double.NaN, out var tbF, out _));
        Assert.False(tbF!.GetValue<bool>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(triBool, "server", "", double.NaN, out var tbEmpty, out _));
        Assert.Null(tbEmpty);

        var integer = new BasaltParameterSpec("max-running", "", "", BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 1, Max: 64);
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(integer, "engine", "", -1, out _, out _));
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(integer, "engine", "", 1.5, out _, out _));
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(integer, "engine", "", 65, out _, out _));

        var dec = new BasaltParameterSpec("adapt-decay", "", "", BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Max: 1);
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(dec, "engine", "", 1.2, out _, out _));
        Assert.False(BasaltParameterValueCodec.TryBuildJsonNode(dec, "engine", "", -0.1, out _, out _));

        var gpuShare = new BasaltParameterSpec("gpu-share", "", "", BasaltParameterControlKind.GpuShare, BasaltParameterScope.EngineOrModel);
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(gpuShare, "engine", "3,1", double.NaN, out var shareText, out _));
        Assert.Equal("3,1", shareText!.GetValue<string>());
        Assert.True(BasaltParameterValueCodec.TryBuildJsonNode(gpuShare, "engine", "[3,1]", double.NaN, out var shareArr, out _));
        Assert.Equal(2, shareArr!.AsArray().Count);

        var obj = new JsonObject { ["Max-Context"] = 32768 };
        BasaltParameterValueCodec.SetProperty(obj, "max-context", JsonValue.Create(65536));
        Assert.Single(obj);
        Assert.Equal(65536, obj["max-context"]!.GetValue<int>());
        BasaltParameterValueCodec.RemoveProperty(obj, "MAX-CONTEXT");
        Assert.Empty(obj);
    }

}
