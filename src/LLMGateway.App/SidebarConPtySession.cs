using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace LLMGateway.App;

internal sealed class SidebarConPtySession : IDisposable
{
    private const int IoBufferSize = 16 * 1024;
    private const int ChannelCapacity = 32;
    private const int InputChannelCapacity = 128;
    private const int MaximumInputBytes = 16 * 1024;
    private const int MaximumCommandLineLength = 32_766;
    private const uint ProcThreadAttributePseudoConsole = 0x0002_0016;
    private const uint ExtendedStartupInfoPresent = 0x0008_0000;
    private const uint CreateUnicodeEnvironment = 0x0000_0400;
    private const uint StartfUseStdHandles = 0x0000_0100;
    private const uint WaitObject0 = 0;
    private const uint Infinite = 0xFFFF_FFFF;
    private const int ErrorIoPending = 997;
    private const int ErrorPipeConnected = 535;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly SafeFileHandle _processHandle;
    private readonly FileStream _inputStream;
    private readonly FileStream _outputStream;
    private readonly Channel<byte[]> _output = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ChannelCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = false,
        SingleWriter = true,
        AllowSynchronousContinuations = false
    });
    private readonly Channel<byte[]> _input = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(InputChannelCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly Channel<ConsoleSize> _resize = Channel.CreateBounded<ConsoleSize>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly CancellationTokenSource _inputCancellation = new();
    private readonly CancellationTokenSource _disposeCancellation = new();
    private readonly object _consoleGate = new();
    private readonly IntPtr _pseudoConsole;
    private readonly Task _inputPump;
    private readonly Task _outputPump;
    private readonly Task _resizePump;
    private readonly Task<int> _completion;
    private Exception? _failure;
    private int _outputReadFailed;
    private int _disposed;

    private SidebarConPtySession(
        SafeFileHandle processHandle,
        FileStream inputStream,
        FileStream outputStream,
        IntPtr pseudoConsole)
    {
        _processHandle = processHandle;
        _inputStream = inputStream;
        _outputStream = outputStream;
        _pseudoConsole = pseudoConsole;

        _inputPump = PumpInputAsync();
        _outputPump = PumpOutputAsync();
        _resizePump = PumpResizeAsync();
        _completion = CompleteAsync();
    }

    public ChannelReader<byte[]> Output => _output.Reader;

    public Task<int> Completion => _completion;

    public static SidebarConPtySession Start(
        string executable,
        string arguments,
        string directory,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? extraEnvironment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (executable.Contains('\0') || executable.Contains('"'))
        {
            throw new ArgumentException("The executable path contains an invalid character.", nameof(executable));
        }

        if (arguments.Contains('\0'))
        {
            throw new ArgumentException("The argument string contains a null character.", nameof(arguments));
        }

        if (columns is <= 0 or > short.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(columns));
        }

        if (rows is <= 0 or > short.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(rows));
        }

        string workingDirectory = Path.GetFullPath(directory);
        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException(workingDirectory);
        }

        string commandLine = BuildCommandLine(executable, arguments);
        if (commandLine.Length > MaximumCommandLineLength)
        {
            throw new ArgumentException("The command line is longer than Windows supports.", nameof(arguments));
        }

        string pipePrefix = $"\\\\.\\pipe\\LLMGateway-ConPTY-{Guid.NewGuid():N}";
        using var inputPipe = CreatePipePair($"{pipePrefix}-in", hostReads: false);
        using var outputPipe = CreatePipePair($"{pipePrefix}-out", hostReads: true);

        IntPtr pseudoConsole = IntPtr.Zero;
        SafeFileHandle? processHandle = null;
        FileStream? inputStream = null;
        FileStream? outputStream = null;
        bool processStarted = false;

        try
        {
            int createConsoleResult = NativeMethods.CreatePseudoConsole(
                new ConsoleSize((short)columns, (short)rows),
                inputPipe.ConsoleEnd,
                outputPipe.ConsoleEnd,
                0,
                out pseudoConsole);
            if (createConsoleResult < 0)
            {
                Marshal.ThrowExceptionForHR(createConsoleResult);
            }

            processHandle = CreateChildProcess(executable, commandLine, workingDirectory, pseudoConsole, extraEnvironment);
            processStarted = true;

            inputPipe.DisposeConsoleEnd();
            outputPipe.DisposeConsoleEnd();

            inputStream = CreateHostStream(inputPipe, FileAccess.Write, bufferSize: 1);
            outputStream = CreateHostStream(outputPipe, FileAccess.Read, IoBufferSize);

            var session = new SidebarConPtySession(
                processHandle,
                inputStream,
                outputStream,
                pseudoConsole);

            processHandle = null;
            inputStream = null;
            outputStream = null;
            pseudoConsole = IntPtr.Zero;
            return session;
        }
        catch
        {
            if (processStarted && processHandle is { IsInvalid: false, IsClosed: false })
            {
                _ = NativeMethods.TerminateProcess(processHandle, 1);
            }

            outputStream?.Dispose();
            inputStream?.Dispose();
            outputPipe.DisposeHostEnd();
            inputPipe.DisposeHostEnd();
            processHandle?.Dispose();

            if (pseudoConsole != IntPtr.Zero)
            {
                NativeMethods.ClosePseudoConsole(pseudoConsole);
            }

            throw;
        }
    }

    public bool TryWriteInput(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (Volatile.Read(ref _disposed) != 0 || data.Length == 0)
        {
            return data.Length == 0 && Volatile.Read(ref _disposed) == 0;
        }

        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(data);
        }
        catch (EncoderFallbackException)
        {
            return false;
        }

        if (byteCount > MaximumInputBytes)
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(data);
        }
        catch (EncoderFallbackException)
        {
            return false;
        }

        return Volatile.Read(ref _disposed) == 0 && _input.Writer.TryWrite(bytes);
    }

    public void Resize(int columns, int rows)
    {
        if (columns is <= 0 or > short.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(columns));
        }

        if (rows is <= 0 or > short.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(rows));
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            _resize.Writer.TryWrite(new ConsoleSize((short)columns, (short)rows));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _input.Writer.TryComplete();
        _resize.Writer.TryComplete();
        _inputCancellation.Cancel();
        _disposeCancellation.Cancel();

        if (!_processHandle.IsInvalid && !_processHandle.IsClosed)
        {
            _ = NativeMethods.TerminateProcess(_processHandle, 1);
        }
    }

    private static string BuildCommandLine(string executable, string arguments)
    {
        var builder = new StringBuilder(executable.Length + arguments.Length + 4);
        builder.Append('"');
        builder.Append(executable);
        int trailingBackslashes = 0;
        for (int index = executable.Length - 1; index >= 0 && executable[index] == '\\'; index--)
        {
            trailingBackslashes++;
        }

        builder.Append('\\', trailingBackslashes);
        builder.Append('"');
        if (arguments.Length > 0)
        {
            builder.Append(' ').Append(arguments);
        }

        return builder.ToString();
    }

    private static FileStream CreateHostStream(PipePair pipe, FileAccess access, int bufferSize)
    {
        SafeFileHandle handle = pipe.TakeHostEnd();
        try
        {
            return new FileStream(handle, access, bufferSize, isAsync: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static PipePair CreatePipePair(string pipeName, bool hostReads)
    {
        uint openMode = (hostReads ? NativeMethods.PipeAccessInbound : NativeMethods.PipeAccessOutbound)
            | NativeMethods.FileFlagOverlapped
            | NativeMethods.FileFlagFirstPipeInstance;
        SafeFileHandle? server = NativeMethods.CreateNamedPipe(
            pipeName,
            openMode,
            NativeMethods.PipeRejectRemoteClients,
            1,
            IoBufferSize,
            IoBufferSize,
            0,
            IntPtr.Zero);
        if (server is null || server.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            server?.Dispose();
            throw new Win32Exception(error, "Could not create a ConPTY communication pipe.");
        }

        SafeFileHandle? client = null;
        try
        {
            uint clientAccess = hostReads ? NativeMethods.GenericWrite : NativeMethods.GenericRead;
            client = NativeMethods.CreateFile(pipeName, clientAccess, 0, IntPtr.Zero, NativeMethods.OpenExisting, 0, IntPtr.Zero);
            if (client is null || client.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not connect a ConPTY communication pipe.");
            }

            using SafeWaitHandle connectEvent = NativeMethods.CreateEvent(IntPtr.Zero, manualReset: true, initialState: false, null);
            if (connectEvent.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create a ConPTY pipe event.");
            }

            var overlapped = new NativeOverlapped
            {
                EventHandle = connectEvent.DangerousGetHandle()
            };
            bool connected = NativeMethods.ConnectNamedPipe(server, ref overlapped);
            int connectError = connected ? 0 : Marshal.GetLastWin32Error();
            if (!connected && connectError == ErrorIoPending)
            {
                if (!NativeMethods.GetOverlappedResult(server, ref overlapped, out _, wait: true))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not finish connecting a ConPTY communication pipe.");
                }
            }
            else if (!connected && connectError != ErrorPipeConnected)
            {
                throw new Win32Exception(connectError, "Could not listen on a ConPTY communication pipe.");
            }

            var pair = new PipePair(server, client);
            server = null;
            client = null;
            return pair;
        }
        finally
        {
            client?.Dispose();
            server?.Dispose();
        }
    }

    private static SafeFileHandle CreateChildProcess(
        string executable,
        string commandLine,
        string directory,
        IntPtr pseudoConsole,
        IReadOnlyDictionary<string, string>? extraEnvironment)
    {
        IntPtr attributeListSize = IntPtr.Zero;
        _ = NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, IntPtr.Zero, ref attributeListSize);
        if (attributeListSize == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not size the process attribute list.");
        }

        char[] environmentBlock = BuildEnvironmentBlock(extraEnvironment);
        GCHandle environmentHandle = GCHandle.Alloc(environmentBlock, GCHandleType.Pinned);
        IntPtr attributeList = Marshal.AllocHGlobal(attributeListSize);
        bool initialized = false;
        try
        {
            if (!NativeMethods.InitializeProcThreadAttributeList(attributeList, 1, IntPtr.Zero, ref attributeListSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize the process attribute list.");
            }

            initialized = true;
            if (!NativeMethods.UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    ProcThreadAttributePseudoConsole,
                    pseudoConsole,
                    new IntPtr(IntPtr.Size),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not attach the ConPTY to the child process.");
            }

            var startupInfo = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = (uint)Marshal.SizeOf<StartupInfoEx>(),
                    // This keeps redirected host handles from bypassing the pseudoconsole.
                    Flags = StartfUseStdHandles
                },
                AttributeList = attributeList
            };

            if (!NativeMethods.CreateProcess(
                    executable,
                    new StringBuilder(commandLine),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    environmentHandle.AddrOfPinnedObject(),
                    directory,
                    ref startupInfo,
                    out ProcessInformation processInformation))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start the ConPTY child process.");
            }

            using var threadHandle = new SafeFileHandle(processInformation.Thread, ownsHandle: true);
            return new SafeFileHandle(processInformation.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized)
            {
                NativeMethods.DeleteProcThreadAttributeList(attributeList);
            }

            Marshal.FreeHGlobal(attributeList);
            if (environmentHandle.IsAllocated)
            {
                environmentHandle.Free();
            }
        }
    }

    private static char[] BuildEnvironmentBlock(IReadOnlyDictionary<string, string>? extraEnvironment)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key || string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0'))
                continue;
            if (key.StartsWith("LLMGATEWAY_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry.Value is string value && !value.Contains('\0'))
                merged[key] = value;
        }

        merged["TERM"] = "xterm-256color";
        merged["COLORTERM"] = "truecolor";

        if (extraEnvironment is not null)
        {
            foreach (var (key, value) in extraEnvironment)
            {
                if (string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0'))
                    continue;
                if (value is null)
                    merged.Remove(key);
                else if (!value.Contains('\0'))
                    merged[key] = value;
            }
        }

        var builder = new StringBuilder();
        foreach (var (key, value) in merged)
        {
            builder.Append(key).Append('=').Append(value).Append('\0');
        }
        builder.Append('\0');
        if (builder.Length == 1)
            builder.Append('\0');
        return builder.ToString().ToCharArray();
    }

    private async Task PumpInputAsync()
    {
        try
        {
            await foreach (byte[] bytes in _input.Reader.ReadAllAsync(_inputCancellation.Token).ConfigureAwait(false))
            {
                await _inputStream.WriteAsync(bytes, _inputCancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_inputCancellation.IsCancellationRequested)
        {
        }
        catch (Exception) when (_inputCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                FailAndTerminate(exception);
            }
        }
    }

    private async Task PumpOutputAsync()
    {
        byte[] buffer = new byte[IoBufferSize];
        try
        {
            while (true)
            {
                int count = await _outputStream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    continue;
                }

                byte[] chunk = buffer.AsSpan(0, count).ToArray();
                try
                {
                    await _output.Writer.WriteAsync(chunk, _disposeCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
                {
                }
            }
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _outputReadFailed, 1);
            if (Volatile.Read(ref _disposed) == 0)
            {
                FailAndTerminate(exception);
            }
        }
    }

    private async Task PumpResizeAsync()
    {
        try
        {
            while (await _resize.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                ConsoleSize latest = default;
                while (_resize.Reader.TryRead(out ConsoleSize size))
                {
                    latest = size;
                }

                if (latest.Columns == 0 || Volatile.Read(ref _disposed) != 0)
                {
                    continue;
                }

                int result;
                lock (_consoleGate)
                {
                    result = _pseudoConsole == IntPtr.Zero
                        ? 0
                        : NativeMethods.ResizePseudoConsole(_pseudoConsole, latest);
                }

                if (result < 0 && Volatile.Read(ref _disposed) == 0)
                {
                    FailAndTerminate(Marshal.GetExceptionForHR(result) ?? new Win32Exception(result));
                }
            }
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                FailAndTerminate(exception);
            }
        }
    }

    private async Task<int> CompleteAsync()
    {
        int exitCode = 0;
        try
        {
            exitCode = await Task.Run(WaitForProcessExit).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordFailure(exception);
            FailAndTerminate(exception);
        }
        finally
        {
            _input.Writer.TryComplete();
            _resize.Writer.TryComplete();
            _inputCancellation.Cancel();
            _inputStream.Dispose();
            await _inputPump.ConfigureAwait(false);

            await _resizePump.ConfigureAwait(false);

            if (Volatile.Read(ref _outputReadFailed) != 0)
            {
                _outputStream.Dispose();
            }

            try
            {
                await Task.Run(ClosePseudoConsole).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RecordFailure(exception);
            }

            await _outputPump.ConfigureAwait(false);
            _outputStream.Dispose();
            _processHandle.Dispose();
            _output.Writer.TryComplete(Volatile.Read(ref _failure));
        }

        Exception? failure = Volatile.Read(ref _failure);
        if (failure is not null)
        {
            throw new IOException("The ConPTY session ended after a native I/O failure.", failure);
        }

        return exitCode;
    }

    private int WaitForProcessExit()
    {
        uint waitResult = NativeMethods.WaitForSingleObject(_processHandle, Infinite);
        if (waitResult != WaitObject0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not wait for the ConPTY child process.");
        }

        if (!NativeMethods.GetExitCodeProcess(_processHandle, out uint exitCode))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the ConPTY child process exit code.");
        }

        return unchecked((int)exitCode);
    }

    private void ClosePseudoConsole()
    {
        lock (_consoleGate)
        {
            if (_pseudoConsole != IntPtr.Zero)
            {
                NativeMethods.ClosePseudoConsole(_pseudoConsole);
            }
        }
    }

    private void FailAndTerminate(Exception exception)
    {
        RecordFailure(exception);
        if (Volatile.Read(ref _disposed) == 0 && !_processHandle.IsClosed && !_processHandle.IsInvalid)
        {
            _ = NativeMethods.TerminateProcess(_processHandle, 1);
        }
    }

    private void RecordFailure(Exception exception)
    {
        _ = Interlocked.CompareExchange(ref _failure, exception, null);
    }

    private sealed class PipePair : IDisposable
    {
        private SafeFileHandle? _hostEnd;
        private SafeFileHandle? _consoleEnd;

        public PipePair(SafeFileHandle hostEnd, SafeFileHandle consoleEnd)
        {
            _hostEnd = hostEnd;
            _consoleEnd = consoleEnd;
        }

        public SafeFileHandle ConsoleEnd => _consoleEnd ?? throw new ObjectDisposedException(nameof(PipePair));

        public SafeFileHandle TakeHostEnd()
        {
            return Interlocked.Exchange(ref _hostEnd, null) ?? throw new ObjectDisposedException(nameof(PipePair));
        }

        public void DisposeConsoleEnd()
        {
            Interlocked.Exchange(ref _consoleEnd, null)?.Dispose();
        }

        public void DisposeHostEnd()
        {
            Interlocked.Exchange(ref _hostEnd, null)?.Dispose();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _hostEnd, null)?.Dispose();
            Interlocked.Exchange(ref _consoleEnd, null)?.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ConsoleSize(short columns, short rows)
    {
        public readonly short Columns = columns;
        public readonly short Rows = rows;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlapped
    {
        public UIntPtr Internal;
        public UIntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    private static class NativeMethods
    {
        public const uint PipeAccessInbound = 0x0000_0001;
        public const uint PipeAccessOutbound = 0x0000_0002;
        public const uint FileFlagOverlapped = 0x4000_0000;
        public const uint FileFlagFirstPipeInstance = 0x0008_0000;
        public const uint PipeRejectRemoteClients = 0x0000_0008;
        public const uint GenericRead = 0x8000_0000;
        public const uint GenericWrite = 0x4000_0000;
        public const uint OpenExisting = 3;

        [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateNamedPipe(
            string pipeName,
            uint openMode,
            uint pipeMode,
            uint maximumInstances,
            uint outputBufferSize,
            uint inputBufferSize,
            uint defaultTimeout,
            IntPtr securityAttributes);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true)]
        public static extern SafeWaitHandle CreateEvent(IntPtr eventAttributes, bool manualReset, bool initialState, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConnectNamedPipe(SafeFileHandle namedPipe, ref NativeOverlapped overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetOverlappedResult(
            SafeFileHandle file,
            ref NativeOverlapped overlapped,
            out uint bytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool wait);

        [DllImport("kernel32.dll", EntryPoint = "CreatePseudoConsole", SetLastError = true)]
        public static extern int CreatePseudoConsole(ConsoleSize size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr pseudoConsole);

        [DllImport("kernel32.dll", EntryPoint = "ResizePseudoConsole", SetLastError = true)]
        public static extern int ResizePseudoConsole(IntPtr pseudoConsole, ConsoleSize size);

        [DllImport("kernel32.dll", EntryPoint = "ClosePseudoConsole")]
        public static extern void ClosePseudoConsole(IntPtr pseudoConsole);

        [DllImport("kernel32.dll", EntryPoint = "InitializeProcThreadAttributeList", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InitializeProcThreadAttributeList(IntPtr attributeList, uint attributeCount, IntPtr flags, ref IntPtr size);

        [DllImport("kernel32.dll", EntryPoint = "UpdateProcThreadAttribute", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateProcThreadAttribute(
            IntPtr attributeList,
            uint flags,
            uint attribute,
            IntPtr value,
            IntPtr size,
            IntPtr previousValue,
            IntPtr returnSize);

        [DllImport("kernel32.dll", EntryPoint = "DeleteProcThreadAttributeList")]
        public static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcess(
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfoEx startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    }
}
