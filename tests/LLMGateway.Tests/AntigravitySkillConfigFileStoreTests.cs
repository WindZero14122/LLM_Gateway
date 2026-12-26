using System.Text;
using LLMGateway.App;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class AntigravitySkillConfigFileStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LLMGateway-AgySkills-" + Guid.NewGuid().ToString("N"));
    private readonly string _profile;
    private readonly string _agentsSkillsRoot;
    private readonly string _skillDir;

    public AntigravitySkillConfigFileStoreTests()
    {
        _profile = Path.Combine(_directory, "profile");
        _agentsSkillsRoot = Path.Combine(_profile, ".agents", "skills");
        _skillDir = Path.Combine(_agentsSkillsRoot, "alpha");
        Directory.CreateDirectory(_skillDir);
    }

    [Fact]
    public async Task SetEnabled_preserves_utf8_bom_and_rejects_concurrent_external_edit()
    {
        var store = new AntigravitySkillConfigFileStore(() => _profile);
        Directory.CreateDirectory(store.GeminiConfigDirectory);
        var bom = new UTF8Encoding(true).GetPreamble();
        var initialBytes = bom.Concat(Encoding.UTF8.GetBytes("{\r\n  \"inherits\": []\r\n}\r\n")).ToArray();
        await File.WriteAllBytesAsync(store.ManifestPath, initialBytes);

        var snapshot = await store.ReadAsync(_agentsSkillsRoot);
        var updated = await store.SetEnabledAsync(_agentsSkillsRoot, _skillDir, "alpha", true, snapshot.Hash);
        var writtenBytes = await File.ReadAllBytesAsync(store.ManifestPath);

        Assert.True(writtenBytes.AsSpan().StartsWith(bom));
        Assert.Contains("\"inherits\": []", updated.Text, StringComparison.Ordinal);
        Assert.True(AntigravitySkillConfigEditor.Inspect(
            updated.Text,
            updated.GeminiConfigDirectory,
            _agentsSkillsRoot,
            _skillDir,
            "alpha",
            updated.IsGlobalSkillsLinked).Enabled);

        await File.WriteAllTextAsync(store.ManifestPath, "{\"exclude\":[]}\n");
        await Assert.ThrowsAsync<IOException>(() =>
            store.SetEnabledAsync(_agentsSkillsRoot, _skillDir, "alpha", false, updated.Hash));
    }

    [Fact]
    public async Task ReadAsync_detects_direct_global_skill_folder_and_cli_override()
    {
        var store = new AntigravitySkillConfigFileStore(() => _profile);
        Directory.CreateDirectory(Path.Combine(store.GeminiSkillsDirectory, "alpha"));
        await File.WriteAllTextAsync(Path.Combine(store.GeminiSkillsDirectory, "alpha", "SKILL.md"), "---\nname: alpha\ndescription: Direct.\n---\n");
        Directory.CreateDirectory(Path.Combine(_profile, ".gemini", "skills", "alpha"));
        await File.WriteAllTextAsync(Path.Combine(_profile, ".gemini", "skills", "alpha", "SKILL.md"), "---\nname: alpha\ndescription: CLI.\n---\n");

        var snapshot = await store.ReadAsync(_agentsSkillsRoot);

        Assert.False(snapshot.IsGlobalSkillsLinked);
        Assert.Contains("alpha", snapshot.DirectGlobalSkillFolders);
        Assert.Contains("alpha", snapshot.CliOverrideFolders);

        var status = AntigravitySkillConfigEditor.Inspect(
            snapshot.Text,
            snapshot.GeminiConfigDirectory,
            _agentsSkillsRoot,
            _skillDir,
            "alpha",
            snapshot.IsGlobalSkillsLinked,
            snapshot.DirectGlobalSkillFolders.Contains("alpha"),
            snapshot.CliOverrideFolders.Contains("alpha"));
        Assert.True(status.Enabled);
        Assert.Contains("~/.gemini/skills", status.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_refuses_reparse_point_skills_json()
    {
        var store = new AntigravitySkillConfigFileStore(() => _profile);
        Directory.CreateDirectory(store.GeminiConfigDirectory);
        var target = Path.Combine(_directory, "real-skills.json");
        await File.WriteAllTextAsync(target, "{}");
        try
        {
            File.CreateSymbolicLink(store.ManifestPath, target);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.ReadAsync(_agentsSkillsRoot));
    }

    [Fact]
    public async Task ReadAsync_detects_antigravity_dedicated_skills_override()
    {
        var store = new AntigravitySkillConfigFileStore(() => _profile);
        var antigravityOverride = Path.Combine(_profile, ".gemini", "antigravity", "skills", "alpha");
        Directory.CreateDirectory(antigravityOverride);
        await File.WriteAllTextAsync(Path.Combine(antigravityOverride, "SKILL.md"), "---\nname: alpha\ndescription: Override.\n---\n");

        var snapshot = await store.ReadAsync(_agentsSkillsRoot);

        Assert.Contains("alpha", snapshot.CliOverrideFolders);
        Assert.NotNull(snapshot.OverrideLocationsBySkill);
        Assert.Contains("~/.gemini/antigravity/skills", snapshot.OverrideLocationsBySkill!["alpha"]);

        var status = AntigravitySkillConfigEditor.Inspect(
            snapshot.Text,
            snapshot.GeminiConfigDirectory,
            _agentsSkillsRoot,
            _skillDir,
            "alpha",
            snapshot.IsGlobalSkillsLinked,
            snapshot.DirectGlobalSkillFolders.Contains("alpha"),
            snapshot.CliOverrideFolders.Contains("alpha"),
            snapshot.GeminiSkillsDirectory,
            snapshot.UserProfileDirectory,
            snapshot.OverrideLocationsBySkill["alpha"]);
        Assert.Contains("~/.gemini/antigravity/skills", status.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Migrate_to_per_skill_entries_and_restore_global_link_preserves_skills_and_state()
    {
        if (!OperatingSystem.IsWindows()) return;

        var betaDir = Path.Combine(_agentsSkillsRoot, "beta");
        Directory.CreateDirectory(betaDir);
        await File.WriteAllTextAsync(Path.Combine(_skillDir, "SKILL.md"), "---\nname: alpha\ndescription: Alpha.\n---\n");
        await File.WriteAllTextAsync(Path.Combine(betaDir, "SKILL.md"), "---\nname: beta\ndescription: Beta.\n---\n");

        var store = new AntigravitySkillConfigFileStore(() => _profile);
        Directory.CreateDirectory(store.GeminiConfigDirectory);
        SkillMappingNativeFileSystem.CreateJunction(store.GeminiSkillsDirectory, _agentsSkillsRoot);
        await File.WriteAllTextAsync(
            store.ManifestPath,
            """
            {
              "entries": [
                { "path": "E:\\Project\\Skills\\External" }
              ],
              "exclude": [
                "beta"
              ]
            }
            """);

        var before = await store.ReadAsync(_agentsSkillsRoot);
        Assert.True(before.IsGlobalSkillsLinked);
        Assert.True(before.CanMigrateToPerSkillEntries);
        Assert.False(before.CanRestoreGlobalSkillsLink);

        var preview = await store.PreviewMigrateToPerSkillEntriesAsync(_agentsSkillsRoot);
        Assert.Equal([_skillDir], preview.AddedEntryPaths);
        Assert.Equal(["beta"], preview.ExcludedSkills);
        Assert.Equal(["beta"], preview.RemovedExcludes);

        var migrated = await store.MigrateToPerSkillEntriesAsync(_agentsSkillsRoot, preview.ExpectedHash);
        Assert.False(migrated.IsGlobalSkillsLinked);
        Assert.False(migrated.CanMigrateToPerSkillEntries);
        Assert.True(migrated.CanRestoreGlobalSkillsLink);
        Assert.True(Directory.Exists(store.GeminiSkillsDirectory));
        Assert.False(Utf8ConfigFileIo.IsReparsePoint(store.GeminiSkillsDirectory));
        Assert.True(File.Exists(Path.Combine(_skillDir, "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(betaDir, "SKILL.md")));

        var migratedJson = System.Text.Json.Nodes.JsonNode.Parse(migrated.Text!)!.AsObject();
        var paths = migratedJson["entries"]!.AsArray().Select(n => n!["path"]!.GetValue<string>()).ToArray();
        Assert.Contains(@"E:\Project\Skills\External", paths);
        Assert.Contains(_skillDir, paths);
        Assert.DoesNotContain(betaDir, paths);
        Assert.Null(migratedJson["exclude"]);

        // Disable alpha in per-skill mode: removed from entries, no exclude added.
        var afterDisableAlpha = await store.SetEnabledAsync(_agentsSkillsRoot, _skillDir, "alpha", false, migrated.Hash);
        var disabledJson = System.Text.Json.Nodes.JsonNode.Parse(afterDisableAlpha.Text!)!.AsObject();
        Assert.Equal([@"E:\Project\Skills\External"], disabledJson["entries"]!.AsArray().Select(n => n!["path"]!.GetValue<string>()).ToArray());
        Assert.Null(disabledJson["exclude"]);

        // Restore global junction: both alpha and beta become excluded, external entry survives.
        var restored = await store.RestoreGlobalSkillsLinkAsync(_agentsSkillsRoot, afterDisableAlpha.Hash);
        Assert.True(restored.IsGlobalSkillsLinked);
        Assert.True(restored.CanMigrateToPerSkillEntries);
        Assert.False(restored.CanRestoreGlobalSkillsLink);
        var restoredJson = System.Text.Json.Nodes.JsonNode.Parse(restored.Text!)!.AsObject();
        Assert.Equal([@"E:\Project\Skills\External"], restoredJson["entries"]!.AsArray().Select(n => n!["path"]!.GetValue<string>()).ToArray());
        var excludes = restoredJson["exclude"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("alpha", excludes);
        Assert.Contains("beta", excludes);
    }

    [Fact]
    public async Task Restore_global_link_refuses_non_empty_directory()
    {
        if (!OperatingSystem.IsWindows()) return;

        var store = new AntigravitySkillConfigFileStore(() => _profile);
        Directory.CreateDirectory(store.GeminiSkillsDirectory);
        await File.WriteAllTextAsync(Path.Combine(store.GeminiSkillsDirectory, "keep.txt"), "user file");

        var snapshot = await store.ReadAsync(_agentsSkillsRoot);
        Assert.False(snapshot.CanRestoreGlobalSkillsLink);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.RestoreGlobalSkillsLinkAsync(_agentsSkillsRoot, snapshot.Hash));
        Assert.True(File.Exists(Path.Combine(store.GeminiSkillsDirectory, "keep.txt")));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;
        var geminiSkills = Path.Combine(_profile, ".gemini", "config", "skills");
        if (Directory.Exists(geminiSkills) && Utf8ConfigFileIo.IsReparsePoint(geminiSkills))
        {
            Directory.Delete(geminiSkills, recursive: false);
        }
        Directory.Delete(_directory, recursive: true);
    }
}
