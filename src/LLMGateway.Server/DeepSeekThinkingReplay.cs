using System.Text;
using System.Text.Json;

namespace LLMGateway.Server;

/// <summary>
/// DeepSeek 思考模式（thinking mode）工具循环的 <c>reasoning_content</c> 回传兼容层。
///
/// 官方规则（api-docs.deepseek.com/guides/thinking_mode）：请求带 <c>tools</c> 时，工具循环里的每条
/// assistant 消息都必须把上一轮的 <c>reasoning_content</c> 原样回传；缺字段时上游直接返回
/// 400「The `reasoning_content` in the thinking mode must be passed back to the API.」，
/// 于是多轮工具调用整条链路不可用。多数客户端（DSH 的 pi-ai 适配器、Cursor、JetBrains 等）
/// 在把历史序列化成 OpenAI 兼容消息时会丢掉该字段。
///
/// 网关是唯一的中间层，可以替客户端补齐：上游刚返回的 reasoning_content 按 tool_call id 记在内存里，
/// 后续请求里凡是「带 tool_calls 但缺 reasoning_content」的 assistant 消息就补回真实推理文本；
/// 没有缓存时补空串——实测空串被上游接受（HTTP 200）且不会被拼进上下文，属于安全兜底。
/// 能力未测时的处理同理：只有明确不支持才拒绝，未知一律放行交给上游裁决。
/// </summary>
public sealed class DeepSeekReasoningCache
{
    private const int MaxEntries = 4096;
    private const long DefaultMaxBytes = 32L * 1024 * 1024;
    private const int EstimatedEntryOverheadBytes = 64;
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(2);

    private readonly object _gate = new();
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly Func<DateTimeOffset> _utcNow;
    private long _currentBytes;
    private long _nextSequence;

    public DeepSeekReasoningCache()
        : this(MaxEntries, DefaultMaxBytes, () => DateTimeOffset.UtcNow)
    {
    }

    internal DeepSeekReasoningCache(int maxEntries, long maxBytes, Func<DateTimeOffset> utcNow)
    {
        if (maxEntries <= 0 || maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "DeepSeek reasoning cache bounds must be positive.");
        }

        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    internal long CurrentBytes
    {
        get
        {
            lock (_gate) return _currentBytes;
        }
    }

    /// <summary>记住一次上游回答里「tool_call id → reasoning_content」的对应关系。</summary>
    public void Remember(
        GatewayAuthenticationPartition? caller,
        string? providerId,
        IEnumerable<string>? toolCallIds,
        string? reasoning,
        string? providerCredentialId = null)
    {
        if (caller is null || string.IsNullOrWhiteSpace(providerId) || toolCallIds is null)
        {
            return;
        }

        var text = reasoning ?? string.Empty;
        var expiresAtUtc = _utcNow() + Ttl;
        lock (_gate)
        {
            foreach (var toolCallId in toolCallIds)
            {
                if (string.IsNullOrWhiteSpace(toolCallId))
                {
                    continue;
                }

                var key = Key(caller, providerId, providerCredentialId, toolCallId);
                if (_entries.Remove(key, out var previous))
                {
                    _currentBytes -= previous.Bytes;
                }

                var bytes = EstimateEntryBytes(key, text);
                if (bytes > _maxBytes)
                {
                    continue;
                }

                _entries[key] = new CacheEntry(text, expiresAtUtc, bytes, ++_nextSequence);
                _currentBytes += bytes;
            }

            PruneExpiredAndEnforceBounds(_utcNow());
        }
    }

    /// <summary>取回该 tool_call 对应的推理文本；未缓存或已过期返回 null。</summary>
    public string? TryGetReasoning(GatewayAuthenticationPartition? caller, string? providerId, string? toolCallId, string? providerCredentialId = null)
    {
        if (caller is null || string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(toolCallId))
        {
            return null;
        }

        var key = Key(caller, providerId, providerCredentialId, toolCallId);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return null;
            }

            if (entry.ExpiresAtUtc <= _utcNow())
            {
                Remove(key, entry);
                return null;
            }

            return entry.Reasoning;
        }
    }

    internal int CleanupExpiredEntries()
    {
        lock (_gate)
        {
            return PruneExpiredAndEnforceBounds(_utcNow());
        }
    }

    private int PruneExpiredAndEnforceBounds(DateTimeOffset now)
    {
        var removed = 0;
        foreach (var pair in _entries.Where(pair => pair.Value.ExpiresAtUtc <= now).ToArray())
        {
            Remove(pair.Key, pair.Value);
            removed++;
        }

        if (_entries.Count > _maxEntries || _currentBytes > _maxBytes)
        {
            // Preserve the newest reasoning within both count and estimated managed-string byte budgets.
            foreach (var pair in _entries.OrderBy(static pair => pair.Value.Sequence).ToArray())
            {
                if (_entries.Count <= _maxEntries && _currentBytes <= _maxBytes)
                {
                    break;
                }

                Remove(pair.Key, pair.Value);
                removed++;
            }
        }

        return removed;
    }

    private void Remove(string key, CacheEntry entry)
    {
        if (_entries.Remove(key)) _currentBytes -= entry.Bytes;
    }

    private static long EstimateEntryBytes(string key, string reasoning)
        => checked(((long)key.Length + reasoning.Length) * sizeof(char) + EstimatedEntryOverheadBytes);

    private static string Key(GatewayAuthenticationPartition caller, string providerId, string? providerCredentialId, string toolCallId)
        => Encode(caller.Key) + Encode(providerId) + Encode(providerCredentialId) + Encode(toolCallId);

    private static string Encode(string? value)
        => value is null
            ? "-1:"
            : value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + value;

    private sealed record CacheEntry(string Reasoning, DateTimeOffset ExpiresAtUtc, long Bytes, long Sequence);
}

/// <summary>DeepSeek reasoning_content 回传的判定与请求改写（纯函数，便于单测）。</summary>
public static class DeepSeekThinkingReplay
{
    public const string DefaultHost = "api.deepseek.com";

    /// <summary>是否为需要该兼容规则的 DeepSeek 官方（或等价位）上游。</summary>
    public static bool IsDeepSeekHost(string? baseUrl, IReadOnlyCollection<string>? additionalHosts = null)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (IsMatch(uri.Host, DefaultHost))
        {
            return true;
        }

        if (additionalHosts is null)
        {
            return false;
        }

        foreach (var host in additionalHosts)
        {
            if (IsMatch(uri.Host, host))
            {
                return true;
            }
        }

        return false;

        static bool IsMatch(string host, string candidate)
            => !string.IsNullOrWhiteSpace(candidate)
               && (string.Equals(host, candidate, StringComparison.OrdinalIgnoreCase)
                   || host.EndsWith("." + candidate, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>请求体是否需要补齐 reasoning_content（存在带 tool_calls 但缺字符串 reasoning_content 的 assistant 消息）。</summary>
    public static bool NeedsReplay(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return NeedsReplayRequestRoot(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool NeedsReplayRequestRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("messages", out var messages) ||
            messages.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var message in messages.EnumerateArray())
        {
            if (NeedsReplay(message)) return true;
        }

        return false;
    }

    /// <summary>
    /// 原样保留其余字段，只补齐 assistant 消息的 reasoning_content（缓存命中用真实推理，
    /// 否则空串），并丢弃空的 reasoning_details（该形状同样会被上游 400 拒绝）。
    /// </summary>
    public static string Apply(string rawJson, Func<string, string?>? reasoningLookup = null)
    {
        using var document = JsonDocument.Parse(rawJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return rawJson;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (property.NameEquals("messages") && property.Value.ValueKind == JsonValueKind.Array)
                {
                    WriteMessages(writer, property.Value, reasoningLookup);
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static void WriteMessages(Utf8JsonWriter writer, JsonElement messages, Func<string, string?>? reasoningLookup)
    {
        writer.WriteStartArray();
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object)
            {
                message.WriteTo(writer);
                continue;
            }

            WriteMessage(writer, message, reasoningLookup);
        }

        writer.WriteEndArray();
    }

    private static void WriteMessage(Utf8JsonWriter writer, JsonElement message, Func<string, string?>? reasoningLookup)
    {
        var isAssistant = message.TryGetProperty("role", out var role) &&
                          role.ValueKind == JsonValueKind.String &&
                          string.Equals(role.GetString(), "assistant", StringComparison.OrdinalIgnoreCase);
        if (!isAssistant)
        {
            message.WriteTo(writer);
            return;
        }

        var hasReasoning = message.TryGetProperty("reasoning_content", out var reasoning) &&
                           reasoning.ValueKind == JsonValueKind.String;
        var needsReplay = !hasReasoning && HasToolCalls(message);

        writer.WriteStartObject();
        foreach (var property in message.EnumerateObject())
        {
            if (needsReplay && property.NameEquals("reasoning_content"))
            {
                // 非字符串（null/数字）同样会被上游拒绝，统一按缺失处理。
                continue;
            }

            if (needsReplay &&
                property.NameEquals("reasoning_details") &&
                property.Value.ValueKind == JsonValueKind.Array &&
                property.Value.GetArrayLength() == 0)
            {
                // 仅在当前 assistant 需要 replay 时移除残留空数组，普通消息保持原始形状。
                continue;
            }

            writer.WritePropertyName(property.Name);
            property.Value.WriteTo(writer);
        }

        if (needsReplay)
        {
            writer.WriteString("reasoning_content", ResolveReasoning(message, reasoningLookup));
        }

        writer.WriteEndObject();
    }

    private static string ResolveReasoning(JsonElement message, Func<string, string?>? reasoningLookup)
    {
        if (reasoningLookup is not null &&
            message.TryGetProperty("tool_calls", out var toolCalls) &&
            toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var toolCall in toolCalls.EnumerateArray())
            {
                if (toolCall.ValueKind != JsonValueKind.Object ||
                    !toolCall.TryGetProperty("id", out var id) ||
                    id.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var toolCallId = id.GetString();
                if (string.IsNullOrWhiteSpace(toolCallId))
                {
                    continue;
                }

                if (reasoningLookup(toolCallId) is { } cached)
                {
                    return cached;
                }
            }
        }

        return string.Empty;
    }

    private static bool NeedsReplay(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("role", out var role) ||
            role.ValueKind != JsonValueKind.String ||
            !string.Equals(role.GetString(), "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!HasToolCalls(message))
        {
            return false;
        }

        return !message.TryGetProperty("reasoning_content", out var reasoning) ||
               reasoning.ValueKind != JsonValueKind.String;
    }

    private static bool HasToolCalls(JsonElement message)
        => message.TryGetProperty("tool_calls", out var toolCalls) &&
           toolCalls.ValueKind == JsonValueKind.Array &&
           toolCalls.GetArrayLength() > 0;
}

/// <summary>从上游响应（流式 chunk / 非流式 body）里提取 reasoning_content 与 tool_call id。</summary>
public static class DeepSeekReasoningReader
{
    /// <summary>流式：累积 delta.reasoning_content 增量，并收集本回答出现的 tool_call id。</summary>
    public static void ReadChunk(string? dataJson, StringBuilder reasoning, List<string> toolCallIds)
    {
        if (string.IsNullOrWhiteSpace(dataJson) || dataJson == "[DONE]")
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(dataJson);
            foreach (var choice in EnumerateChoices(document.RootElement))
            {
                if (choice.TryGetProperty("delta", out var delta))
                {
                    ReadContent(delta, reasoning, toolCallIds);
                }
                else if (choice.TryGetProperty("message", out var message))
                {
                    ReadContent(message, reasoning, toolCallIds);
                }
            }
        }
        catch (JsonException)
        {
            // 非 JSON 的 keep-alive/注释帧直接跳过。
        }
    }

    /// <summary>非流式：读取 choices[0].message 的 reasoning_content 与 tool_call id。</summary>
    public static void ReadMessage(string? bodyJson, StringBuilder reasoning, List<string> toolCallIds)
    {
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(bodyJson);
            foreach (var choice in EnumerateChoices(document.RootElement))
            {
                if (choice.TryGetProperty("message", out var message))
                {
                    ReadContent(message, reasoning, toolCallIds);
                }
            }
        }
        catch (JsonException)
        {
            // 上游返回非 JSON（错误页等）时忽略。
        }
    }

    private static IEnumerable<JsonElement> EnumerateChoices(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array)
        {
            foreach (var choice in choices.EnumerateArray())
            {
                yield return choice;
            }
        }
    }

    private static void ReadContent(JsonElement container, StringBuilder reasoning, List<string> toolCallIds)
    {
        if (container.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (container.TryGetProperty("reasoning_content", out var reasoningContent) &&
            reasoningContent.ValueKind == JsonValueKind.String)
        {
            reasoning.Append(reasoningContent.GetString());
        }

        if (container.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var toolCall in toolCalls.EnumerateArray())
            {
                if (toolCall.ValueKind == JsonValueKind.Object &&
                    toolCall.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(id.GetString()) &&
                    !toolCallIds.Contains(id.GetString()!))
                {
                    toolCallIds.Add(id.GetString()!);
                }
            }
        }
    }
}
