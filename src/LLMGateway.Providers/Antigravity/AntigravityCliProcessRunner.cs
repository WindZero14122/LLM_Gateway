using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace LLMGateway.Providers.Antigravity;

public sealed record AntigravityCliProcessResult(int ExitCode, string StandardOutput);

public interface IAntigravityCliProcessRunner
{
    Task<AntigravityCliProcessResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        int maximumOutputBytes,
        CancellationToken cancellationToken);
}

/// <summary>
/// Runs the installed official Antigravity CLI without a shell. Credentials are
/// never copied into arguments, environment variables, logs, or the result.
/// </summary>
public sealed class AntigravityCliProcessRunner : IAntigravityCliProcessRunner
{
    public async Task<AntigravityCliProcessResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        int maximumOutputBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (maximumOutputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumOutputBytes));

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            }
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The Antigravity CLI process could not be started.");
            }
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("The Antigravity CLI process could not be started.", exception);
        }

        process.StandardInput.Close();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var stdoutTask = ReadBoundedTextAsync(process.StandardOutput.BaseStream, maximumOutputBytes, deadline.Token);
            var stderrTask = ReadBoundedTextAsync(process.StandardError.BaseStream, 64 * 1024, deadline.Token);
            var exitTask = process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);
            return new AntigravityCliProcessResult(process.ExitCode, stdoutTask.Result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException("The Antigravity CLI command exceeded its time limit.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (InvalidDataException)
        {
            TryKill(process);
            throw;
        }
        catch
        {
            TryKill(process);
            throw;
        }
    }

    private static async Task<string> ReadBoundedTextAsync(
        Stream stream,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maximumBytes)
            {
                throw new InvalidDataException("CLI output exceeded its permitted size.");
            }
            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort only; the caller receives the original failure.
        }
    }
}
