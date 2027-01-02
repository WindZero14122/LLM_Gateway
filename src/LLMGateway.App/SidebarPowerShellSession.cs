using System.Diagnostics;
using System.Text;

namespace LLMGateway.App;

internal sealed class SidebarPowerShellSession : IDisposable
{
    internal const int TranscriptLimit = 64 * 1024;
    private const int MaximumCompletionFrameLength = 192 * 1024;
    private const string Base64CommandPrefix = "\u001dB64:";
    private static readonly UTF8Encoding Utf8 = new(false);
    private static string CreateBootstrap(string completionMarker) => $$"""
        [Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $OutputEncoding = [Console]::OutputEncoding
        # Windows PowerShell 5.1 otherwise treats BOM-less source files as ANSI.
        $PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'
        $ProgressPreference = 'SilentlyContinue'
        Set-Location -LiteralPath ([Environment]::CurrentDirectory) -ErrorAction Stop
        $__gatewayB64Prefix = ([char]29).ToString() + 'B64:'
        while ($null -ne ($__gatewayLine = [Console]::ReadLine())) {
            $__gatewayPreviousError = $Error[0]
            $__gatewaySucceeded = $false
            $__gatewayInvocationSucceeded = $true
            $__gatewayScriptText = if ($__gatewayLine.StartsWith($__gatewayB64Prefix, [System.StringComparison]::Ordinal)) {
                [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($__gatewayLine.Substring($__gatewayB64Prefix.Length)))
            } else {
                $__gatewayLine
            }
            try {
                # Capture the last pipeline status inside the submitted block, before wrapper commands overwrite it.
                $__gatewayScript = [ScriptBlock]::Create($__gatewayScriptText + "`n`n" + '$__gatewayInvocationSucceeded = $?')
                . $__gatewayScript 2>&1 3>&1 | ForEach-Object {
                    if ($_ -is [System.Management.Automation.WarningRecord]) {
                        [Console]::Out.WriteLine('WARNING: ' + $_.Message)
                    }
                    elseif ($_ -is [System.Management.Automation.ErrorRecord]) {
                        if ($_.FullyQualifiedErrorId -like 'NativeCommandError*') { [Console]::Out.WriteLine($_.ToString()) }
                        else { [Console]::Out.WriteLine('ERROR: ' + $_.ToString()) }
                    }
                    else { $_ }
                } | Out-Default
                $__gatewaySucceeded = $__gatewayInvocationSucceeded -and ([object]::ReferenceEquals($__gatewayPreviousError, $Error[0]) -or
                    $Error[0].FullyQualifiedErrorId -like 'NativeCommandError*')
            }
            catch {
                $__gatewaySucceeded = $false
                [Console]::Out.WriteLine('ERROR: ' + $_.ToString())
            }
            finally {
                $__gatewayLocation = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($PWD.Path))
                $__gatewayStatus = if ($__gatewaySucceeded) { '0:' } else { '1:' }
                [Console]::Out.Write(([char]30).ToString() + '{{completionMarker}}' + ':' + $__gatewayStatus + $__gatewayLocation + [char]31 + [Environment]::NewLine)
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
    private bool _commandSucceeded;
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

    public static SidebarPowerShellSession Start(string directory, string? executablePath = null)
    {
        var resolvedExecutable = string.IsNullOrWhiteSpace(executablePath)
            ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
            : executablePath;
        var start = new ProcessStartInfo
        {
            FileName = resolvedExecutable,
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

    public Task SendAsync(string command)
    {
        if (command.IndexOfAny(['\r', '\n']) >= 0)
        {
            var normalized = command.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var encoded = Convert.ToBase64String(Utf8.GetBytes(normalized));
            return _process.StandardInput.WriteLineAsync(Base64CommandPrefix + encoded);
        }

        return _process.StandardInput.WriteLineAsync(command);
    }

    public SidebarPowerShellOutput TakeOutput()
    {
        lock (_pending)
        {
            var result = new SidebarPowerShellOutput(_pending.ToString(), _omitted, _commandCompleted, _workingDirectory, _commandSucceeded);
            _pending.Clear();
            _omitted = false;
            _commandCompleted = false;
            _commandSucceeded = false;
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
                var frame = text.AsSpan(valueStart, markerEnd - valueStart);
                var succeeded = frame.StartsWith("0:", StringComparison.Ordinal);
                var workingDirectory = frame.Length >= 2 ? DecodeWorkingDirectory(frame[2..].ToString()) : null;
                lock (_pending)
                {
                    _commandCompleted = true;
                    _commandSucceeded = succeeded;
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
    string Text, bool Omitted, bool CommandCompleted, string? WorkingDirectory, bool CommandSucceeded = false)
{
    public void Deconstruct(out string text, out bool omitted)
    {
        text = Text;
        omitted = Omitted;
    }
}
