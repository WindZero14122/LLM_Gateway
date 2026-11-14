using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Server.Acp;

public enum AcpPendingState { WaitingForTool, ResumeReady, Completed, Failed }

public sealed record AcpPendingToolCall(string CallId, string Name, string ArgumentsJson);

public sealed record AcpPendingSnapshot(string PendingId, AcpPendingState State, IReadOnlyList<AcpPendingToolCall> Calls, long ExpiresAtUnixSeconds);

public sealed record AcpToolResult(string Text, bool IsError);

public sealed record AcpToolBridgeRegistration(string PendingId, string CallbackToken, long ExpiresAtUnixSeconds);

public sealed record AcpToolInvocation(string CallId, string ToolName, string ArgumentsJson, Task<AcpToolResult> Completion, string Partition = "");

public sealed class AcpPendingUnavailableException(string message) : Exception(message);

/// <summary>Bounded process-local state for one ACP turn waiting on downstream tool results.</summary>
public sealed class AcpPendingStore(int maxEntries = 256, int maxEntryBytes = 8 * 1024 * 1024, TimeSpan? ttl = null)
{
    private const int MaxToolCallsPerEntry = 128;
    private const int MaxArgumentsBytes = 1024 * 1024;
    private const int MaxResultBytes = 1024 * 1024;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromMinutes(15);

    private sealed class Entry(string pendingId, string partition, string responseId, DateTimeOffset expiresAt,
        byte[]? callbackTokenHash, IReadOnlySet<string> allowedTools, IReadOnlyList<AcpPendingToolCall> initialCalls,
        IAsyncDisposable? resource, Task? completion)
    {
        public string PendingId { get; } = pendingId;
        public string Partition { get; } = partition;
        public string ResponseId { get; } = responseId;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public byte[]? CallbackTokenHash { get; } = callbackTokenHash;
        public IReadOnlySet<string> AllowedTools { get; } = allowedTools;
        public ConcurrentQueue<AcpPendingToolCall> Calls { get; } = new(initialCalls);
        public ConcurrentDictionary<string, Invocation> Invocations { get; } = new(StringComparer.Ordinal);
        public IAsyncDisposable? Resource { get; } = resource;
        public Task? Completion { get; } = completion;
        public int State = (int)AcpPendingState.WaitingForTool;
        public int Bytes = initialCalls.Sum(call => Encoding.UTF8.GetByteCount(call.ArgumentsJson));
    }

    private sealed record Invocation(string PendingId, string Partition, string CallId, string ToolName, string ArgumentsJson,
        TaskCompletionSource<AcpToolResult> Completion, int Bytes);

    public static string PartitionKey(string localApiKeyId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(localApiKeyId)));

    public string Add(string partition, string responseId, IReadOnlyList<AcpPendingToolCall> calls, IAsyncDisposable? resource = null, Task? completion = null)
    {
        if (calls.Count == 0) throw new ArgumentException("At least one tool call is required.", nameof(calls));
        ValidatePartitionAndResponse(partition, responseId);
        return AddCore(partition, responseId, calls, null, new HashSet<string>(StringComparer.Ordinal), resource, completion).PendingId;
    }

    /// <summary>Registers an ACP MCP bridge without exposing the callback token in serialized state.</summary>
    public AcpToolBridgeRegistration RegisterBridge(string partition, string responseId, IReadOnlyCollection<string> toolNames,
        IAsyncDisposable? resource = null, Task? completion = null)
    {
        ValidatePartitionAndResponse(partition, responseId);
        ArgumentNullException.ThrowIfNull(toolNames);
        if (toolNames.Count is 0 or > MaxToolCallsPerEntry) throw new ArgumentException("Between one and 128 tools are required.", nameof(toolNames));
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in toolNames)
            if (!IsValidToolName(name) || !allowed.Add(name)) throw new ArgumentException("ACP tool names must be unique and bounded.", nameof(toolNames));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var entry = AddCore(partition, responseId, Array.Empty<AcpPendingToolCall>(), HashToken(token), allowed, resource, completion);
        return new AcpToolBridgeRegistration(entry.PendingId, token, entry.ExpiresAt.ToUnixTimeSeconds());
    }

    public AcpPendingSnapshot? TryGet(string pendingId, string partition)
    {
        var entry = TryGetEntry(pendingId);
        if (entry is null || entry.Partition != partition) return null;
        return CreateSnapshot(entry);
    }

    public AcpToolInvocation? TryAcceptToolCall(string pendingId, string callbackToken, string toolName, string argumentsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pendingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(callbackToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(argumentsJson);
        var entry = TryAuthenticate(pendingId, callbackToken);
        if (entry is null || !entry.AllowedTools.Contains(toolName)) return null;
        if (Volatile.Read(ref entry.State) != (int)AcpPendingState.WaitingForTool) return null;
        var argumentBytes = Encoding.UTF8.GetByteCount(argumentsJson);
        if (argumentBytes > MaxArgumentsBytes || entry.Invocations.Count >= MaxToolCallsPerEntry) return null;
        var current = Volatile.Read(ref entry.Bytes);
        if (current > maxEntryBytes - argumentBytes || Interlocked.CompareExchange(ref entry.Bytes, current + argumentBytes, current) != current) return null;

        var callId = "acp-call-" + Guid.NewGuid().ToString("N");
        var source = new TaskCompletionSource<AcpToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = new Invocation(entry.PendingId, entry.Partition, callId, toolName, argumentsJson, source, argumentBytes);
        if (!entry.Invocations.TryAdd(callId, invocation))
        {
            Interlocked.Add(ref entry.Bytes, -argumentBytes);
            return null;
        }
        entry.Calls.Enqueue(new AcpPendingToolCall(callId, toolName, argumentsJson));
        return new AcpToolInvocation(callId, toolName, argumentsJson, source.Task, entry.Partition);
    }

    public AcpToolInvocation? TryGetInvocation(string pendingId, string partition, string callId)
    {
        if (string.IsNullOrWhiteSpace(callId)) return null;
        var entry = TryGetEntry(pendingId);
        if (entry is null || entry.Partition != partition || !entry.Invocations.TryGetValue(callId, out var invocation)) return null;
        return new AcpToolInvocation(invocation.CallId, invocation.ToolName, invocation.ArgumentsJson, invocation.Completion.Task, entry.Partition);
    }
    public bool TrySubmitToolResult(string pendingId, string partition, string callId, AcpToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var entry = TryGetEntry(pendingId);
        if (entry is null || entry.Partition != partition || !entry.Invocations.TryGetValue(callId, out var invocation)) return false;
        if (Encoding.UTF8.GetByteCount(result.Text) > MaxResultBytes) return false;
        if (!invocation.Completion.TrySetResult(result)) return false;
        Interlocked.Exchange(ref entry.State, (int)AcpPendingState.ResumeReady);
        return true;
    }

    public bool TryCancelInvocation(string pendingId, string partition, string callId)
    {
        var entry = TryGetEntry(pendingId);
        if (entry is null || entry.Partition != partition || !entry.Invocations.TryRemove(callId, out var invocation)) return false;
        invocation.Completion.TrySetException(new AcpPendingUnavailableException("The ACP tool call was cancelled before receiving a result."));
        Interlocked.Add(ref entry.Bytes, -invocation.Bytes);
        return true;
    }
    public bool TryMarkReady(string pendingId, string partition)
    {
        var entry = TryGetEntry(pendingId);
        if (entry is null || entry.Partition != partition) return false;
        Interlocked.Exchange(ref entry.State, (int)AcpPendingState.ResumeReady);
        return true;
    }

    public IAsyncDisposable? TakeResource(string pendingId, string partition)
    {
        var entry = TryGetEntry(pendingId);
        if (entry is null || entry.Partition != partition || !_entries.TryRemove(pendingId, out var removed)) return null;
        FailInvocations(removed, new AcpPendingUnavailableException("The ACP pending state was released."));
        return removed.Resource;
    }

    public Task? GetCompletion(string pendingId, string partition)
    {
        var entry = TryGetEntry(pendingId);
        return entry is not null && entry.Partition == partition ? entry.Completion : null;
    }

    public void Remove(string pendingId, string partition)
    {
        var entry = TryGetEntry(pendingId);
        if (entry is not null && entry.Partition == partition) RemoveAsync(pendingId, entry);
    }

    public int Count => _entries.Count;
    public long ApproximateBytes => _entries.Values.Sum(entry => (long)Volatile.Read(ref entry.Bytes));

    public async Task ClearAsync()
    {
        foreach (var pair in _entries.ToArray()) if (_entries.TryRemove(pair.Key, out var entry)) await DisposeEntryAsync(entry);
    }

    private Entry AddCore(string partition, string responseId, IReadOnlyList<AcpPendingToolCall> calls, byte[]? tokenHash,
        IReadOnlySet<string> allowedTools, IAsyncDisposable? resource, Task? completion)
    {
        PruneExpired();
        var encoded = JsonSerializer.SerializeToUtf8Bytes(calls);
        if (encoded.Length > maxEntryBytes) throw new AcpApiException(413, "acp_tool_state_too_large", "The pending ACP tool state exceeds its limit.");
        if (_entries.Count >= maxEntries) throw new AcpApiException(429, "acp_tool_state_full", "Too many ACP turns are waiting for tool results.");
        var id = "acp-pending-" + Guid.NewGuid().ToString("N");
        var entry = new Entry(id, partition, responseId, DateTimeOffset.UtcNow.Add(_ttl), tokenHash, allowedTools, calls, resource, completion);
        if (!_entries.TryAdd(id, entry)) throw new InvalidOperationException("ACP pending ID collision.");
        return entry;
    }

    private Entry? TryAuthenticate(string pendingId, string callbackToken)
    {
        var entry = TryGetEntry(pendingId);
        if (entry?.CallbackTokenHash is null) return null;
        var supplied = HashToken(callbackToken);
        try { return CryptographicOperations.FixedTimeEquals(supplied, entry.CallbackTokenHash) ? entry : null; }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    private Entry? TryGetEntry(string pendingId)
    {
        if (!_entries.TryGetValue(pendingId, out var entry)) return null;
        if (entry.ExpiresAt > DateTimeOffset.UtcNow) return entry;
        RemoveAsync(pendingId, entry);
        return null;
    }

    private static AcpPendingSnapshot CreateSnapshot(Entry entry) => new(entry.PendingId,
        (AcpPendingState)Volatile.Read(ref entry.State), entry.Calls.ToArray(), entry.ExpiresAt.ToUnixTimeSeconds());

    private static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static bool IsValidToolName(string? name) => name is { Length: >= 1 and <= 128 } &&
        (char.IsAsciiLetterOrDigit(name[0])) && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    private static void ValidatePartitionAndResponse(string partition, string responseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(responseId);
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _entries) if (pair.Value.ExpiresAt <= now) RemoveAsync(pair.Key, pair.Value);
    }

    private void RemoveAsync(string id, Entry entry)
    {
        if (_entries.TryRemove(id, out var removed)) FailInvocations(removed, new AcpPendingUnavailableException("The ACP pending state expired or was released."));
        _ = DisposeEntryAsync(entry);
    }

    private static void FailInvocations(Entry entry, Exception error)
    {
        foreach (var invocation in entry.Invocations.Values) invocation.Completion.TrySetException(error);
    }

    private static async Task DisposeEntryAsync(Entry entry)
    {
        try { if (entry.Resource is not null) await entry.Resource.DisposeAsync(); } catch (Exception) { }
    }
}
