using System.Text.Json.Nodes;
using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure;

namespace LLMGateway.Tests;

public sealed class SkillLibraryIntegrationTests : IDisposable
{
    private readonly string _fixture = Path.Combine(Path.GetTempPath(), "Gateway-SkillLibrary-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _codexHome;
    private readonly string _dshHome;
    private readonly LocalSkillStore _legacy;
    private readonly LocalSkillStore _custom;
    private readonly DshSkillConfigFileStore _dsh;
    private readonly AntigravitySkillConfigFileStore _antigravity;
    private readonly SkillLibrarySettingsStore _settings;
    private readonly SkillMappingCoordinator _coordinator;

    public SkillLibraryIntegrationTests()
    {
        var profile = Path.Combine(_fixture, "profile");
        _root = Directory.CreateDirectory(Path.Combine(_fixture, "library")).FullName;
        _codexHome = Directory.CreateDirectory(Path.Combine(_fixture, "codex")).FullName;
        _dshHome = Directory.CreateDirectory(Path.Combine(_fixture, "dsh")).FullName;
        _legacy = new(() => profile);
        _custom = new(_root);
        _dsh = new(() => profile, () => _dshHome);
        _antigravity = new(() => profile);
        _settings = new(new DataRoot(Path.Combine(_fixture, "data")));
        _coordinator = new(_settings, _legacy, new(() => profile, () => _codexHome), _antigravity, _dsh);
    }

    [Fact]
    public async Task Migration_keeps_resources_switches_and_original_DSH_stub_through_rollback()
    {
        if (!OperatingSystem.IsWindows()) return;
        var original = AddSkill(_legacy.SkillRootPath, "portable");
        var dsh = await _dsh.ReadAsync(_legacy.SkillRootPath);
        await _dsh.SetEnabledAsync(_legacy.SkillRootPath, original, "portable", false, dsh.Hash);
        var plan = await _coordinator.PreviewAsync(_root);
        Assert.Single(plan.Stubs);
        Assert.Equal(SkillHarnessKind.Codex, Assert.Single(plan.Mappings).Harness);
        Assert.True(Directory.Exists(original));
        Assert.False(File.Exists(_settings.Read().File.Path));
        await _coordinator.ApplyAsync(plan);
        Assert.True(Directory.Exists(Assert.Single(plan.Moves).BackupPath));
        Assert.True(Directory.Exists(Assert.Single(plan.Stubs).Backup));
        Assert.False(Directory.Exists(original));
        var codexLink = Path.Combine(_codexHome, "skills", "portable");
        var dshLink = Path.Combine(_dshHome, "skills", "portable");
        Assert.Equal("fixture resource", File.ReadAllText(Path.Combine(codexLink, "refs", "guide.txt")));
        Assert.False(Directory.Exists(dshLink));
        var current = Assert.Single(await _coordinator.ReadCatalogAsync(_coordinator.Read(), _custom));
        await _coordinator.SetEnabledAsync(current.LibraryRevision!, current, SkillHarnessKind.Dsh, true);
        Assert.Equal("fixture resource", File.ReadAllText(Path.Combine(dshLink, "refs", "guide.txt")));
        await Assert.ThrowsAsync<IOException>(() => _coordinator.SetEnabledAsync(current.LibraryRevision!, current, SkillHarnessKind.Codex, false));
        await _coordinator.RollbackAsync(_coordinator.Read().Revision);
        Assert.Null(_coordinator.Read().State.Root);
        Assert.Equal("fixture resource", File.ReadAllText(Path.Combine(original, "refs", "guide.txt")));
        Assert.False(Directory.Exists(codexLink));
        Assert.Contains("dsh-disabled-stub", File.ReadAllText(Path.Combine(dshLink, "SKILL.md")));
    }

    [Fact]
    public async Task Migration_preflight_protects_modified_resources_before_copy_and_rollback()
    {
        if (!OperatingSystem.IsWindows()) return;
        var original = AddSkill(_legacy.SkillRootPath, "resource-skill");
        var plan = await _coordinator.PreviewAsync(_root);
        var resource = Path.Combine(original, "refs", "guide.txt");
        File.WriteAllText(resource, "changed before confirmation");
        await Assert.ThrowsAsync<IOException>(() => _coordinator.ApplyAsync(plan));
        Assert.Null(_coordinator.Read().State.Transaction);
        plan = await _coordinator.PreviewAsync(_root);
        await _coordinator.ApplyAsync(plan);
        var moved = Assert.Single(plan.Moves).LibraryPath;
        File.WriteAllText(Path.Combine(moved, "refs", "guide.txt"), "custom changes");
        await Assert.ThrowsAsync<IOException>(() => _coordinator.RollbackAsync(_coordinator.Read().Revision));
        Assert.False(_coordinator.Read().State.Transaction!.RollingBack);
        Assert.Equal(2, _coordinator.Read().State.Mappings.Length);
        Assert.Equal("custom changes", File.ReadAllText(Path.Combine(moved, "refs", "guide.txt")));
    }

    [Fact]
    public async Task Two_Antigravity_entries_are_independent_and_external_rules_survive()
    {
        if (!OperatingSystem.IsWindows()) return;
        AddSkill(_root, "first");
        AddSkill(_root, "second");
        Directory.CreateDirectory(_antigravity.GeminiConfigDirectory);
        File.WriteAllText(_antigravity.ManifestPath, "{\"inherits\":[],\"extension-rule\":42}");
        await _coordinator.ApplyAsync(await _coordinator.PreviewAsync(_root));
        var mappedItem = (await _coordinator.ReadCatalogAsync(_coordinator.Read(), _custom))
            .Single(item => item.Name == "first");
        Assert.Contains("Codex 自定义库开关只控制当前技能入口", mappedItem.Codex.Message, StringComparison.Ordinal);
        Assert.Contains("DSH 用户级自定义技能入口", mappedItem.Dsh.Message, StringComparison.Ordinal);
        async Task Toggle(string name, bool enabled)
        {
            var item = (await _coordinator.ReadCatalogAsync(_coordinator.Read(), _custom)).Single(item => item.Name == name);
            await _coordinator.SetEnabledAsync(item.LibraryRevision!, item, SkillHarnessKind.Antigravity, enabled);
        }
        await Toggle("first", true);
        await Toggle("second", true);
        var json = JsonNode.Parse(File.ReadAllText(_antigravity.ManifestPath))!.AsObject();
        json["extension-rule"] = 73;
        File.WriteAllText(_antigravity.ManifestPath, json.ToJsonString());
        await Toggle("first", false);
        json = JsonNode.Parse(File.ReadAllText(_antigravity.ManifestPath))!.AsObject();
        Assert.Equal(73, json["extension-rule"]!.GetValue<int>());
        Assert.Equal(Path.Combine(_root, "second"), Assert.Single(json["entries"]!.AsArray())!["path"]!.GetValue<string>());
        await _coordinator.RollbackAsync(_coordinator.Read().Revision);
        Assert.True(Directory.Exists(Path.Combine(_root, "second")));
        json = JsonNode.Parse(File.ReadAllText(_antigravity.ManifestPath))!.AsObject();
        Assert.Equal(73, json["extension-rule"]!.GetValue<int>());
        Assert.Null(json["entries"]);
    }

    [Fact]
    public async Task Recovery_replays_an_already_published_copy_and_offline_library_preserves_state()
    {
        if (!OperatingSystem.IsWindows()) return;
        AddSkill(_legacy.SkillRootPath, "recoverable");
        var plan = await _coordinator.PreviewAsync(_root);
        var before = _coordinator.Read();
        _settings.Save(before, before.State with { Transaction = new(plan, false) });
        SkillLibraryMigration.Apply(Assert.Single(plan.Moves), plan.LegacyRoot, plan.Root);
        await _coordinator.ResumeAsync();
        var after = _coordinator.Read();
        Assert.Equal(_root, after.State.Root);
        var held = Path.Combine(_fixture, "offline");
        Directory.Move(_root, held);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _coordinator.ReadCatalogAsync(after, _custom));
        Assert.Equal(after.Revision, _coordinator.Read().Revision);
        Directory.Move(held, _root);
        Assert.Single(await _coordinator.ReadCatalogAsync(after, _custom));
    }

    private static string AddSkill(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(path, "refs"));
        File.WriteAllText(Path.Combine(path, "SKILL.md"), $"---\nname: {name}\ndescription: A fixture.\n---\n");
        File.WriteAllText(Path.Combine(path, "refs", "guide.txt"), "fixture resource");
        return path;
    }

    private sealed record DataRoot(string DirectoryPath) : IDataDirectoryProvider
    {
        public string GetFilePath(string relativePath) => Path.Combine(DirectoryPath, relativePath);
    }

    public void Dispose()
    {
        static void CleanDirectory(string path)
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) == 0)
                foreach (var child in Directory.EnumerateFileSystemEntries(path))
                {
                    if ((File.GetAttributes(child) & FileAttributes.Directory) != 0) CleanDirectory(child);
                    else File.Delete(child);
                }
            Directory.Delete(path, recursive: false);
        }
        if (Directory.Exists(_fixture)) CleanDirectory(_fixture);
    }
}
