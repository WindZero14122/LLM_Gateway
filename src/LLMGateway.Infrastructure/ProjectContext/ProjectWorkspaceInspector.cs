using System.Diagnostics;
using LLMGateway.Core.ProjectContext;

namespace LLMGateway.Infrastructure.ProjectContext;

public static class ProjectWorkspaceInspector
{
    public static async Task<GitObservedState> InspectGitStateAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return new GitObservedState(false, null, null, false);

        var gitDir = Path.Combine(workspaceRoot, ".git");
        if (!Directory.Exists(gitDir) && !File.Exists(gitDir))
            return new GitObservedState(false, null, null, false);

        try
        {
            var branch = await RunGitCommandAsync(workspaceRoot, ["rev-parse", "--abbrev-ref", "HEAD"], cancellationToken).ConfigureAwait(false);
            var commit = await RunGitCommandAsync(workspaceRoot, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false);
            var status = await RunGitCommandAsync(workspaceRoot, ["status", "--porcelain"], cancellationToken).ConfigureAwait(false);

            var isRepo = !string.IsNullOrWhiteSpace(commit);
            var hasUncommitted = !string.IsNullOrWhiteSpace(status);

            return new GitObservedState(
                isRepo,
                isRepo ? branch?.Trim() : null,
                isRepo ? commit?.Trim() : null,
                hasUncommitted);
        }
        catch
        {
            return new GitObservedState(false, null, null, false);
        }
    }

    private static async Task<string?> RunGitCommandAsync(string workingDirectory, string[] arguments, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi);
        if (process is null) return null;

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        if (process.ExitCode != 0) return null;
        return await stdoutTask.ConfigureAwait(false);
    }
}
