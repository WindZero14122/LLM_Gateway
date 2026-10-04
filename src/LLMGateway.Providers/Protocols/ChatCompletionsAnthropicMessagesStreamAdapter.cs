using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Usage;

namespace LLMGateway.Providers.Protocols;

public sealed class ChatCompletionsAnthropicMessagesStreamAdapter
{
    private readonly string _model;
    private readonly string _messageId = "msg_adapted_" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<int, ToolState> _tools = [];
    private bool _started;
    private bool _finished;
    private bool _textBlockStarted;
    private int _nextBlockIndex;
    private int? _textBlockIndex;
    private string? _pendingFinishReason;

    public ChatCompletionsAnthropicMessagesStreamAdapter(string downstreamModelId)
        => _model = string.IsNullOrWhiteSpace(downstreamModelId) ? throw new ArgumentException("A model is required.", nameof(downstreamModelId)) : downstreamModelId;

    public UsageTokens Tokens { get; private set; } = UsageTokens.Unknown;
    public bool HasError { get; private set; }
    public bool Completed { get; private set; }
    public bool HasPendingFinishReason => _pendingFinishReason is not null;

    public IReadOnlyList<ServerSentEvent> Start()
    {
        if (_started) return [];
        _started = true;
        var message = new JsonObject { ["id"] = _messageId, ["type"] = "message", ["role"] = "assistant", ["model"] = _model, ["content"] = new JsonArray(), ["stop_reason"] = null, ["stop_sequence"] = null, ["usage"] = Tokens == UsageTokens.Unknown ? new JsonObject() : AnthropicMessagesProtocolAdapter.AnthropicUsageFromTokens(Tokens) };
        return [Event("message_start", new JsonObject { ["type"] = "message_start", ["message"] = message })];
    }

    public IReadOnlyList<ServerSentEvent> Convert(ServerSentEvent upstream)
    {
        if (Completed) return [];
        if (upstream.IsDone) return Complete();
        var output = new List<ServerSentEvent>();
        try
        {
            using var doc = JsonDocument.Parse(upstream.Data);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                return Fail(ReadString(error, "message") ?? "The upstream Chat Completions request failed.");
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object) Tokens = OpenAiUsageParser.Parse(root);
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    output.AddRange(Start());
                    if (ReadString(delta, "content") is { Length: > 0 } text) AppendText(text, output);
                    if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                        foreach (var call in calls.EnumerateArray()) AppendTool(call, output);
                    if (ReadString(delta, "reasoning_content") is { Length: > 0 }) return Fail("Chat reasoning_content cannot be represented as Anthropic thinking without a valid signature.");
                }
                if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String && finish.GetString() is { } reason)
                {
                    _pendingFinishReason = reason;
                }
            }
        }
        catch (JsonException) { return Fail("The upstream Chat Completions stream contained invalid JSON."); }
        return output;
    }

    public IReadOnlyList<ServerSentEvent> Complete()
        => _finished ? [] : _pendingFinishReason is { } reason
            ? Finish(MapStop(reason))
            : Fail("The Chat Completions stream ended without a finish_reason.");

    private void AppendText(string text, List<ServerSentEvent> output)
    {
        if (!_textBlockStarted)
        {
            _textBlockStarted = true; _textBlockIndex = _nextBlockIndex++;
            output.Add(Event("content_block_start", new JsonObject { ["type"] = "content_block_start", ["index"] = _textBlockIndex.Value, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = string.Empty } }));
        }
        output.Add(Event("content_block_delta", new JsonObject { ["type"] = "content_block_delta", ["index"] = _textBlockIndex!.Value, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text } }));
    }

    private void AppendTool(JsonElement call, List<ServerSentEvent> output)
    {
        var index = call.TryGetProperty("index", out var indexValue) && indexValue.TryGetInt32(out var parsed) ? parsed : _tools.Count;
        if (!_tools.TryGetValue(index, out var state)) _tools[index] = state = new ToolState(_nextBlockIndex++);
        if (ReadString(call, "id") is { Length: > 0 } id) state.Id = id;
        if (call.TryGetProperty("function", out var fn))
        {
            if (ReadString(fn, "name") is { Length: > 0 } name) state.Name.Append(name);
            if (ReadString(fn, "arguments") is { Length: > 0 } args) state.Arguments.Append(args);
        }
        if (state.Arguments.Length > 0) StartTool(state, output);
        EmitNewArguments(state, output);
    }

    private static void StartTool(ToolState state, List<ServerSentEvent> output)
    {
        if (state.Started || string.IsNullOrWhiteSpace(state.Id) || state.Name.Length == 0) return;
        state.Started = true;
        output.Add(Event("content_block_start", new JsonObject { ["type"] = "content_block_start", ["index"] = state.BlockIndex, ["content_block"] = new JsonObject { ["type"] = "tool_use", ["id"] = state.Id, ["name"] = state.Name.ToString(), ["input"] = new JsonObject() } }));
    }

    private static void EmitNewArguments(ToolState state, List<ServerSentEvent> output)
    {
        if (!state.Started) return;
        var arguments = state.Arguments.ToString();
        if (arguments.Length > state.EmittedLength)
        {
            var delta = arguments[state.EmittedLength..]; state.EmittedLength = arguments.Length;
            output.Add(Event("content_block_delta", new JsonObject { ["type"] = "content_block_delta", ["index"] = state.BlockIndex, ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = delta } }));
        }
    }

    private IReadOnlyList<ServerSentEvent> Finish(string reason)
    {
        if (_finished) return [];
        if (_tools.Values.Any(static tool => string.IsNullOrWhiteSpace(tool.Id) || tool.Name.Length == 0)) return Fail("A streamed tool call ended without an id or name.");
        if (_tools.Values.Any(static tool => !HasValidArguments(tool))) return Fail("A streamed tool call ended with invalid JSON arguments.");
        _finished = true; Completed = true;
        var output = new List<ServerSentEvent>(); output.AddRange(Start());
        if (_textBlockIndex is { } textIndex) output.Add(Event("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = textIndex }));
        foreach (var tool in _tools.Values.OrderBy(static x => x.BlockIndex))
        {
            StartTool(tool, output);
            EmitNewArguments(tool, output);
            output.Add(Event("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = tool.BlockIndex }));
        }
        output.Add(Event("message_delta", new JsonObject { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = reason, ["stop_sequence"] = null }, ["usage"] = AnthropicMessagesProtocolAdapter.AnthropicUsageFromTokens(Tokens) }));
        output.Add(Event("message_stop", new JsonObject { ["type"] = "message_stop" }));
        return output;
    }

    private IReadOnlyList<ServerSentEvent> Fail(string message)
    {
        if (Completed) return [];
        HasError = true; Completed = true; _finished = true;
        var output = new List<ServerSentEvent>();
        var anthropic = AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError(string.Empty, message);
        using var doc = JsonDocument.Parse(anthropic);
        output.Add(Event("error", JsonNode.Parse(doc.RootElement.GetRawText())!));
        return output;
    }

    private static string MapStop(string reason) => AnthropicMessagesProtocolAdapter.MapChatFinishReasonToAnthropic(reason);
    private static bool HasValidArguments(ToolState tool)
    {
        if (tool.Arguments.Length == 0) return true;
        try
        {
            using var document = JsonDocument.Parse(tool.Arguments.ToString());
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }
    private static ServerSentEvent Event(string name, JsonNode data) => new(data.ToJsonString(), name);
    private static string? ReadString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private sealed class ToolState(int blockIndex)
    {
        public int BlockIndex { get; } = blockIndex;
        public string? Id { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
        public int EmittedLength { get; set; }
        public bool Started { get; set; }
    }
}
