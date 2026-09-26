using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Usage;

namespace LLMGateway.Providers.Protocols;

/// <summary>Converts Chat Completions SSE chunks to the Responses event stream.</summary>
public sealed class ChatCompletionsResponsesStreamAdapter
{
    private readonly string _model;
    private string _responseId = "resp-adapted-" + Guid.NewGuid().ToString("N");
    private readonly List<JsonObject> _output = [];
    private readonly Dictionary<int, JsonObject> _toolCalls = [];
    private readonly JsonArray _textParts = [];
    private bool _started;
    private bool _finished;
    private bool _messageAdded;

    public ChatCompletionsResponsesStreamAdapter(string model)
    {
        _model = string.IsNullOrWhiteSpace(model) ? throw new ArgumentException("A model is required.", nameof(model)) : model;
    }

    public UsageTokens Tokens { get; private set; } = UsageTokens.Unknown;

    public bool HasError { get; private set; }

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
            if (root.TryGetProperty("error", out var error))
            {
                result.Add(Failure(ReadString(error, "message") ?? "The upstream Chat Completions request failed."));
                return result;
            }

            CaptureUsage(root);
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
                // Register the message item only once the upstream actually
                // streams text. Upstreams such as DeepSeek and SiliconFlow open
                // with `content: null`, and publishing a message item then would
                // produce an empty assistant item ahead of a function call - a
                // turn shape the first-party platform never returns.
                if (ReadString(delta, "content") is { Length: > 0 } content)
                {
                    EnsureMessageAdded(result);
                    _textParts.Add(content);
                    result.Add(new ServerSentEvent(new JsonObject
                    {
                        ["type"] = "response.output_text.delta", ["response_id"] = _responseId,
                        ["item_id"] = _responseId + "-msg", ["output_index"] = 0, ["content_index"] = 0, ["delta"] = content
                    }.ToJsonString(), "response.output_text.delta"));
                }

                if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in toolCalls.EnumerateArray())
                    {
                        ConvertToolCall(call, result);
                    }
                }
            }

            if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String && finish.GetString() is not null)
            {
                result.AddRange(Complete(finish.GetString()));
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
        _finished = true;
        if (_messageAdded)
        {
            var message = _output.FirstOrDefault(static item => string.Equals(item["type"]?.GetValue<string>(), "message", StringComparison.Ordinal));
            if (message is not null)
            {
                message["status"] = "completed";
                message["content"] = _textParts;
            }
        }

        foreach (var toolCall in _toolCalls.Values)
        {
            toolCall["status"] = "completed";
        }

        var response = ResponseObject(finishReason is "length" or "content_filter" ? "incomplete" : "completed");
        response["output"] = new JsonArray(_output.Select(static item => item.DeepClone()).ToArray());
        if (finishReason is "length" or "content_filter") response["incomplete_details"] = new JsonObject { ["reason"] = finishReason };
        if (ConvertUsage(Tokens) is { } usage) response["usage"] = usage;
        return [new ServerSentEvent(new JsonObject { ["type"] = "response.completed", ["response"] = response }.ToJsonString(), "response.completed")];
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
    private void EnsureMessageAdded(List<ServerSentEvent> output)
    {
        if (_messageAdded)
        {
            return;
        }

        _messageAdded = true;
        var item = new JsonObject
        {
            ["type"] = "message",
            ["id"] = _responseId + "-msg",
            ["status"] = "in_progress",
            ["role"] = "assistant",
            ["content"] = new JsonArray(),
        };
        _output.Add(item);
        output.Add(new ServerSentEvent(new JsonObject
        {
            ["type"] = "response.output_item.added",
            ["response_id"] = _responseId,
            ["output_index"] = _output.Count - 1,
            ["item"] = item.DeepClone(),
        }.ToJsonString(), "response.output_item.added"));
    }

    private void ConvertToolCall(JsonElement call, List<ServerSentEvent> output)
    {
        var index = call.TryGetProperty("index", out var indexElement) && indexElement.TryGetInt32(out var parsed) ? parsed : _toolCalls.Count;
        if (!_toolCalls.TryGetValue(index, out var item))
        {
            var function = call.TryGetProperty("function", out var functionElement) ? functionElement : default;
            var callId = ReadString(call, "id") ?? _responseId + "-call-" + index;
            item = new JsonObject
            {
                ["type"] = "function_call", ["id"] = callId, ["call_id"] = callId,
                ["name"] = ReadString(function, "name") ?? string.Empty, ["arguments"] = string.Empty, ["status"] = "in_progress"
            };
            _toolCalls[index] = item;
            _output.Add(item);
            output.Add(new ServerSentEvent(new JsonObject
            {
                ["type"] = "response.output_item.added", ["response_id"] = _responseId,
                ["output_index"] = _output.Count - 1, ["item"] = item.DeepClone()
            }.ToJsonString(), "response.output_item.added"));
        }

        if (call.TryGetProperty("function", out var functionPart) && ReadString(functionPart, "arguments") is { Length: > 0 } arguments)
        {
            item["arguments"] = (item["arguments"]?.GetValue<string>() ?? string.Empty) + arguments;
            output.Add(new ServerSentEvent(new JsonObject
            {
                ["type"] = "response.function_call_arguments.delta", ["response_id"] = _responseId,
                ["item_id"] = item["id"]?.GetValue<string>(), ["output_index"] = _output.Count - 1, ["delta"] = arguments
            }.ToJsonString(), "response.function_call_arguments.delta"));
        }
    }

    private ServerSentEvent Failure(string message)
    {
        _finished = true;
        HasError = true;
        var response = ResponseObject("failed");
        response["error"] = new JsonObject { ["message"] = message, ["code"] = "upstream_chat_completions_failed" };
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
}
