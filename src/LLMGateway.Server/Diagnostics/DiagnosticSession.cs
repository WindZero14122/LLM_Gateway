using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Core.Usage;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server.Diagnostics;

/// <summary>Bounded metadata collected at the point of use, never a post-failure database dump.</summary>
public sealed partial class DiagnosticSession(HttpContext context, IDiagnosticStore store) : IDiagnosticObserver
{
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _configuration = new();
    private readonly List<DiagnosticAttempt> _attempts = [];
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private DateTimeOffset? _failedAt;
    private string _failureStage = "request_validation";
    private string? _errorCode;
    private int _status;
    private bool _truncated;
    private bool _saveAttempted;
    public string TraceId { get; } = "GW-" + Guid.NewGuid().ToString("N");
    public bool Failed { get; private set; }
    public bool Saved { get; private set; }
    public bool ShouldPersist
    {
        get { lock (_sync) return Failed; }
    }
    public bool SawTerminal { get; set; }
    public bool SawStream { get; set; }

    internal static string SafeEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "not_configured";
        // Do not disclose private hosts, tenant-bearing authorities, or arbitrary path segments.
        var path = string.Join("/", uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(12)
            .Select(DiagnosticMetadata.SafeEndpointSegment));
        return uri.Scheme + "://[" + DiagnosticMetadata.Identifier(uri.IdnHost) + "]/" + path;
    }

    public static string Fingerprint(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static int ProtocolAdapterStatus(ProtocolAdapterException exception)
        => exception.Code is "invalid_native_input_item" or "invalid_protocol_payload" or
            "invalid_protocol_parameter" or "invalid_compaction_envelope" or Compatibility.AlibabaTokenPlanResponsesRequestPolicy.InvalidCallIdCode
            ? StatusCodes.Status400BadRequest
            : StatusCodes.Status409Conflict;


    public void Set(string name, object? value)
    {
        if (DiagnosticMetadata.TryProject(name, value, out var key, out var projected))
            SetProjected(key, projected);
    }

    private void SetProjected(string name, string value)
    {
        lock (_sync)
        {
            if (_configuration.Count >= 256 && !_configuration.ContainsKey(name)) { _truncated = true; return; }
            _configuration[name] = value;
        }
    }

    internal void RecordException(Exception exception)
        => SetProjected("exception.type", exception.GetType().IsVisible && exception.GetType().Assembly.IsDynamic == false
            ? exception.GetType().Name
            : nameof(Exception));

    public static DiagnosticSession? Current => DiagnosticExecution.Current as DiagnosticSession;
    public void CaptureRequest(string json, string stage)
    {
        var values = ProjectRequest(json);
        CaptureRequestProjection(values, stage);
    }

    public void CaptureRequest(JsonElement root, string stage, int utf8ByteCount)
        => CaptureRequestProjection(ProjectRequest(root, utf8ByteCount), stage);

    private void CaptureRequestProjection(Dictionary<string, string> values, string stage)
    {
        stage = DiagnosticMetadata.Stage(stage);
        lock (_sync)
        {
            // Synthetic adapters/candidates must not replace the original client configuration.
            if (stage == "downstream" && _configuration.ContainsKey("downstream.bytes")) return;
            foreach (var value in values) SetProjected(stage + "." + value.Key, value.Value);
            _failureStage = stage;
        }
    }

    /// <summary>Capture bounded replay failure metadata without persisting item values or exception text.</summary>
    public void CaptureReplayRejected(string requestJson, ProtocolAdapterException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var itemType = exception.ItemType is null ? null : SafeInputType(exception.ItemType);
        var projection = ProjectReplayInput(requestJson);
        lock (_sync)
        {
            _failureStage = "replay_prepare";
            Failed = true;
            _failedAt ??= DateTimeOffset.UtcNow;
            _status = ProtocolAdapterStatus(exception);
            _errorCode = DiagnosticMetadata.Code(exception.Code, "unsupported_conversation_replay");
            Set("replay.reject.parameter", SafeParameter(exception.Parameter));
            Set("replay.reject.input_type", itemType ?? projection.FailureItemType ?? "not_available");
            Set("replay.reject.upstream_sent", false);
            if (projection.AgentMessageFound)
            {
                Set("replay.agent_message.count", projection.AgentMessageCount);
                Set("replay.agent_message.input_text_blocks", projection.AgentTextBlocks);
                Set("replay.agent_message.encrypted_content_blocks", projection.AgentEncryptedBlocks);
            }
        }
    }

    private static (string? FailureItemType, bool AgentMessageFound, int AgentMessageCount, int AgentTextBlocks, int AgentEncryptedBlocks)
        ProjectReplayInput(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ProjectReplayInput(document.RootElement, null);
        }
        catch (JsonException) { return (null, false, 0, 0, 0); }
    }

    private static (string? FailureItemType, bool AgentMessageFound, int AgentMessageCount, int AgentTextBlocks, int AgentEncryptedBlocks)
        ProjectReplayInput(JsonElement root, int? failureIndex)
    {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array)
                return (null, false, 0, 0, 0);
            string? failureType = null;
            var foundAgentMessage = false;
            var agentMessageCount = 0;
            var textBlocks = 0;
            var encryptedBlocks = 0;
            var index = -1;
            foreach (var item in input.EnumerateArray())
            {
                index++;
                if (failureIndex == index)
                {
                    failureType = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var itemType)
                        ? SafeInputType(itemType)
                        : item.ValueKind == JsonValueKind.Object ? "message" : "non_object";
                }
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String || type.GetString() != "agent_message") continue;
                foundAgentMessage = true;
                agentMessageCount++;
                if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out var blockType) ||
                        blockType.ValueKind != JsonValueKind.String) continue;
                    if (blockType.GetString() == "input_text") textBlocks++;
                    if (blockType.GetString() == "encrypted_content") encryptedBlocks++;
                }
            }
            return (failureType, foundAgentMessage, agentMessageCount, textBlocks, encryptedBlocks);
    }

    internal static Dictionary<string, string> ProjectRequest(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ProjectRequest(document.RootElement, Encoding.UTF8.GetByteCount(json));
        }
        catch (JsonException) { return new Dictionary<string, string> { ["parse"] = "invalid_json" }; }
    }

    internal static Dictionary<string, string> ProjectRequest(JsonElement root, int utf8ByteCount)
    {
            var result = new Dictionary<string, string>();
            if (root.ValueKind != JsonValueKind.Object) return result;
            result["bytes"] = utf8ByteCount.ToString(CultureInfo.InvariantCulture);
            if (root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String)
                result["model"] = DiagnosticMetadata.Identifier(model.GetString());
            foreach (var name in new[] { "stream", "parallel_tool_calls", "store" })
                if (root.TryGetProperty(name, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    result[name] = flag.GetBoolean().ToString();
            foreach (var name in new[] { "temperature", "top_p" })
                if (root.TryGetProperty(name, out var scalar) && scalar.ValueKind == JsonValueKind.Number &&
                    scalar.TryGetDecimal(out var number) && number is >= 0 and <= 2)
                    result[name] = number.ToString(CultureInfo.InvariantCulture);
            foreach (var name in new[] { "max_tokens", "max_completion_tokens", "max_output_tokens" })
                if (root.TryGetProperty(name, out var count) && count.ValueKind == JsonValueKind.Number &&
                    count.TryGetInt32(out var tokens) && tokens >= 0)
                    result[name] = tokens.ToString(CultureInfo.InvariantCulture);
            foreach (var name in new[] { "reasoning_effort", "prompt_cache_retention" })
                if (root.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String)
                    result[name] = DiagnosticMetadata.Value(text.GetString());
            foreach (var (parent, child) in new[] { ("reasoning", "effort"), ("reasoning", "summary"), ("text", "verbosity"), ("response_format", "type"), ("text", "format"), ("cache_control", "type"), ("cache_control", "ttl"), ("prompt_cache_options", "mode"), ("prompt_cache_options", "ttl"), ("prompt_cache_breakpoint", "mode"), ("prompt_cache_breakpoint", "ttl") })
                if (root.TryGetProperty(parent, out var obj) && obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(child, out var value))
                {
                    if (value.ValueKind == JsonValueKind.String) result[parent + "." + child] = DiagnosticMetadata.Value(value.GetString());
                    else if (child == "format" && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type)) result["text.format.type"] = DiagnosticMetadata.Value(type.ValueKind == JsonValueKind.String ? type.GetString() : null);
                }
            foreach (var name in new[] { "previous_response_id", "prompt_cache_key" })
                if (root.TryGetProperty(name, out var value)) result[name + ".sha256"] = Fingerprint(value.GetRawText());
            foreach (var name in new[] { "input", "messages", "tools" })
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
                {
                    result[name + ".count"] = value.GetArrayLength().ToString(CultureInfo.InvariantCulture);
                    if (name == "tools") result["tools.sha256"] = Fingerprint(value.GetRawText());
                    else
                    {
                        var types = value.EnumerateArray().GroupBy(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("type", out var t)
                            ? SafeInputType(t) : "message");
                        result[name + ".types"] = string.Join(",", types.Take(32).Select(g => g.Key + ":" + g.Count()));
                    }
                }
            var agentMetrics = ProjectReplayInput(root, null);
            if (agentMetrics.AgentMessageFound)
            {
                result["agent_message.count"] = agentMetrics.AgentMessageCount.ToString(CultureInfo.InvariantCulture);
                result["agent_message.input_text_blocks"] = agentMetrics.AgentTextBlocks.ToString(CultureInfo.InvariantCulture);
                result["agent_message.encrypted_content_blocks"] = agentMetrics.AgentEncryptedBlocks.ToString(CultureInfo.InvariantCulture);
            }
            if (root.TryGetProperty("tool_choice", out var choice))
                result["tool_choice"] = choice.ValueKind == JsonValueKind.String ? DiagnosticMetadata.Value(choice.GetString()) : "structured";
        return result;
    }

    private static string SafeInputType(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return "other";
        return value.GetString() switch
        {
            "message" or "reasoning" or "function_call" or "function_call_output" or "custom_tool_call" or
            "custom_tool_call_output" or "tool_search_call" or "tool_search_output" or "compaction" or "configuration_update" or
            "compaction_summary" or "agent_message" or "shell_call" or "shell_call_output" or "apply_patch_call" or
            "apply_patch_call_output" or "computer_call" or "computer_call_output" or "mcp_call" or "mcp_list_tools" or
            "mcp_approval_request" or "mcp_approval_response" or "file_search_call" or "code_interpreter_call" or
            "image_generation_call" or "web_search_call" or "local_shell_call" or "local_shell_call_output" or
            "item_reference" or "compaction_trigger" or "additional_tools" => value.GetString()!,
            _ => "other"
        };
    }

    private static string SafeInputType(string value)
        => value switch
        {
            "message" or "reasoning" or "function_call" or "function_call_output" or "custom_tool_call" or
            "custom_tool_call_output" or "tool_search_call" or "tool_search_output" or "compaction" or "configuration_update" or
            "compaction_summary" or "agent_message" or "shell_call" or "shell_call_output" or "apply_patch_call" or
            "apply_patch_call_output" or "computer_call" or "computer_call_output" or "mcp_call" or "mcp_list_tools" or
            "mcp_approval_request" or "mcp_approval_response" or "file_search_call" or "code_interpreter_call" or
            "image_generation_call" or "web_search_call" or "local_shell_call" or "local_shell_call_output" or
            "item_reference" or "compaction_trigger" or "additional_tools" => value,
            _ => "other"
        };

    private static string SafeParameter(string? parameter)
        => DiagnosticMetadata.Parameter(parameter);

    public void Route(Provider provider, ProviderModel model, string upstreamModel, string? protocol = null)
    {
        lock (_sync)
        {
            var prefix = "route." + DiagnosticMetadata.Identifier(model.Id) + ".";
            SetProjected(prefix + "provider_id", DiagnosticMetadata.Identifier(provider.Id));
            SetProjected(prefix + "provider_kind", provider.Kind.ToString());
            SetProjected(prefix + "upstream_model", DiagnosticMetadata.Identifier(upstreamModel));
            SetProjected(prefix + "endpoint", SafeEndpoint(provider.BaseUrl));
            SetProjected(prefix + "protocol", DiagnosticMetadata.Protocol(protocol ?? (model.ProtocolOverride ?? provider.Protocol).ToString()));
            SetProjected(prefix + "timeout_seconds", provider.TimeoutSeconds?.ToString(CultureInfo.InvariantCulture) ?? "unlimited");
            SetProjected(prefix + "reasoning_policy", DiagnosticMetadata.Value(model.ReasoningHandling.ToString()));
            SetProjected(prefix + "default_effort", DiagnosticMetadata.Value(model.DefaultReasoningEffort?.ToString()));
            SetProjected(prefix + "fast_mode", model.UseFastMode.ToString());
            SetProjected(prefix + "context_tokens", model.ContextWindowTokens.ToString(CultureInfo.InvariantCulture));
            SetProjected(prefix + "capabilities", string.Join(",", model.CapabilityStates.Select(v => v.Key + ":" + v.Value)));
            _failureStage = "route_prepared";
        }
    }

    public Action<int, long, string?, string?>? BeginAttempt(string kind, string endpoint, string? model, string? protocol, string json)
        => BeginAttempt(kind, endpoint, model, protocol, ProjectRequest(json));

    public Action<int, long, string?, string?>? BeginAttempt(string kind, string endpoint, string? model, string? protocol, ReadOnlyMemory<byte> utf8Json)
    {
        Dictionary<string, string> configuration;
        try
        {
            using var document = JsonDocument.Parse(utf8Json);
            configuration = ProjectRequest(document.RootElement, utf8Json.Length);
        }
        catch (JsonException)
        {
            configuration = ProjectRequest(Encoding.UTF8.GetString(utf8Json.Span));
        }
        return BeginAttempt(kind, endpoint, model, protocol, configuration);
    }

    private Action<int, long, string?, string?>? BeginAttempt(
        string kind, string endpoint, string? model, string? protocol, Dictionary<string, string> configuration)
    {
        configuration["kind"] = DiagnosticMetadata.ProviderKind(kind);
        configuration["endpoint"] = SafeEndpoint(endpoint);
        configuration["protocol"] = DiagnosticMetadata.Protocol(protocol);
        int index;
        lock (_sync)
        {
            if (_attempts.Count >= 256) { _truncated = true; return null; }
            index = _attempts.Count;
            _attempts.Add(new((index + 1).ToString(CultureInfo.InvariantCulture), null, null, DiagnosticMetadata.Identifier(model), null, null, null, configuration));
            _failureStage = "upstream";
        }
        return (status, duration, reason, upstreamTrace) =>
        {
            lock (_sync)
            {
                var copy = new Dictionary<string, string>(configuration);
                if (!string.IsNullOrEmpty(upstreamTrace)) copy["upstream_trace_id"] = DiagnosticMetadata.Identifier(upstreamTrace);
                _attempts[index] = _attempts[index] with { StatusCode = status, DurationMilliseconds = duration, FailureReason = reason is null ? null : DiagnosticMetadata.Code(reason), Configuration = copy };
            }
        };
    }

    public void CaptureUsage(IReadOnlyList<UsageAttempt> attempts)
    {
        lock (_sync)
        {
            foreach (var attempt in attempts.Take(128))
            {
                if (_attempts.Count >= 256) { _truncated = true; break; }
                _attempts.Add(new("outcome-" + (_attempts.Count + 1), DiagnosticMetadata.Identifier(attempt.ProviderId), DiagnosticMetadata.Identifier(attempt.ProviderModelId), DiagnosticMetadata.Identifier(attempt.UpstreamModelId),
                    attempt.StatusCode, attempt.DurationMilliseconds, attempt.FailureReason is null ? null : DiagnosticMetadata.Code(attempt.FailureReason),
                    new Dictionary<string, string> { ["winner"] = attempt.IsWinner.ToString(), ["cancelled"] = attempt.WasCancelled.ToString(), ["pool_stage"] = DiagnosticMetadata.Value(attempt.PoolStage) }));
            }
        }
    }

    public void Fail(int status, string? code = null, string? stage = null)
    {
        lock (_sync)
        {
            Failed = true;
            _failedAt ??= DateTimeOffset.UtcNow;
            _status = status;
            if (code is not null) _errorCode = DiagnosticMetadata.Code(code);
            if (stage is not null) _failureStage = DiagnosticMetadata.Stage(stage);
        }
    }

    public async Task<bool> SaveAsync(bool refresh = false)
    {
        DiagnosticRecord record;
        lock (_sync)
        {
            if (!Failed) return false;
            if (_saveAttempted && !refresh) return Saved;
            _saveAttempted = true;
            var recordedAt = _failedAt ?? DateTimeOffset.UtcNow;
            record = new(TraceId, SafeLogFields.RequestId(context.TraceIdentifier) ?? "unknown", _started, recordedAt,
                typeof(GatewayHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown",
                DiagnosticMetadata.Method(context.Request.Method), SafePath(context.Request.Path.Value), Failed ? _status : context.Response.StatusCode, _failureStage, _errorCode,
                Failed ? "Error content omitted; use the error code, effective configuration and attempt outcomes." : "Title processing outcome recorded; response content omitted.",
                new Dictionary<string, string>(_configuration), _attempts.ToArray(), _truncated);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { Saved = (await store.SaveAsync(record, timeout.Token).ConfigureAwait(false)).Saved; }
        catch (Exception) { Saved = false; } // Auxiliary storage must never replace the API's original outcome.
        return Saved;
    }

    private static string SafePath(string? path)
    {
        if (path is "/v1/models" or "/v1/responses" or "/v1/chat/completions" or "/v1/messages" or "/v1/search" or "/v1/search/messages" or "/mcp") return path;
        if (path is "/mcp/vision" or "/mcp/search" or "/mcp/inspiration" or "/mcp/project-memory") return path;
        return "/[other-route]";
    }
}
