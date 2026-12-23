using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarGitDandelionTests
{
    [Fact]
    public void ParseWorktreeListPorcelain_handles_main_linked_detached_locked_and_prunable()
    {
        var output = """
            worktree E:/Project/LLM Gateway
            HEAD dfb2e08a11111111111111111111111111111111
            branch refs/heads/main

            worktree E:/Project/LLM Gateway/.worktrees/feat-dandelion
            HEAD 1234567890abcdef1234567890abcdef12345678
            branch refs/heads/feat/sidebar-git-dandelion
            locked

            worktree C:/Users/Test/Gone
            HEAD aaaaaaaa00000000000000000000000000000000
            detached
            prunable gitdir file points to non-existent location

            """;

        var items = SidebarGitCliService.ParseWorktreeListPorcelain(output);
        Assert.Equal(3, items.Count);

        Assert.True(items[0].IsMain);
        Assert.Equal("main", items[0].BranchName);
        Assert.False(items[0].IsPrunable);

        Assert.False(items[1].IsMain);
        Assert.Equal("feat/sidebar-git-dandelion", items[1].BranchName);
        Assert.True(items[1].IsLocked);
        Assert.False(items[1].IsDetached);

        Assert.True(items[2].IsDetached);
        Assert.True(items[2].IsPrunable);
        Assert.Null(items[2].BranchName);
    }

    [Fact]
    public void ParseCommitLog_and_ParseAheadBehind_and_ParseStatusPorcelain_parse_expected_values()
    {
        var logOutput = "aaaa1111\u001faaaa111\u001ffix: deadlock\u001f1766460000\u001fWindZero\n" +
                        "bbbb2222\u001fbbbb222\u001ffeat: sidebar git\u001f1766450000\u001fWindZero\n";

        var commits = SidebarGitCliService.ParseCommitLog(logOutput);
        Assert.Equal(2, commits.Count);
        Assert.Equal("aaaa111", commits[0].ShortSha);
        Assert.Equal("fix: deadlock", commits[0].Subject);
        Assert.Equal(1766460000, commits[0].UnixTimestamp);

        Assert.Equal((3, 5), SidebarGitCliService.ParseAheadBehind("3\t5\n"));
        Assert.Equal((0, 0), SidebarGitCliService.ParseAheadBehind(""));

        var (changed, conflicts) = SidebarGitCliService.ParseStatusPorcelain(" M src/A.cs\n?? src/B.cs\nUU src/C.cs\n");
        Assert.Equal(3, changed);
        Assert.True(conflicts);

        var (cleanChanged, cleanConflicts) = SidebarGitCliService.ParseStatusPorcelain(" M src/A.cs\n");
        Assert.Equal(1, cleanChanged);
        Assert.False(cleanConflicts);
    }

    [Fact]
    public void Layout_places_head_worktrees_in_crown_and_older_base_worktrees_along_stem()
    {
        var c0 = new GitCommitNode("sha0", "sha0", "main head", "dev", 100);
        var c1 = new GitCommitNode("sha1", "sha1", "previous", "dev", 90);
        var c2 = new GitCommitNode("sha2", "sha2", "older", "dev", 80);

        var wtMain = new GitWorktreeEntry("E:/repo", "repo", "sha0", "sha0", "main", true, false, false, false, false, "sha0", 0, 0, false, 0, false, []);
        var wtFeat = new GitWorktreeEntry("E:/repo/.wt/feat", "feat", "shaF", "shaF", "feat/ui", false, false, false, false, false, "sha0", 2, 0, true, 3, false, []);
        var wtStale = new GitWorktreeEntry("E:/repo/.wt/stale", "stale", "shaS", "shaS", "fix/old", false, false, false, false, false, "sha2", 1, 2, false, 0, false, []);
        var wtOffWindow = new GitWorktreeEntry("E:/repo/.wt/ancient", "ancient", "shaA", "shaA", "exp/ancient", false, false, false, false, false, "sha999", 1, 10, false, 0, false, []);

        var snapshot = new GitDandelionSnapshot(
            RepositoryRoot: "E:/repo",
            CommonGitDir: "E:/repo/.git",
            MainBranchName: "main",
            MainHeadSha: "sha0",
            TrunkCommits: [c0, c1, c2],
            Worktrees: [wtMain, wtFeat, wtStale, wtOffWindow],
            HiddenPrunableCount: 4,
            RefreshedAtUtc: DateTimeOffset.UtcNow);

        var layout = SidebarGitDandelionLayout.Compute(snapshot, viewportWidthDip: 360);

        Assert.Equal(3, layout.TrunkNodes.Count);
        Assert.Equal(4, layout.WorktreeRays.Count);

        var crownRays = layout.WorktreeRays.Where(r => r.IsCrown).ToList();
        Assert.Equal(2, crownRays.Count);
        Assert.All(crownRays, ray => Assert.True(ray.End.Y < layout.ReceptacleY));

        var staleRay = layout.WorktreeRays.Single(r => r.Worktree.Path == wtStale.Path);
        Assert.False(staleRay.IsCrown);
        Assert.False(staleRay.IsOffWindowBase);
        Assert.Equal(layout.TrunkNodes[2].Y, staleRay.Start.Y);

        var offWindowRay = layout.WorktreeRays.Single(r => r.Worktree.Path == wtOffWindow.Path);
        Assert.False(offWindowRay.IsCrown);
        Assert.True(offWindowRay.IsOffWindowBase);
        Assert.Equal(layout.TrunkNodes[^1].Y, offWindowRay.Start.Y);

        var featRay = layout.WorktreeRays.Single(r => r.Worktree.Path == wtFeat.Path);
        Assert.Equal(2, featRay.AheadDots.Count);
    }

    [Fact]
    public void Layout_clamps_coordinates_safely_on_narrow_sidebar_width_with_many_worktrees()
    {
        var c0 = new GitCommitNode("sha0", "sha0", "main head", "dev", 100);
        var worktrees = Enumerable.Range(0, 8)
            .Select(i => new GitWorktreeEntry(
                $"E:/repo/.wt/{i}", $"wt-{i}", $"sha{i}", $"sha{i}", $"feat/wt-{i}",
                i == 0, false, false, false, false, "sha0", i % 4, 0, false, 0, false, []))
            .ToList();

        var snapshot = new GitDandelionSnapshot(
            "E:/repo", "E:/repo/.git", "main", "sha0", [c0], worktrees, 0, DateTimeOffset.UtcNow);

        var layout = SidebarGitDandelionLayout.Compute(snapshot, viewportWidthDip: 260);

        Assert.Equal(280.0, layout.CanvasWidth);
        Assert.All(layout.WorktreeRays, ray =>
        {
            Assert.InRange(ray.End.X, 20.0, layout.CanvasWidth - 20.0);
            Assert.True(ray.End.Y >= 40.0);
        });
    }

    [Fact]
    public void Layout_separates_multiple_worktrees_sharing_same_older_trunk_commit_and_centers_trunk_label()
    {
        var c0 = new GitCommitNode("sha0", "sha0", "main head", "dev", 100);
        var c1 = new GitCommitNode("sha1", "sha1", "shared base", "dev", 90);
        var c2 = new GitCommitNode("sha2", "sha2", "next commit", "dev", 80);

        var wt1 = new GitWorktreeEntry("E:/repo/.wt/1", "wt1", "s1", "s1", "dot/key-layout", false, false, false, false, false, "sha1", 3, 2, true, 1, false, []);
        var wt2 = new GitWorktreeEntry("E:/repo/.wt/2", "wt2", "s2", "s2", "dot/webdav-key", false, false, false, false, false, "sha1", 4, 2, true, 8, false, []);
        var wt3 = new GitWorktreeEntry("E:/repo/.wt/3", "wt3", "s3", "s3", "feat/sidebar-git", false, false, false, false, false, "sha1", 1, 2, false, 0, false, []);

        var snapshot = new GitDandelionSnapshot(
            "E:/repo", "E:/repo/.git", "main", "sha0", [c0, c1, c2], [wt1, wt2, wt3], 0, DateTimeOffset.UtcNow);

        var layout = SidebarGitDandelionLayout.Compute(snapshot, viewportWidthDip: 360);

        var sharedNode = layout.TrunkNodes[1];
        Assert.True(sharedNode.LabelCenteredBelow);
        Assert.True(layout.TrunkNodes[2].Y - sharedNode.Y >= 70.0);

        var rightRays = layout.WorktreeRays.Where(r => r.End.X > layout.ReceptacleX).ToList();
        Assert.Equal(2, rightRays.Count);
        Assert.True(Math.Abs(rightRays[0].End.Y - rightRays[1].End.Y) >= 50.0);
        Assert.All(layout.WorktreeRays, r => Assert.True(r.LabelAnchor.Y < r.End.Y - 10.0));
    }
}
