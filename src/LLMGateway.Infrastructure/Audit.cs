using LLMGateway.Core.Diagnostics;
using System.Collections.Frozen;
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

    private static readonly FrozenSet<string> Operations = new[]
    {
        "anthropic.messages", "anthropic.messages.failed", "chat.completions",
        "chat.completions.failed", "chat.completions.cancelled", "chat.completions.adapted",
        "chat.completions.adapted.failed", "chat.completions.antigravity", "chat.completions.antigravity.failed",
        "chat.completions.race", "chat.completions.race.failed", "race.output.failed",
        "race.candidate.cleanup.failed", "usage.record.failed", "usage.record.rejected.failed"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly string _filePath;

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
        // Strings on the public event contract can have upstream/configuration origin.
        // Project known event kinds and error codes and write a request fingerprint.
        // Provider identifiers are configured strings and are not needed in the audit file.
        var safe = new PersistedAuditEvent(
            auditEvent.Timestamp,
            auditEvent.Operation is { Length: <= 64 } operation && Operations.Contains(operation) ? operation : "audit.event",
            SafeLogFields.RequestId(auditEvent.RequestId),
            auditEvent.StatusCode is >= 100 and <= 599 ? auditEvent.StatusCode : null,
            auditEvent.DurationMilliseconds is >= 0 ? auditEvent.DurationMilliseconds : null,
            SafeLogFields.ErrorCode(auditEvent.ErrorCode));
        var line = JsonSerializer.Serialize(safe, SerializerOptions);
        RollingFileLogger.AppendLineToPath(
            _filePath,
            line,
            maxFileBytes: 8 * 1024 * 1024,
            flushToDisk: true);
    }

    private sealed record PersistedAuditEvent(
        DateTimeOffset Timestamp,
        string Operation,
        string? RequestId,
        int? StatusCode,
        long? DurationMilliseconds,
        string? ErrorCode);
}
