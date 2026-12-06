using System.Buffers.Binary;

namespace LLMGateway.Server.Media;

internal static class BailianWaveInput
{
    private const int BytesPerSecond = 32_000;
    private const int MaxDurationSeconds = 300;
    internal const int MaximumBytes = 10 * 1024 * 1024;
    internal const int MaximumBase64Length = ((MaximumBytes + 2) / 3) * 4;

    internal static int ReadDurationMilliseconds(ReadOnlySpan<byte> wave)
    {
        if (wave.Length is < 44 or > MaximumBytes ||
            !wave[..4].SequenceEqual("RIFF"u8) ||
            U32(wave[4..]) != wave.Length - 8 ||
            !wave[8..12].SequenceEqual("WAVE"u8))
            throw new FormatException();

        var position = 12;
        var foundFormat = false;
        var duration = 0;
        while (position < wave.Length)
        {
            var remaining = wave[position..];
            if (remaining.Length < 8) throw new FormatException();
            var size = U32(remaining[4..]);
            if (size > remaining.Length - 8) throw new FormatException();
            var paddedSize = (int)size + ((int)size & 1);
            if (paddedSize > remaining.Length - 8) throw new FormatException();
            if (remaining[..4].SequenceEqual("fmt "u8))
            {
                var format = remaining.Slice(8, (int)size);
                if (foundFormat || format.Length < 16 || U16(format) != 1 || U16(format[2..]) != 1 ||
                    U32(format[4..]) != 16_000 || U32(format[8..]) != BytesPerSecond ||
                    U16(format[12..]) != 2 || U16(format[14..]) != 16)
                    throw new FormatException();
                foundFormat = true;
            }
            else if (remaining[..4].SequenceEqual("data"u8))
            {
                if (!foundFormat || duration != 0 || size == 0 || size > BytesPerSecond * MaxDurationSeconds ||
                    (size & 1) != 0)
                    throw new FormatException();
                duration = (int)((size * 1000L + BytesPerSecond - 1) / BytesPerSecond);
            }
            position += 8 + paddedSize;
        }
        return duration > 0 ? duration : throw new FormatException();
    }

    private static uint U32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32LittleEndian(value);
    private static ushort U16(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16LittleEndian(value);
}
