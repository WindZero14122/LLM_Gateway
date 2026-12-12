using System.Text;
using LLMGateway.Providers;

namespace LLMGateway.Server;

/// <summary>
/// Shared SSE frame formatter and bounded body-log recorder used across proxies,
/// protocol adapters, and race stream forwarders.
/// </summary>
internal static class SseResponseWriter
{
    internal const int MaxLoggedBodyChars = 1_000_000;

    public static async Task WriteEventAsync(
        StreamWriter writer,
        ServerSentEvent item,
        StringBuilder? bodyLog,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(item);

        if (!string.IsNullOrEmpty(item.Event))
        {
            await writer.WriteLineAsync($"event: {item.Event}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(item.Id))
        {
            await writer.WriteLineAsync($"id: {item.Id}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        var remaining = item.Data.AsMemory();
        while (true)
        {
            var newline = remaining.Span.IndexOf('\n');
            await writer.WriteAsync("data: ".AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.WriteLineAsync(newline < 0 ? remaining : remaining[..newline], cancellationToken).ConfigureAwait(false);
            if (newline < 0) break;
            remaining = remaining[(newline + 1)..];
        }

        await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        if (bodyLog is not null)
        {
            AppendEventLog(bodyLog, item);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteDataAsync(
        StreamWriter writer,
        string data,
        StringBuilder? bodyLog,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(data);

        await writer.WriteLineAsync($"data: {data}".AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (bodyLog is not null && bodyLog.Length < MaxLoggedBodyChars)
        {
            AppendBounded(bodyLog, "data: ");
            AppendBounded(bodyLog, data);
            AppendBounded(bodyLog, "\n\n");
        }
    }

    public static string SerializeEvent(ServerSentEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var builder = new StringBuilder(item.Data.Length + 64);
        if (!string.IsNullOrEmpty(item.Event))
        {
            builder.Append("event: ").Append(item.Event).Append('\n');
        }

        if (!string.IsNullOrEmpty(item.Id))
        {
            builder.Append("id: ").Append(item.Id).Append('\n');
        }

        foreach (var line in item.Data.Split('\n'))
        {
            builder.Append("data: ").Append(line).Append('\n');
        }

        return builder.Append('\n').ToString();
    }

    public static void AppendEventLog(StringBuilder bodyLog, ServerSentEvent item)
    {
        ArgumentNullException.ThrowIfNull(bodyLog);
        ArgumentNullException.ThrowIfNull(item);
        if (bodyLog.Length >= MaxLoggedBodyChars)
        {
            return;
        }

        AppendBounded(bodyLog, SerializeEvent(item));
    }

    private static void AppendBounded(StringBuilder bodyLog, string text)
    {
        var remaining = MaxLoggedBodyChars - bodyLog.Length;
        if (remaining <= 0 || text.Length == 0)
        {
            return;
        }

        bodyLog.Append(text, 0, Math.Min(remaining, text.Length));
    }
}
