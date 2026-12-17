using System.Diagnostics;
using System.Text;

namespace LLMGateway.App;

internal sealed class SidebarPowerShellSession : IDisposable
{
    internal const int TranscriptLimit = 64 * 1024;
    private const int MaximumCompletionFrameLength = 192 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false);
    private static string CreateBootstrap(string completionMarker) => $$"""
        [Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $OutputEncoding = [Console]::OutputEncoding
        # Fix the app transport independently from the native program decoder.
        # This lets a legacy command opt in to its own code page without
        # breaking stdout/stderr and the completion frame read by the app.
        $__gatewayOutput = [System.IO.StreamWriter]::new([Console]::OpenStandardOutput(), [System.Text.UTF8Encoding]::new($false))
        $__gatewayError = [System.IO.StreamWriter]::new([Console]::OpenStandardError(), [System.Text.UTF8Encoding]::new($false))
        $__gatewayOutput.AutoFlush = $__gatewayError.AutoFlush = $true
        [Console]::SetOut($__gatewayOutput)
        [Console]::SetError($__gatewayError)
        # Windows PowerShell 5.1 otherwise treats BOM-less source files as ANSI.
        $PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'
        $ProgressPreference = 'SilentlyContinue'
        Set-Location -LiteralPath ([Environment]::CurrentDirectory) -ErrorAction Stop
        while ($null -ne ($__gatewayLine = [Console]::ReadLine())) {
            try { . ([ScriptBlock]::Create($__gatewayLine)) | Out-Default }
            catch { [Console]::Error.WriteLine($_.ToString()) }
            finally {
                $__gatewayLocation = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($PWD.Path))
                [Console]::Out.Write(([char]30).ToString() + '{{completionMarker}}' + ':' + $__gatewayLocation + [char]31 + [Environment]::NewLine)
            }
        }
        """;

    private readonly Process _process;
    private readonly CancellationTokenSource _stop = new();
    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _standardOutputTail = new();
    private readonly string _completionFramePrefix;
    private const string CompletionFrameSuffix = "\u001f\r\n";
    private bool _omitted;
    private bool _commandCompleted;
    private string? _workingDirectory;
    private int _disposed;

    private SidebarPowerShellSession(Process process, string completionFramePrefix)
    {
        _process = process;
        _completionFramePrefix = completionFramePrefix;
        Completion = Task.WhenAll(
            ReadStandardOutputAsync(process.StandardOutput, _stop.Token),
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
        var marker = Guid.NewGuid().ToString("N");
        var completionFramePrefix = "\u001e" + marker + ":";
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(CreateBootstrap(marker))) })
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
        return new SidebarPowerShellSession(process, completionFramePrefix);
    }

    public Task SendAsync(string command) => _process.StandardInput.WriteLineAsync(command);

    public SidebarPowerShellOutput TakeOutput()
    {
        lock (_pending)
        {
            var result = new SidebarPowerShellOutput(_pending.ToString(), _omitted, _commandCompleted, _workingDirectory);
            _pending.Clear();
            _omitted = false;
            _commandCompleted = false;
            _workingDirectory = null;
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

    private async Task ReadStandardOutputAsync(StreamReader stream, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            var text = _standardOutputTail.ToString() + new string(buffer, 0, count);
            while (true)
            {
                var markerIndex = text.IndexOf(_completionFramePrefix, StringComparison.Ordinal);
                if (markerIndex < 0)
                {
                    var retainedLength = _completionFramePrefix.Length - 1;
                    var flushLength = Math.Max(0, text.Length - retainedLength);
                    AppendOutput(text[..flushLength]);
                    text = text[flushLength..];
                    break;
                }

                var valueStart = markerIndex + _completionFramePrefix.Length;
                var markerEnd = text.IndexOf(CompletionFrameSuffix, valueStart, StringComparison.Ordinal);
                if (markerEnd < 0)
                {
                    if (text.Length - markerIndex > MaximumCompletionFrameLength)
                    {
                        AppendOutput(text[..(markerIndex + 1)]);
                        text = text[(markerIndex + 1)..];
                        continue;
                    }

                    AppendOutput(text[..markerIndex]);
                    text = text[markerIndex..];
                    break;
                }

                AppendOutput(text[..markerIndex]);
                var workingDirectory = DecodeWorkingDirectory(text[valueStart..markerEnd]);
                lock (_pending)
                {
                    _commandCompleted = true;
                    _workingDirectory = workingDirectory;
                }
                text = text[(markerEnd + CompletionFrameSuffix.Length)..];
            }

            _standardOutputTail.Clear();
            _standardOutputTail.Append(text);
        }

        if (_standardOutputTail.Length > 0)
        {
            AppendOutput(_standardOutputTail.ToString());
            _standardOutputTail.Clear();
        }
    }

    private static string? DecodeWorkingDirectory(string encodedPath)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(encodedPath));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void AppendOutput(string text)
    {
        if (text.Length == 0) return;
        lock (_pending)
        {
            _pending.Append(text);
            if (_pending.Length <= TranscriptLimit) return;
            _pending.Remove(0, _pending.Length - TranscriptLimit);
            _omitted = true;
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

internal readonly record struct SidebarPowerShellOutput(
    string Text, bool Omitted, bool CommandCompleted, string? WorkingDirectory)
{
    public void Deconstruct(out string text, out bool omitted)
    {
        text = Text;
        omitted = Omitted;
    }
}
