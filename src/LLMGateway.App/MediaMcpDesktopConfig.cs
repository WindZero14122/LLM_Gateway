using System.Text.Json;

namespace LLMGateway.App;

internal sealed record MediaMcpDependencies(string? Python, string? FFmpeg, string? FFprobe)
{
    public bool Ready => Python is not null && FFmpeg is not null && FFprobe is not null;

    public static MediaMcpDependencies Discover(IEnumerable<string?> pathValues, string? ffmpegFolder = null)
    {
        var directories = pathValues.SelectMany(value => (value ?? "").Split(Path.PathSeparator))
            .Select(value => value.Trim().Trim('"')).Where(IsLocalAbsolute)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var mediaDirectories = ffmpegFolder is null ? directories : new[] { ffmpegFolder };
        return new(Find(directories, "python.exe", "python3.exe"),
            Find(mediaDirectories, "ffmpeg.exe"), Find(mediaDirectories, "ffprobe.exe"));
    }

    private static string? Find(IEnumerable<string> directories, params string[] names)
    {
        foreach (var directory in directories.Where(IsLocalAbsolute))
        {
            // Exclude Microsoft Store placeholders; discovery does not launch executables.
            if (string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)), "WindowsApps",
                StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }
        return null;
    }

    internal static bool IsLocalAbsolute(string value) =>
        Path.IsPathFullyQualified(value) && !value.StartsWith(@"\\", StringComparison.Ordinal) &&
        !value.StartsWith("//", StringComparison.Ordinal) && !value.Any(char.IsControl);
}

internal static class MediaMcpDesktopConfig
{
    public const string ServerName = "llm-gateway-media";
    public const string FFmpegDownload = "https://ffmpeg.org/download.html";
    public const string PythonDownload = "https://www.python.org/downloads/windows/";

    public static string ScriptPath(string appDirectory) =>
        Path.Combine(appDirectory, "tools", "media-workspace", "media_workspace_mcp.py");

    public static bool CanUseProject(string? path) =>
        path is not null && MediaMcpDependencies.IsLocalAbsolute(path) && Directory.Exists(path) &&
        !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
            Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!), StringComparison.OrdinalIgnoreCase);

    public static string Serialize(string appDirectory, string projectPath, MediaMcpDependencies tools, bool codexToml)
    {
        var script = ScriptPath(appDirectory);
        if (!CanUseProject(projectPath) || !File.Exists(script) || !File.Exists(Path.Combine(
                Path.GetDirectoryName(script)!, "media_workspace.py")) || !tools.Ready ||
            !new[] { tools.Python!, tools.FFmpeg!, tools.FFprobe! }.All(
                path => MediaMcpDependencies.IsLocalAbsolute(path) && File.Exists(path)))
            throw new InvalidOperationException("Media MCP prerequisites are missing.");

        // -B prevents bytecode writes in Program Files. -E ignores Python environment overrides.
        string[] args = ["-B", "-E", script, "--project", Path.GetFullPath(projectPath), "--ffmpeg", tools.FFmpeg!,
            "--ffprobe", tools.FFprobe!];
        if (codexToml)
        {
            static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            return $"[mcp_servers.{ServerName}]\ncommand = {Quote(tools.Python!)}\nargs = [{string.Join(", ", args.Select(Quote))}]\ntool_timeout_sec = 600\n";
        }
        return JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                [ServerName] = new { command = tools.Python, args }
            }
        }, new JsonSerializerOptions { WriteIndented = true });
    }
}
