using System.Text;
using LLMGateway.Providers;

namespace LLMGateway.Server;

/// <summary>
/// Incrementally buffers raw SSE chunks, splits complete frames on LF or CRLF
/// blank lines, and parses standard SSE fields without duplicating framing logic
/// across stream conversion bridges.
/// </summary>
internal sealed class SseFrameBuffer : IDisposable
{
    private readonly MemoryStream _buffer = new();
    private int _scanned;

    public long Length => _buffer.Length;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        _buffer.Position = _buffer.Length;
        _buffer.Write(bytes);
    }

    public ValueTask AppendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        _buffer.Position = _buffer.Length;
        return _buffer.WriteAsync(bytes, cancellationToken);
    }

    public bool TryTakeFrame(out byte[] frame)
    {
        var buffer = _buffer.GetBuffer();
        var length = (int)_buffer.Length;
        for (var index = _scanned; index < length; index++)
        {
            var delimiterStart = -1;
            if (buffer[index] == (byte)'\n' && index > 0 && buffer[index - 1] == (byte)'\n')
            {
                delimiterStart = index - 1;
            }
            else if (buffer[index] == (byte)'\n' && index >= 3 &&
                     buffer[index - 1] == (byte)'\r' && buffer[index - 2] == (byte)'\n' && buffer[index - 3] == (byte)'\r')
            {
                delimiterStart = index - 3;
            }

            if (delimiterStart < 0)
            {
                continue;
            }

            var remainingStart = index + 1;
            frame = buffer.AsSpan(0, delimiterStart).ToArray();
            var remaining = buffer.AsSpan(remainingStart, length - remainingStart).ToArray();
            _buffer.SetLength(0);
            _buffer.Position = 0;
            _buffer.Write(remaining);
            _scanned = 0;
            return true;
        }

        _scanned = Math.Max(0, length - 1);
        frame = [];
        return false;
    }

    public byte[] DrainRemaining()
    {
        if (_buffer.Length == 0)
        {
            return [];
        }

        var remaining = _buffer.ToArray();
        Reset();
        return remaining;
    }

    public void Reset()
    {
        _buffer.SetLength(0);
        _buffer.Position = 0;
        _scanned = 0;
    }

    public static ServerSentEvent? TryParseEvent(string raw, bool stripAllLeadingSpaces = false, bool includeId = true)
    {
        string? eventName = null;
        string? id = null;
        var data = new StringBuilder();
        using var reader = new StringReader(raw);
        while (reader.ReadLine() is { } line)
        {
            if (line.EndsWith('\r'))
            {
                line = line[..^1];
            }

            if (line.Length == 0 || line[0] == ':')
            {
                continue;
            }

            var separator = line.IndexOf(':');
            var field = separator < 0 ? line : line[..separator];
            var value = separator < 0 ? string.Empty : line[(separator + 1)..];
            value = stripAllLeadingSpaces
                ? value.TrimStart()
                : value.StartsWith(' ') ? value[1..] : value;

            if (field == "data")
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(value);
            }
            else if (field == "event")
            {
                eventName = value;
            }
            else if (includeId && field == "id")
            {
                id = value;
            }
        }

        return data.Length == 0 ? null : new ServerSentEvent(data.ToString(), eventName, includeId ? id : null);
    }

    public void Dispose() => _buffer.Dispose();
}
