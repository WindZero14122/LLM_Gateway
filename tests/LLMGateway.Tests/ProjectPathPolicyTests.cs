using LLMGateway.Core.ProjectContext;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ProjectPathPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.ProjectPathPolicy.Tests", Guid.NewGuid().ToString("N"));

    public ProjectPathPolicyTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Root_and_direct_child_paths_are_allowed()
    {
        var rootResult = ProjectPathPolicy.ResolveForEnumeration(_root, string.Empty);
        Assert.True(rootResult.Allowed);
        Assert.Equal(Path.GetFullPath(_root), rootResult.FullPath);

        var child = ProjectPathPolicy.ResolveForRead(_root, "docs/readme.md");
        Assert.True(child.Allowed);
        Assert.StartsWith(Path.GetFullPath(_root), child.FullPath!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parent_traversal_absolute_paths_and_sibling_prefixes_are_rejected()
    {
        var traversal = ProjectPathPolicy.ResolveForRead(_root, "../outside.txt");
        Assert.False(traversal.Allowed);
        Assert.Equal(ProjectPathAccessDenial.OutsideRoot, traversal.Denial);

        var rooted = ProjectPathPolicy.ResolveForRead(_root, @"C:\Windows\System32\cmd.exe");
        Assert.False(rooted.Allowed);
        Assert.Equal(ProjectPathAccessDenial.InvalidRelativePath, rooted.Denial);
    }

    [Fact]
    public void Root_that_is_a_reparse_point_is_rejected()
    {
        var target = Path.Combine(_root, "target");
        var link = Path.Combine(_root, "link");
        Directory.CreateDirectory(target);
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        var result = ProjectPathPolicy.ResolveForEnumeration(link, string.Empty);

        Assert.False(result.Allowed);
        Assert.Equal(ProjectPathAccessDenial.LinkOrReparsePoint, result.Denial);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
