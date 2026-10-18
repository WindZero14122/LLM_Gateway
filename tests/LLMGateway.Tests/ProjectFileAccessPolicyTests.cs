using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ProjectFileAccessPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.FilePolicy.Tests", Guid.NewGuid().ToString("N"));

    public ProjectFileAccessPolicyTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Root_and_direct_child_paths_are_allowed()
    {
        var rootResult = ProjectFileAccessPolicy.ResolveForEnumeration(_root, string.Empty);
        Assert.True(rootResult.Allowed);
        Assert.Equal(Path.GetFullPath(_root), rootResult.FullPath);

        var child = ProjectFileAccessPolicy.ResolveForRead(_root, "docs/readme.md");
        Assert.True(child.Allowed);
        Assert.StartsWith(Path.GetFullPath(_root), child.FullPath!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parent_traversal_absolute_paths_and_sibling_prefixes_are_rejected()
    {
        var sibling = _root + "-evil";
        Directory.CreateDirectory(sibling);
        try
        {
            Assert.Equal(ProjectFileAccessDenial.InvalidRelativePath,
                ProjectFileAccessPolicy.ResolveForRead(_root, Path.GetFullPath(Path.Combine(_root, "x.txt"))).Denial);
            Assert.Equal(ProjectFileAccessDenial.OutsideRoot,
                ProjectFileAccessPolicy.ResolveForRead(_root, "../outside.txt").Denial);
            Assert.Equal(ProjectFileAccessDenial.OutsideRoot,
                ProjectFileAccessPolicy.ResolveForRead(_root, "../" + Path.GetFileName(sibling)).Denial);
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }
    }

    [Fact]
    public void Missing_root_is_reported_instead_of_returning_an_empty_path()
    {
        var missing = Path.Combine(_root, "missing");
        var result = ProjectFileAccessPolicy.ResolveForEnumeration(missing, string.Empty);
        Assert.False(result.Allowed);
        Assert.Equal(ProjectFileAccessDenial.NotFound, result.Denial);
    }

    [Theory]
    [InlineData("readme.md", true)]
    [InlineData("Program.CS", true)]
    [InlineData("photo.PNG", true)]
    [InlineData("archive.zip", true)]
    [InlineData("script.ps1", false)]
    [InlineData("payload.exe", false)]
    [InlineData("shortcut.lnk", false)]
    [InlineData("noextension", false)]
    public void External_open_policy_blocks_scripts_executables_and_unknown_types(string name, bool expected) =>
        Assert.Equal(expected, ProjectFileAccessPolicy.CanOpenExternally(name));

    [Fact]
    public void Markdown_and_text_classification_is_extension_based()
    {
        Assert.True(ProjectFileAccessPolicy.IsMarkdownFile("A.MD"));
        Assert.False(ProjectFileAccessPolicy.IsMarkdownFile("a.txt"));
        Assert.True(ProjectFileAccessPolicy.IsTextFile("appsettings.json"));
        Assert.False(ProjectFileAccessPolicy.IsTextFile("photo.png"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
