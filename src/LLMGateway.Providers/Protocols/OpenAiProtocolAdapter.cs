using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Providers.Protocols;

/// <summary>Stable error raised when a request cannot be represented by the target protocol.</summary>
public sealed class ProtocolAdapterException : InvalidOperationException
{
    public ProtocolAdapterException(string code, string message, string? parameter = null, string? itemType = null)
        : base(message)
    {
        Code = string.IsNullOrWhiteSpace(code) ? "unsupported_protocol_feature" : code;
        Parameter = parameter;
        ItemType = itemType;
    }

    public string Code { get; }

    public string? Parameter { get; }

    /// <summary>Known protocol item type, never a client-provided type string.</summary>
    public string? ItemType { get; }
}

/// <summary>
/// Converts the supported OpenAI Chat Completions and Responses JSON shapes.
/// The adapter deliberately rejects semantics that cannot be preserved instead
/// of silently dropping them.
/// </summary>
public static class OpenAiProtocolAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static string ChatCompletionsToResponses(string rawJson, string upstreamModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModelId);
        using var document = ParseObject(rawJson, "The Chat Completions request must be a JSON object.");
        var root = document.RootElement;
        _ = RequiredString(root, "model");
        var output = new JsonObject
        {
            ["model"] = upstreamModelId,
            ["input"] = ConvertMessages(RequiredArray(root, "messages")),
            ["store"] = false,
            ["stream"] = OptionalBoolean(root, "stream")
        };

        if (root.TryGetProperty("store", out var store))
        {
            if (store.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Unsupported("store must be a boolean.", "store");
            }

            output["store"] = Clone(store);
        }

        output["text"] = new JsonObject
        {
            ["format"] = new JsonObject { ["type"] = "text" }
        };

        if (root.TryGetProperty("max_completion_tokens", out var maxCompletionTokens))
        {
            output["max_output_tokens"] = Clone(maxCompletionTokens);
        }
        else if (root.TryGetProperty("max_tokens", out var maxTokens))
        {
            output["max_output_tokens"] = Clone(maxTokens);
        }

        CopyOptional(root, output, "temperature", "top_p", "parallel_tool_calls", "service_tier", "metadata");

        if (root.TryGetProperty("user", out var user))
        {
            output["safety_identifier"] = Clone(user);
        }

        if (root.TryGetProperty("reasoning_effort", out var reasoningEffort))
        {
            if (reasoningEffort.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(reasoningEffort.GetString()))
            {
                throw Unsupported("reasoning_effort must be a non-empty string.", "reasoning_effort");
            }

            output["reasoning"] = new JsonObject { ["effort"] = reasoningEffort.GetString() };
        }

        if (root.TryGetProperty("response_format", out var responseFormat))
        {
            output["text"] = new JsonObject { ["format"] = ConvertResponseFormat(responseFormat) };
        }

        if (root.TryGetProperty("tools", out var tools))
        {
            output["tools"] = ConvertTools(tools);
        }

        if (root.TryGetProperty("tool_choice", out var toolChoice))
        {
            output["tool_choice"] = ConvertToolChoice(toolChoice);
        }

        ValidateUnsupportedFields(root);
        OpenAiPromptCachePolicy.Copy(root, output, toChat: false);
        return output.ToJsonString(JsonOptions);
    }

    /// <summary>Converts a Responses request to the Chat Completions request shape.</summary>
    public static string ResponsesRequestToChatCompletions(string rawJson, string upstreamModelId)
        => ResponsesRequestToChatCompletions(rawJson, upstreamModelId, out _);

    public static string ResponsesRequestToChatCompletions(string rawJson, string upstreamModelId, out ResponsesToolNameMap toolNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModelId);
        using var document = ParseProjectedResponsesRequest(rawJson);
        var root = document.RootElement;

        if (TryConvertSimpleTextRequest(root, upstreamModelId, out var simpleRequest))
        {
            toolNames = new ResponsesToolNameMap();
            return simpleRequest;
        }

        _ = RequiredString(root, "model");
        toolNames = new ResponsesToolNameMap();
        if (root.TryGetProperty("tools", out var declaredTools))
        {
            RegisterResponsesTools(declaredTools, toolNames);
        }
        RegisterAdditionalTools(root, toolNames);

        var messages = new JsonArray();
        if (root.TryGetProperty("instructions", out var instructions))
        {
            if (instructions.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(instructions.GetString()))
            {
                throw Unsupported("instructions must be a non-empty string when supplied.", "instructions");
            }

            messages.Add(new JsonObject { ["role"] = "system", ["content"] = instructions.GetString() });
        }

        if (root.TryGetProperty("input", out var input))
        {
            if (input.ValueKind == JsonValueKind.String)
            {
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = input.GetString() ?? string.Empty });
            }
            else if (input.ValueKind == JsonValueKind.Array)
            {
                var callsAwaitingResult = new HashSet<string>(StringComparer.Ordinal);
                var pendingToolObservations = new JsonArray();
                foreach (var item in input.EnumerateArray())
                {
                    var itemType = item.ValueKind == JsonValueKind.Object ? ReadString(item, "type") : null;
                    if (string.Equals(itemType, "additional_tools", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(itemType, "local_shell_call", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (IsDroppableReplayItem(itemType))
                    {
                        continue;
                    }

                    if (IsCompactionItemType(itemType))
                    {
                        string replayText;
                        try
                        {
                            replayText = CodexCompactionText.ToReplayText(ReadString(item, "encrypted_content"));
                        }
                        catch (FormatException)
                        {
                            throw new ProtocolAdapterException(
                                "opaque_compaction_not_portable",
                                "This compacted history belongs to its source model and cannot be read by the selected model. Restart the conversation or switch back to the source model.",
                                "input");
                        }

                        messages.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = replayText,
                        });
                        continue;
                    }

                    if (itemType is "function_call" or "custom_tool_call" &&
                        ReadString(item, "call_id") is { Length: > 0 } callAwaitingResult)
                    {
                        callsAwaitingResult.Add(callAwaitingResult);
                    }
                    else if (itemType is "function_call_output" or "custom_tool_call_output" &&
                             ReadString(item, "call_id") is { Length: > 0 } answeredCall)
                    {
                        callsAwaitingResult.Remove(answeredCall);
                    }

                    ConvertInputItem(item, messages, toolNames, pendingToolObservations);
                    // Chat requires every result in a parallel call group before
                    // another user message. Screenshot observations follow the group.
                    if (callsAwaitingResult.Count == 0)
                    {
                        foreach (var observation in pendingToolObservations)
                            messages.Add(observation?.DeepClone());
                        pendingToolObservations.Clear();
                    }
                }

                if (callsAwaitingResult.Count > 0)
                {
                    throw Unsupported(
                        "A replayed function call has no result in this request, which a Chat Completions upstream rejects.",
                        "input");
                }
            }
            else
            {
                throw Unsupported("input must be a string or an array.", "input");
            }
        }

        var output = new JsonObject
        {
            ["model"] = upstreamModelId,
            ["messages"] = messages,
            ["stream"] = OptionalBoolean(root, "stream")
        };

        if (root.TryGetProperty("max_output_tokens", out var maxOutputTokens))
        {
            // max_completion_tokens is the current Chat Completions spelling;
            // unlike max_tokens it is not ambiguous for reasoning models.
            output["max_completion_tokens"] = Clone(maxOutputTokens);
        }

        CopyOptional(root, output, "temperature", "top_p", "parallel_tool_calls", "service_tier", "metadata");
        if (root.TryGetProperty("safety_identifier", out var safetyIdentifier))
        {
            output["user"] = Clone(safetyIdentifier);
        }

        if (root.TryGetProperty("reasoning", out var reasoning))
        {
            if (reasoning.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("reasoning must be an object.", "reasoning");
            }
            if (reasoning.TryGetProperty("effort", out var effort))
            {
                if (effort.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(effort.GetString()))
                    throw Unsupported("reasoning.effort must be a non-empty string.", "reasoning.effort");
                output["reasoning_effort"] = Clone(effort);
            }
        }

        if (root.TryGetProperty("text", out var text))
        {
            if (text.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("text must be an object.", "text");
            }
            if (text.TryGetProperty("format", out var format))
                output["response_format"] = ConvertResponsesFormatToChat(format);
            if (text.TryGetProperty("verbosity", out var verbosity))
            {
                if (verbosity.ValueKind != JsonValueKind.String || verbosity.GetString() is not ("low" or "medium" or "high"))
                    throw Unsupported("text.verbosity must be low, medium, or high.", "text.verbosity");
                output["verbosity"] = Clone(verbosity);
            }
        }

        var chatTools = ConvertResponsesToolsToChat(root, toolNames);
        if (chatTools.Count > 0)
        {
            output["tools"] = chatTools;
        }

        if (root.TryGetProperty("tool_choice", out var toolChoice))
        {
            output["tool_choice"] = ConvertResponsesToolChoiceToChat(toolChoice, toolNames);
        }

        // Codex's desktop client asks for usage in the stream. That is a
        // response-shaping hint with the same spelling on both wires, so it is
        // carried over instead of failing the whole request.
        if (root.TryGetProperty("stream_options", out var streamOptions))
        {
            var converted = ConvertResponsesStreamOptionsToChat(streamOptions);
            if (converted is not null)
            {
                output["stream_options"] = converted;
            }
        }

        OpenAiPromptCachePolicy.Copy(root, output, toChat: true);

        ValidateResponsesRequestUnsupported(root);
        return output.ToJsonString(JsonOptions);
    }

    private static JsonDocument ParseProjectedResponsesRequest(string rawJson)
    {
        var document = ParseObject(rawJson, "The Responses request must be a JSON object.");
        if (document.RootElement.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.String)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (document.RootElement.EnumerateObject().All(property => names.Add(property.Name)))
                return document;
        }

        document.Dispose();
        var projectedJson = ResponsesConfigurationUpdatePolicy.ProjectToRequestReasoning(rawJson);
        return ParseObject(projectedJson, "The Responses request must be a JSON object.");
    }

    private static bool TryConvertSimpleTextRequest(JsonElement root, string upstreamModelId, out string converted)
    {
        converted = string.Empty;
        if (!root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is not ("model" or "input" or "stream"))
            {
                return false;
            }
        }

        _ = RequiredString(root, "model");
        var output = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteString("model", upstreamModelId);
            writer.WritePropertyName("messages");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WritePropertyName("content");
            input.WriteTo(writer);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteBoolean("stream", OptionalBoolean(root, "stream"));
            writer.WriteEndObject();
            writer.Flush();
        }

        converted = Encoding.UTF8.GetString(output.WrittenSpan);
        return true;
    }

    /// <summary>Converts one Chat Completions JSON response to a Responses response.</summary>
    public static string ChatCompletionsResponseToResponses(string rawJson, string downstreamModelId)
        => ChatCompletionsResponseToResponses(rawJson, downstreamModelId, new ResponsesToolNameMap());

    public static string ChatCompletionsResponseToResponses(string rawJson, string downstreamModelId, ResponsesToolNameMap toolNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downstreamModelId);
        using var document = ParseObject(rawJson, "The Chat Completions response must be a JSON object.");
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            return rawJson;
        }

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            throw new ProtocolAdapterException("invalid_protocol_payload", "The Chat Completions response has no choices.", "choices");
        }

        var choice = choices[0];
        var message = choice.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.Object
            ? messageElement
            : default;
        var output = new JsonArray();
        var messageId = "msg_" + Guid.NewGuid().ToString("N");
        var reasoningId = ReadString(root, "id") is { } responseId ? responseId + "-msg" : "msg-adapted";
        var text = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString()
            : null;
        var reasoning = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("reasoning_content", out var reasoningElement) && reasoningElement.ValueKind == JsonValueKind.String
            ? reasoningElement.GetString()
            : null;

        if (!string.IsNullOrEmpty(reasoning))
        {
            output.Add(new JsonObject
            {
                ["type"] = "reasoning",
                ["id"] = reasoningId + "-reasoning",
                ["summary"] = new JsonArray { new JsonObject { ["type"] = "summary_text", ["text"] = reasoning } }
            });
        }

        if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in toolCalls.EnumerateArray())
            {
                if (!call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
                {
                    throw Unsupported("Only function tool calls can be adapted.", "choices.message.tool_calls");
                }

                var chatName = RequiredString(function, "name");
                var mappedTool = toolNames.Resolve(chatName);
                var arguments = ReadString(function, "arguments") ?? "{}";
                var callId = ReadString(call, "id") ?? Guid.NewGuid().ToString("N");
                var itemType = mappedTool?.IsCustom == true ? "custom_tool_call" : "function_call";
                var itemId = ResponsesToolItemIdentity.CreateItemId(itemType);
                var callItem = new JsonObject
                {
                    ["type"] = itemType,
                    ["id"] = itemId,
                    ["call_id"] = callId,
                    ["name"] = mappedTool?.Name ?? chatName,
                    ["status"] = "completed"
                };
                if (mappedTool?.Namespace is { } toolNamespace) callItem["namespace"] = toolNamespace;
                if (mappedTool?.IsCustom == true) callItem["input"] = CustomToolInput(arguments);
                else callItem["arguments"] = arguments;
                CopyExtraContent(call, callItem);
                output.Add(callItem);
            }
        }

        if (text is not null)
        {
            output.Add(new JsonObject
            {
                ["type"] = "message",
                ["id"] = messageId,
                ["status"] = "completed",
                ["role"] = "assistant",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray() } }
            });
        }

        var finishReason = choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String
            ? finish.GetString()
            : "stop";
        var incomplete = finishReason is "length" or "content_filter";
        var response = new JsonObject
        {
            ["id"] = ReadString(root, "id") ?? "resp-adapted-" + Guid.NewGuid().ToString("N"),
            ["object"] = "response",
            ["created_at"] = ReadInt64(root, "created") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["status"] = incomplete ? "incomplete" : "completed",
            ["model"] = downstreamModelId,
            ["output"] = output
        };
        if (incomplete)
        {
            response["incomplete_details"] = new JsonObject { ["reason"] = finishReason };
        }

        if (ConvertChatUsage(root) is { } usage)
        {
            response["usage"] = usage;
        }

        return response.ToJsonString(JsonOptions);
    }

    public static string ResponsesToChatCompletions(string rawJson, string downstreamModelId)
    {
        using var document = ParseObject(rawJson, "The Responses response must be a JSON object.");
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            // Error envelopes are already understood by OpenAI-compatible clients.
            return rawJson;
        }

        // A successful Responses object normally includes error: null. Its
        // presence alone must not bypass conversion and leak a Responses
        // payload to a Chat Completions caller (or the model test center).

        var text = new System.Text.StringBuilder();
        var reasoning = new System.Text.StringBuilder();
        var toolCalls = new JsonArray();
        var hasFunctionCall = false;

        if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var typeElement))
                {
                    continue;
                }

                switch (typeElement.GetString())
                {
                    case "message":
                        AppendOutputMessage(item, text);
                        break;
                    case "function_call":
                        hasFunctionCall = true;
                        toolCalls.Add(ConvertFunctionCall(item));
                        break;
                    case "reasoning":
                        AppendReasoning(item, reasoning);
                        break;
                }
            }
        }

        var message = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = text.Length == 0 ? null : text.ToString()
        };
        if (hasFunctionCall)
        {
            message["tool_calls"] = toolCalls;
        }

        var status = root.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String
            ? statusElement.GetString()
            : null;
        var finishReason = hasFunctionCall
            ? "tool_calls"
            : status == "incomplete"
                ? ReadIncompleteReason(root) switch
                {
                    "content_filter" => "content_filter",
                    _ => "length"
                }
                : "stop";

        var result = new JsonObject
        {
            ["id"] = ReadString(root, "id") ?? "chatcmpl-adapted",
            ["object"] = "chat.completion",
            ["created"] = ReadInt64(root, "created_at") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = downstreamModelId,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = message,
                    ["finish_reason"] = finishReason
                }
            }
        };

        var usage = ConvertUsage(root);
        if (usage is not null)
        {
            result["usage"] = usage;
        }

        if (reasoning.Length > 0)
        {
            message["reasoning_content"] = reasoning.ToString();
        }

        return result.ToJsonString(JsonOptions);
    }

    private static JsonArray ConvertMessages(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("messages must be an array.", "messages");
        }

        var result = new JsonArray();
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("Each message must be an object.", "messages");
            }

            var role = RequiredString(message, "role");
            if (string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                var callId = RequiredString(message, "tool_call_id");
                result.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = callId,
                    ["output"] = ConvertToolOutput(message.TryGetProperty("content", out var toolContent) ? toolContent : default)
                });
                continue;
            }

            var content = message.TryGetProperty("content", out var contentElement) &&
                          contentElement.ValueKind != JsonValueKind.Null
                ? ConvertContent(contentElement, role)
                : new JsonArray();
            if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) &&
                message.TryGetProperty("refusal", out var refusal) &&
                refusal.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(refusal.GetString()))
            {
                content.Add(new JsonObject
                {
                    ["type"] = "refusal",
                    ["refusal"] = refusal.GetString()
                });
            }

            if (content.Count > 0)
            {
                result.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = content
                });
            }

            if (message.TryGetProperty("tool_calls", out var toolCalls))
            {
                if (toolCalls.ValueKind != JsonValueKind.Array)
                {
                    throw Unsupported("assistant.tool_calls must be an array.", "messages.tool_calls");
                }

                foreach (var call in toolCalls.EnumerateArray())
                {
                    if (call.ValueKind != JsonValueKind.Object ||
                        !call.TryGetProperty("function", out var function) ||
                        function.ValueKind != JsonValueKind.Object)
                    {
                        throw Unsupported("Only function tool calls can be adapted.", "messages.tool_calls");
                    }

                    var functionCall = new JsonObject
                    {
                        ["type"] = "function_call",
                        ["call_id"] = RequiredString(call, "id"),
                        ["name"] = RequiredString(function, "name"),
                        ["arguments"] = ReadString(function, "arguments") ?? "{}"
                    };
                    CopyExtraContent(call, functionCall);
                    result.Add(functionCall);
                }
            }
        }

        return result;
    }

    private static void ConvertInputItem(JsonElement item, JsonArray messages, ResponsesToolNameMap toolNames,
        JsonArray pendingToolObservations)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("Each input item must be an object.", "input");
        }

        var type = ReadString(item, "type") ?? (item.TryGetProperty("role", out _) ? "message" : null);
        switch (type)
        {
            case "message":
                var role = RequiredString(item, "role");
                var content = item.TryGetProperty("content", out var messageContent)
                    ? ConvertResponsesContentToChat(messageContent)
                    : throw Unsupported("A message input item requires content.", "input.content");
                messages.Add(new JsonObject { ["role"] = MapResponsesRole(role), ["content"] = content });
                break;
            case "function_call_output":
            case "custom_tool_call_output":
                var outputCallId = ReadString(item, "call_id") ?? ReadString(item, "id")
                    ?? throw Unsupported("function_call_output requires call_id.", "input.call_id");
                var outputText = ConvertResponsesToolOutput(
                    item.TryGetProperty("output", out var output) ? output : default, out var observation);
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = outputCallId,
                    ["content"] = outputText
                });
                if (observation is not null)
                {
                    observation.Insert(0, new JsonObject
                    {
                        ["type"] = "text", ["text"] = $"Tool output for call_id {outputCallId}:"
                    });
                    pendingToolObservations.Add(new JsonObject { ["role"] = "user", ["content"] = observation });
                }
                break;
            case "function_call":
            case "custom_tool_call":
                var callId = ReadString(item, "call_id") ?? ReadString(item, "id") ?? throw Unsupported("function_call requires call_id.", "input.call_id");
                var custom = type == "custom_tool_call";
                var name = ResponsesToolNameMap.ReadName(item);
                var toolNamespace = ReadString(item, "namespace");
                var chatName = toolNames.Find(toolNamespace, name, custom)?.ChatName
                    ?? toolNames.Add(toolNamespace, name, custom).ChatName;
                var chatCall = new JsonObject
                {
                    ["id"] = callId,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = chatName,
                        ["arguments"] = custom
                            ? new JsonObject { ["input"] = ReadString(item, "input") ?? string.Empty }.ToJsonString()
                            : ReadString(item, "arguments") ?? "{}"
                    }
                };
                CopyExtraContent(item, chatCall);
                if (messages.LastOrDefault() is JsonObject previous &&
                    previous["role"]?.GetValue<string>() == "assistant" &&
                    previous["content"] is null && previous["tool_calls"] is JsonArray previousCalls)
                {
                    previousCalls.Add(chatCall);
                }
                else messages.Add(new JsonObject
                {
                    ["role"] = "assistant", ["content"] = null,
                    ["tool_calls"] = new JsonArray(chatCall)
                });
                break;
            default:
                throw Unsupported($"Input item type '{type ?? "unknown"}' is not supported.", "input.type");
        }
    }

    /// <summary>
    /// Replay state that carries no content a third-party upstream can use: an
    /// encrypted compaction summary (Codex still sends the visible messages
    /// after it), encrypted reasoning, a reference to history already present in
    /// the request, and hosted search calls the upstream cannot reproduce.
    /// Dropping these keeps a resumed session usable instead of failing.
    /// </summary>
    private static bool IsDroppableReplayItem(string? type) =>
        type is not null &&
        (type.Equals("reasoning", StringComparison.OrdinalIgnoreCase) ||
         type.Equals("item_reference", StringComparison.OrdinalIgnoreCase) ||
         type.Equals("web_search_call", StringComparison.OrdinalIgnoreCase) ||
         ResponsesReplayItemPolicy.IsToolSearchItem(type));

    private static bool IsCompactionItemType(string? type) => CodexCompactionText.IsCompactionItemType(type);

    /// <summary>
    /// Responses carries a developer role that most Chat Completions upstreams
    /// reject outright. It is an instruction message in both protocols, so
    /// mapping it to system keeps a replayed conversation usable after a model
    /// switch instead of failing on the role name alone.
    /// </summary>
    private static string MapResponsesRole(string role) =>
        string.Equals(role, "developer", StringComparison.OrdinalIgnoreCase) ? "system" : role;

    private static JsonNode ConvertResponsesContentToChat(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return JsonValue.Create(content.GetString() ?? string.Empty)!;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("Message content must be a string or an array.", "input.content");
        }

        var result = new JsonArray();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("Message content parts must be objects.", "input.content");
            }

            switch (ReadString(part, "type"))
            {
                case "input_text":
                case "output_text":
                case "text":
                    result.Add(new JsonObject { ["type"] = "text", ["text"] = ReadString(part, "text")
                        ?? throw Unsupported("Text content requires a string text field.", "input.content.text") });
                    break;
                case "input_image":
                    var imageUrl = ReadString(part, "image_url") ?? throw Unsupported("input_image requires image_url.", "input.content.image_url");
                    var image = new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = imageUrl } };
                    if (part.TryGetProperty("detail", out var detail))
                    {
                        ((JsonObject)image["image_url"]!)["detail"] = Clone(detail);
                    }

                    result.Add(image);
                    break;
                case "input_video":
                    ValidateVideoFields(part, "input.content", "type", "video_url", "cache_control");
                    result.Add(new JsonObject
                    {
                        ["type"] = "video_url",
                        ["video_url"] = new JsonObject { ["url"] = RequiredString(part, "video_url") }
                    });
                    break;
                default:
                    throw Unsupported("Only text, image and URL video input content can be adapted.", "input.content.type");
            }
            OpenAiPromptCachePolicy.CopyBreakpoint(part, result[^1]!.AsObject());
        }

        return result;
    }

    private static string ConvertResponsesToolOutput(JsonElement output, out JsonArray? observation)
    {
        observation = null;
        if (output.ValueKind == JsonValueKind.String)
        {
            return output.GetString() ?? string.Empty;
        }

        if (output.ValueKind == JsonValueKind.Array)
        {
            var builder = new System.Text.StringBuilder();
            var hasImage = false;
            foreach (var part in output.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                    throw Unsupported("Tool output parts must be objects.", "input.output");
                switch (ReadString(part, "type"))
                {
                    case "text":
                    case "input_text":
                    case "output_text":
                        builder.Append(ReadString(part, "text")
                            ?? throw Unsupported("Text tool output requires a string text field.", "input.output.text"));
                        break;
                    case "input_image":
                        hasImage = true;
                        break;
                    default:
                        throw Unsupported("Only text and image tool output can be adapted.", "input.output.type");
                }
            }
            if (hasImage)
                observation = (JsonArray)ConvertResponsesContentToChat(output);
            return builder.ToString();
        }

        return output.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? string.Empty : output.GetRawText();
    }

    private static void RegisterResponsesTools(JsonElement tools, ResponsesToolNameMap toolNames)
    {
        if (tools.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("tools must be an array.", "tools");
        }
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("Each tool must be an object.", "tools.type");
            }

            var toolType = ReadString(tool, "type");
            if (toolType == "namespace")
            {
                var name = RequiredString(tool, "name");
                if (!tool.TryGetProperty("tools", out var members) || members.ValueKind != JsonValueKind.Array)
                    throw Unsupported("namespace requires a tools array.", "tools");
                foreach (var member in members.EnumerateArray()) RegisterTool(member, name, toolNames);
                continue;
            }
            RegisterTool(tool, null, toolNames);
        }
    }

    private static void RegisterAdditionalTools(JsonElement root, ResponsesToolNameMap toolNames)
    {
        if (!root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !string.Equals(ReadString(item, "type"), "additional_tools", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!item.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            {
                throw Unsupported("additional_tools must contain a tools array.", "input.tools");
            }

            RegisterResponsesTools(tools, toolNames);
        }
    }

    private static void RegisterTool(JsonElement tool, string? toolNamespace, ResponsesToolNameMap toolNames)
    {
        var type = ReadString(tool, "type");
        if (type is "function" or "custom")
        {
            toolNames.Add(toolNamespace, ResponsesToolNameMap.ReadName(tool), type == "custom");
        }
        else if (!IsOmittableHostedTool(type))
        {
            throw Unsupported(type is null ? "Every tool must declare a type." : $"The tool type '{type}' has no safe Chat Completions mapping yet.", "tools.type");
        }
    }

    private static JsonArray ConvertResponsesToolsToChat(JsonElement root, ResponsesToolNameMap toolNames)
    {
        var result = new JsonArray();
        var seen = new HashSet<(string? Namespace, string Name, bool IsCustom)>();
        if (root.TryGetProperty("tools", out var tools))
        {
            AppendResponsesToolsToChat(tools, toolNames, seen, result);
        }

        if (root.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in input.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    string.Equals(ReadString(item, "type"), "additional_tools", StringComparison.OrdinalIgnoreCase))
                {
                    if (!item.TryGetProperty("tools", out var additionalTools) || additionalTools.ValueKind != JsonValueKind.Array)
                    {
                        throw Unsupported("additional_tools must contain a tools array.", "input.tools");
                    }

                    AppendResponsesToolsToChat(additionalTools, toolNames, seen, result);
                }
            }
        }

        return result;
    }

    private static void AppendResponsesToolsToChat(
        JsonElement tools,
        ResponsesToolNameMap toolNames,
        HashSet<(string? Namespace, string Name, bool IsCustom)> seen,
        JsonArray result)
    {
        foreach (var tool in tools.EnumerateArray())
        {
            if (ReadString(tool, "type") == "namespace")
            {
                var toolNamespace = RequiredString(tool, "name");
                foreach (var member in tool.GetProperty("tools").EnumerateArray())
                    AddChatTool(member, toolNamespace, toolNames, seen, result);
            }
            else AddChatTool(tool, null, toolNames, seen, result);
        }
    }

    private static void AddChatTool(
        JsonElement tool,
        string? toolNamespace,
        ResponsesToolNameMap toolNames,
        HashSet<(string? Namespace, string Name, bool IsCustom)> seen,
        JsonArray result)
    {
        var type = ReadString(tool, "type");
        if (type is "function" or "custom")
        {
            var name = ResponsesToolNameMap.ReadName(tool);
            var isCustom = type == "custom";
            if (!seen.Add((toolNamespace, name, isCustom))) return;

            var mapped = toolNames.Find(toolNamespace, name, isCustom)!;
            var function = new JsonObject { ["name"] = mapped.ChatName };
            if (type == "function")
            {
                CopyOptional(tool, function, "description", "parameters", "strict");
                if (tool.TryGetProperty("function", out var nested) && nested.ValueKind == JsonValueKind.Object)
                    CopyOptional(nested, function, "description", "parameters", "strict");
            }
            else
            {
                function["description"] = (ReadString(tool, "description") ?? string.Empty) + " Supply the complete freeform tool input in the input string.";
                function["parameters"] = new JsonObject
                {
                    ["type"] = "object", ["properties"] = new JsonObject { ["input"] = new JsonObject { ["type"] = "string" } },
                    ["required"] = new JsonArray("input")
                };
            }
            result.Add(new JsonObject { ["type"] = "function", ["function"] = function });
        }
    }

    internal static string CustomToolInput(string arguments)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                ReadString(document.RootElement, "input") is { } input) return input;
        }
        catch (JsonException) { }
        return arguments;
    }

    /// <summary>
    /// Hosted Responses tools that a third-party Chat upstream cannot execute.
    /// Codex namespace functions and freeform tools are mapped above instead.
    /// </summary>
    private static bool IsOmittableHostedTool(string? toolType) =>
        toolType is not null &&
        (toolType.Equals("web_search", StringComparison.OrdinalIgnoreCase) ||
         toolType.Equals("web_search_preview", StringComparison.OrdinalIgnoreCase) ||
         toolType.Equals("code_interpreter", StringComparison.OrdinalIgnoreCase) ||
         toolType.Equals("file_search", StringComparison.OrdinalIgnoreCase) ||
         toolType.Equals("image_generation", StringComparison.OrdinalIgnoreCase) ||
         toolType.Equals("computer_use_preview", StringComparison.OrdinalIgnoreCase) ||
         toolType.Equals("mcp", StringComparison.OrdinalIgnoreCase));

    private static JsonNode ConvertResponsesToolChoiceToChat(JsonElement choice, ResponsesToolNameMap toolNames)
    {
        if (choice.ValueKind == JsonValueKind.String)
        {
            var value = choice.GetString();
            return value is "none" or "auto" or "required"
                ? JsonValue.Create(value)!
                : throw Unsupported($"tool_choice '{value}' is not supported.", "tool_choice");
        }

        if (choice.ValueKind == JsonValueKind.Object && ReadString(choice, "type") is "function" or "custom")
        {
            var name = ResponsesToolNameMap.ReadName(choice);
            var mapped = toolNames.Find(ReadString(choice, "namespace"), name, ReadString(choice, "type") == "custom");
            return new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = mapped?.ChatName ?? name } };
        }

        throw Unsupported("Only none, auto, required, or a named function tool_choice is supported.", "tool_choice");
    }

    private static JsonObject? ConvertChatUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new JsonObject();
        CopyRenamedInt(usage, result, "prompt_tokens", "input_tokens");
        CopyRenamedInt(usage, result, "completion_tokens", "output_tokens");
        CopyOptional(usage, result, "total_tokens");
        if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails) && promptDetails.ValueKind == JsonValueKind.Object &&
            promptDetails.TryGetProperty("cached_tokens", out var cached) && cached.ValueKind != JsonValueKind.Null)
        {
            result["input_tokens_details"] = new JsonObject { ["cached_tokens"] = Clone(cached) };
        }

        return result.Count == 0 ? null : result;
    }

    private static void ValidateResponsesRequestUnsupported(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is "model" or "input" or "instructions" or "stream" or "max_output_tokens" or
                "temperature" or "top_p" or "parallel_tool_calls" or "service_tier" or "metadata" or
                "safety_identifier" or "reasoning" or "text" or "tools" or "tool_choice" or "store")
            {
                continue;
            }

            // Codex always requests opaque reasoning items and sends its own
            // client metadata. Neither carries content a Chat Completions
            // upstream can accept or use.
            if (property.Name == "include")
            {
                if (!IsIntentionallyDroppedInclude(property.Value))
                {
                    throw Unsupported("Only opaque-resumption include entries can be dropped safely.", "include");
                }

                continue;
            }

            if (property.Name == "client_metadata")
            {
                continue;
            }

            // prompt_cache_key has the same meaning upstream and is carried
            // through below, so it must not be treated as unsupported here.
            if (property.Name is "prompt_cache_key" or "prompt_cache_retention" or "prompt_cache_options")
            {
                continue;
            }

            // stream_options only asks for optional response metadata; it is
            // mapped below and never changes what the model is asked to do.
            if (property.Name == "stream_options")
            {
                if (property.Value.ValueKind != JsonValueKind.Object)
                {
                    throw Unsupported("stream_options must be an object.", "stream_options");
                }

                if (property.Value.TryGetProperty("include_usage", out var includeUsage) &&
                    includeUsage.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw Unsupported("stream_options.include_usage must be a boolean.", "stream_options.include_usage");
                }

                continue;
            }

            throw Unsupported($"The Responses parameter '{property.Name}' has no safe Chat Completions mapping yet.", property.Name);
        }
    }

    /// <summary>
    /// Maps the Responses stream_options hint to its Chat Completions form.
    /// Unrecognised keys are ignored: they can only request response metadata the
    /// gateway does not forward, and treating them as fatal would block every
    /// request from a client that adds one.
    /// </summary>
    private static JsonObject? ConvertResponsesStreamOptionsToChat(JsonElement streamOptions)
    {
        if (streamOptions.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("stream_options must be an object.", "stream_options");
        }

        if (!streamOptions.TryGetProperty("include_usage", out var includeUsage))
        {
            return null;
        }

        return includeUsage.ValueKind switch
        {
            JsonValueKind.True => new JsonObject { ["include_usage"] = true },
            JsonValueKind.False => null,
            _ => throw Unsupported("stream_options.include_usage must be a boolean.", "stream_options.include_usage")
        };
    }

    /// <summary>
    /// Recognises include entries that only ask for provider-opaque state which
    /// is meaningless to a Chat Completions upstream, including encrypted
    /// reasoning and output replay state, or optional message metadata.
    /// </summary>
    private static bool IsIntentionallyDroppedInclude(JsonElement include)
    {
        if (include.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var entry in include.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            if (entry.GetString() is not ("reasoning.encrypted_content" or "output.encrypted_content" or "message.input_image.image_url" or "message.output_text.logprobs"))
            {
                return false;
            }
        }

        return true;
    }

    private static JsonArray ConvertContent(JsonElement content, string role)
    {
        var isAssistant = string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase);
        if (content.ValueKind == JsonValueKind.String)
        {
            return new JsonArray
            {
                new JsonObject
                {
                    ["type"] = isAssistant ? "output_text" : "input_text",
                    ["text"] = content.GetString() ?? string.Empty
                }
            };
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("Message content must be a string or an array.", "messages.content");
        }

        var result = new JsonArray();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("Message content parts must be objects.", "messages.content");
            }

            var type = RequiredString(part, "type");
            switch (type)
            {
                case "text":
                    result.Add(new JsonObject
                    {
                        ["type"] = isAssistant ? "output_text" : "input_text",
                        ["text"] = RequiredString(part, "text")
                    });
                    break;
                case "input_text":
                    result.Add(new JsonObject
                    {
                        ["type"] = isAssistant ? "output_text" : "input_text",
                        ["text"] = RequiredString(part, "text")
                    });
                    break;
                case "output_text":
                    result.Add(new JsonObject
                    {
                        ["type"] = isAssistant ? "output_text" : "input_text",
                        ["text"] = RequiredString(part, "text")
                    });
                    break;
                case "refusal":
                    if (!isAssistant)
                    {
                        throw Unsupported("refusal content is only valid for assistant messages.", "messages.content.type");
                    }

                    result.Add(new JsonObject { ["type"] = "refusal", ["refusal"] = RequiredString(part, "refusal") });
                    break;
                case "image_url":
                    if (isAssistant)
                    {
                        throw Unsupported("Assistant history cannot contain image input content.", "messages.content.type");
                    }

                    if (!part.TryGetProperty("image_url", out var image) || image.ValueKind != JsonValueKind.Object)
                    {
                        throw Unsupported("image_url must be an object with a url field.", "messages.content.image_url");
                    }

                    var imageUrl = RequiredString(image, "url");
                    var imageInput = new JsonObject { ["type"] = "input_image", ["image_url"] = imageUrl };
                    if (image.TryGetProperty("detail", out var detail))
                    {
                        imageInput["detail"] = Clone(detail);
                    }

                    result.Add(imageInput);
                    break;
                case "video_url":
                    if (isAssistant)
                    {
                        throw Unsupported("Assistant history cannot contain video input content.", "messages.content.type");
                    }
                    ValidateVideoFields(part, "messages.content", "type", "video_url", "cache_control");
                    if (!part.TryGetProperty("video_url", out var video) || video.ValueKind != JsonValueKind.Object)
                    {
                        throw Unsupported("video_url must be an object with a url field.", "messages.content.video_url");
                    }
                    ValidateVideoFields(video, "messages.content.video_url", "url");
                    result.Add(new JsonObject { ["type"] = "input_video", ["video_url"] = RequiredString(video, "url") });
                    break;
                case "input_image":
                    result.Add(Clone(part));
                    break;
                default:
                    throw Unsupported($"Content part '{type}' is not supported by the first protocol adapter.", "messages.content.type");
            }
            OpenAiPromptCachePolicy.CopyBreakpoint(part, result[^1]!.AsObject());
        }

        return result;
    }

    private static void ValidateVideoFields(JsonElement value, string parameter, params string[] allowed)
    {
        foreach (var property in value.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                throw Unsupported($"Video parameter '{property.Name}' has no safe protocol mapping.", $"{parameter}.{property.Name}");
            }
        }
    }

    private static string ConvertToolOutput(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var text = new System.Text.StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && ReadString(part, "text") is { } value)
                {
                    text.Append(value);
                }
            }

            return text.ToString();
        }

        return content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? string.Empty : content.GetRawText();
    }

    private static JsonArray ConvertTools(JsonElement tools)
    {
        if (tools.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("tools must be an array.", "tools");
        }

        var result = new JsonArray();
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object || !string.Equals(ReadString(tool, "type"), "function", StringComparison.OrdinalIgnoreCase))
            {
                throw Unsupported("Only function tools can be adapted in the first phase.", "tools.type");
            }

            if (!tool.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("A function tool must contain a function object.", "tools.function");
            }

            var converted = new JsonObject
            {
                ["type"] = "function",
                ["name"] = RequiredString(function, "name")
            };
            CopyOptional(function, converted, "description", "parameters", "strict");
            result.Add(converted);
        }

        return result;
    }

    private static JsonNode ConvertToolChoice(JsonElement choice)
    {
        if (choice.ValueKind == JsonValueKind.String)
        {
            var value = choice.GetString();
            return value is "none" or "auto" or "required"
                ? JsonValue.Create(value)!
                : throw Unsupported($"tool_choice '{value}' is not supported.", "tool_choice");
        }

        if (choice.ValueKind == JsonValueKind.Object &&
            string.Equals(ReadString(choice, "type"), "function", StringComparison.OrdinalIgnoreCase) &&
            choice.TryGetProperty("function", out var function))
        {
            return new JsonObject { ["type"] = "function", ["name"] = RequiredString(function, "name") };
        }

        throw Unsupported("Only none, auto, required, or a named function tool_choice is supported.", "tool_choice");
    }

    private static JsonObject ConvertResponseFormat(JsonElement responseFormat)
    {
        if (responseFormat.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("response_format must be an object.", "response_format");
        }

        return ReadString(responseFormat, "type") switch
        {
            "text" => new JsonObject { ["type"] = "text" },
            "json_object" => new JsonObject { ["type"] = "json_object" },
            "json_schema" => ConvertJsonSchemaFormat(responseFormat),
            _ => throw Unsupported("The response_format type is not supported.", "response_format.type")
        };
    }

    private static JsonObject ConvertResponsesFormatToChat(JsonElement format)
    {
        if (format.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("text.format must be an object.", "text.format");
        }

        return ReadString(format, "type") switch
        {
            "text" => new JsonObject { ["type"] = "text" },
            "json_object" => new JsonObject { ["type"] = "json_object" },
            "json_schema" => ConvertResponsesJsonSchemaToChat(format),
            _ => throw Unsupported("The text.format type is not supported.", "text.format.type")
        };
    }

    private static JsonObject ConvertResponsesJsonSchemaToChat(JsonElement format)
    {
        if (format.TryGetProperty("json_schema", out var nestedSchema) && nestedSchema.ValueKind == JsonValueKind.Object)
        {
            return new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = Clone(nestedSchema)
            };
        }

        if (!format.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("json_schema text.format requires a schema object.", "text.format.schema");
        }

        var converted = new JsonObject();
        CopyOptional(format, converted, "name", "description", "strict");
        converted["schema"] = Clone(schema);
        return new JsonObject
        {
            ["type"] = "json_schema",
            ["json_schema"] = converted
        };
    }

    private static JsonObject ConvertJsonSchemaFormat(JsonElement responseFormat)
    {
        if (!responseFormat.TryGetProperty("json_schema", out var schema) || schema.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("json_schema response_format requires a json_schema object.", "response_format.json_schema");
        }

        var result = new JsonObject { ["type"] = "json_schema" };
        CopyOptional(schema, result, "name", "description", "schema", "strict");
        return result;
    }

    private static void AppendOutputMessage(JsonElement item, System.Text.StringBuilder text)
    {
        if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                string.Equals(ReadString(part, "type"), "output_text", StringComparison.OrdinalIgnoreCase) &&
                ReadString(part, "text") is { } value)
            {
                text.Append(value);
            }
        }
    }

    private static void AppendReasoning(JsonElement item, System.Text.StringBuilder reasoning)
    {
        if (!item.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in summary.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && ReadString(part, "text") is { } value)
            {
                reasoning.Append(value);
            }
        }
    }

    private static JsonObject ConvertFunctionCall(JsonElement item)
    {
        var callId = ReadString(item, "call_id");
        if (string.IsNullOrWhiteSpace(callId))
        {
            callId = ReadString(item, "id");
        }

        if (string.IsNullOrWhiteSpace(callId))
        {
            throw new ProtocolAdapterException(
                "invalid_protocol_parameter",
                "The Responses function_call requires a non-empty call_id or id.",
                "output.call_id");
        }

        var name = ReadString(item, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ProtocolAdapterException(
                "invalid_protocol_parameter",
                "The Responses function_call requires a non-empty name.",
                "output.name");
        }

        var result = new JsonObject
        {
            ["id"] = callId,
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = ReadString(item, "arguments") ?? "{}"
            }
        };
        CopyExtraContent(item, result);
        return result;
    }

    private static void CopyExtraContent(JsonElement source, JsonObject target)
    {
        if (CreateThoughtSignatureExtension(source) is { } extension)
        {
            target["extra_content"] = extension;
        }
    }

    internal static JsonObject? CreateThoughtSignatureExtension(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object ||
            !source.TryGetProperty("extra_content", out var extraContent) ||
            extraContent.ValueKind != JsonValueKind.Object ||
            !extraContent.TryGetProperty("google", out var google) ||
            google.ValueKind != JsonValueKind.Object ||
            !google.TryGetProperty("thought_signature", out var signature) ||
            signature.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(signature.GetString()))
        {
            return null;
        }

        return new JsonObject
        {
            ["google"] = new JsonObject { ["thought_signature"] = signature.GetString() }
        };
    }

    private static JsonObject? ConvertUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new JsonObject();
        CopyRenamedInt(usage, result, "input_tokens", "prompt_tokens");
        CopyRenamedInt(usage, result, "output_tokens", "completion_tokens");
        CopyOptional(usage, result, "total_tokens");
        if (usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object &&
            inputDetails.TryGetProperty("cached_tokens", out var cached))
        {
            result["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = Clone(cached) };
        }

        if (usage.TryGetProperty("output_tokens_details", out var outputDetails) && outputDetails.ValueKind == JsonValueKind.Object &&
            outputDetails.TryGetProperty("reasoning_tokens", out var reasoning))
        {
            result["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = Clone(reasoning) };
        }

        return result.Count == 0 ? null : result;
    }

    private static string? ReadIncompleteReason(JsonElement root)
        => root.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? ReadString(details, "reason")
            : null;

    private static void ValidateUnsupportedFields(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is "model" or "messages" or "stream" or "max_completion_tokens" or "max_tokens" or
                "temperature" or "top_p" or "parallel_tool_calls" or "service_tier" or "metadata" or "user" or
                "reasoning_effort" or "response_format" or "tools" or "tool_choice" or "stream_options" or "store" or
                "prompt_cache_key" or "prompt_cache_retention" or "prompt_cache_options")
            {
                continue;
            }

            if (property.Name is "n" or "stop" or "presence_penalty" or "frequency_penalty" or "logit_bias" or
                "logprobs" or "top_logprobs" or "seed" or "modalities" or "audio" or "prediction")
            {
                throw Unsupported($"The Chat Completions parameter '{property.Name}' has no safe Responses mapping yet.", property.Name);
            }

            throw Unsupported($"The Chat Completions parameter '{property.Name}' is not supported by the first protocol adapter.", property.Name);
        }
    }

    private static void CopyOptional(JsonElement source, JsonObject target, params string[] names)
    {
        foreach (var name in names)
        {
            if (source.TryGetProperty(name, out var value))
            {
                target[name] = Clone(value);
            }
        }
    }

    private static void CopyRenamedInt(JsonElement source, JsonObject target, string sourceName, string targetName)
    {
        if (source.TryGetProperty(sourceName, out var value))
        {
            target[targetName] = Clone(value);
        }
    }

    private static JsonDocument ParseObject(string rawJson, string message)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            throw new ProtocolAdapterException("invalid_protocol_payload", message);
        }

        try
        {
            var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw new ProtocolAdapterException("invalid_protocol_payload", message);
            }

            return document;
        }
        catch (JsonException)
        {
            throw new ProtocolAdapterException("invalid_protocol_payload", message, null);
        }
    }

    private static JsonElement RequiredArray(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value
            : throw new ProtocolAdapterException("invalid_protocol_parameter", $"The {name} field must be an array.", name);

    private static string RequiredString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new ProtocolAdapterException("invalid_protocol_parameter", $"The {name} field must be a non-empty string.", name);

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? ReadInt64(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.TryGetInt64(out var result) ? result : null;

    private static bool OptionalBoolean(JsonElement root, string name)
        => !root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.False && value.ValueKind != JsonValueKind.True
            ? false
            : value.GetBoolean();

    private static JsonNode Clone(JsonElement element)
        => JsonNode.Parse(element.GetRawText()) ?? throw new ProtocolAdapterException("invalid_protocol_payload", "A JSON value could not be cloned.");

    private static ProtocolAdapterException Unsupported(string message, string? parameter)
        => new("unsupported_protocol_parameter", message, parameter);
}

