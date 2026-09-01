using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Infrastructure;

/// <summary>
/// Audit metadata only. There are intentionally no prompt, response, body, or
/// credential fields in this contract.
/// </summary>
public sealed record AuditEvent(
    DateTimeOffset Timestamp,
    string Operation,
    string? ProviderId = null,
    string? RequestId = null,
    int? StatusCode = null,
    long? DurationMilliseconds = null,
    string? ErrorCode = null);

public interface IAuditSink
{
    void Record(AuditEvent auditEvent);
}

public interface IAuditWriter
{
    void Write(AuditEvent auditEvent);
}

/// <summary>
/// Append-only JSON Lines audit sink. Only the allow-listed fields from
/// <see cref="AuditEvent"/> are persisted, so request bodies and prompts cannot
/// accidentally enter the audit file through an unstructured dictionary.
/// </summary>
public sealed class JsonFileAuditSink : IAuditSink, IAuditWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _filePath;
    private readonly object _sync = new();

    public JsonFileAuditSink(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("An audit file path is required.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public JsonFileAuditSink(IDataDirectoryProvider dataDirectoryProvider, string fileName = "audit.ndjson")
        : this(
            (dataDirectoryProvider ?? throw new ArgumentNullException(nameof(dataDirectoryProvider)))
                .GetFilePath(fileName))
    {
    }

    public string FilePath => _filePath;

    public void Record(AuditEvent auditEvent) => Write(auditEvent);

    public void Write(AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        Validate(auditEvent);

        // Serialize the exact known event type. No caller-supplied payload or
        // dictionary can add prompt/body fields to the persisted line.
        var line = JsonSerializer.Serialize(auditEvent, SerializerOptions);
        lock (_sync)
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var stream = new FileStream(
                _filePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                options: FileOptions.WriteThrough);
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.WriteLine(line);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
    }

    private static void Validate(AuditEvent auditEvent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(auditEvent.Operation);
        if (auditEvent.Operation.Length > 128 ||
            auditEvent.ProviderId is { Length: > 128 } ||
            auditEvent.RequestId is { Length: > 256 } ||
            auditEvent.ErrorCode is { Length: > 128 })
        {
            throw new ArgumentException("Audit metadata is too long.", nameof(auditEvent));
        }

        if (auditEvent.DurationMilliseconds is < 0 ||
            auditEvent.StatusCode is < 100 or > 599)
        {
            throw new ArgumentException("Audit metadata contains an invalid duration or status code.", nameof(auditEvent));
        }
    }
}
