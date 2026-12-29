using System.Runtime.InteropServices;

namespace LLMGateway.App;

internal static class WindowsVoiceTyping
{
    private const ushort LeftWin = 0x5B, H = 0x48;
    private const uint Extended = 1, KeyUp = 2;

    internal static bool TryInvoke(nint owner) => TryInvoke(owner, GetForegroundWindow,
        key => GetAsyncKeyState(key) < 0, inputs => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()));

    internal static bool TryInvoke(nint owner, Func<nint> foreground, Func<int, bool> down, Func<Input[], uint> send)
    {
        // Win+H is global. Never combine it with a held Shift, Ctrl, Alt, Windows or H key.
        if (owner == 0 || down(0x10) || down(0x11) || down(0x12) || down(LeftWin) || down(0x5C) || down(H)
            || foreground() != owner)
            return false;

        var sent = send([new(LeftWin, Extended), new(H, 0), new(H, KeyUp), new(LeftWin, Extended | KeyUp)]);
        if (sent == 2)
            send([new(H, KeyUp), new(LeftWin, Extended | KeyUp)]);
        else if (sent is 1 or 3)
            send([new(LeftWin, Extended | KeyUp)]);
        return sent == 4;
    }

    // Native INPUT is 40 bytes on both supported architectures (x64 and ARM64).
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct Input(ushort key, uint flags)
    {
        [FieldOffset(0)] public uint Type = 1;
        [FieldOffset(8)] public ushort Key = key;
        [FieldOffset(12)] public uint Flags = flags;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
}
