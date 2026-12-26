using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Windows.Forms;

internal static class Bootstrap
{
    [STAThread]
    private static int Main(string[] args)
    {
        var root = Path.Combine(Path.GetTempPath(), "Gateway-Setup-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root) || File.Exists(root)) return 1;
        try
        {
            Directory.CreateDirectory(root);
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Bundle"))
                ExtractShared(root, stream);
            var target = args.Length == 0 ? Path.Combine(root, "Frontend", "FluentSetup.exe") : Path.Combine(root, "Engine", "Setup.exe");
            var start = new ProcessStartInfo(target, string.Join(" ", args.Select(Quote))) {
                WorkingDirectory = Path.GetDirectoryName(target), UseShellExecute = false
            };
            start.EnvironmentVariables.Remove("LLMGATEWAY_SETUP_PROGRESS");
            using (var app = Process.Start(start))
            {
                app.WaitForExit();
                return app.ExitCode;
            }
        }
        catch (Exception)
        {
            if (!args.Any(arg => arg.Equals("/SILENT", StringComparison.OrdinalIgnoreCase) || arg.Equals("/VERYSILENT", StringComparison.OrdinalIgnoreCase) || arg.Equals("/SUPPRESSMSGBOXES", StringComparison.OrdinalIgnoreCase)))
                MessageBox.Show("无法打开安装程序。请确认临时磁盘空间充足，并重新获取安装包。", "LLM Gateway", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Quote the Windows argument vector without interpreting Inno's switches.
    private static string Quote(string arg)
    {
        return "\"" + System.Text.RegularExpressions.Regex.Replace(arg, "(\\\\*)(\"|$)", match =>
            new string('\\', match.Groups[1].Length * 2 + (match.Groups[2].Length == 0 ? 0 : 1)) + match.Groups[2].Value) + "\"";
    }

    private static void ExtractShared(string root, Stream archive)
    {
        // Use the OS extractor, never one resolved from the working directory or PATH.
        var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        var start = new ProcessStartInfo(tar, "-xf - -C \"" + root + "\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            WorkingDirectory = root
        };
        using (var process = Process.Start(start))
        {
            try { archive.CopyTo(process.StandardInput.BaseStream); }
            finally { process.StandardInput.Close(); process.WaitForExit(); }
            if (process.ExitCode != 0) throw new InvalidDataException("Could not extract bundle.");
        }
    }
}
