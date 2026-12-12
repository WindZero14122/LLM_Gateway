using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Usage;

namespace LLMGateway.Providers.Protocols;

/// <summary>Converts Chat Completions SSE chunks to the Responses event stream.</summary>
public sealed class ChatCompletionsResponsesStreamAdapter
{
    private readonly string _model;
    private readonly ResponsesToolNameMap _toolNames;
    private readonly bool _failEmptyCompletion;
    private readonly bool _requireTrustedFinish;
    private readonly bool _collectTrailingUsage;
    private string? _finishReason;
    private bool _hasUsage;
    private string _responseId = "resp-adapted-" + Guid.NewGuid().ToString("N");
    private readonly string _messageId = "msg_" + Guid.NewGuid().ToString("N");
    private readonly List<JsonObject> _output = [];
    private readonly Dictionary<int, JsonObject> _toolCalls = [];
    private readonly Dictionary<int, string> _toolChatNames = [];
    private readonly Dictionary<int, int> _toolOutputIndices = [];
    private readonly HashSet<int> _toolCallIdsReceived = [];
    private readonly List<string> _textParts = [];
    private readonly System.Text.StringBuilder _reasoningText = new();
    private bool _started;
    private bool _finished;
    private int? _messageOutputIndex;
    private bool _hasTrustedFinish;

    public ChatCompletionsResponsesStreamAdapter(
        string model,
        ResponsesToolNameMap? toolNames = null,
        bool failEmptyCompletion = false,
        bool requireTrustedFinish = false,
        bool collectTrailingUsage = false)
    {
        _model = string.IsNullOrWhiteSpace(model) ? throw new ArgumentException("A model is required.", nameof(model)) : model;
        _toolNames = toolNames ?? new ResponsesToolNameMap();
        _failEmptyCompletion = failEmptyCompletion;
        _requireTrustedFinish = requireTrustedFinish;
        _collectTrailingUsage = collectTrailingUsage;
    }

    public UsageTokens Tokens { get; private set; } = UsageTokens.Unknown;

    public bool HasSingleMessageOutput => _finished && _messageOutputIndex == 0 && _output.Count == 1;

    public bool HasError { get; private set; }
    public bool HasTrustedFinish => _hasTrustedFinish;
    public bool IsFinished => _finished;

    public IReadOnlyList<ServerSentEvent> Start()
    {
        if (_started) return [];
        _started = true;
        var response = ResponseObject("in_progress");
        return [new ServerSentEvent(new JsonObject { ["type"] = "response.created", ["response"] = response }.ToJsonString(), "response.created")];
    }

    public IReadOnlyList<ServerSentEvent> Convert(ServerSentEvent upstream)
    {
        if (_finished)
        {
            CaptureUsage(upstream.Data);
            return [];
        }
        var result = new List<ServerSentEvent>();
        result.AddRange(Start());
        if (upstream.IsDone)
        {
            result.AddRange(Complete());
            return result;
        }

        try
        {
            using var document = JsonDocument.Parse(upstream.Data);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            {
                result.Add(Failure(ReadString(error, "message") ?? "The upstream Chat Completions request failed."));
                return result;
            }

            CaptureUsage(root);
            _hasUsage |= root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object;
            if (_hasTrustedFinish)
            {
                if (_hasUsage) result.AddRange(Complete());
                return result;
            }
            if (ReadString(root, "id") is { } id && id.Length > 0)
            {
                // Chat chunk IDs are stable for a stream; use it as the public response ID.
                _responseId = id.StartsWith("resp-", StringComparison.Ordinal) ? id : _responseId;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return result;
            }

            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                ProcessChatPayload(delta, result);
            }
            else if (choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                // A few compatible providers emit one final non-delta message
                // object instead of a regular delta chunk.
                ProcessChatPayload(message, result);
            }

            if (!_finished && choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(finish.GetString()))
            {
                _hasTrustedFinish = true;
                _finishReason = finish.GetString();
                // Usage may follow finish_reason in a separate chunk. Complete
                // when it arrives, or at DONE/EOF for providers without usage.
                if (!_collectTrailingUsage || _hasUsage) result.AddRange(Complete());
            }
        }
        catch (JsonException)
        {
            result.Add(Failure("The upstream Chat Completions stream contained invalid JSON."));
        }

        return result;
    }

    public IReadOnlyList<ServerSentEvent> Complete(string? finishReason = null)
    {
        if (_finished) return [];
        finishReason ??= _finishReason;
        if (_requireTrustedFinish && !_hasTrustedFinish)
            return [Failure("The upstream Chat Completions stream ended without a trusted finish reason.", "upstream_stream_incomplete")];
        if (_toolCalls.Keys.Any(index => !_toolCallIdsReceived.Contains(index) ||
                string.IsNullOrWhiteSpace(_toolChatNames.GetValueOrDefault(index))))
            return [Failure("The upstream Chat Completions stream ended without a tool name or call ID.")];
        var hasToolCall = _toolCalls.Count > 0;
        var isIncomplete = finishReason is "length" or "content_filter";
        if (!isIncomplete && string.Equals(finishReason, "tool_calls", StringComparison.Ordinal) && !hasToolCall)
            return [Failure("The upstream Chat Completions stream reported tool calls without a tool item.")];
        if (!isIncomplete && _toolCalls.Any(pair => IsTruncatedFunctionArguments(pair.Key, pair.Value)))
            return [Failure("The upstream Chat Completions stream ended with incomplete tool arguments.")];
        if (_failEmptyCompletion && _messageOutputIndex is null && !hasToolCall)
        {
            if (_reasoningText.Length > 0)
            {
                // Structured-output callers may receive JSON only through
                // reasoning_content. Promote it to assistant text so the
                // downstream parser sees the payload instead of an empty success.
                _messageOutputIndex = _output.Count;
                _output.Add(new JsonObject
                {
                    ["type"] = "message",
                    ["id"] = _messageId,
                    ["role"] = "assistant",
                    ["status"] = "in_progress",
                    ["content"] = new JsonArray()
                });
                _textParts.Add(_reasoningText.ToString());
            }
            else
            {
                return [Failure("The upstream Chat Completions stream completed without text or a tool call.")];
            }
        }

        _finished = true;
        var events = new List<ServerSentEvent>();
        if (!isIncomplete)
        {
            foreach (var (index, toolCall) in _toolCalls)
            {
                if (!_toolOutputIndices.ContainsKey(index))
                {
                    var outputIndex = AddTool(index, toolCall, _toolChatNames[index], events);
                    AddToolArgumentsDelta(toolCall, outputIndex, toolCall["arguments"]?.GetValue<string>(), events);
                }
            }
        }

        if (_messageOutputIndex is { } messageOutputIndex)
        {
            var message = _output[messageOutputIndex];
            message["status"] = isIncomplete ? "incomplete" : "completed";
            message["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "output_text",
                ["text"] = string.Concat(_textParts),
                ["annotations"] = new JsonArray()
            });
            events.Add(new ServerSentEvent(new JsonObject
            {
                ["type"] = "response.output_item.done",
                ["response_id"] = _responseId,
                ["output_index"] = messageOutputIndex,
                ["item"] = message.DeepClone()
            }.ToJsonString(), "response.output_item.done"));
            _textParts.Clear();
        }

        if (!isIncomplete)
        {
            foreach (var (index, toolCall) in _toolCalls)
            {
                toolCall["status"] = "completed";
                var outputIndex = _toolOutputIndices[index];
                if (toolCall["type"]?.GetValue<string>() == "custom_tool_call")
                {
                    toolCall["input"] = OpenAiProtocolAdapter.CustomToolInput(toolCall["arguments"]?.GetValue<string>() ?? "{}");
                    toolCall.Remove("arguments");
                }
                if (toolCall["type"]?.GetValue<string>() == "function_call")
                {
                    events.Add(new ServerSentEvent(new JsonObject
                    {
                        ["type"] = "response.function_call_arguments.done", ["response_id"] = _responseId,
                        ["item_id"] = toolCall["id"]?.GetValue<string>(), ["output_index"] = outputIndex,
                        ["arguments"] = toolCall["arguments"]?.GetValue<string>()
                    }.ToJsonString(), "response.function_call_arguments.done"));
                }
                events.Add(new ServerSentEvent(new JsonObject
                {
                    ["type"] = "response.output_item.done", ["response_id"] = _responseId,
                    ["output_index"] = outputIndex, ["item"] = toolCall.DeepClone()
                }.ToJsonString(), "response.output_item.done"));
            }
        }

        var response = ResponseObject(isIncomplete ? "incomplete" : "completed");
        response["output"] = new JsonArray(_output.Select(static item => item.DeepClone()).ToArray());
        if (isIncomplete) response["incomplete_details"] = new JsonObject { ["reason"] = finishReason };
        if (ConvertUsage(Tokens) is { } usage) response["usage"] = usage;
        var terminalEvent = isIncomplete ? "response.incomplete" : "response.completed";
        events.Add(new ServerSentEvent(new JsonObject { ["type"] = terminalEvent, ["response"] = response }.ToJsonString(), terminalEvent));
        return events;
    }

    private bool IsTruncatedFunctionArguments(int index, JsonObject toolCall)
        => _toolNames.Resolve(_toolChatNames[index])?.IsCustom != true &&
           toolCall["arguments"]?.GetValue<string>() is { } arguments &&
           arguments.Length > 0 &&
           !IsCompleteJson(arguments);

    private static bool IsCompleteJson(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void ProcessChatPayload(JsonElement payload, List<ServerSentEvent> output)
    {
        // Register the message item only once the upstream actually streams
        // text. Upstreams such as DeepSeek and SiliconFlow open with
        // `content: null`, and publishing a message item then would produce an
        // empty assistant item ahead of a function call.
        if (ReadDeltaText(payload, "content") is { Length: > 0 } content)
        {
            AppendMessageText(content, output);
        }

        foreach (var propertyName in new[] { "reasoning_content", "reasoning" })
        {
            if (ReadDeltaText(payload, propertyName) is { Length: > 0 } reasoning)
            {
                _reasoningText.Append(reasoning);
            }
        }

        if (payload.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in toolCalls.EnumerateArray())
            {
                ConvertToolCall(call, output);
            }
        }
    }

    private void AppendMessageText(string text, List<ServerSentEvent> output)
    {
        if (text.Length == 0)
        {
            return;
        }

        var outputIndex = EnsureMessageAdded(output);
        _textParts.Add(text);
        output.Add(new ServerSentEvent(new JsonObject
        {
            ["type"] = "response.output_text.delta", ["response_id"] = _responseId,
            ["item_id"] = _messageId, ["output_index"] = outputIndex, ["content_index"] = 0, ["delta"] = text
        }.ToJsonString(), "response.output_text.delta"));
    }

    private static string? ReadDeltaText(JsonElement delta, string propertyName)
    {
        if (!delta.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Array => ReadContentParts(value),
            _ => null
        };
    }

    private static string? ReadContentParts(JsonElement parts)
    {
        var text = new System.Text.StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (part.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String)
            {
                text.Append(textValue.GetString());
            }
        }

        return text.Length == 0 ? null : text.ToString();
    }

    private void CaptureUsage(string data)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            CaptureUsage(document.RootElement);
        }
        catch (JsonException)
        {
        }
    }

    private void CaptureUsage(JsonElement root)
    {
        var usage = OpenAiUsageParser.Parse(root);
        if (usage != UsageTokens.Unknown) Tokens = usage;
    }

    private static JsonObject? ConvertUsage(UsageTokens tokens)
    {
        if (tokens == UsageTokens.Unknown)
        {
            return null;
        }

        var usage = new JsonObject();
        if (tokens.InputTokens is { } input) usage["input_tokens"] = input;
        if (tokens.OutputTokens is { } output) usage["output_tokens"] = output;
        if (tokens.TotalTokens is { } total) usage["total_tokens"] = total;
        if (tokens.CachedReadTokens is { } cached) usage["input_tokens_details"] = new JsonObject { ["cached_tokens"] = cached };
        return usage.Count == 0 ? null : usage;
    }

    /// <summary>
    /// Registers the assistant message item the first time text arrives. It is
    /// emitted from the text path only, so a pure tool-call turn carries no empty
    /// message item, matching the first-party platform's turn shape.
    /// </summary>
    private int EnsureMessageAdded(List<ServerSentEvent> output)
    {
        if (_messageOutputIndex is { } existingIndex) return existingIndex;

        _messageOutputIndex = _output.Count;
        var item = new JsonObject
        {
            ["type"] = "message",
            ["id"] = _messageId,
            ["status"] = "in_progress",
            ["role"] = "assistant",
            ["content"] = new JsonArray(),
        };
        _output.Add(item);
        output.Add(new ServerSentEvent(new JsonObject
        {
            ["type"] = "response.output_item.added",
            ["response_id"] = _responseId,
            ["output_index"] = _messageOutputIndex.Value,
            ["item"] = item.DeepClone(),
        }.ToJsonString(), "response.output_item.added"));
        return _messageOutputIndex.Value;
    }

    private void ConvertToolCall(JsonElement call, List<ServerSentEvent> output)
    {
        if (_finished) return;
        var index = call.TryGetProperty("index", out var indexElement) && indexElement.TryGetInt32(out var parsed) ? parsed : _toolCalls.Count;
        if (!_toolCalls.TryGetValue(index, out var item))
        {
            var callId = ReadString(call, "id") ?? _responseId + "-call-" + index;
            var itemId = ResponsesToolItemIdentity.CreateItemId("function_call");
            item = new JsonObject
            {
                ["type"] = "function_call", ["id"] = itemId, ["call_id"] = callId,
                ["name"] = string.Empty, ["arguments"] = string.Empty, ["status"] = "in_progress"
            };
            _toolCalls[index] = item;
        }
        if (ReadString(call, "id") is { Length: > 0 } receivedId)
        {
            item["call_id"] = receivedId;
            _toolCallIdsReceived.Add(index);
        }
        CopyExtraContent(call, item);
        var functionPart = call.TryGetProperty("function", out var functionElement) ? functionElement : default;
        var emitted = _toolOutputIndices.TryGetValue(index, out var outputIndex);
        var chatName = _toolChatNames.GetValueOrDefault(index, string.Empty);
        var nameDelta = ReadString(functionPart, "name");
        if (nameDelta is { Length: > 0 })
        {
            if (emitted && !string.Equals(chatName, nameDelta, StringComparison.Ordinal))
            {
                output.Add(Failure("The upstream tool name changed after its call was emitted."));
                return;
            }
            if (!emitted) _toolChatNames[index] = chatName += nameDelta;
        }
        var arguments = ReadString(functionPart, "arguments");
        if (arguments is { Length: > 0 })
            item["arguments"] = (item["arguments"]?.GetValue<string>() ?? string.Empty) + arguments;

        if (!emitted && _toolCallIdsReceived.Contains(index) && !string.IsNullOrWhiteSpace(chatName))
        {
            // A declared name is safe to publish early once it cannot be a prefix
            // of another declaration. Without declarations, wait for arguments.
            var isCompleteName = _toolNames.Resolve(chatName) is not null && !_toolNames.Tools.Any(tool =>
                tool.ChatName.Length > chatName.Length && tool.ChatName.StartsWith(chatName, StringComparison.Ordinal));
            var bufferedArguments = item["arguments"]?.GetValue<string>();
            if (isCompleteName || (!_toolNames.Tools.Any() && string.IsNullOrEmpty(nameDelta) && bufferedArguments is { Length: > 0 }))
            {
                outputIndex = AddTool(index, item, chatName, output);
                emitted = true;
                arguments = bufferedArguments;
            }
        }
        if (emitted) AddToolArgumentsDelta(item, outputIndex, arguments, output);
    }

    private int AddTool(int index, JsonObject item, string chatName, List<ServerSentEvent> output)
    {
        var mapped = _toolNames.Resolve(chatName);
        item["name"] = mapped?.Name ?? chatName;
        if (mapped?.Namespace is { } toolNamespace) item["namespace"] = toolNamespace;
        if (mapped?.IsCustom == true)
        {
            item["type"] = "custom_tool_call";
            item["id"] = ResponsesToolItemIdentity.CreateItemId("custom_tool_call");
        }
        var outputIndex = _output.Count;
        _toolOutputIndices[index] = outputIndex;
        _output.Add(item);
        var addedItem = (JsonObject)item.DeepClone();
        if (mapped?.IsCustom == true)
        {
            addedItem.Remove("arguments");
            addedItem["input"] = string.Empty;
        }
        else addedItem["arguments"] = string.Empty;
        output.Add(new ServerSentEvent(new JsonObject
        {
            ["type"] = "response.output_item.added", ["response_id"] = _responseId,
            ["output_index"] = outputIndex, ["item"] = addedItem
        }.ToJsonString(), "response.output_item.added"));
        return outputIndex;
    }

    private void AddToolArgumentsDelta(JsonObject item, int outputIndex, string? arguments, List<ServerSentEvent> output)
    {
        if (arguments is { Length: > 0 } &&
            item["type"]?.GetValue<string>() == "function_call")
        {
            output.Add(new ServerSentEvent(new JsonObject
            {
                ["type"] = "response.function_call_arguments.delta", ["response_id"] = _responseId,
                ["item_id"] = item["id"]?.GetValue<string>(), ["output_index"] = outputIndex, ["delta"] = arguments
            }.ToJsonString(), "response.function_call_arguments.delta"));
        }
    }

    public IReadOnlyList<ServerSentEvent> Fail(string message, string code = "upstream_chat_completions_failed")
    {
        if (_finished) return [];
        return [Failure(message, code)];
    }

    private ServerSentEvent Failure(string message, string code = "upstream_chat_completions_failed")
    {
        _finished = true;
        HasError = true;
        var response = ResponseObject("failed");
        response["error"] = new JsonObject { ["message"] = message, ["code"] = code };
        return new ServerSentEvent(new JsonObject { ["type"] = "response.failed", ["response"] = response }.ToJsonString(), "response.failed");
    }

    private JsonObject ResponseObject(string status)
        => new()
        {
            ["id"] = _responseId,
            ["object"] = "response",
            ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["status"] = status,
            ["model"] = _model,
            ["output"] = new JsonArray()
        };

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void CopyExtraContent(JsonElement source, JsonObject target)
    {
        if (OpenAiProtocolAdapter.CreateThoughtSignatureExtension(source) is { } extension)
        {
            target["extra_content"] = extension;
        }
    }
}

