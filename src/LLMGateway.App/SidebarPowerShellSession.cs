using System.Diagnostics;
using System.Text;

namespace LLMGateway.App;

internal sealed class SidebarPowerShellSession : IDisposable
{
    internal const int TranscriptLimit = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false);
    private const string Bootstrap = """
        [Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $OutputEncoding = [Console]::OutputEncoding
        $ProgressPreference = 'SilentlyContinue'
        Set-Location -LiteralPath ([Environment]::CurrentDirectory) -ErrorAction Stop
        while ($null -ne ($__gatewayLine = [Console]::ReadLine())) {
            try { . ([ScriptBlock]::Create($__gatewayLine)) | Out-Default }
            catch { [Console]::Error.WriteLine($_.ToString()) }
        }
        """;

    private readonly Process _process;
    private readonly CancellationTokenSource _stop = new();
    private readonly StringBuilder _pending = new();
    private bool _omitted;
    private int _disposed;

    private SidebarPowerShellSession(Process process)
    {
        _process = process;
        Completion = Task.WhenAll(
            ReadAsync(process.StandardOutput, _stop.Token),
            ReadAsync(process.StandardError, _stop.Token),
            process.WaitForExitAsync(_stop.Token));
    }

    public Task Completion { get; }

    public static SidebarPowerShellSession Start(string directory)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = directory,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap)) })
            start.ArgumentList.Add(argument);

        // Inherit Windows shell configuration without passing Gateway's environment secrets.
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "SystemDrive", "COMSPEC", "PATH", "PATHEXT", "PSModulePath",
                     "TEMP", "TMP", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "USERNAME", "USERDOMAIN", "APPDATA",
                     "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        }

        var process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
        return new SidebarPowerShellSession(process);
    }

    public Task SendAsync(string command) => _process.StandardInput.WriteLineAsync(command);

    public (string Text, bool Omitted) TakeOutput()
    {
        lock (_pending)
        {
            var result = (_pending.ToString(), _omitted);
            _pending.Clear();
            _omitted = false;
            return result;
        }
    }

    private async Task ReadAsync(StreamReader stream, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            lock (_pending)
            {
                _pending.Append(buffer, 0, count);
                if (_pending.Length <= TranscriptLimit) continue;
                _pending.Remove(0, _pending.Length - TranscriptLimit);
                _omitted = true;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Process.Dispose leaves redirected streams open after a caller accesses them.
        using var input = _process.StandardInput.BaseStream;
        using var output = _process.StandardOutput.BaseStream;
        using var error = _process.StandardError.BaseStream;
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (_process.HasExited)
        {
            // The shell exited between the check and Kill.
        }
        finally
        {
            _stop.Cancel();
            _process.Dispose();
            _stop.Dispose();
        }
    }
}
