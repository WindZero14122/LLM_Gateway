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
    private string? _responseId;
    private bool _started;
    private bool _hasToolCall;
    private bool _finished;

    public ResponsesChatCompletionStreamAdapter(string model)
    {
        _model = string.IsNullOrWhiteSpace(model) ? throw new ArgumentException("A model is required.", nameof(model)) : model;
    }

    public UsageTokens Tokens { get; private set; } = UsageTokens.Unknown;

    public bool HasError { get; private set; }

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
            output.AddRange(Finish(null));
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
                        var index = EnsureToolIndex(root);
                        _hasToolCall = true;
                        output.Add(Chunk(new JsonObject
                        {
                            ["tool_calls"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["index"] = index,
                                    ["function"] = new JsonObject { ["arguments"] = argumentsDelta }
                                }
                            }
                        }, null));
                    }

                    break;
                case "response.completed":
                    output.AddRange(Finish(ReadNestedElement(root, "response")));
                    break;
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

    public IEnumerable<ServerSentEvent> Complete()
    {
        if (_finished)
        {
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

        var index = EnsureToolIndex(item.Value);
        _hasToolCall = true;
        var function = new JsonObject();
        if (ReadString(item.Value, "name") is { } name)
        {
            function["name"] = name;
        }

        yield return Chunk(new JsonObject
        {
            ["tool_calls"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = index,
                    ["id"] = ReadString(item.Value, "call_id") ?? ReadString(item.Value, "id"),
                    ["type"] = "function",
                    ["function"] = function
                }
            }
        }, null);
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
            Tokens = OpenAiUsageParser.Parse(responseElement);
        }

        _finished = true;
        yield return Chunk(new JsonObject(), _hasToolCall ? "tool_calls" : "stop");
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
        var chunk = new JsonObject
        {
            ["id"] = _responseId ?? _fallbackId,
            ["object"] = "chat.completion.chunk",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = _model,
            ["choices"] = new JsonArray { choice }
        };
        return new ServerSentEvent(chunk.ToJsonString());
    }

    private int EnsureToolIndex(JsonElement root)
    {
        var key = ReadString(root, "call_id") ?? ReadString(root, "item_id") ?? ReadString(root, "id") ?? "tool-0";
        if (!_toolIndexes.TryGetValue(key, out var index))
        {
            index = _toolIndexes.Count;
            _toolIndexes[key] = index;
        }

        return index;
    }

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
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
}
