using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private bool _threadTitleObserved;
    public string TraceId { get; } = "GW-" + Guid.NewGuid().ToString("N");
    public bool Failed { get; private set; }
    public bool Saved { get; private set; }
    public bool ShouldPersist
    {
        get { lock (_sync) return Failed || _threadTitleObserved; }
    }
    public bool SawTerminal { get; set; }
    public bool SawStream { get; set; }

    [GeneratedRegex("(?i)(?:sk-[a-z0-9_-]{8,}|Bearer\\s+[^\\s]+|eyJ[a-z0-9_-]+\\.[a-z0-9_-]+\\.[a-z0-9_-]+)")]
    private static partial Regex SecretPattern();
    [GeneratedRegex("\\A[a-zA-Z0-9_.-]{1,96}\\z")]
    private static partial Regex CodePattern();
    public static string Safe(string? value)
    {
        if (value is null) return "unknown";
        // Bound before regex inspection, including deliberately oversized/invalid model identifiers.
        var text = SecretPattern().Replace(value.Length > 1024 ? value[..1024] : value, "[redacted]");
        return new string(text.Take(256).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
    }
    public static string SafeEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return "not_configured";
        // Path segments may themselves contain API keys; retain shape through a fingerprint, not arbitrary paths.
        var authority = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "", Path = "/" }.Uri.GetLeftPart(UriPartial.Authority);
        var knownSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "v1", "v1beta", "v1internal", "v2", "chat", "completions", "responses", "messages", "api", "backend-api", "codex", "generateContent", "streamGenerateContent" };
        var path = string.Join("/", uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment =>
            knownSegments.Contains(segment) ? segment : "[sha256:" + Fingerprint(segment)[..16] + "]"));
        return authority + "/" + path;
    }
    public static string Fingerprint(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static int ProtocolAdapterStatus(ProtocolAdapterException exception)
        => exception.Code is "invalid_native_input_item" or "invalid_protocol_payload" or
            "invalid_protocol_parameter" or "invalid_compaction_envelope"
            ? StatusCodes.Status400BadRequest
            : StatusCodes.Status409Conflict;

    public void RecordThreadTitle(string metadataSource, string gate, string result)
    {
        lock (_sync)
        {
            _threadTitleObserved = true;
            Set("gateway.session_title_metadata_source", metadataSource);
            Set("gateway.session_title_gate", gate);
            Set("gateway.session_title_mark_result", result);
        }
    }

    public void SetThreadTitleResult(string result)
    {
        lock (_sync)
        {
            if (!_threadTitleObserved) return;
            Set("gateway.session_title_mark_result", result);
        }
    }

    internal string? SerializeTitleObservation()
    {
        lock (_sync)
        {
            if (!_threadTitleObserved) return null;
            var fields = _configuration.Where(pair => pair.Key.StartsWith("gateway.session_title_", StringComparison.Ordinal) ||
                pair.Key is "downstream.model" or "downstream.stream" or "quota_protection.remaining_percent" or "quota_protection.threshold_percent")
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            return JsonSerializer.Serialize(new { TraceId, RequestId = context.TraceIdentifier,
                RecordedAtUtc = DateTimeOffset.UtcNow, StatusCode = context.Response.StatusCode,
                GatewayVersion = typeof(GatewayHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                Configuration = fields });
        }
    }

    public void Set(string name, object? value)
    {
        lock (_sync)
        {
            if (_configuration.Count >= 256 && !_configuration.ContainsKey(name)) { _truncated = true; return; }
            _configuration[Safe(name)] = Safe(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
    }

    public static DiagnosticSession? Current => DiagnosticExecution.Current as DiagnosticSession;
    public void CaptureRequest(string json, string stage)
    {
        var values = ProjectRequest(json);
        lock (_sync)
        {
            // Synthetic adapters/candidates must not replace the original client configuration.
            if (stage == "downstream" && _configuration.ContainsKey("downstream.bytes")) return;
            foreach (var value in values) Set(stage + "." + value.Key, value.Value);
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
            _errorCode = CodePattern().IsMatch(exception.Code) ? exception.Code : "unsupported_conversation_replay";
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
        var result = new Dictionary<string, string>();
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return result;
            result["bytes"] = Encoding.UTF8.GetByteCount(json).ToString(CultureInfo.InvariantCulture);
            foreach (var name in new[] { "model", "stream", "temperature", "top_p", "max_tokens", "max_completion_tokens", "max_output_tokens", "parallel_tool_calls", "store", "reasoning_effort", "prompt_cache_retention" })
                if (root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    result[name] = Safe(value.ToString());
            foreach (var (parent, child) in new[] { ("reasoning", "effort"), ("reasoning", "summary"), ("text", "verbosity"), ("response_format", "type"), ("text", "format"), ("cache_control", "type"), ("cache_control", "ttl"), ("prompt_cache_options", "mode"), ("prompt_cache_options", "ttl"), ("prompt_cache_breakpoint", "mode"), ("prompt_cache_breakpoint", "ttl") })
                if (root.TryGetProperty(parent, out var obj) && obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(child, out var value))
                {
                    if (value.ValueKind == JsonValueKind.String) result[parent + "." + child] = Safe(value.GetString());
                    else if (child == "format" && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type)) result["text.format.type"] = Safe(type.ToString());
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
                result["tool_choice"] = choice.ValueKind == JsonValueKind.String ? Safe(choice.GetString()) : "structured";
        }
        catch (JsonException) { result["parse"] = "invalid_json"; }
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
    {
        if (parameter is null) return "unknown";
        if (parameter.Length > 64 || parameter.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '[' or ']')))
            return "unrecognized";
        return parameter;
    }

    public void Route(Provider provider, ProviderModel model, string upstreamModel, string? protocol = null)
    {
        lock (_sync)
        {
            var prefix = "route." + Safe(model.Id) + ".";
            Set(prefix + "provider_id", provider.Id);
            Set(prefix + "provider_kind", provider.Kind);
            Set(prefix + "upstream_model", upstreamModel);
            Set(prefix + "endpoint", SafeEndpoint(provider.BaseUrl));
            Set(prefix + "protocol", protocol ?? (model.ProtocolOverride ?? provider.Protocol).ToString());
            Set(prefix + "timeout_seconds", provider.TimeoutSeconds?.ToString() ?? "unlimited");
            Set(prefix + "reasoning_policy", model.ReasoningHandling);
            Set(prefix + "default_effort", model.DefaultReasoningEffort);
            Set(prefix + "fast_mode", model.UseFastMode);
            Set(prefix + "context_tokens", model.ContextWindowTokens);
            Set(prefix + "capabilities", string.Join(",", model.CapabilityStates.Select(v => v.Key + ":" + v.Value)));
            _failureStage = "route_prepared";
        }
    }

    public Action<int, long, string?, string?>? BeginAttempt(string kind, string endpoint, string? model, string? protocol, string json)
    {
        var configuration = ProjectRequest(json);
        configuration["kind"] = Safe(kind);
        configuration["endpoint"] = SafeEndpoint(endpoint);
        configuration["protocol"] = Safe(protocol);
        int index;
        lock (_sync)
        {
            if (_attempts.Count >= 256) { _truncated = true; return null; }
            index = _attempts.Count;
            _attempts.Add(new((index + 1).ToString(CultureInfo.InvariantCulture), null, null, Safe(model), null, null, null, configuration));
            _failureStage = "upstream";
        }
        return (status, duration, reason, upstreamTrace) =>
        {
            lock (_sync)
            {
                var copy = new Dictionary<string, string>(configuration);
                if (!string.IsNullOrEmpty(upstreamTrace)) copy["upstream_trace_id"] = Safe(upstreamTrace);
                _attempts[index] = _attempts[index] with { StatusCode = status, DurationMilliseconds = duration, FailureReason = reason is null ? null : Safe(reason), Configuration = copy };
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
                _attempts.Add(new("outcome-" + (_attempts.Count + 1), Safe(attempt.ProviderId), Safe(attempt.ProviderModelId), Safe(attempt.UpstreamModelId),
                    attempt.StatusCode, attempt.DurationMilliseconds, attempt.FailureReason is null ? null : Safe(attempt.FailureReason),
                    new Dictionary<string, string> { ["winner"] = attempt.IsWinner.ToString(), ["cancelled"] = attempt.WasCancelled.ToString(), ["pool_stage"] = Safe(attempt.PoolStage) }));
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
            if (code is not null) _errorCode = CodePattern().IsMatch(code) ? Safe(code) : "upstream_error";
            if (stage is not null) _failureStage = stage;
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
            record = new(TraceId, context.TraceIdentifier, _started, recordedAt,
                typeof(GatewayHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown",
                Safe(context.Request.Method), SafePath(context.Request.Path.Value), Failed ? _status : context.Response.StatusCode, _failureStage, _errorCode,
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
        return "/[other-route]";
    }
}
