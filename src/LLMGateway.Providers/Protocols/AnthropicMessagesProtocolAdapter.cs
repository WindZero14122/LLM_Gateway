using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Usage;

namespace LLMGateway.Providers.Protocols;

public static class AnthropicMessagesProtocolAdapter
{
    public const int DefaultMaxTokens = 4096;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string ChatCompletionsToAnthropicMessages(string rawJson, string upstreamModelId, int defaultMaxTokens = DefaultMaxTokens, bool enablePromptCaching = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModelId);
        if (defaultMaxTokens <= 0) throw new ArgumentOutOfRangeException(nameof(defaultMaxTokens));
        using var doc = ParseObject(rawJson, "The Chat Completions request must be a JSON object.");
        var root = doc.RootElement;
        ValidateProperties(root, "Chat Completions request", "model", "messages", "max_completion_tokens", "max_tokens", "temperature", "top_p", "stop", "stream", "metadata", "user", "tools", "tool_choice", "parallel_tool_calls", "response_format", "prompt_cache_key", "cache_control");
        // OpenAI's key is only a routing/accounting hint. It has no Anthropic wire
        // equivalent; validate it without treating it as a cache enable switch.
        if (root.TryGetProperty("prompt_cache_key", out var cacheKey) && cacheKey.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw Invalid("prompt_cache_key must be a string or null.", "prompt_cache_key");
        var messages = RequiredArray(root, "messages");
        var system = new List<JsonNode?>();
        var converted = new JsonArray();
        var pendingToolResults = new JsonArray();
        var hasConversationMessage = false;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object) throw Invalid("Each message must be an object.", "messages");
            ValidateProperties(message, "Chat message", "role", "content", "tool_calls", "tool_call_id");
            var role = RequiredString(message, "role");
            if (role is "system" or "developer")
            {
                if (hasConversationMessage) throw Unsupported("system and developer messages must precede conversation messages.", "messages.role");
                var text = TextContent(message, "messages.content");
                if (!string.IsNullOrEmpty(text)) system.Add(JsonValue.Create(text));
                continue;
            }
            if (role == "tool")
            {
                hasConversationMessage = true;
                var callId = RequiredString(message, "tool_call_id");
                pendingToolResults.Add(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = callId, ["content"] = ConvertChatContent(message, allowImages: true) });
                continue;
            }
            if (role is not ("user" or "assistant")) throw Unsupported($"The message role '{role}' has no Anthropic Messages mapping.", "messages.role");

            hasConversationMessage = true;
            var content = new JsonArray();
            if (pendingToolResults.Count > 0)
            {
                if (role == "user")
                {
                    foreach (var result in pendingToolResults) content.Add(result?.DeepClone());
                }
                else converted.Add(new JsonObject { ["role"] = "user", ["content"] = pendingToolResults.DeepClone() });
                pendingToolResults.Clear();
            }
            if (message.TryGetProperty("content", out var body) && body.ValueKind != JsonValueKind.Null)
                AddChatContentBlocks(body, content);
            if (message.TryGetProperty("tool_calls", out var calls))
            {
                if (role != "assistant" || calls.ValueKind != JsonValueKind.Array) throw Invalid("tool_calls must be an array on an assistant message.", "messages.tool_calls");
                foreach (var call in calls.EnumerateArray()) content.Add(ConvertToolCall(call));
            }
            if (message.TryGetProperty("reasoning_content", out var reasoning) && reasoning.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(reasoning.GetString()))
                throw Unsupported("Chat reasoning_content cannot be sent as Anthropic thinking without a valid provider signature.", "messages.reasoning_content");
            if (content.Count > 0) converted.Add(new JsonObject { ["role"] = role, ["content"] = content });
        }
        if (pendingToolResults.Count > 0)
            converted.Add(new JsonObject { ["role"] = "user", ["content"] = pendingToolResults.DeepClone() });

        var maxTokens = root.TryGetProperty("max_completion_tokens", out var maxCompletion) ? Clone(maxCompletion)
            : root.TryGetProperty("max_tokens", out var max) ? Clone(max) : JsonValue.Create(defaultMaxTokens);
        if (maxTokens is not JsonValue maxValue || !maxValue.TryGetValue<int>(out var tokenCount) || tokenCount <= 0)
            throw Invalid("max_tokens must be a positive integer.", root.TryGetProperty("max_completion_tokens", out _) ? "max_completion_tokens" : "max_tokens");

        if (root.TryGetProperty("response_format", out var format) && format.ValueKind != JsonValueKind.Null &&
            !(format.ValueKind == JsonValueKind.Object && ReadString(format, "type") == "text" && format.EnumerateObject().Count() == 1))
            throw Unsupported("Anthropic Messages has no equivalent for response_format; structured output cannot be preserved.", "response_format");
        var output = new JsonObject { ["model"] = upstreamModelId, ["max_tokens"] = tokenCount, ["messages"] = converted };
        if (root.TryGetProperty("cache_control", out var cacheControl))
        {
            ValidateProperties(cacheControl, "Prompt cache control", "type", "ttl");
            if (ReadString(cacheControl, "type") != "ephemeral" ||
                (cacheControl.TryGetProperty("ttl", out var ttl) && (ttl.ValueKind != JsonValueKind.String || ttl.GetString() is not ("5m" or "1h"))))
                throw Invalid("cache_control must specify ephemeral with an optional 5m or 1h ttl.", "cache_control");
            output["cache_control"] = Clone(cacheControl);
        }
        else if (enablePromptCaching)
            output["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        if (system.Count == 1) output["system"] = system[0]?.DeepClone();
        else if (system.Count > 1)
            output["system"] = new JsonArray(system.Select(static text => (JsonNode?)new JsonObject
            {
                ["type"] = "text",
                ["text"] = text?.GetValue<string>() ?? string.Empty
            }).ToArray());
        CopyOptional(root, output, "temperature", "top_p");
        if (root.TryGetProperty("stop", out var stop))
            output["stop_sequences"] = stop.ValueKind == JsonValueKind.String
                ? new JsonArray(JsonValue.Create(stop.GetString()))
                : Clone(stop);
        if (root.TryGetProperty("stream", out var stream)) output["stream"] = Clone(stream);
        if (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            ValidateProperties(metadata, "Chat metadata", "user_id");
            if (metadata.TryGetProperty("user_id", out var userId)) output["metadata"] = new JsonObject { ["user_id"] = Clone(userId) };
        }
        else if (root.TryGetProperty("user", out var user)) output["metadata"] = new JsonObject { ["user_id"] = Clone(user) };
        if (root.TryGetProperty("tools", out var tools)) output["tools"] = ConvertTools(tools);
        if (root.TryGetProperty("tool_choice", out var choice)) output["tool_choice"] = ConvertToolChoice(choice);
        if (root.TryGetProperty("parallel_tool_calls", out var parallelToolCalls) && parallelToolCalls.ValueKind == JsonValueKind.False)
        {
            if (output["tool_choice"] is JsonObject anthropicChoice) anthropicChoice["disable_parallel_tool_use"] = true;
            else output["tool_choice"] = new JsonObject { ["type"] = "auto", ["disable_parallel_tool_use"] = true };
        }
        return output.ToJsonString(JsonOptions);
    }

    public static string AnthropicMessagesToChatCompletions(string rawJson, string downstreamModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downstreamModelId);
        using var doc = ParseObject(rawJson, "The Anthropic Messages response must be a JSON object.");
        var root = doc.RootElement;
        if (root.TryGetProperty("messages", out var requestMessages))
            return AnthropicRequestToChatCompletions(root, requestMessages, downstreamModelId);
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new JsonArray();
        if (root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                var type = ReadString(block, "type");
                switch (type)
                {
                    case "text": content.Append(ReadString(block, "text")); break;
                    case "thinking":
                        if (!string.IsNullOrWhiteSpace(ReadString(block, "signature")))
                            throw Unsupported("Anthropic thinking signatures cannot be preserved in a Chat Completions response.", "content.signature");
                        reasoning.Append(ReadString(block, "thinking"));
                        break;
                    case "tool_use":
                        calls.Add(new JsonObject { ["id"] = RequiredString(block, "id"), ["type"] = "function", ["function"] = new JsonObject { ["name"] = RequiredString(block, "name"), ["arguments"] = block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}" } });
                        break;
                    case "tool_result": throw Unsupported("tool_result is request history and cannot appear in an assistant response.", "content");
                    case "image":
                        throw Unsupported("An Anthropic image output block cannot be represented in a Chat completion response.", "content");
                    default: throw Unsupported($"The Anthropic content block '{type ?? "unknown"}' cannot be represented safely.", "content");
                }
            }
        }
        var message = new JsonObject { ["role"] = "assistant" };
        if (content.Length > 0) message["content"] = content.ToString();
        else message["content"] = null;
        if (reasoning.Length > 0) message["reasoning_content"] = reasoning.ToString();
        if (calls.Count > 0) message["tool_calls"] = calls;
        var choice = new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = MapStopReason(ReadString(root, "stop_reason")) };
        var output = new JsonObject
        {
            ["id"] = ReadString(root, "id") ?? "msg-adapted-" + Guid.NewGuid().ToString("N"),
            ["object"] = "chat.completion", ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = downstreamModelId, ["choices"] = new JsonArray(choice)
        };
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object) output["usage"] = ToOpenAiUsage(ParseAnthropicUsage(usage));
        return output.ToJsonString(JsonOptions);
    }

    private static string AnthropicRequestToChatCompletions(JsonElement root, JsonElement messages, string model)
    {
        ValidateProperties(root, "Anthropic Messages request", "model", "max_tokens", "messages", "system", "temperature", "top_p", "stop_sequences", "stream", "metadata", "tools", "tool_choice", "thinking", "top_k");
        if (messages.ValueKind != JsonValueKind.Array) throw Invalid("messages must be an array.", "messages");
        var chatMessages = new JsonArray();
        if (root.TryGetProperty("system", out var system) && system.ValueKind != JsonValueKind.Null)
        {
            var systemText = system.ValueKind == JsonValueKind.String ? system.GetString() : AnthropicSystemToText(system);
            if (!string.IsNullOrEmpty(systemText)) chatMessages.Add(new JsonObject { ["role"] = "system", ["content"] = systemText });
        }
        foreach (var message in messages.EnumerateArray())
        {
            var role = RequiredString(message, "role");
            if (role is not ("user" or "assistant")) throw Unsupported("Anthropic message roles must be user or assistant.", "messages.role");
            if (!message.TryGetProperty("content", out var blocks)) throw Invalid("message content is required.", "messages.content");
            if (blocks.ValueKind == JsonValueKind.String)
            {
                chatMessages.Add(new JsonObject { ["role"] = role, ["content"] = blocks.GetString() });
                continue;
            }
            if (blocks.ValueKind != JsonValueKind.Array) throw Invalid("message content must be a string or array.", "messages.content");
            var parts = new JsonArray(); var calls = new JsonArray(); var reasoning = new StringBuilder();
            foreach (var block in blocks.EnumerateArray())
            {
                switch (ReadString(block, "type"))
                {
                    case "text": ValidateProperties(block, "Anthropic text block", "type", "text"); parts.Add(new JsonObject { ["type"] = "text", ["text"] = ReadString(block, "text") ?? string.Empty }); break;
                    case "image": ValidateProperties(block, "Anthropic image block", "type", "source"); parts.Add(AnthropicImageToChat(block)); break;
                    case "thinking":
                        ValidateProperties(block, "Anthropic thinking block", "type", "thinking", "signature");
                        if (role != "assistant") throw Unsupported("Thinking blocks are only supported on assistant history messages.", "messages.content");
                        if (!string.IsNullOrWhiteSpace(ReadString(block, "signature")))
                            throw Unsupported("Anthropic thinking signatures cannot be preserved in Chat Completions history.", "messages.content.signature");
                        reasoning.Append(ReadString(block, "thinking"));
                        break;
                    case "tool_use":
                        ValidateProperties(block, "Anthropic tool_use block", "type", "id", "name", "input");
                        if (role != "assistant") throw Unsupported("tool_use blocks are only supported on assistant messages.", "messages.content");
                        calls.Add(new JsonObject { ["id"] = RequiredString(block, "id"), ["type"] = "function", ["function"] = new JsonObject { ["name"] = RequiredString(block, "name"), ["arguments"] = block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}" } });
                        break;
                    case "tool_result":
                        ValidateProperties(block, "Anthropic tool_result block", "type", "tool_use_id", "content", "is_error");
                        if (role != "user") throw Unsupported("tool_result blocks are only supported on user messages.", "messages.content");
                        if (block.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
                            throw Unsupported("Chat tool messages cannot preserve Anthropic tool_result is_error.", "messages.content.is_error");
                        if (parts.Count > 0)
                        {
                            chatMessages.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
                            parts = [];
                        }
                        chatMessages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = RequiredString(block, "tool_use_id"), ["content"] = AnthropicToolResultContent(block.TryGetProperty("content", out var resultContent) ? resultContent : default) });
                        break;
                    default: throw Unsupported("This Anthropic content block has no Chat Completions equivalent.", "messages.content");
                }
            }
            var converted = new JsonObject { ["role"] = role, ["content"] = parts.Count == 0 ? null : parts };
            if (calls.Count > 0) converted["tool_calls"] = calls;
            if (reasoning.Length > 0) converted["reasoning_content"] = reasoning.ToString();
            if (parts.Count > 0 || calls.Count > 0 || reasoning.Length > 0) chatMessages.Add(converted);
        }
        var output = new JsonObject { ["model"] = model, ["messages"] = chatMessages };
        CopyOptional(root, output, "max_tokens", "temperature", "top_p", "stream");
        if (root.TryGetProperty("stop_sequences", out var stop)) output["stop"] = Clone(stop);
        if (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            ValidateProperties(metadata, "Anthropic metadata", "user_id");
            if (metadata.TryGetProperty("user_id", out var userId)) output["user"] = Clone(userId);
        }
        if (root.TryGetProperty("tools", out var tools)) output["tools"] = AnthropicToolsToChat(tools);
        if (root.TryGetProperty("tool_choice", out var choice)) output["tool_choice"] = AnthropicToolChoiceToChat(choice);
        if (choice.ValueKind == JsonValueKind.Object && choice.TryGetProperty("disable_parallel_tool_use", out var disableParallel) && disableParallel.ValueKind == JsonValueKind.True)
            output["parallel_tool_calls"] = false;
        if (root.TryGetProperty("thinking", out var thinking) && thinking.ValueKind != JsonValueKind.Null) throw Unsupported("Anthropic thinking configuration has no safe Chat Completions equivalent.", "thinking");
        if (root.TryGetProperty("top_k", out var topK) && topK.ValueKind != JsonValueKind.Null) throw Unsupported("Anthropic top_k has no Chat Completions equivalent.", "top_k");
        return output.ToJsonString(JsonOptions);
    }

    private static JsonObject AnthropicImageToChat(JsonElement block)
    {
        if (!block.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object) throw Invalid("Image source is required.", "messages.content.source");
        var type = ReadString(source, "type");
        var url = type switch
        {
            "url" => ReadString(source, "url"),
            "base64" => $"data:{RequiredString(source, "media_type")};base64,{RequiredString(source, "data")}",
            _ => throw Unsupported("Unsupported Anthropic image source type.", "messages.content.source.type")
        };
        if (string.IsNullOrWhiteSpace(url)) throw Invalid("Image URL is required.", "messages.content.source.url");
        return new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url } };
    }

    private static string AnthropicSystemToText(JsonElement system)
    {
        if (system.ValueKind != JsonValueKind.Array) throw Invalid("system must be a string or array of text blocks.", "system");
        var result = new StringBuilder();
        foreach (var block in system.EnumerateArray())
        {
            ValidateProperties(block, "Anthropic system text block", "type", "text");
            if (ReadString(block, "type") != "text") throw Unsupported("Only text blocks are supported in system.", "system");
            result.Append(ReadString(block, "text"));
        }
        return result.ToString();
    }

    private static JsonNode AnthropicToolResultContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return JsonValue.Create(content.GetString())!;
        if (content.ValueKind != JsonValueKind.Array) return JsonValue.Create(string.Empty)!;
        var result = new JsonArray();
        foreach (var block in content.EnumerateArray())
        {
            if (ReadString(block, "type") == "text") result.Add(new JsonObject { ["type"] = "text", ["text"] = ReadString(block, "text") ?? string.Empty });
            else if (ReadString(block, "type") == "image") result.Add(AnthropicImageToChat(block));
            else throw Unsupported("This tool_result block has no Chat Completions equivalent.", "messages.content");
        }
        return result;
    }

    private static JsonArray AnthropicToolsToChat(JsonElement tools)
    {
        if (tools.ValueKind != JsonValueKind.Array) throw Invalid("tools must be an array.", "tools");
        var result = new JsonArray();
        foreach (var tool in tools.EnumerateArray())
        {
            var function = new JsonObject { ["name"] = RequiredString(tool, "name"), ["parameters"] = tool.TryGetProperty("input_schema", out var schema) ? Clone(schema) : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() } };
            CopyOptional(tool, function, "description");
            result.Add(new JsonObject { ["type"] = "function", ["function"] = function });
        }
        return result;
    }

    private static JsonNode AnthropicToolChoiceToChat(JsonElement choice)
    {
        var type = ReadString(choice, "type");
        return type switch
        {
            "auto" => JsonValue.Create("auto")!,
            "none" => JsonValue.Create("none")!,
            "any" => JsonValue.Create("required")!,
            "tool" => new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = RequiredString(choice, "name") } },
            _ => throw Unsupported("Unsupported Anthropic tool_choice value.", "tool_choice")
        };
    }

    public static string ResponsesToAnthropicMessages(string rawJson, string upstreamModelId, int defaultMaxTokens = DefaultMaxTokens)
    {
        var chat = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(rawJson, upstreamModelId, out var toolNames);
        // The tool map is serialized into tool aliases by the shared request adapter. Anthropic uses those aliases on the wire.
        _ = toolNames;
        return ChatCompletionsToAnthropicMessages(chat, upstreamModelId, defaultMaxTokens);
    }

    public static string AnthropicMessagesToResponses(string rawJson, string downstreamModelId, out ResponsesToolNameMap toolNames)
    {
        toolNames = new ResponsesToolNameMap();
        using var doc = ParseObject(rawJson, "The Anthropic Messages response must be a JSON object.");
        if (doc.RootElement.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
                if (ReadString(block, "type") == "tool_use") toolNames.Add(null, RequiredString(block, "name"), false);
        }
        var chat = AnthropicMessagesToChatCompletions(rawJson, downstreamModelId);
        return OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(chat, downstreamModelId, toolNames);
    }

    public static string AnthropicMessagesStreamToChatCompletions(string sseBody, string downstreamModelId)
    {
        var adapter = new AnthropicMessagesChatCompletionsStreamAdapter(downstreamModelId);
        var events = new List<ServerSentEvent>();
        foreach (var item in ParseSse(sseBody)) events.AddRange(adapter.Convert(item));
        events.AddRange(adapter.Complete());
        return SerializeSse(events);
    }

    public static string ChatCompletionsStreamToAnthropicMessages(string sseBody, string downstreamModelId)
    {
        var adapter = new ChatCompletionsAnthropicMessagesStreamAdapter(downstreamModelId);
        var events = new List<ServerSentEvent>();
        foreach (var item in ParseSse(sseBody)) events.AddRange(adapter.Convert(item));
        events.AddRange(adapter.Complete());
        return SerializeSse(events);
    }

    public static string OpenAiErrorToAnthropicError(string body, string? fallbackMessage = null)
    {
        var message = SafeErrorMessage(body, "error", "message") ?? fallbackMessage ?? "The upstream request failed.";
        string? type = null;
        try { using var doc = JsonDocument.Parse(body); type = ReadString(doc.RootElement, "error") is null && doc.RootElement.TryGetProperty("error", out var error) ? ReadString(error, "type") ?? ReadString(error, "code") : null; } catch (JsonException) { }
        return new JsonObject { ["type"] = "error", ["error"] = new JsonObject { ["type"] = string.IsNullOrWhiteSpace(type) ? "api_error" : type, ["message"] = message } }.ToJsonString(JsonOptions);
    }

    public static string AnthropicErrorToOpenAiError(string body, string? fallbackMessage = null)
    {
        var message = SafeErrorMessage(body, "error", "message") ?? fallbackMessage ?? "The upstream request failed.";
        string? type = null;
        try { using var doc = JsonDocument.Parse(body); type = doc.RootElement.TryGetProperty("error", out var error) ? ReadString(error, "type") : null; } catch (JsonException) { }
        return new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = string.IsNullOrWhiteSpace(type) ? "upstream_error" : type } }.ToJsonString(JsonOptions);
    }

    public static UsageTokens ParseAnthropicUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object) return UsageTokens.Unknown;
        var input = ReadLong(usage, "input_tokens");
        var cachedRead = ReadLong(usage, "cache_read_input_tokens");
        var cacheWrite = ReadLong(usage, "cache_creation_input_tokens");
        var output = ReadLong(usage, "output_tokens");
        long? totalInput = input is null && cachedRead is null && cacheWrite is null ? null : (input ?? 0) + (cachedRead ?? 0) + (cacheWrite ?? 0);
        var total = ReadLong(usage, "total_tokens") ?? (totalInput is not null && output is not null ? totalInput.Value + output.Value : null);
        var reasoning = ReadLong(usage, "reasoning_tokens");
        return new UsageTokens(totalInput, cachedRead, cacheWrite, output, reasoning, total);
    }

    public static UsageTokens MergeAnthropicUsage(UsageTokens previous, UsageTokens current)
    {
        if (current == UsageTokens.Unknown) return previous;
        if (previous == UsageTokens.Unknown) return current;

        var merged = new UsageTokens(
            current.InputTokens ?? previous.InputTokens,
            current.CachedReadTokens ?? previous.CachedReadTokens,
            current.CacheWriteTokens ?? previous.CacheWriteTokens,
            current.OutputTokens ?? previous.OutputTokens,
            current.ReasoningTokens ?? previous.ReasoningTokens,
            null);
        var total = merged.InputTokens is { } input && merged.OutputTokens is { } output
            ? input + output
            : current.TotalTokens ?? previous.TotalTokens;
        return merged with { TotalTokens = total };
    }

    public static JsonObject AnthropicUsageFromTokens(UsageTokens tokens)
    {
        var usage = new JsonObject();
        if (tokens.InputTokens is { } input)
        {
            var cached = tokens.CachedReadTokens ?? 0;
            var write = tokens.CacheWriteTokens ?? 0;
            usage["input_tokens"] = Math.Max(0, input - cached - write);
            if (tokens.CachedReadTokens is { } cachedRead) usage["cache_read_input_tokens"] = cachedRead;
            if (tokens.CacheWriteTokens is { } cacheWrite) usage["cache_creation_input_tokens"] = cacheWrite;
        }
        if (tokens.OutputTokens is { } output) usage["output_tokens"] = output;
        return usage;
    }

    public static string MapChatFinishReasonToAnthropic(string? reason) => reason switch
    {
        "tool_calls" or "function_call" => "tool_use",
        "length" or "model_context_window_exceeded" => "max_tokens",
        "content_filter" => "refusal",
        _ => "end_turn"
    };

    internal static IReadOnlyList<ServerSentEvent> ParseSse(string body)
    {
        var events = new List<ServerSentEvent>();
        var data = new StringBuilder(); string? eventName = null; string? id = null;
        using var reader = new StringReader(body ?? string.Empty);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0) { if (data[^1] == '\n') data.Length--; events.Add(new ServerSentEvent(data.ToString(), eventName, id)); }
                data.Clear(); eventName = null; id = null; continue;
            }
            if (line[0] == ':') continue;
            var split = line.IndexOf(':'); var field = split < 0 ? line : line[..split]; var value = split < 0 ? string.Empty : line[(split + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            if (field == "data") data.Append(value).Append('\n'); else if (field == "event") eventName = value; else if (field == "id") id = value;
        }
        if (data.Length > 0) { if (data[^1] == '\n') data.Length--; events.Add(new ServerSentEvent(data.ToString(), eventName, id)); }
        return events;
    }

    private static string SerializeSse(IEnumerable<ServerSentEvent> events)
    {
        var output = new StringBuilder();
        foreach (var item in events)
        {
            if (item.Event is { Length: > 0 }) output.Append("event: ").Append(item.Event).Append('\n');
            foreach (var line in item.Data.Split('\n')) output.Append("data: ").Append(line).Append('\n');
            output.Append('\n');
        }
        return output.ToString();
    }

    private static JsonObject ConvertToolCall(JsonElement call)
    {
        ValidateProperties(call, "Chat tool call", "id", "type", "function");
        var function = call.TryGetProperty("function", out var f) ? f : default;
        ValidateProperties(function, "Chat tool function", "name", "arguments");
        var arguments = ReadString(function, "arguments") ?? "{}";
        JsonNode input;
        try { input = JsonNode.Parse(arguments) ?? new JsonObject(); } catch (JsonException) { throw Invalid("Tool arguments must be valid JSON.", "messages.tool_calls.function.arguments"); }
        if (input is not JsonObject) throw Unsupported("Anthropic tool_use input must be a JSON object.", "messages.tool_calls.function.arguments");
        return new JsonObject { ["type"] = "tool_use", ["id"] = RequiredString(call, "id"), ["name"] = RequiredString(function, "name"), ["input"] = input };
    }

    private static JsonArray ConvertTools(JsonElement tools)
    {
        if (tools.ValueKind != JsonValueKind.Array) throw Invalid("tools must be an array.", "tools");
        var result = new JsonArray();
        foreach (var tool in tools.EnumerateArray())
        {
            ValidateProperties(tool, "Chat tool", "type", "function");
            var function = tool.TryGetProperty("function", out var f) ? f : tool;
            ValidateProperties(function, "Chat tool function declaration", "name", "parameters", "description");
            var item = new JsonObject { ["name"] = RequiredString(function, "name"), ["input_schema"] = function.TryGetProperty("parameters", out var schema) ? Clone(schema) : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() } };
            CopyOptional(function, item, "description"); result.Add(item);
        }
        return result;
    }

    private static JsonNode ConvertToolChoice(JsonElement choice)
    {
        if (choice.ValueKind == JsonValueKind.String) return choice.GetString() switch
        {
            "auto" => new JsonObject { ["type"] = "auto" }, "none" => new JsonObject { ["type"] = "none" }, "required" => new JsonObject { ["type"] = "any" },
            _ => throw Unsupported("Unsupported tool_choice value.", "tool_choice")
        };
        if (choice.ValueKind == JsonValueKind.Object)
        {
            var name = choice.TryGetProperty("function", out var fn) ? ReadString(fn, "name") : ReadString(choice, "name");
            if (string.IsNullOrWhiteSpace(name)) throw Invalid("tool_choice function name is required.", "tool_choice");
            return new JsonObject { ["type"] = "tool", ["name"] = name };
        }
        throw Invalid("tool_choice must be a string or object.", "tool_choice");
    }

    private static void AddChatContentBlocks(JsonElement content, JsonArray result)
    {
        if (content.ValueKind == JsonValueKind.String) { if (!string.IsNullOrEmpty(content.GetString())) result.Add(new JsonObject { ["type"] = "text", ["text"] = content.GetString() }); return; }
        if (content.ValueKind != JsonValueKind.Array) throw Unsupported("Message content must be text or an array of text and image blocks.", "messages.content");
        foreach (var part in content.EnumerateArray())
        {
            var type = ReadString(part, "type");
            if (type is "text" or "input_text") result.Add(new JsonObject { ["type"] = "text", ["text"] = ReadString(part, "text") ?? string.Empty });
            else if (type is "image_url" or "input_image")
            {
                var image = part.TryGetProperty("image_url", out var nested) ? nested : part;
                var url = image.ValueKind == JsonValueKind.String ? image.GetString() : ReadString(image, "url");
                if (string.IsNullOrWhiteSpace(url)) throw Invalid("Image URL is required.", "messages.content.image_url");
                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = url.IndexOf(','); var semicolon = url.IndexOf(';');
                    if (comma <= 0 || semicolon <= 0 || semicolon >= comma || !url[..semicolon].StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || !url[semicolon..comma].Contains("base64", StringComparison.OrdinalIgnoreCase))
                        throw Unsupported("Only base64 image data URLs can be converted to Anthropic image blocks.", "messages.content.image_url");
                    result.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = url[5..semicolon], ["data"] = url[(comma + 1)..] } });
                }
                else result.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "url", ["url"] = url } });
            }
            else throw Unsupported($"The Chat content block '{type ?? "unknown"}' has no Anthropic Messages mapping.", "messages.content");
        }
    }

    private static JsonNode ConvertChatContent(JsonElement message, bool allowImages)
    {
        var result = new JsonArray();
        if (message.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null) AddChatContentBlocks(content, result);
        return result;
    }

    private static string? TextContent(JsonElement message, string parameter)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        var blocks = new JsonArray(); AddChatContentBlocks(content, blocks);
        var values = blocks.Select(node => node is JsonObject obj && obj["type"]?.GetValue<string>() == "text" ? obj["text"]?.GetValue<string>() : null).ToArray();
        if (values.Any(static x => x is null)) throw Unsupported("system/developer messages can contain only text.", parameter);
        return string.Join("\n", values!);
    }

    private static string ContentToText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind == JsonValueKind.Array) return string.Concat(content.EnumerateArray().Where(x => ReadString(x, "type") == "text").Select(x => ReadString(x, "text")));
        return string.Empty;
    }

    internal static string? MapStopReason(string? reason) => reason switch { "end_turn" or "stop_sequence" => "stop", "max_tokens" or "model_context_window_exceeded" => "length", "tool_use" => "tool_calls", "refusal" => "content_filter", null => null, _ => "stop" };

    private static JsonObject ToOpenAiUsage(UsageTokens tokens)
    {
        var usage = new JsonObject();
        if (tokens.InputTokens is { } input) usage["prompt_tokens"] = input;
        if (tokens.OutputTokens is { } output) usage["completion_tokens"] = output;
        if (tokens.TotalTokens is { } total) usage["total_tokens"] = total;
        if (tokens.CachedReadTokens is { } cached) usage["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached };
        return usage;
    }

    private static string? SafeErrorMessage(string body, string outer, string inner)
    {
        try { using var doc = JsonDocument.Parse(body); return doc.RootElement.TryGetProperty(outer, out var value) ? ReadString(value, inner) : null; } catch (JsonException) { return null; }
    }

    private static JsonDocument ParseObject(string raw, string message)
    {
        try { var doc = JsonDocument.Parse(raw); if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc; doc.Dispose(); }
        catch (JsonException) { }
        throw new ProtocolAdapterException("invalid_protocol_payload", message);
    }
    private static JsonElement RequiredArray(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value : throw Invalid($"{name} must be an array.", name);
    private static string RequiredString(JsonElement root, string name) => ReadString(root, name) is { Length: > 0 } value ? value : throw Invalid($"{name} must be a non-empty string.", name);
    private static string? ReadString(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long? ReadLong(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;
    private static JsonNode Clone(JsonElement value) => JsonNode.Parse(value.GetRawText())!;
    private static void CopyOptional(JsonElement source, JsonObject target, params string[] names) { foreach (var name in names) if (source.TryGetProperty(name, out var value)) target[name] = Clone(value); }
    private static void ValidateProperties(JsonElement value, string shape, params string[] supported)
    {
        if (value.ValueKind != JsonValueKind.Object) return;
        var allowed = new HashSet<string>(supported, StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name)) throw Unsupported($"The {shape} field '{property.Name}' has no safe mapping.", property.Name);
    }
    private static ProtocolAdapterException Invalid(string message, string parameter) => new("invalid_protocol_parameter", message, parameter);
    private static ProtocolAdapterException Unsupported(string message, string parameter) => new("unsupported_protocol_feature", message, parameter);
}
