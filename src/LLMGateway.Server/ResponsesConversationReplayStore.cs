using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

/// <summary>
/// Process-local, bounded Responses conversation history used when an upstream
/// is stateless or a conversation changes upstream. It intentionally stores no
/// provider-encrypted reasoning items; those are opaque and not portable.
/// </summary>
public sealed class ResponsesConversationReplayStore
{
    private const int DefaultMaxEntries = 512;
    private const long DefaultMaxBytes = 32L * 1024 * 1024;
    private const int DefaultMaxEntryBytes = 8 * 1024 * 1024;
    private const int DefaultMaxChainLength = 64;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(2);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _insertionOrder = new();
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly int _maxEntryBytes;
    private readonly int _maxChainLength;
    private readonly TimeSpan _ttl;
    private long _currentBytes;

    public ResponsesConversationReplayStore()
        : this(DefaultMaxEntries, DefaultMaxBytes, DefaultMaxEntryBytes, DefaultMaxChainLength, DefaultTtl, () => DateTimeOffset.UtcNow)
    {
    }

    internal ResponsesConversationReplayStore(
        int maxEntries,
        long maxBytes,
        int maxEntryBytes,
        int maxChainLength,
        TimeSpan ttl,
        Func<DateTimeOffset> utcNow)
    {
        if (maxEntries <= 0 || maxBytes <= 0 || maxEntryBytes <= 0 || maxChainLength <= 0 || ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Replay store bounds must be positive.");
        }

        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
        _maxEntryBytes = maxEntryBytes;
        _maxChainLength = maxChainLength;
        _ttl = ttl;
        UtcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    private Func<DateTimeOffset> UtcNow { get; }

    /// <summary>
    /// Return a request safe for the selected upstream. Chat Completions is
    /// always replayed from the bounded transcript. Responses upstreams may
    /// keep their native state only when the preceding response came from the
    /// same provider-model route; otherwise the prior_response_id is removed
    /// and semantic history is expanded into input.
    /// </summary>
    public string PrepareRequest(
        string rawJson,
        string routeKey,
        bool statelessUpstream,
        string? conversationPartition = null,
        bool preserveNativeCompaction = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);

        var portableJson = ResponsesInputPortability.NormalizeRequest(rawJson, preserveNativeCompaction);
        using var document = ParseRequest(portableJson);
        var root = document.RootElement;
        var previousId = ReadString(root, "previous_response_id");
        if (string.IsNullOrWhiteSpace(previousId))
        {
            return portableJson;
        }

        var history = ReadHistory(previousId, CreatePartitionKey(conversationPartition));
        if (!statelessUpstream && string.Equals(history[^1].RouteKey, routeKey, StringComparison.Ordinal))
        {
            return portableJson;
        }

        var expandedInput = new JsonArray();
        foreach (var entry in history)
        {
            foreach (var item in entry.SemanticItems)
            {
                expandedInput.Add(item?.DeepClone() ?? throw PreviousResponseUnavailable());
            }
        }

        AppendRequestSemanticInput(root, expandedInput);
        _ = ResponsesInputPortability.NormalizeInput(expandedInput, preserveNativeCompaction);
        var request = JsonNode.Parse(portableJson)!.AsObject();
        request.Remove("previous_response_id");
        // Instructions are placed in their chronological position in input;
        // keeping the top-level field would move current instructions ahead
        // of earlier conversation history in the Chat conversion.
        request.Remove("instructions");
        request["input"] = expandedInput;
        return request.ToJsonString();
    }

    /// <summary>
    /// Capture only complete successful Responses payloads. Oversized,
    /// incomplete, malformed, or non-portable turns are deliberately omitted;
    /// a later continuation then receives an explicit unavailable-history error.
    /// </summary>
    public bool TryStoreCompleted(
        string requestJson,
        string responsePayload,
        bool streaming,
        string routeKey,
        string? conversationPartition = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(responsePayload);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);

        try
        {
            using var requestDocument = ParseRequest(requestJson);
            var requestRoot = requestDocument.RootElement;
            var response = ParseCompletedResponse(responsePayload, streaming);
            if (response is null || ReadString(response.Value, "id") is not { Length: > 0 } responseId)
            {
                return false;
            }

            var semanticItems = new JsonArray();
            var isCompactionReset = IsCompactionResetResponse(response.Value);
            if (isCompactionReset)
            {
                AppendResponseSemanticOutput(response.Value, semanticItems);
            }
            else
            {
                AppendRequestSemanticInput(requestRoot, semanticItems);
                AppendResponseSemanticOutput(response.Value, semanticItems);
            }
            var serialized = semanticItems.ToJsonString();
            var entryBytes = Encoding.UTF8.GetByteCount(serialized);
            if (entryBytes <= 0 || entryBytes > _maxEntryBytes)
            {
                return false;
            }

            var partitionKey = CreatePartitionKey(conversationPartition);
            var parentId = isCompactionReset ? null : ReadString(requestRoot, "previous_response_id");
            var parentKey = parentId is null ? null : CreateEntryKey(partitionKey, parentId);
            var responseKey = CreateEntryKey(partitionKey, responseId);
            lock (_gate)
            {
                PruneExpired(UtcNow());
                if (parentKey is not null && !_entries.ContainsKey(parentKey))
                {
                    return false;
                }

                if (_entries.Remove(responseKey, out var previous))
                {
                    _currentBytes -= previous.Bytes;
                    CompactInsertionOrder();
                }

                var entry = new Entry(responseKey, parentKey, routeKey, semanticItems, entryBytes, UtcNow());
                _entries[responseKey] = entry;
                _insertionOrder.Enqueue(responseKey);
                _currentBytes += entryBytes;
                EvictToBounds();
                return _entries.ContainsKey(responseKey);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ProtocolAdapterException or FormatException)
        {
            return false;
        }
    }

    private List<Entry> ReadHistory(string responseId, string partitionKey)
    {
        lock (_gate)
        {
            PruneExpired(UtcNow());
            var reversed = new List<Entry>();
            var currentKey = CreateEntryKey(partitionKey, responseId);
            while (true)
            {
                if (reversed.Count >= _maxChainLength || !_entries.TryGetValue(currentKey, out var entry))
                {
                    throw PreviousResponseUnavailable();
                }

                reversed.Add(entry);
                if (entry.ParentCacheKey is null)
                {
                    break;
                }

                currentKey = entry.ParentCacheKey;
            }

            reversed.Reverse();
            return reversed;
        }
    }

    private static void AppendRequestSemanticInput(JsonElement root, JsonArray target)
    {
        if (root.TryGetProperty("instructions", out var instructions) && instructions.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(instructions.GetString()))
        {
            target.Add(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "system",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = instructions.GetString() } }
            });
        }
        else if (instructions.ValueKind == JsonValueKind.Array)
        {
            foreach (var instruction in instructions.EnumerateArray())
            {
                var type = ReadString(instruction, "type") ?? (instruction.TryGetProperty("role", out _) ? "message" : null);
                if (type is not ("message" or "function_call" or "function_call_output"))
                {
                    throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses instruction item cannot be safely replayed across upstreams.", "instructions");
                }

                target.Add(JsonNode.Parse(instruction.GetRawText()));
            }
        }

        if (!root.TryGetProperty("input", out var input))
        {
            return;
        }

        if (input.ValueKind == JsonValueKind.String)
        {
            target.Add(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = input.GetString() ?? string.Empty } }
            });
            return;
        }

        if (input.ValueKind != JsonValueKind.Array)
        {
            throw new ProtocolAdapterException("unsupported_conversation_replay", "Responses input cannot be safely replayed.", "input");
        }

        foreach (var item in input.EnumerateArray())
        {
            var type = ReadString(item, "type") ?? (item.TryGetProperty("role", out _) ? "message" : null);
            // Trailing control items are request-scoped markers, not conversation
            // content: a compaction trigger asks the backend to summarize, and
            // additional_tools only widens this request's tool set. Neither
            // belongs in replayed history, and failing on them ended every
            // compaction turn before routing.
            if (type is "compaction_trigger" or "additional_tools")
            {
                continue;
            }

            if (CodexCompactionText.IsCompactionItemType(type))
            {
                // Preserve the source item in semantic history. The selected
                // route decides whether it is portable before any early return.
                target.Add(JsonNode.Parse(item.GetRawText()));
                continue;
            }

            if (type is not ("message" or "function_call" or "function_call_output"))
            {
                throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses input item cannot be safely replayed across upstreams.", "input");
            }

            target.Add(JsonNode.Parse(item.GetRawText()));
        }
    }

    private static void AppendResponseSemanticOutput(JsonElement response, JsonArray target)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            throw new ProtocolAdapterException("unsupported_conversation_replay", "The completed Responses payload has no replayable output array.", "output");
        }

        foreach (var item in output.EnumerateArray())
        {
            var type = ReadString(item, "type");
            if (CodexCompactionText.IsCompactionItemType(type))
            {
                // Gateway envelopes become text on the next route preparation;
                // native opaque items remain available to their source route.
                target.Add(JsonNode.Parse(item.GetRawText()));
                continue;
            }

            if (type == "reasoning")
            {
                // Reasoning summaries and encrypted_content are upstream-specific
                // opaque state. Never claim they can be replayed cross-provider.
                continue;
            }

            if (type == "message")
            {
                if (!TryCreatePortableMessage(item, out var message))
                {
                    throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses output message contains content that cannot be safely replayed.", "output");
                }

                target.Add(message);
                continue;
            }

            if (type == "function_call")
            {
                if (ReadString(item, "call_id") is not { Length: > 0 } callId ||
                    ReadString(item, "name") is not { Length: > 0 } name)
                {
                    throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses function call is missing its call id or name.", "output");
                }

                target.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = callId,
                    ["name"] = name,
                    ["arguments"] = ReadString(item, "arguments") ?? "{}"
                });
                continue;
            }

            throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses output item cannot be safely replayed across upstreams.", "output");
        }
    }

    private static bool IsCompactionResetResponse(JsonElement response)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array || output.GetArrayLength() != 1)
        {
            return false;
        }

        var item = output[0];
        return CodexCompactionText.IsCompactionItemType(ReadString(item, "type"));
    }

    private static bool TryCreatePortableMessage(JsonElement item, out JsonObject message)
    {
        message = new JsonObject();
        var role = ReadString(item, "role");
        if (role is not ("assistant" or "user" or "system" or "developer") ||
            !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parts = new JsonArray();
        foreach (var part in content.EnumerateArray())
        {
            var type = ReadString(part, "type");
            if (type == "output_text" && ReadString(part, "text") is { } text)
            {
                parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = text });
            }
            else if (type is "refusal" && ReadString(part, "refusal") is { } refusal)
            {
                parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = refusal });
            }
            else
            {
                return false;
            }
        }

        message = new JsonObject { ["type"] = "message", ["role"] = role, ["content"] = parts };
        return true;
    }

    private static JsonElement? ParseCompletedResponse(string payload, bool streaming)
    {
        if (!streaming)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            return ReadString(root, "object") == "response" && ReadString(root, "status") == "completed"
                ? root.Clone()
                : null;
        }

        JsonElement? completed = null;
        foreach (var line in payload.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = trimmed[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (ReadString(root, "type") == "response.completed" &&
                root.TryGetProperty("response", out var response) && ReadString(response, "status") == "completed")
            {
                completed = response.Clone();
            }
        }

        return completed;
    }

    private static JsonDocument ParseRequest(string json)
    {
        var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new ProtocolAdapterException("invalid_protocol_payload", "The Responses request must be a JSON object.");
        }

        return document;
    }

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var item in _entries.Values.Where(item => now - item.CreatedAt >= _ttl).ToArray())
        {
            _entries.Remove(item.CacheKey);
            _currentBytes -= item.Bytes;
        }

        // Expiry can remove entries without naturally consuming the FIFO queue.
        // Compact it periodically so stale IDs cannot grow without bound.
        if (_insertionOrder.Count > _maxEntries * 2)
        {
            CompactInsertionOrder();
        }
    }

    private void CompactInsertionOrder()
    {
        var retained = _insertionOrder.Where(id => _entries.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
        _insertionOrder.Clear();
        foreach (var id in retained) _insertionOrder.Enqueue(id);
    }

    private void EvictToBounds()
    {
        while (_entries.Count > _maxEntries || _currentBytes > _maxBytes)
        {
            while (_insertionOrder.Count > 0)
            {
                var oldestId = _insertionOrder.Dequeue();
                if (_entries.Remove(oldestId, out var oldest))
                {
                    _currentBytes -= oldest.Bytes;
                    break;
                }
            }
        }
    }

    private static ProtocolAdapterException PreviousResponseUnavailable()
        => new("previous_response_unavailable", "The previous Responses context is missing, expired, or exceeds replay limits. Start a new conversation or retry before its history is evicted.", "previous_response_id");

    private static string CreatePartitionKey(string? partition)
    {
        var bytes = Encoding.UTF8.GetBytes(partition ?? "default");
        try
        {
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string CreateEntryKey(string partitionKey, string responseId)
        => partitionKey + ":" + responseId;

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record Entry(
        string CacheKey,
        string? ParentCacheKey,
        string RouteKey,
        JsonArray SemanticItems,
        int Bytes,
        DateTimeOffset CreatedAt);
}
