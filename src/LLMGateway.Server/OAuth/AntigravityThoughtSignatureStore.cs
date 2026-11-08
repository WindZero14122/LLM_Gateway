using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Keeps Gemini 3 function-call thought signatures for clients that cannot
/// round-trip provider-specific fields. Entries are scoped to the provider,
/// upstream model, and OAuth account and are evicted after a bounded lifetime.
/// </summary>
public sealed class AntigravityThoughtSignatureStore
{
    private const int MaxEntries = 4096;
    private const long MaxEstimatedBytes = 32 * 1024 * 1024; // 32 MiB
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<PendingEntry> _pendingEntries = new();
    private long _estimatedBytes;

    public string Apply(
        string providerId,
        string upstreamModelId,
        string? accountScopeKey,
        string chatJson)
    {
        try
        {
            if (JsonNode.Parse(chatJson) is not JsonObject root ||
                root["messages"] is not JsonArray messages ||
                messages.Count == 0)
            {
                return chatJson;
            }

            var changed = false;
            foreach (var message in messages.OfType<JsonObject>())
            {
                if (message["tool_calls"] is not JsonArray toolCalls) continue;
                foreach (var call in toolCalls.OfType<JsonObject>())
                {
                    if (ReadString(call, "id") is not { Length: > 0 } callId ||
                        !TryGet(providerId, upstreamModelId, accountScopeKey, callId, out var signature) ||
                        HasThoughtSignature(call))
                    {
                        continue;
                    }

                    var extraContent = call["extra_content"] as JsonObject ?? new JsonObject();
                    var google = extraContent["google"] as JsonObject ?? new JsonObject();
                    google["thought_signature"] = signature;
                    extraContent["google"] = google;
                    call["extra_content"] = extraContent;
                    changed = true;
                }
            }

            return changed ? root.ToJsonString(JsonOptions) : chatJson;
        }
        catch (JsonException)
        {
            return chatJson;
        }
    }

    public void Remember(
        string providerId,
        string upstreamModelId,
        string? accountScopeKey,
        string chatJson)
    {
        try
        {
            if (JsonNode.Parse(chatJson) is not JsonObject root) return;
            RememberChoices(root, providerId, upstreamModelId, accountScopeKey);
        }
        catch (JsonException)
        {
            // Signature capture must never turn a valid provider response into
            // a gateway failure.
        }
    }

    private void RememberChoices(
        JsonObject root,
        string providerId,
        string upstreamModelId,
        string? accountScopeKey)
    {
        if (root["choices"] is not JsonArray choices) return;
        foreach (var choice in choices.OfType<JsonObject>())
        {
            RememberToolCalls(choice["message"] as JsonObject, providerId, upstreamModelId, accountScopeKey);
            RememberToolCalls(choice["delta"] as JsonObject, providerId, upstreamModelId, accountScopeKey);
        }
    }

    private void RememberToolCalls(
        JsonObject? container,
        string providerId,
        string upstreamModelId,
        string? accountScopeKey)
    {
        if (container?["tool_calls"] is not JsonArray toolCalls) return;
        foreach (var call in toolCalls.OfType<JsonObject>())
        {
            if (ReadString(call, "id") is not { Length: > 0 } callId ||
                ReadThoughtSignature(call) is not { Length: > 0 } signature)
            {
                continue;
            }

            Set(providerId, upstreamModelId, accountScopeKey, callId, signature);
        }
    }

    public void CleanupExpiredEntries()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            while (_pendingEntries.TryPeek(out var pending) && pending.ExpiresAt <= now)
            {
                _pendingEntries.Dequeue();
                if (_entries.TryGetValue(pending.Key, out var current) && current.ExpiresAt <= now)
                {
                    _entries.Remove(pending.Key);
                    _estimatedBytes = Math.Max(0, _estimatedBytes - current.EstimatedBytes);
                }
            }
        }
    }

    private void Set(
        string providerId,
        string upstreamModelId,
        string? accountScopeKey,
        string callId,
        string signature)
    {
        var now = DateTimeOffset.UtcNow;
        var key = CreateKey(providerId, upstreamModelId, accountScopeKey, callId);
        var entryBytes = EstimateBytes(key, signature);
        lock (_sync)
        {
            while (_pendingEntries.TryPeek(out var pending) && pending.ExpiresAt <= now)
            {
                _pendingEntries.Dequeue();
                if (_entries.TryGetValue(pending.Key, out var current) && current.ExpiresAt <= now)
                {
                    _entries.Remove(pending.Key);
                    _estimatedBytes = Math.Max(0, _estimatedBytes - current.EstimatedBytes);
                }
            }

            if (_entries.TryGetValue(key, out var existing))
            {
                _estimatedBytes = Math.Max(0, _estimatedBytes - existing.EstimatedBytes + entryBytes);
                _entries[key] = new Entry(signature, now + EntryLifetime, entryBytes);
                return;
            }

            _entries[key] = new Entry(signature, now + EntryLifetime, entryBytes);
            _estimatedBytes += entryBytes;
            _pendingEntries.Enqueue(new PendingEntry(key, now + EntryLifetime));
            while ((_entries.Count > MaxEntries || _estimatedBytes > MaxEstimatedBytes) && _pendingEntries.TryDequeue(out var oldest))
            {
                if (_entries.Remove(oldest.Key, out var evicted))
                {
                    _estimatedBytes = Math.Max(0, _estimatedBytes - evicted.EstimatedBytes);
                }
            }
        }
    }

    private bool TryGet(
        string providerId,
        string upstreamModelId,
        string? accountScopeKey,
        string callId,
        out string signature)
    {
        var key = CreateKey(providerId, upstreamModelId, accountScopeKey, callId);
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                if (entry.ExpiresAt > now)
                {
                    signature = entry.Signature;
                    return true;
                }

                _entries.Remove(key);
                _estimatedBytes = Math.Max(0, _estimatedBytes - entry.EstimatedBytes);
            }
        }

        signature = string.Empty;
        return false;
    }

    private static long EstimateBytes(string key, string signature)
        => (key.Length * 2L) + (signature.Length * 2L) + 64L;
    private static string CreateKey(
        string providerId,
        string upstreamModelId,
        string? accountScopeKey,
        string callId)
        => string.Join('\u001f', providerId, upstreamModelId, accountScopeKey ?? string.Empty, callId);

    private static bool HasThoughtSignature(JsonObject call)
        => ReadThoughtSignature(call) is { Length: > 0 };

    private static string? ReadThoughtSignature(JsonObject call)
    {
        if (call["extra_content"] is not JsonObject extraContent ||
            extraContent["google"] is not JsonObject google)
        {
            return null;
        }

        return ReadString(google, "thought_signature");
    }

    private static string? ReadString(JsonObject value, string name)
        => value[name] is JsonValue node && node.TryGetValue<string>(out var text) ? text : null;

    private sealed record Entry(string Signature, DateTimeOffset ExpiresAt, long EstimatedBytes);

    private sealed record PendingEntry(string Key, DateTimeOffset ExpiresAt);
}
