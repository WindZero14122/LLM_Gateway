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

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
