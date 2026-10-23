using System.Text;
using LLMGateway.App;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexSkillConfigFileStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LLMGateway-CodexSkills-" + Guid.NewGuid().ToString("N"));
    private readonly string _profile;
    private readonly string _codexHome;

    public CodexSkillConfigFileStoreTests()
    {
        _profile = Path.Combine(_directory, "profile");
        _codexHome = Path.Combine(_directory, "codex-home");
        Directory.CreateDirectory(_profile);
        Directory.CreateDirectory(_codexHome);
    }

    [Fact]
    public async Task SetEnabled_respects_CODEX_HOME_and_preserves_utf8_bom_and_existing_settings()
    {
        var store = new CodexSkillConfigFileStore(() => _profile, () => _codexHome);
        var expected = new UTF8Encoding(true).GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes("model = 'keep'\r\n")).ToArray();
        await File.WriteAllBytesAsync(store.ConfigPath, expected);
        var snapshot = await store.ReadAsync();
        var skill = Path.Combine(_profile, ".agents", "skills", "sample");

        var updated = await store.SetEnabledAsync(skill, Path.Combine(skill, "SKILL.md"), false, snapshot.Hash);
        var bytes = await File.ReadAllBytesAsync(store.ConfigPath);

        Assert.True(bytes.AsSpan().StartsWith(new UTF8Encoding(true).GetPreamble()));
        Assert.Contains("model = 'keep'\r\n", updated.Text);
        Assert.Equal(CodexSkillEnablementStatus.Disabled, CodexSkillConfigEditor.Inspect(updated.Text, skill).Status);
        Assert.False(File.Exists(Path.Combine(_profile, ".codex", "config.toml")));
    }

    [Fact]
    public async Task SetEnabled_rejects_an_external_edit_after_status_was_read()
    {
        var store = new CodexSkillConfigFileStore(() => _profile, () => _codexHome);
        var snapshot = await store.ReadAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
        await File.WriteAllTextAsync(store.ConfigPath, "model = 'external'\n");
        var skill = Path.Combine(_profile, ".agents", "skills", "sample");

        await Assert.ThrowsAsync<IOException>(() => store.SetEnabledAsync(skill, Path.Combine(skill, "SKILL.md"), false, snapshot.Hash));
        Assert.Equal("model = 'external'\n", await File.ReadAllTextAsync(store.ConfigPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
