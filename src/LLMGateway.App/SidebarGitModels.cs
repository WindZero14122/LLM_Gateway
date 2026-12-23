namespace LLMGateway.App;

public sealed record GitCommitNode(
    string Sha,
    string ShortSha,
    string Subject,
    string Author,
    long UnixTimestamp);

public sealed record GitWorktreeEntry(
    string Path,
    string DisplayName,
    string HeadSha,
    string ShortSha,
    string? BranchName,
    bool IsMain,
    bool IsBare,
    bool IsDetached,
    bool IsLocked,
    bool IsPrunable,
    string? MergeBaseSha,
    int AheadCount,
    int BehindCount,
    bool IsDirty,
    int ChangedFileCount,
    bool HasConflicts,
    IReadOnlyList<GitCommitNode> AheadCommits)
{
    public string Label => !string.IsNullOrWhiteSpace(BranchName)
        ? BranchName
        : IsDetached
            ? $"detached@{ShortSha}"
            : DisplayName;
}

public sealed record GitDandelionSnapshot(
    string RepositoryRoot,
    string CommonGitDir,
    string MainBranchName,
    string MainHeadSha,
    IReadOnlyList<GitCommitNode> TrunkCommits,
    IReadOnlyList<GitWorktreeEntry> Worktrees,
    int HiddenPrunableCount,
    DateTimeOffset RefreshedAtUtc,
    string? ErrorMessage = null)
{
    public static GitDandelionSnapshot Empty(string? errorMessage = null) => new(
        RepositoryRoot: string.Empty,
        CommonGitDir: string.Empty,
        MainBranchName: string.Empty,
        MainHeadSha: string.Empty,
        TrunkCommits: [],
        Worktrees: [],
        HiddenPrunableCount: 0,
        RefreshedAtUtc: DateTimeOffset.UtcNow,
        ErrorMessage: errorMessage);
}

public sealed record DandelionPoint(double X, double Y);

public sealed record DandelionTrunkNodeLayout(
    GitCommitNode Commit,
    double X,
    double Y,
    bool IsMainHead,
    bool LabelOnLeft,
    bool LabelCenteredBelow = false);

public sealed record DandelionWorktreeRayLayout(
    GitWorktreeEntry Worktree,
    DandelionPoint Start,
    DandelionPoint Control,
    DandelionPoint End,
    DandelionPoint LabelAnchor,
    bool LabelAlignRight,
    bool LabelCentered,
    bool IsCrown,
    bool IsOffWindowBase,
    IReadOnlyList<DandelionPoint> AheadDots);

public sealed record GitDandelionLayoutResult(
    double CanvasWidth,
    double CanvasHeight,
    double ReceptacleX,
    double ReceptacleY,
    IReadOnlyList<DandelionTrunkNodeLayout> TrunkNodes,
    IReadOnlyList<DandelionWorktreeRayLayout> WorktreeRays);
