using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarFilesSessionTests
{
    [Fact]
    public void Switching_projects_invalidates_previous_state_and_resets_cache()
    {
        var session = new SidebarFilesSession();
        session.BeginProject(Path.GetTempPath());
        session.StoreSnapshot(string.Empty, Snapshot("src"));
        session.RememberSelection("src/app.cs");

        var generation = session.ProjectGeneration;
        session.BeginProject(Path.GetTempPath());

        Assert.True(session.ProjectGeneration > generation);
        Assert.Null(session.TryGetSnapshot(string.Empty));
        Assert.Null(session.SelectedRelativePath);
    }

    [Fact]
    public void Cached_directory_count_is_bounded_by_lru_eviction()
    {
        var session = new SidebarFilesSession();
        session.BeginProject(Path.GetTempPath());
        for (var index = 0; index < SidebarFilesSession.MaxCachedDirectories + 3; index++)
            session.StoreSnapshot("dir" + index, Snapshot("entry" + index));

        Assert.Null(session.TryGetSnapshot("dir0"));
        Assert.NotNull(session.TryGetSnapshot("dir" + (SidebarFilesSession.MaxCachedDirectories + 2)));
    }

    [Fact]
    public void Expanded_directories_track_collapse_and_reload()
    {
        var session = new SidebarFilesSession();
        session.BeginProject(Path.GetTempPath());
        session.MarkExpanded("src");
        Assert.Contains("src", session.ExpandedDirectories);

        session.MarkCollapsed("src");
        Assert.DoesNotContain("src", session.ExpandedDirectories);
    }

    [Fact]
    public void Node_budget_is_released_when_nodes_are_removed()
    {
        var session = new SidebarFilesSession();
        session.BeginProject(Path.GetTempPath());
        session.UpdateNodeCount(10);
        session.UpdateNodeCount(-10);
        Assert.Equal(0, session.TotalNodes);
        session.UpdateNodeCount(-5);
        Assert.Equal(0, session.TotalNodes);
    }

    [Fact]
    public void Display_count_defaults_to_zero_and_is_independent_per_directory()
    {
        var session = new SidebarFilesSession();
        session.BeginProject(Path.GetTempPath());
        Assert.Equal(0, session.GetDisplayedCount("src"));
        session.SetDisplayedCount("src", 120);
        session.SetDisplayedCount("docs", 40);
        Assert.Equal(120, session.GetDisplayedCount("src"));
        Assert.Equal(40, session.GetDisplayedCount("docs"));
    }

    private static ProjectDirectorySnapshot Snapshot(string name) =>
        new(string.Empty, [new ProjectFileEntry(name, name, ProjectFileEntryKind.File, 1, null, null)], false, null);
}
