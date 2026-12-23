using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LLMGateway.App;

public sealed class SidebarGitCliService
{
    private const int DefaultTimeoutMs = 8000;
    private const int MaxConcurrentWorktreeProbes = 4;
    private static readonly string[] FallbackGitPaths =
    [
        @"C:\Program Files\Git\cmd\git.exe",
        @"C:\Program Files (x86)\Git\cmd\git.exe",
        @"D:\Git\Git\cmd\git.exe",
        @"D:\Git\cmd\git.exe"
    ];

    private readonly string _gitExecutable;

    public SidebarGitCliService(string? gitExecutable = null)
    {
        _gitExecutable = !string.IsNullOrWhiteSpace(gitExecutable)
            ? gitExecutable
            : ResolveGitExecutable();
    }

    public static string ResolveGitExecutable()
    {
        foreach (var candidate in FallbackGitPaths)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return "git";
    }

    public async Task<GitDandelionSnapshot> LoadSnapshotAsync(
        string folderPath,
        bool includePrunable = false,
        int maxTrunkCommits = 24,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return GitDandelionSnapshot.Empty("当前项目未绑定有效的本地目录。");

        var topLevelResult = await RunGitAsync(
            folderPath,
            ["rev-parse", "--show-toplevel", "--git-common-dir"],
            cancellationToken).ConfigureAwait(false);

        if (!topLevelResult.Succeeded)
            return GitDandelionSnapshot.Empty("所选目录不是 Git 仓库。");

        var lines = topLevelResult.StdOut
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2)
            return GitDandelionSnapshot.Empty("无法解析 Git 仓库根目录。");

        var repoRoot = Path.GetFullPath(lines[0]);
        var commonGitDir = Path.IsPathRooted(lines[1])
            ? Path.GetFullPath(lines[1])
            : Path.GetFullPath(Path.Combine(folderPath, lines[1]));

        var mainBranch = await ResolveMainBranchAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        var clampedMax = Math.Clamp(maxTrunkCommits, 5, 60);

        var worktreeTask = RunGitAsync(repoRoot, ["worktree", "list", "--porcelain"], cancellationToken);
        var trunkTask = RunGitAsync(
            repoRoot,
            ["log", "--first-parent", "-n", clampedMax.ToString(CultureInfo.InvariantCulture), "--format=%H%x1f%h%x1f%s%x1f%ct%x1f%an", mainBranch],
            cancellationToken);

        await Task.WhenAll(worktreeTask, trunkTask).ConfigureAwait(false);

        var rawWorktrees = worktreeTask.Result.Succeeded
            ? ParseWorktreeListPorcelain(worktreeTask.Result.StdOut)
            : [];
        var trunkCommits = trunkTask.Result.Succeeded
            ? ParseCommitLog(trunkTask.Result.StdOut)
            : [];

        var mainHeadSha = trunkCommits.Count > 0 ? trunkCommits[0].Sha : string.Empty;
        var hiddenPrunable = rawWorktrees.Count(wt => wt.IsPrunable);

        var visibleRaw = includePrunable
            ? rawWorktrees
            : rawWorktrees.Where(wt => !wt.IsPrunable).ToList();

        var enriched = new GitWorktreeEntry[visibleRaw.Count];
        using var gate = new SemaphoreSlim(MaxConcurrentWorktreeProbes);
        var probeTasks = visibleRaw.Select(async (raw, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                enriched[index] = await EnrichWorktreeAsync(repoRoot, mainBranch, mainHeadSha, raw, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(probeTasks).ConfigureAwait(false);

        return new GitDandelionSnapshot(
            RepositoryRoot: repoRoot,
            CommonGitDir: commonGitDir,
            MainBranchName: mainBranch,
            MainHeadSha: mainHeadSha,
            TrunkCommits: trunkCommits,
            Worktrees: enriched,
            HiddenPrunableCount: includePrunable ? 0 : hiddenPrunable,
            RefreshedAtUtc: DateTimeOffset.UtcNow);
    }

    private async Task<string> ResolveMainBranchAsync(string repoRoot, CancellationToken cancellationToken)
    {
        foreach (var candidate in new[] { "main", "master" })
        {
            var verify = await RunGitAsync(
                repoRoot,
                ["rev-parse", "--verify", "--quiet", $"refs/heads/{candidate}"],
                cancellationToken).ConfigureAwait(false);
            if (verify.Succeeded && !string.IsNullOrWhiteSpace(verify.StdOut))
                return candidate;
        }

        var current = await RunGitAsync(repoRoot, ["branch", "--show-current"], cancellationToken).ConfigureAwait(false);
        var branch = current.StdOut.Trim();
        return !string.IsNullOrWhiteSpace(branch) ? branch : "HEAD";
    }

    private async Task<GitWorktreeEntry> EnrichWorktreeAsync(
        string repoRoot,
        string mainBranch,
        string mainHeadSha,
        RawWorktreeInfo raw,
        CancellationToken cancellationToken)
    {
        var shortSha = raw.HeadSha.Length >= 7 ? raw.HeadSha[..7] : raw.HeadSha;
        var displayName = Path.GetFileName(raw.Path.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = raw.Path;

        if (raw.IsBare || raw.IsPrunable || !Directory.Exists(raw.Path))
        {
            return new GitWorktreeEntry(
                Path: raw.Path,
                DisplayName: displayName,
                HeadSha: raw.HeadSha,
                ShortSha: shortSha,
                BranchName: raw.BranchName,
                IsMain: raw.IsMain,
                IsBare: raw.IsBare,
                IsDetached: raw.IsDetached,
                IsLocked: raw.IsLocked,
                IsPrunable: raw.IsPrunable,
                MergeBaseSha: null,
                AheadCount: 0,
                BehindCount: 0,
                IsDirty: false,
                ChangedFileCount: 0,
                HasConflicts: false,
                AheadCommits: []);
        }

        string? mergeBaseSha = mainHeadSha;
        var behind = 0;
        var ahead = 0;
        IReadOnlyList<GitCommitNode> aheadCommits = [];

        if (!string.IsNullOrWhiteSpace(mainHeadSha) && !string.IsNullOrWhiteSpace(raw.HeadSha))
        {
            if (!string.Equals(raw.HeadSha, mainHeadSha, StringComparison.OrdinalIgnoreCase))
            {
                var baseTask = RunGitAsync(repoRoot, ["merge-base", mainBranch, raw.HeadSha], cancellationToken);
                var countTask = RunGitAsync(repoRoot, ["rev-list", "--left-right", "--count", $"{mainBranch}...{raw.HeadSha}"], cancellationToken);
                await Task.WhenAll(baseTask, countTask).ConfigureAwait(false);

                if (baseTask.Result.Succeeded)
                    mergeBaseSha = baseTask.Result.StdOut.Trim();
                if (countTask.Result.Succeeded)
                    (behind, ahead) = ParseAheadBehind(countTask.Result.StdOut);

                if (ahead > 0)
                {
                    var aheadLog = await RunGitAsync(
                        repoRoot,
                        ["log", "--first-parent", "-n", "5", "--format=%H%x1f%h%x1f%s%x1f%ct%x1f%an", $"{mainBranch}..{raw.HeadSha}"],
                        cancellationToken).ConfigureAwait(false);
                    if (aheadLog.Succeeded)
                        aheadCommits = ParseCommitLog(aheadLog.StdOut);
                }
            }
        }

        var statusResult = await RunGitAsync(
            raw.Path,
            ["status", "--porcelain=v1", "--untracked-files=normal"],
            cancellationToken).ConfigureAwait(false);

        var (changedCount, hasConflicts) = statusResult.Succeeded
            ? ParseStatusPorcelain(statusResult.StdOut)
            : (0, false);

        return new GitWorktreeEntry(
            Path: raw.Path,
            DisplayName: displayName,
            HeadSha: raw.HeadSha,
            ShortSha: shortSha,
            BranchName: raw.BranchName,
            IsMain: raw.IsMain,
            IsBare: raw.IsBare,
            IsDetached: raw.IsDetached,
            IsLocked: raw.IsLocked,
            IsPrunable: raw.IsPrunable,
            MergeBaseSha: string.IsNullOrWhiteSpace(mergeBaseSha) ? null : mergeBaseSha,
            AheadCount: ahead,
            BehindCount: behind,
            IsDirty: changedCount > 0,
            ChangedFileCount: changedCount,
            HasConflicts: hasConflicts,
            AheadCommits: aheadCommits);
    }

    public static IReadOnlyList<RawWorktreeInfo> ParseWorktreeListPorcelain(string output)
    {
        var results = new List<RawWorktreeInfo>();
        if (string.IsNullOrWhiteSpace(output))
            return results;

        string? path = null;
        var headSha = string.Empty;
        string? branchName = null;
        var isBare = false;
        var isDetached = false;
        var isLocked = false;
        var isPrunable = false;

        void Flush()
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            results.Add(new RawWorktreeInfo(
                Path: path,
                HeadSha: headSha,
                BranchName: branchName,
                IsMain: results.Count == 0,
                IsBare: isBare,
                IsDetached: isDetached,
                IsLocked: isLocked,
                IsPrunable: isPrunable));

            path = null;
            headSha = string.Empty;
            branchName = null;
            isBare = false;
            isDetached = false;
            isLocked = false;
            isPrunable = false;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                Flush();
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                Flush();
                path = line["worktree ".Length..].Trim();
            }
            else if (line.StartsWith("HEAD ", StringComparison.Ordinal))
            {
                headSha = line["HEAD ".Length..].Trim();
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                var fullRef = line["branch ".Length..].Trim();
                branchName = fullRef.StartsWith("refs/heads/", StringComparison.Ordinal)
                    ? fullRef["refs/heads/".Length..]
                    : fullRef;
            }
            else if (line.Equals("bare", StringComparison.Ordinal))
            {
                isBare = true;
            }
            else if (line.Equals("detached", StringComparison.Ordinal))
            {
                isDetached = true;
            }
            else if (line.Equals("locked", StringComparison.Ordinal) || line.StartsWith("locked ", StringComparison.Ordinal))
            {
                isLocked = true;
            }
            else if (line.Equals("prunable", StringComparison.Ordinal) || line.StartsWith("prunable ", StringComparison.Ordinal))
            {
                isPrunable = true;
            }
        }

        Flush();
        return results;
    }

    public static IReadOnlyList<GitCommitNode> ParseCommitLog(string output)
    {
        var commits = new List<GitCommitNode>();
        if (string.IsNullOrWhiteSpace(output))
            return commits;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var parts = line.Split('\x1f');
            if (parts.Length < 5)
                continue;

            var sha = parts[0].Trim();
            var shortSha = parts[1].Trim();
            var subject = parts[2].Trim();
            long.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp);
            var author = parts[4].Trim();

            if (!string.IsNullOrWhiteSpace(sha))
                commits.Add(new GitCommitNode(sha, shortSha, subject, author, timestamp));
        }

        return commits;
    }

    public static (int Behind, int Ahead) ParseAheadBehind(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return (0, 0);

        var parts = output.Trim().Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return (0, 0);

        int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var behind);
        int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead);
        return (behind, ahead);
    }

    public static (int ChangedFileCount, bool HasConflicts) ParseStatusPorcelain(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return (0, false);

        var count = 0;
        var hasConflicts = false;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 2)
                continue;

            count++;
            var xy = line[..2];
            if (xy is "UU" or "AA" or "DD" or "AU" or "UA" or "DU" or "UD")
                hasConflicts = true;
        }

        return (count, hasConflicts);
    }

    private async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultTimeoutMs);

        var startInfo = new ProcessStartInfo
        {
            FileName = _gitExecutable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new GitCommandResult(false, string.Empty, "Failed to start git process.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return new GitCommandResult(process.ExitCode == 0, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception ex)
        {
            TryKill(process);
            return new GitCommandResult(false, string.Empty, ex.Message);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process already exited or cannot be terminated.
        }
    }

    private readonly record struct GitCommandResult(bool Succeeded, string StdOut, string StdErr);
}

public sealed record RawWorktreeInfo(
    string Path,
    string HeadSha,
    string? BranchName,
    bool IsMain,
    bool IsBare,
    bool IsDetached,
    bool IsLocked,
    bool IsPrunable);
