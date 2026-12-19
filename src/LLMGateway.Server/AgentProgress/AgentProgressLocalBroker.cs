using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using LLMGateway.Core.AgentProgress;

namespace LLMGateway.Server.AgentProgress;

/// <summary>Explicit opt-in local broker, owned by the desktop app, independent of HTTP hosting.</summary>
[SupportedOSPlatform("windows")]
public sealed class AgentProgressLocalBroker : IAsyncDisposable
{
    private readonly AgentProgressBoard _board;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _run;

    private AgentProgressLocalBroker(AgentProgressBoard board, NamedPipeServerStream server)
    {
        _board = board;
        _board.SetEnabled(true);
        _run = RunAsync(server);
    }

    public static AgentProgressLocalBroker Start(AgentProgressBoard board)
    {
        ArgumentNullException.ThrowIfNull(board);
        return new(board, OpenCurrentUserLocalPipe());
    }

    private async Task RunAsync(NamedPipeServerStream pipe)
    {
        await using var server = pipe;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(1));
                    var envelope = await AgentProgressPipeProtocol.ReadAsync(server, timeout.Token).ConfigureAwait(false);
                    var result = envelope switch
                    {
                        { ChildFinish: { } finish } => _board.FinishChild(finish.Id, finish.Capability),
                        { Command: { } command } => _board.Apply(envelope.Reporter, command),
                        _ => AgentProgressResult.Invalid
                    };
                    await server.WriteAsync(new byte[] { (byte)result }, timeout.Token).ConfigureAwait(false);
                    // Disconnect may discard unread bytes; let the client read and close
                    // while enforcing the same one-second bound for a stalled peer.
                    await server.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false);
                }
                catch (IOException) { }
                catch (OperationCanceledException) { }
                finally
                {
                    server.Disconnect();
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (IOException) { }
        finally { _board.SetEnabled(false); }
    }

    public async ValueTask DisposeAsync()
    {
        _board.SetEnabled(false);
        await _stop.CancelAsync().ConfigureAwait(false);
        try { await _run.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }

    private static NamedPipeServerStream OpenCurrentUserLocalPipe()
    {
        // The Win32 mode flag rejects remote clients at open time; setting a
        // restrictive DACL independently prevents access by other local users.
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("No local owner identity.");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor($"O:{sid}G:{sid}D:P(A;;GA;;;{sid})",
            1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not secure the local activity pipe.");
        try
        {
            var security = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = descriptor
            };
            const uint Duplex = 3, Overlapped = 0x40000000, FirstInstance = 0x00080000;
            const uint RejectRemoteClients = 8;
            var handle = CreateNamedPipe(@"\\.\pipe\" + AgentProgressPipeProtocol.CurrentAccountPipeName(),
                Duplex | Overlapped | FirstInstance, RejectRemoteClients, 1, 1024, 1024, 0, ref security);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Could not start the local activity pipe.");
            }
            try { return new(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int Inherit; }

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text,
        uint revision, out IntPtr descriptor, out uint size);

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode,
        uint maximumInstances, uint outBufferSize, uint inBufferSize, uint timeout, ref SecurityAttributes options);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
