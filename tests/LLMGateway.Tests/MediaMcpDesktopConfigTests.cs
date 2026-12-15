using System.Text.Json;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class MediaMcpDesktopConfigTests
{
    [Fact]
    public void DiscoversEachExecutableIndependentlyAndHonorsAnExplicitToolFolder()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var bin = root.CreateSubdirectory("bin tools");
            var manual = root.CreateSubdirectory("selected");
            File.WriteAllText(Path.Combine(bin.FullName, "ffmpeg.exe"), "");
            File.WriteAllText(Path.Combine(bin.FullName, "python.exe"), "");
            var paths = new[] { "." + Path.PathSeparator + "\"" + bin.FullName + "\"" };
            var partial = MediaMcpDependencies.Discover(paths);
            Assert.NotNull(partial.FFmpeg);
            Assert.Null(partial.FFprobe);
            Assert.False(partial.Ready);

            File.WriteAllText(Path.Combine(manual.FullName, "ffprobe.exe"), "");
            Assert.Null(MediaMcpDependencies.Discover(paths, manual.FullName).FFmpeg);
            File.WriteAllText(Path.Combine(manual.FullName, "ffmpeg.exe"), "");
            var ready = MediaMcpDependencies.Discover(paths, manual.FullName);
            Assert.True(ready.Ready);
            Assert.Equal(Path.Combine(bin.FullName, "python.exe"), ready.Python);
            Assert.Equal(Path.Combine(manual.FullName, "ffmpeg.exe"), ready.FFmpeg);
            Assert.Equal(Path.Combine(manual.FullName, "ffprobe.exe"), ready.FFprobe);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ExportsLocalOnlyStdioWithFixedPathsAndRejectsMissingDependencies()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var bin = root.CreateSubdirectory("agent bin");
            foreach (var name in new[] { "python.exe", "ffmpeg.exe", "ffprobe.exe" })
                File.WriteAllText(Path.Combine(bin.FullName, name), "");
            var installed = root.CreateSubdirectory("portal");
            var project = root.CreateSubdirectory("素材 录音");
            var script = MediaMcpDesktopConfig.ScriptPath(installed.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(script, "");
            var tools = MediaMcpDependencies.Discover([bin.FullName]);
            Assert.Throws<InvalidOperationException>(() =>
                MediaMcpDesktopConfig.Serialize(installed.FullName, project.FullName, tools, false));
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(script)!, "media_workspace.py"), "");
            var json = MediaMcpDesktopConfig.Serialize(installed.FullName, project.FullName, tools, false);
            using var doc = JsonDocument.Parse(json);
            var cfg = doc.RootElement.GetProperty("mcpServers").GetProperty("llm-gateway-media");
            Assert.Equal(tools.Python, cfg.GetProperty("command").GetString());
            string?[] args = cfg.GetProperty("args").EnumerateArray().Select(x => x.GetString()).ToArray();
            Assert.Equal(new[] { "-B", "-E", script, "--project", project.FullName, "--ffmpeg",
                tools.FFmpeg, "--ffprobe", tools.FFprobe }, args);
            Assert.False(cfg.TryGetProperty("env", out _));
            var toml = MediaMcpDesktopConfig.Serialize(installed.FullName, project.FullName, tools, true);
            Assert.StartsWith("[mcp_servers.llm-gateway-media]", toml);
            Assert.Contains("素材 录音", toml);
            Assert.False(MediaMcpDesktopConfig.CanUseProject(Path.GetPathRoot(project.FullName)));
            File.Delete(tools.FFprobe!);
            Assert.Throws<InvalidOperationException>(() =>
                MediaMcpDesktopConfig.Serialize(installed.FullName, project.FullName, tools, true));
        }
        finally { root.Delete(true); }
    }
}
