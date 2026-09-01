using System.Runtime.CompilerServices;
using System.Text;

namespace LLMGateway.Providers;

public sealed record ServerSentEvent(string Data, string? Event = null, string? Id = null)
{
    public bool IsDone => Data.Trim().Equals("[DONE]", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Line-safe SSE reader that handles fragmented UTF-8 and multi-line data.</summary>
public static class ServerSentEvents
{
    public static async IAsyncEnumerable<ServerSentEvent> ReadAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var data = new StringBuilder();
        string? eventName = null;
        string? id = null;

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    if (data[^1] == '\n')
                    {
                        data.Length--;
                    }

                    yield return new ServerSentEvent(data.ToString(), eventName, id);
                }

                data.Clear();
                eventName = null;
                id = null;
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var separator = line.IndexOf(':');
            var field = separator >= 0 ? line[..separator] : line;
            var value = separator >= 0 ? line[(separator + 1)..] : string.Empty;
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            switch (field)
            {
                case "data":
                    data.Append(value).Append('\n');
                    break;
                case "event":
                    eventName = value;
                    break;
                case "id":
                    id = value;
                    break;
            }
        }

        if (data.Length > 0)
        {
            if (data[^1] == '\n')
            {
                data.Length--;
            }

            yield return new ServerSentEvent(data.ToString(), eventName, id);
        }
    }
}
