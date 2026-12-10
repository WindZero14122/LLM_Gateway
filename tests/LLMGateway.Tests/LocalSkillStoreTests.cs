using LLMGateway.App;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class LocalSkillStoreTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway-Skills-" + Guid.NewGuid().ToString("N"));
    private readonly string _profile;
    private readonly string _source;
    private readonly LocalSkillStore _store;

    public LocalSkillStoreTests()
    {
        _profile = Path.Combine(_temporaryRoot, "profile");
        _source = Path.Combine(_temporaryRoot, "source", "package");
        Directory.CreateDirectory(_profile);
        Directory.CreateDirectory(Path.Combine(_source, "references"));
        _store = new LocalSkillStore(() => _profile);
    }

    [Fact]
    public async Task Create_and_list_builds_the_user_level_agents_skill()
    {
        var created = await _store.CreateAsync("code-review", "Review source changes.");
        var listed = await _store.ListAsync(null);

        Assert.Equal(Path.Combine(_profile, ".agents", "skills", "code-review"), created.DirectoryPath);
        Assert.True(created.IsValid);
        Assert.Contains(listed, item => item.DirectoryPath == created.DirectoryPath && item.Name == "code-review");
    }

    [Fact]
    public async Task Save_rejects_stale_content_and_accepts_a_valid_front_matter_update()
    {
        var skill = await _store.CreateAsync("safe-edit", "Initial description.");
        await File.WriteAllTextAsync(Path.Combine(skill.DirectoryPath, "SKILL.md"), "---\nname: safe-edit\ndescription: external edit\n---\n");
        await Assert.ThrowsAsync<IOException>(() => _store.SaveManifestAsync(skill,
            "---\nname: safe-edit\ndescription: my edit\n---\n", skill.ManifestHash));

        var current = (await _store.ListAsync(null)).Single();
        var saved = await _store.SaveManifestAsync(current,
            "---\nname: safe-edit\ndescription: revised description\n---\n", current.ManifestHash);

        Assert.True(saved.IsValid);
        Assert.Contains("revised description", await _store.ReadManifestAsync(saved));
    }

    [Fact]
    public async Task Import_and_export_copy_the_entire_skill_without_overwriting()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "SKILL.md"), "---\nname: helper-skill\ndescription: Helpful utility.\n---\n");
        await File.WriteAllTextAsync(Path.Combine(_source, "references", "guide.md"), "# Guide");
        var imported = await _store.ImportAsync(_source);
        var exportRoot = Path.Combine(_temporaryRoot, "export");
        Directory.CreateDirectory(exportRoot);

        await _store.ExportAsync(imported, exportRoot);

        Assert.Equal("# Guide", await File.ReadAllTextAsync(Path.Combine(exportRoot, "helper-skill", "references", "guide.md")));
        await Assert.ThrowsAsync<IOException>(() => _store.ExportAsync(imported, exportRoot));
        Assert.Equal("# Guide", await File.ReadAllTextAsync(Path.Combine(exportRoot, "helper-skill", "references", "guide.md")));
    }

    [Fact]
    public async Task Export_rejects_a_destination_inside_the_skill_tree()
    {
        var skill = await _store.CreateAsync("nested-export", "Do not copy a directory into itself.");
        var childDirectory = Path.Combine(skill.DirectoryPath, "references");
        Directory.CreateDirectory(childDirectory);

        await Assert.ThrowsAsync<IOException>(() => _store.ExportAsync(skill, childDirectory));

        Assert.False(Directory.Exists(Path.Combine(childDirectory, skill.DirectoryName)));
    }

    [Fact]
    public async Task List_shows_broken_skill_directories_instead_of_hiding_them()
    {
        var root = _store.SkillRootPath;
        Directory.CreateDirectory(Path.Combine(root, "broken-skill"));

        var items = await _store.ListAsync(null);

        var broken = Assert.Single(items);
        Assert.False(broken.IsValid);
        Assert.Contains("SKILL.md", broken.Error);
    }

    [Fact]
    public async Task List_reads_optional_nested_openai_display_metadata()
    {
        var skill = await _store.CreateAsync("metadata-skill", "Manifest description.");
        var agents = Path.Combine(skill.DirectoryPath, "agents");
        Directory.CreateDirectory(agents);
        await File.WriteAllTextAsync(Path.Combine(agents, "openai.yaml"),
            "interface:\n  display_name: Styled name\n  short_description: Short display description\n");

        var listed = await _store.ListAsync(null);

        Assert.Equal("Styled name", Assert.Single(listed).DisplayName);
        Assert.Equal("Short display description", listed[0].Description);
    }

    [Fact]
    public async Task Read_text_rejects_parent_traversal()
    {
        var skill = await _store.CreateAsync("bounded", "Bounded files.");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _store.ReadTextFileAsync(skill, "..\\outside.txt"));
    }

    [Fact]
    public async Task Resolve_external_resource_path_rechecks_skill_boundary()
    {
        var skill = await _store.CreateAsync("safe-resource", "A skill for resource path checks.");
        var relativePath = "payload.pdf";
        await File.WriteAllTextAsync(Path.Combine(skill.DirectoryPath, relativePath), "content");

        Assert.Equal(Path.Combine(skill.DirectoryPath, relativePath),
            await _store.ResolveExternalResourcePathAsync(skill, relativePath));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _store.ResolveExternalResourcePathAsync(skill, "..\\outside.pdf"));
    }

    [Fact]
    public async Task List_extracts_optional_version_and_marks_malformed_manifest_editable_while_missing_is_not()
    {
        var root = _store.SkillRootPath;
        Directory.CreateDirectory(Path.Combine(root, "versioned"));
        await File.WriteAllTextAsync(Path.Combine(root, "versioned", "SKILL.md"),
            "---\nname: versioned\ndescription: Versioned skill.\nversion: 2.1.0\n---\n# Body\n");

        Directory.CreateDirectory(Path.Combine(root, "malformed"));
        await File.WriteAllTextAsync(Path.Combine(root, "malformed", "SKILL.md"),
            "---\nname: malformed\n---\n");

        Directory.CreateDirectory(Path.Combine(root, "missing-manifest"));

        var items = await _store.ListAsync(null);
        var versioned = items.Single(item => item.DirectoryName == "versioned");
        var malformed = items.Single(item => item.DirectoryName == "malformed");
        var missing = items.Single(item => item.DirectoryName == "missing-manifest");

        Assert.True(versioned.IsValid);
        Assert.Equal("2.1.0", versioned.Version);
        Assert.True(versioned.CanEditManifest);

        Assert.False(malformed.IsValid);
        Assert.True(malformed.CanEditManifest);
        var repaired = await _store.SaveManifestAsync(malformed,
            "---\nname: malformed\ndescription: Fixed now.\n---\n", malformed.ManifestHash);
        Assert.True(repaired.IsValid);

        Assert.False(missing.IsValid);
        Assert.False(missing.CanEditManifest);
    }

    [Fact]
    public async Task List_combines_codex_antigravity_and_dsh_enablement_states()
    {
        var skill = await _store.CreateAsync("tri-harness", "Multi harness skill.");
        var codexConfig = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(skill.DirectoryPath)}\nenabled = false\n";
        var geminiConfigDir = Path.Combine(_profile, ".gemini", "config");
        var antigravitySnapshot = new AntigravitySkillConfigSnapshot(
            Path.Combine(geminiConfigDir, "skills.json"),
            geminiConfigDir,
            Path.Combine(geminiConfigDir, "skills"),
            IsGlobalSkillsLinked: true,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            """{"exclude":["tri-harness"]}""",
            "HASH",
            System.Text.Encoding.UTF8);
        var dshStore = new DshSkillConfigFileStore(() => _profile, () => null);
        var dshInitial = await dshStore.ReadAsync(_store.SkillRootPath);
        var dshAfterDisable = await dshStore.SetEnabledAsync(_store.SkillRootPath, skill.DirectoryPath, "tri-harness", false, dshInitial.Hash);

        var items = await _store.ListAsync(codexConfig, antigravitySnapshot, dshAfterDisable);
        var loaded = Assert.Single(items);

        Assert.Equal(CodexSkillEnablementStatus.Enabled, loaded.CodexStatus);
        Assert.True(loaded.CodexEnabled);
        Assert.True(loaded.CodexUsesUnsupportedDirectorySelector);
        Assert.Contains("忽略了旧目录路径", loaded.ResolveCodexStatusText(hasConfigSnapshot: true), StringComparison.Ordinal);
        Assert.Equal(HarnessSkillEnablementStatus.Disabled, loaded.Antigravity.Status);
        Assert.False(loaded.Antigravity.Enabled);
        Assert.Equal(HarnessSkillEnablementStatus.Disabled, loaded.Dsh.Status);
        Assert.False(loaded.Dsh.Enabled);
        Assert.Equal(1, loaded.EnabledHarnessCount);
    }

    public void Dispose()
    {
        if (Directory.Exists(_temporaryRoot)) Directory.Delete(_temporaryRoot, recursive: true);
    }
}
