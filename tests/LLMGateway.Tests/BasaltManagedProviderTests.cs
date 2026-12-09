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
            ["server"] = new JsonObject { ["idle-unload"] = 120 },
            ["engine"] = new JsonObject { ["gpu"] = 0 },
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

}
