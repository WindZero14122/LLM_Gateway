using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Usage;

namespace LLMGateway.Providers.Protocols;

public sealed class AnthropicMessagesChatCompletionsStreamAdapter
{
    private readonly string _model;
    private readonly string _fallbackId = "chatcmpl-anthropic-" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<int, ToolState> _tools = [];
    private string? _id;
    private int? _finishReason;
    private bool _started;
    private bool _sawMessageDelta;
    private bool _hasStopReason;

    public AnthropicMessagesChatCompletionsStreamAdapter(string downstreamModelId)
        => _model = string.IsNullOrWhiteSpace(downstreamModelId) ? throw new ArgumentException("A model is required.", nameof(downstreamModelId)) : downstreamModelId;

    public UsageTokens Tokens { get; private set; } = UsageTokens.Unknown;
    public bool HasError { get; private set; }
    public bool Completed { get; private set; }

    public IReadOnlyList<ServerSentEvent> Start()
    {
        if (_started) return [];
        _started = true;
        return [Chunk(new JsonObject { ["role"] = "assistant" }, null)];
    }

    public IReadOnlyList<ServerSentEvent> Convert(ServerSentEvent upstream)
    {
        if (Completed) return [];
        var output = new List<ServerSentEvent>();
        if (upstream.IsDone) return Fail("The Anthropic stream ended without message_stop.");
        try
        {
            using var doc = JsonDocument.Parse(upstream.Data);
            var root = doc.RootElement;
            var type = ReadString(root, "type") ?? upstream.Event;
            if (type == "error") return Fail(AnthropicMessagesProtocolAdapter.AnthropicErrorToOpenAiError(upstream.Data));
            switch (type)
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var message))
                    {
                        _id = ReadString(message, "id") ?? _id;
                        if (message.TryGetProperty("usage", out var usage)) Tokens = AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(Tokens, AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage));
                    }
                    output.AddRange(Start());
                    break;
                case "content_block_start":
                    output.AddRange(Start());
                    ConvertBlockStart(root, output);
                    break;
                case "content_block_delta":
                    output.AddRange(Start());
                    ConvertDelta(root, output);
                    break;
                case "message_delta":
                    _sawMessageDelta = true;
                    if (root.TryGetProperty("usage", out var deltaUsage)) Tokens = AnthropicMessagesProtocolAdapter.MergeAnthropicUsage(Tokens, AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(deltaUsage));
                    if (root.TryGetProperty("delta", out var delta))
                    {
                        var stopReason = ReadString(delta, "stop_reason");
                        if (!string.IsNullOrWhiteSpace(stopReason))
                        {
                            _hasStopReason = true;
                            if (_finishReason is null)
                            {
                                _finishReason = MapFinish(stopReason);
                                output.Add(Chunk(new JsonObject(), _finishReason));
                            }
                        }
                    }
                    break;
                case "message_stop":
                    if (!_sawMessageDelta || !_hasStopReason) return Fail("The Anthropic stream ended without message_delta.stop_reason.");
                    Completed = true;
                    output.Add(new ServerSentEvent("[DONE]"));
                    break;
            }
        }
        catch (JsonException) { return Fail("The Anthropic stream contained invalid JSON."); }
        return output;
    }

    public IReadOnlyList<ServerSentEvent> Complete()
        => Completed ? [] : Fail("The Anthropic stream ended without message_stop.");

    private void ConvertBlockStart(JsonElement root, List<ServerSentEvent> output)
    {
        var index = ReadInt(root, "index");
        if (!root.TryGetProperty("content_block", out var block)) return;
        var type = ReadString(block, "type");
        if (type == "tool_use")
        {
            var id = ReadString(block, "id"); var name = ReadString(block, "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) { output.AddRange(Fail("Anthropic tool_use is missing its id or name.")); return; }
            _tools[index] = new ToolState(id, name);
            output.Add(Chunk(new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = index, ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = string.Empty } }) }, null));
        }
        else if (type is not ("text" or "thinking"))
            output.AddRange(Fail($"Anthropic content block '{type ?? "unknown"}' cannot be represented in Chat Completions."));
    }

    private void ConvertDelta(JsonElement root, List<ServerSentEvent> output)
    {
        if (!root.TryGetProperty("delta", out var delta)) return;
        switch (ReadString(delta, "type"))
        {
            case "text_delta":
                if (ReadString(delta, "text") is { Length: > 0 } text) output.Add(Chunk(new JsonObject { ["content"] = text }, null));
                break;
            case "thinking_delta":
                if (ReadString(delta, "thinking") is { Length: > 0 } thinking) output.Add(Chunk(new JsonObject { ["reasoning_content"] = thinking }, null));
                break;
            case "signature_delta":
                output.AddRange(Fail("Anthropic thinking signatures cannot be represented in Chat Completions."));
                break;
            case "input_json_delta":
                var index = ReadInt(root, "index");
                if (!_tools.TryGetValue(index, out var tool)) { output.AddRange(Fail("Anthropic input_json_delta has no matching tool_use block.")); return; }
                if (ReadString(delta, "partial_json") is { Length: > 0 } arguments) output.Add(Chunk(new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = index, ["function"] = new JsonObject { ["arguments"] = arguments } }) }, null));
                break;
            default:
                if (ReadString(delta, "type") is { } deltaType)
                    output.AddRange(Fail($"Anthropic delta type '{deltaType}' cannot be represented in Chat Completions."));
                break;
        }
    }

    private IReadOnlyList<ServerSentEvent> Fail(string message)
    {
        if (Completed) return [];
        HasError = true; Completed = true;
        return [new ServerSentEvent(AnthropicMessagesProtocolAdapter.AnthropicErrorToOpenAiError(message, message), "error"), new ServerSentEvent("[DONE]")];
    }

    private ServerSentEvent Chunk(JsonObject delta, object? finish)
    {
        var choice = new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish is null ? null : JsonValue.Create(finish) };
        var chunk = new JsonObject { ["id"] = _id ?? _fallbackId, ["object"] = "chat.completion.chunk", ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["model"] = _model, ["choices"] = new JsonArray(choice) };
        if (Tokens != UsageTokens.Unknown) chunk["usage"] = UsageToOpenAi();
        return new ServerSentEvent(chunk.ToJsonString());
    }

    private JsonObject UsageToOpenAi()
    {
        var result = new JsonObject();
        if (Tokens.InputTokens is { } input) result["prompt_tokens"] = input;
        if (Tokens.OutputTokens is { } output) result["completion_tokens"] = output;
        if (Tokens.TotalTokens is { } total) result["total_tokens"] = total;
        if (Tokens.CachedReadTokens is { } cached) result["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached };
        return result;
    }

    private static int MapFinish(string? reason) => reason switch { "end_turn" or "stop_sequence" => 1, "max_tokens" => 2, "tool_use" => 3, _ => 1 };
    private static string? ReadString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static int ReadInt(JsonElement value, string name) => value.TryGetProperty(name, out var property) && property.TryGetInt32(out var index) ? index : 0;
    private sealed record ToolState(string Id, string Name);
}
