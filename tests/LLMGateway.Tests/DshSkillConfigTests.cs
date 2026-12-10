using LLMGateway.App;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class DshSkillConfigTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LLMGateway-DshSkills-" + Guid.NewGuid().ToString("N"));
    private readonly string _profile;
    private readonly string _dshHome;
    private readonly string _agentsRoot;

    public DshSkillConfigTests()
    {
        _profile = Path.Combine(_directory, "profile");
        _dshHome = Path.Combine(_directory, "dsh-home");
        _agentsRoot = Path.Combine(_profile, ".agents", "skills");
        Directory.CreateDirectory(_agentsRoot);
    }

    [Fact]
    public async Task Missing_dsh_skills_defaults_to_enabled_and_toggle_creates_and_cleans_verified_stub()
    {
        var store = new DshSkillConfigFileStore(() => _profile, () => _dshHome);
        var skillDir = Path.Combine(_agentsRoot, "code-review");
        Directory.CreateDirectory(skillDir);

        var initial = await store.ReadAsync(_agentsRoot);
        Assert.True(initial.IsAvailable);
        var initialState = DshSkillConfigEditor.Inspect(initial, "code-review", "code-review", skillIsValid: true);
        Assert.Equal(HarnessSkillEnablementStatus.Unconfigured, initialState.Status);
        Assert.True(initialState.Enabled);
        Assert.True(initialState.CanToggle);
        AssertUserScopeMessage(initialState.Message);

        var disabledSnapshot = await store.SetEnabledAsync(_agentsRoot, skillDir, "code-review", false, initial.Hash);
        var stubManifestPath = Path.Combine(store.DshSkillsPath, "code-review", "SKILL.md");
        Assert.True(File.Exists(stubManifestPath));
        var stubText = await File.ReadAllTextAsync(stubManifestPath);
        Assert.Contains("disable-model-invocation: true", stubText, StringComparison.Ordinal);
        Assert.Contains("user-invocable: false", stubText, StringComparison.Ordinal);
        Assert.Contains("managed-by: llm-gateway", stubText, StringComparison.Ordinal);

        var disabledState = DshSkillConfigEditor.Inspect(disabledSnapshot, "code-review", "code-review", skillIsValid: true);
        Assert.Equal(HarnessSkillEnablementStatus.Disabled, disabledState.Status);
        Assert.False(disabledState.Enabled);
        Assert.True(disabledState.CanToggle);
        AssertUserScopeMessage(disabledState.Message);

        var enabledSnapshot = await store.SetEnabledAsync(_agentsRoot, skillDir, "code-review", true, disabledSnapshot.Hash);
        Assert.False(Directory.Exists(Path.Combine(store.DshSkillsPath, "code-review")));
        var enabledState = DshSkillConfigEditor.Inspect(enabledSnapshot, "code-review", "code-review", skillIsValid: true);
        Assert.True(enabledState.Enabled);
        AssertUserScopeMessage(enabledState.Message);
    }

    [Fact]
    public async Task User_owned_dsh_skill_or_extra_files_mark_shadowed_and_refuse_modification()
    {
        var store = new DshSkillConfigFileStore(() => _profile, () => _dshHome);
        var skillDir = Path.Combine(_agentsRoot, "user-skill");
        Directory.CreateDirectory(skillDir);
        var userStubDir = Path.Combine(store.DshSkillsPath, "user-skill");
        Directory.CreateDirectory(userStubDir);
        await File.WriteAllTextAsync(Path.Combine(userStubDir, "SKILL.md"), "---\nname: user-skill\ndescription: User owned.\n---\n# Real DSH skill\n");

        var snapshot = await store.ReadAsync(_agentsRoot);
        var state = DshSkillConfigEditor.Inspect(snapshot, "user-skill", "user-skill", skillIsValid: true);
        Assert.Equal(HarnessSkillEnablementStatus.Shadowed, state.Status);
        Assert.False(state.CanToggle);
        AssertUserScopeMessage(state.Message);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SetEnabledAsync(_agentsRoot, skillDir, "user-skill", true, snapshot.Hash));
        Assert.True(File.Exists(Path.Combine(userStubDir, "SKILL.md")));

        // Extra non-managed file inside an otherwise managed stub directory must also block deletion.
        var otherDir = Path.Combine(_agentsRoot, "mixed-skill");
        Directory.CreateDirectory(otherDir);
        var fresh = await store.ReadAsync(_agentsRoot);
        var disabled = await store.SetEnabledAsync(_agentsRoot, otherDir, "mixed-skill", false, fresh.Hash);
        await File.WriteAllTextAsync(Path.Combine(store.DshSkillsPath, "mixed-skill", "notes.txt"), "user note");

        var afterExtra = await store.ReadAsync(_agentsRoot);
        Assert.NotEqual(disabled.Hash, afterExtra.Hash);
        var afterExtraState = DshSkillConfigEditor.Inspect(afterExtra, "mixed-skill", "mixed-skill", skillIsValid: true);
        Assert.Equal(HarnessSkillEnablementStatus.Shadowed, afterExtraState.Status);
        AssertUserScopeMessage(afterExtraState.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SetEnabledAsync(_agentsRoot, otherDir, "mixed-skill", true, afterExtra.Hash));
        Assert.True(File.Exists(Path.Combine(store.DshSkillsPath, "mixed-skill", "notes.txt")));
    }

    [Fact]
    public async Task Concurrent_modification_and_custom_agents_home_fail_closed()
    {
        var store = new DshSkillConfigFileStore(() => _profile, () => _dshHome);
        var skillDir = Path.Combine(_agentsRoot, "race-skill");
        Directory.CreateDirectory(skillDir);
        var initial = await store.ReadAsync(_agentsRoot);

        Directory.CreateDirectory(Path.Combine(store.DshSkillsPath, "other-skill"));
        await File.WriteAllTextAsync(Path.Combine(store.DshSkillsPath, "other-skill", "SKILL.md"), "---\nname: other-skill\ndescription: External.\n---\n");

        await Assert.ThrowsAsync<IOException>(() =>
            store.SetEnabledAsync(_agentsRoot, skillDir, "race-skill", false, initial.Hash));

        var redirectedStore = new DshSkillConfigFileStore(() => _profile, () => _dshHome, () => Path.Combine(_directory, "other-agents"));
        var redirected = await redirectedStore.ReadAsync(_agentsRoot);
        var redirectedState = DshSkillConfigEditor.Inspect(redirected, "race-skill", "race-skill", skillIsValid: true);
        Assert.Equal(HarnessSkillEnablementStatus.Conflict, redirectedState.Status);
        Assert.False(redirectedState.CanToggle);
        AssertUserScopeMessage(redirectedState.Message);
    }

    private static void AssertUserScopeMessage(string? message)
    {
        Assert.Contains("DSH 用户级", message, StringComparison.Ordinal);
        Assert.Contains("工作区 .dsh/skills", message, StringComparison.Ordinal);
        Assert.Contains(".agents/skills", message, StringComparison.Ordinal);
        Assert.Contains("自定义技能目录", message, StringComparison.Ordinal);
        Assert.Contains("仍可能被发现", message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
