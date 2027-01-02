using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LLMGateway.App;

internal sealed class WindowsAudioRecorder : IDisposable
{
    internal const int SampleRate = 16_000;
    internal const short Channels = 1;
    internal const short BitsPerSample = 16;
    internal const int BytesPerSecond = SampleRate * Channels * (BitsPerSample / 8);
    internal const int MaxDurationSeconds = 300;
    internal const int MaxPcmBytes = BytesPerSecond * MaxDurationSeconds;

    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint CallbackEvent = 0x00050000;
    private const uint WhdrDone = 0x00000001;
    private const uint WhdrPrepared = 0x00000002;
    private const int BufferCount = 4;
    private const int BufferBytes = 6_400; // 200ms at 16kHz, 16-bit mono

    private readonly object _sync = new();
    private readonly MemoryStream _pcm = new();
    private readonly AutoResetEvent _dataEvent = new(false);
    private nint _waveInHandle;
    private nint[] _headerPointers = [];
    private GCHandle[] _bufferHandles = [];
    private byte[][] _buffers = [];
    private Task? _captureTask;
    private volatile bool _recording;
    private volatile bool _stopping;
    private bool _disposed;

    public event Action? MaxDurationReached;

    public bool IsRecording => _recording;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_recording)
            throw new InvalidOperationException("录音已在进行中。");

        if (waveInGetNumDevs() == 0)
            throw new InvalidOperationException("未检测到可用的麦克风输入设备。");

        var format = new WaveFormatEx
        {
            FormatTag = 1, // WAVE_FORMAT_PCM
            Channels = Channels,
            SamplesPerSec = SampleRate,
            AvgBytesPerSec = BytesPerSecond,
            BlockAlign = (short)(Channels * (BitsPerSample / 8)),
            BitsPerSample = BitsPerSample,
            Size = 0
        };

        var openResult = waveInOpen(
            out _waveInHandle,
            WaveMapper,
            ref format,
            _dataEvent.SafeWaitHandle.DangerousGetHandle(),
            0,
            CallbackEvent);
        if (openResult != 0 || _waveInHandle == 0)
            throw new InvalidOperationException($"无法打开麦克风设备（错误码 {openResult}）。请检查麦克风权限或设备占用情况。");

        var headerSize = Marshal.SizeOf<WaveHdr>();
        _buffers = new byte[BufferCount][];
        _bufferHandles = new GCHandle[BufferCount];
        _headerPointers = new nint[BufferCount];

        try
        {
            for (var i = 0; i < BufferCount; i++)
            {
                _buffers[i] = new byte[BufferBytes];
                _bufferHandles[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);
                var headerPtr = Marshal.AllocHGlobal(headerSize);
                _headerPointers[i] = headerPtr;

                var header = new WaveHdr
                {
                    Data = _bufferHandles[i].AddrOfPinnedObject(),
                    BufferLength = (uint)BufferBytes,
                    BytesRecorded = 0,
                    User = i,
                    Flags = 0,
                    Loops = 0,
                    Next = 0,
                    Reserved = 0
                };
                Marshal.StructureToPtr(header, headerPtr, false);

                var prepareResult = waveInPrepareHeader(_waveInHandle, headerPtr, (uint)headerSize);
                if (prepareResult != 0)
                    throw new InvalidOperationException($"初始化录音缓冲区失败（错误码 {prepareResult}）。");

                var addResult = waveInAddBuffer(_waveInHandle, headerPtr, (uint)headerSize);
                if (addResult != 0)
                    throw new InvalidOperationException($"提交录音缓冲区失败（错误码 {addResult}）。");
            }

            _stopping = false;
            _recording = true;
            var startResult = waveInStart(_waveInHandle);
            if (startResult != 0)
            {
                _recording = false;
                throw new InvalidOperationException($"启动录音失败（错误码 {startResult}）。");
            }

            _captureTask = Task.Run(CaptureLoop);
        }
        catch
        {
            CleanupDevice();
            throw;
        }
    }

    public byte[] StopAndGetWaveBytes()
    {
        if (!_recording && _waveInHandle == 0)
        {
            lock (_sync)
                return BuildWaveBytes(_pcm.ToArray());
        }

        _stopping = true;
        _recording = false;
        _dataEvent.Set();

        if (_waveInHandle != 0)
        {
            _ = waveInStop(_waveInHandle);
            _ = waveInReset(_waveInHandle);
        }

        _dataEvent.Set();
        try
        {
            _captureTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Best-effort drain on stop.
        }

        DrainCompletedBuffers(requeue: false);
        CleanupDevice();

        lock (_sync)
            return BuildWaveBytes(_pcm.ToArray());
    }

    private void CaptureLoop()
    {
        while (!_stopping)
        {
            _dataEvent.WaitOne(100);
            var hitLimit = DrainCompletedBuffers(requeue: !_stopping);
            if (hitLimit)
            {
                _stopping = true;
                _recording = false;
                MaxDurationReached?.Invoke();
                return;
            }
        }
    }

    private bool DrainCompletedBuffers(bool requeue)
    {
        var headerSize = (uint)Marshal.SizeOf<WaveHdr>();
        var hitLimit = false;
        for (var i = 0; i < _headerPointers.Length; i++)
        {
            var ptr = _headerPointers[i];
            if (ptr == 0)
                continue;

            var header = Marshal.PtrToStructure<WaveHdr>(ptr);
            if ((header.Flags & WhdrDone) == 0)
                continue;

            var recorded = (int)Math.Min(header.BytesRecorded, (uint)_buffers[i].Length);
            if (recorded > 0)
            {
                lock (_sync)
                {
                    var remaining = MaxPcmBytes - (int)_pcm.Length;
                    if (remaining > 0)
                    {
                        var toWrite = Math.Min(recorded, remaining);
                        _pcm.Write(_buffers[i], 0, toWrite);
                    }
                    if (_pcm.Length >= MaxPcmBytes)
                        hitLimit = true;
                }
            }

            if (requeue && !hitLimit && _waveInHandle != 0)
            {
                header.BytesRecorded = 0;
                header.Flags &= ~WhdrDone;
                Marshal.StructureToPtr(header, ptr, false);
                _ = waveInAddBuffer(_waveInHandle, ptr, headerSize);
            }
        }

        return hitLimit;
    }

    private void CleanupDevice()
    {
        var headerSize = (uint)Marshal.SizeOf<WaveHdr>();
        if (_waveInHandle != 0)
        {
            for (var i = 0; i < _headerPointers.Length; i++)
            {
                var ptr = _headerPointers[i];
                if (ptr == 0)
                    continue;
                var header = Marshal.PtrToStructure<WaveHdr>(ptr);
                if ((header.Flags & WhdrPrepared) != 0)
                    _ = waveInUnprepareHeader(_waveInHandle, ptr, headerSize);
            }

            _ = waveInClose(_waveInHandle);
            _waveInHandle = 0;
        }

        for (var i = 0; i < _headerPointers.Length; i++)
        {
            if (_headerPointers[i] != 0)
            {
                Marshal.FreeHGlobal(_headerPointers[i]);
                _headerPointers[i] = 0;
            }
        }

        for (var i = 0; i < _bufferHandles.Length; i++)
        {
            if (_bufferHandles[i].IsAllocated)
                _bufferHandles[i].Free();
        }

        _headerPointers = [];
        _bufferHandles = [];
        _buffers = [];
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stopping = true;
        _recording = false;
        _dataEvent.Set();
        if (_waveInHandle != 0)
        {
            _ = waveInStop(_waveInHandle);
            _ = waveInReset(_waveInHandle);
        }
        try
        {
            _captureTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Ignore shutdown wait errors.
        }
        CleanupDevice();
        _pcm.Dispose();
        _dataEvent.Dispose();
    }

    internal static byte[] BuildWaveBytes(ReadOnlySpan<byte> pcm)
    {
        var dataLength = pcm.Length & ~1; // Ensure 16-bit sample alignment
        var result = new byte[44 + dataLength];
        var span = result.AsSpan();

        "RIFF"u8.CopyTo(span[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)(36 + dataLength));
        "WAVE"u8.CopyTo(span[8..12]);

        "fmt "u8.CopyTo(span[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], (ushort)Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], (uint)SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], (uint)BytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], (ushort)(Channels * (BitsPerSample / 8)));
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], (ushort)BitsPerSample);

        "data"u8.CopyTo(span[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)dataLength);
        if (dataLength > 0)
            pcm[..dataLength].CopyTo(span[44..]);

        return result;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public short Channels;
        public int SamplesPerSec;
        public int AvgBytesPerSec;
        public short BlockAlign;
        public short BitsPerSample;
        public short Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public nint Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public nint User;
        public uint Flags;
        public uint Loops;
        public nint Next;
        public nint Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(
        out nint phwi,
        uint uDeviceID,
        ref WaveFormatEx pwfx,
        nint dwCallback,
        nint dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(nint hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(nint hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(nint hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(nint hwi);
}
