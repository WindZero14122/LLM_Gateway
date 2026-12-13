using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;

namespace LLMGateway.Providers.Protocols;

/// <summary>
/// Converts the text and function-call subset of Responses SSE events into
/// Chat Completions chunks. The state is kept per downstream request.
/// </summary>
public sealed class ResponsesChatCompletionStreamAdapter
{
    private readonly string _model;
    private readonly string _fallbackId = "chatcmpl-adapted-" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, int> _toolIndexes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ToolCallState> _toolCalls = [];
    private readonly Dictionary<int, int> _responseOutputIndexes = [];
    private string? _responseId;
    private bool _started;
    private bool _hasToolCall;
    private bool _finished;
    private readonly bool _requireTrustedTerminal;
    private readonly bool _includeUsage;
    private readonly long _created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public ResponsesChatCompletionStreamAdapter(string model, bool requireTrustedTerminal = false, bool includeUsage = false)
    {
        _model = string.IsNullOrWhiteSpace(model) ? throw new ArgumentException("A model is required.", nameof(model)) : model;
        _requireTrustedTerminal = requireTrustedTerminal;
        _includeUsage = includeUsage;
    }

    public UsageTokens Tokens { get; private set; } = UsageTokens.Unknown;

    public bool HasError { get; private set; }

    public bool? EndTurn { get; private set; }

    public IReadOnlyList<ServerSentEvent> Start()
    {
        if (_started)
        {
            return Array.Empty<ServerSentEvent>();
        }

        _started = true;
        return [Chunk(new JsonObject { ["role"] = "assistant" }, null)];
    }

    public IReadOnlyList<ServerSentEvent> Convert(ServerSentEvent upstream)
    {
        var output = new List<ServerSentEvent>();
        if (_finished)
        {
            return output;
        }

        output.AddRange(Start());

        if (upstream.IsDone)
        {
            output.AddRange(Complete());
            return output;
        }

        try
        {
            using var document = JsonDocument.Parse(upstream.Data);
            var root = document.RootElement;
            var type = ReadString(root, "type") ?? upstream.Event;
            switch (type)
            {
                case "response.created":
                case "response.in_progress":
                    _responseId = ReadString(root, "id") ?? ReadNestedString(root, "response", "id") ?? _responseId;
                    break;
                case "response.output_text.delta":
                    if (ReadString(root, "delta") is { } text && text.Length > 0)
                    {
                        output.Add(Chunk(new JsonObject { ["content"] = text }, null));
                    }

                    break;
                case "response.output_item.added":
                    output.AddRange(ConvertOutputItemAdded(root));
                    break;
                case "response.function_call_arguments.delta":
                    if (ReadString(root, "delta") is { } argumentsDelta && argumentsDelta.Length > 0)
                    {
                        var toolCall = ResolveToolCall(root, null);
                        toolCall.Arguments.Append(argumentsDelta);
                        _hasToolCall = true;
                        output.AddRange(EmitReadyToolCall(toolCall));
                    }

                    break;
                case "response.function_call_arguments.done":
                    output.AddRange(ConvertFunctionCallArgumentsDone(root));
                    break;
                case "response.output_item.done":
                    output.AddRange(ConvertOutputItemDone(root));
                    break;
                case "response.completed":
                    var completed = ReadNestedElement(root, "response");
                    if ((_requireTrustedTerminal && completed is null) || !IsSuccessful(root) ||
                        (completed is { } payload && !IsSuccessful(payload)))
                    {
                        output.AddRange(Failure("The upstream Responses completion was not successful."));
                        break;
                    }
                    output.AddRange(Finish(completed));
                    break;
                case "error":
                case "response.failed":
                case "response.incomplete":
                    output.AddRange(Failure(root));
                    break;
            }
        }
        catch (JsonException)
        {
            output.AddRange(Failure("The upstream Responses stream contained invalid JSON."));
        }

        return output;
    }

    private static bool IsSuccessful(JsonElement value)
        => value.ValueKind == JsonValueKind.Object &&
           (!value.TryGetProperty("status", out var status) || status.ValueKind == JsonValueKind.String && status.ValueEquals("completed")) &&
           (!value.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null);

    public IEnumerable<ServerSentEvent> Complete()
    {
        if (_finished)
        {
            yield break;
        }

        if (_requireTrustedTerminal)
        {
            foreach (var item in Failure("The upstream Responses stream ended without a terminal completed event."))
            {
                yield return item;
            }
            yield break;
        }

        foreach (var item in Finish(null))
        {
            yield return item;
        }
    }

    private IEnumerable<ServerSentEvent> ConvertOutputItemAdded(JsonElement root)
    {
        var item = ReadNestedElement(root, "item");
        if (item is null || !string.Equals(ReadString(item.Value, "type"), "function_call", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var toolCall = ResolveToolCall(root, item.Value);
        _hasToolCall = true;
        if (ReadString(item.Value, "arguments") is { } arguments && arguments.Length > 0)
        {
            toolCall.Arguments.Append(arguments);
        }

        foreach (var @event in EmitReadyToolCall(toolCall))
        {
            yield return @event;
        }
    }

    private IEnumerable<ServerSentEvent> ConvertFunctionCallArgumentsDone(JsonElement root)
    {
        var toolCall = ResolveToolCall(root, null);
        _hasToolCall = true;
        if (ReadString(root, "arguments") is { } arguments && !SetFinalArguments(toolCall, arguments, out var error))
        {
            foreach (var @event in Failure(error!))
            {
                yield return @event;
            }

            yield break;
        }

        foreach (var @event in EmitReadyToolCall(toolCall))
        {
            yield return @event;
        }
    }

    private IEnumerable<ServerSentEvent> ConvertOutputItemDone(JsonElement root)
    {
        var item = ReadNestedElement(root, "item");
        if (item is null || !string.Equals(ReadString(item.Value, "type"), "function_call", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var toolCall = ResolveToolCall(root, item.Value);
        _hasToolCall = true;
        if (ReadString(item.Value, "arguments") is { } arguments && !SetFinalArguments(toolCall, arguments, out var error))
        {
            foreach (var @event in Failure(error!))
            {
                yield return @event;
            }

            yield break;
        }

        if (!HasToolMetadata(toolCall))
        {
            foreach (var @event in Failure(MissingToolMetadataMessage(toolCall)))
            {
                yield return @event;
            }

            yield break;
        }

        foreach (var @event in EmitReadyToolCall(toolCall))
        {
            yield return @event;
        }
    }

    private IEnumerable<ServerSentEvent> Finish(JsonElement? response)
    {
        if (_finished)
        {
            yield break;
        }

        if (response is { } responseElement)
        {
            _responseId = ReadString(responseElement, "id") ?? _responseId;
        }

        foreach (var toolCall in _toolCalls.Values.OrderBy(static call => call.Index))
        {
            if (!HasToolMetadata(toolCall))
            {
                foreach (var @event in Failure(MissingToolMetadataMessage(toolCall)))
                {
                    yield return @event;
                }

                yield break;
            }

            foreach (var @event in EmitReadyToolCall(toolCall))
            {
                yield return @event;
            }
        }

        _finished = true;
        if (response is { } completed)
        {
            Tokens = OpenAiUsageParser.Parse(completed);
            if (completed.TryGetProperty("end_turn", out var endTurn) && endTurn.ValueKind is JsonValueKind.True or JsonValueKind.False)
                EndTurn = endTurn.GetBoolean();
        }
        yield return Chunk(new JsonObject(), _hasToolCall ? "tool_calls" : "stop");
        if (_includeUsage && OpenAiProtocolAdapter.ToChatUsage(Tokens) is { } usage)
            yield return CreateChunk(new JsonArray(), usage);
        yield return new ServerSentEvent("[DONE]");
    }

    private IEnumerable<ServerSentEvent> Failure(JsonElement root)
    {
        var error = ReadNestedElement(root, "error");
        var message = error is { } errorElement
            ? ReadString(errorElement, "message") ?? "The upstream Responses request failed."
            : "The upstream Responses request failed.";
        foreach (var item in Failure(message))
        {
            yield return item;
        }
    }

    private IEnumerable<ServerSentEvent> Failure(string message)
    {
        if (_finished)
        {
            yield break;
        }

        _finished = true;
        HasError = true;
        var error = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["message"] = message,
                ["type"] = "upstream_error",
                ["code"] = "upstream_responses_failed"
            }
        };
        yield return new ServerSentEvent(error.ToJsonString(), "error");
        yield return new ServerSentEvent("[DONE]");
    }

    private ServerSentEvent Chunk(JsonObject delta, string? finishReason)
    {
        var choice = new JsonObject
        {
            ["index"] = 0,
            ["delta"] = delta,
            ["finish_reason"] = finishReason
        };
        return CreateChunk(new JsonArray(choice), null);
    }

    private ServerSentEvent CreateChunk(JsonArray choices, JsonObject? usage)
    {
        var chunk = new JsonObject
        {
            ["id"] = _responseId ?? _fallbackId,
            ["object"] = "chat.completion.chunk",
            ["created"] = _created,
            ["model"] = _model,
            ["choices"] = choices
        };
        if (_includeUsage) chunk["usage"] = usage;
        return new ServerSentEvent(chunk.ToJsonString());
    }

    private ToolCallState ResolveToolCall(JsonElement root, JsonElement? item)
    {
        var outputIndex = ReadInt32(root, "output_index");
        var identifiers = new[]
        {
            ReadNonEmptyString(root, "call_id"),
            ReadNonEmptyString(root, "item_id"),
            item is { } itemElement ? ReadNonEmptyString(itemElement, "call_id") : null,
            item is { } itemWithId ? ReadNonEmptyString(itemWithId, "id") : null
        };

        ToolCallState? state = null;
        if (outputIndex is { } responseIndex && _responseOutputIndexes.TryGetValue(responseIndex, out var knownIndex))
        {
            state = _toolCalls[knownIndex];
        }

        if (state is null)
        {
            foreach (var identifier in identifiers.Where(static value => value is not null))
            {
                if (_toolIndexes.TryGetValue(identifier!, out var index) && _toolCalls.TryGetValue(index, out state))
                {
                    break;
                }
            }
        }

        if (state is null && outputIndex is null && identifiers.All(static value => value is null))
        {
            state = _toolCalls.Values.SingleOrDefault(static call => !call.MetadataEmitted && call.ResponseOutputIndex is null);
        }

        if (state is null)
        {
            state = new ToolCallState(_toolCalls.Count);
            _toolCalls[state.Index] = state;
        }

        if (outputIndex is { } newResponseIndex)
        {
            state.ResponseOutputIndex = newResponseIndex;
            _responseOutputIndexes[newResponseIndex] = state.Index;
        }

        state.ItemId = ReadNonEmptyString(root, "item_id") ?? state.ItemId;
        state.CallId = ReadNonEmptyString(root, "call_id") ?? state.CallId;
        if (item is { } functionCallItem)
        {
            state.ItemId = ReadNonEmptyString(functionCallItem, "id") ?? state.ItemId;
            state.CallId = ReadNonEmptyString(functionCallItem, "call_id") ?? state.CallId;
            state.Name = ReadNonEmptyString(functionCallItem, "name") ?? state.Name;
            if (OpenAiProtocolAdapter.CreateThoughtSignatureExtension(functionCallItem) is { } extension)
            {
                state.ExtraContent = extension;
            }
        }

        foreach (var identifier in new[] { state.ItemId, state.CallId }.Where(static value => value is not null))
        {
            _toolIndexes[identifier!] = state.Index;
        }

        return state;
    }

    private IEnumerable<ServerSentEvent> EmitReadyToolCall(ToolCallState toolCall)
    {
        if (!HasToolMetadata(toolCall))
        {
            yield break;
        }

        if (!toolCall.MetadataEmitted)
        {
            toolCall.MetadataEmitted = true;
            var call = new JsonObject
            {
                ["index"] = toolCall.Index,
                ["id"] = toolCall.CallId ?? toolCall.ItemId,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = toolCall.Name }
            };
            if (toolCall.ExtraContent is not null)
            {
                call["extra_content"] = toolCall.ExtraContent.DeepClone();
                toolCall.ExtraContentEmitted = true;
            }

            yield return Chunk(new JsonObject { ["tool_calls"] = new JsonArray(call) }, null);
        }
        else if (toolCall.ExtraContent is not null && !toolCall.ExtraContentEmitted)
        {
            toolCall.ExtraContentEmitted = true;
            yield return Chunk(new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = toolCall.Index,
                    ["id"] = toolCall.CallId ?? toolCall.ItemId,
                    ["type"] = "function",
                    ["extra_content"] = toolCall.ExtraContent.DeepClone()
                })
            }, null);
        }

        var arguments = toolCall.Arguments.ToString();
        if (toolCall.EmittedArgumentLength < arguments.Length)
        {
            var delta = arguments[toolCall.EmittedArgumentLength..];
            toolCall.EmittedArgumentLength = arguments.Length;
            yield return Chunk(new JsonObject
            {
                ["tool_calls"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["index"] = toolCall.Index,
                        ["function"] = new JsonObject { ["arguments"] = delta }
                    }
                }
            }, null);
        }
    }

    private static bool HasToolMetadata(ToolCallState toolCall)
        => !string.IsNullOrWhiteSpace(toolCall.Name) &&
           !string.IsNullOrWhiteSpace(toolCall.CallId ?? toolCall.ItemId);

    private static string MissingToolMetadataMessage(ToolCallState toolCall)
        => $"Responses function_call at output index {toolCall.ResponseOutputIndex?.ToString() ?? "unknown"} is missing a non-empty name and call_id/id.";

    private static bool SetFinalArguments(ToolCallState toolCall, string arguments, out string? error)
    {
        error = null;
        var current = toolCall.Arguments.ToString();
        if (current.Length == 0)
        {
            toolCall.Arguments.Append(arguments);
            return true;
        }

        if (string.Equals(current, arguments, StringComparison.Ordinal))
        {
            return true;
        }

        if (arguments.StartsWith(current, StringComparison.Ordinal))
        {
            toolCall.Arguments.Append(arguments[current.Length..]);
            return true;
        }

        error = $"Responses function_call arguments for tool index {toolCall.Index} were inconsistent between delta and done events.";
        return false;
    }

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadNonEmptyString(JsonElement root, string name)
    {
        var value = ReadString(root, name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? ReadInt32(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.TryGetInt32(out var result)
            ? result
            : null;

    private static string? ReadNestedString(JsonElement root, string objectName, string propertyName)
    {
        var nested = ReadNestedElement(root, objectName);
        return nested is { } element ? ReadString(element, propertyName) : null;
    }

    private static JsonElement? ReadNestedElement(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Object
            ? element
            : null;

    private sealed class ToolCallState(int index)
    {
        public int Index { get; } = index;
        public int? ResponseOutputIndex { get; set; }
        public string? ItemId { get; set; }
        public string? CallId { get; set; }
        public string? Name { get; set; }
        public JsonObject? ExtraContent { get; set; }
        public StringBuilder Arguments { get; } = new();
        public int EmittedArgumentLength { get; set; }
        public bool MetadataEmitted { get; set; }
        public bool ExtraContentEmitted { get; set; }
    }
}
