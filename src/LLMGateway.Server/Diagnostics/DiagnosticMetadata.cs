using System.Globalization;
using System.Text.RegularExpressions;
using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;

namespace LLMGateway.Server.Diagnostics;

/// <summary>Projection for the opt-in diagnostic record, not a formatter for arbitrary values.</summary>
internal static partial class DiagnosticMetadata
{
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "antigravity.thinking_level", "antigravity.upstream_method", "antigravity.wire_model",
        "auth.kind", "auth.partition.sha256", "auth.upstream_account.sha256",
        "compaction_checkpoint.gate_count", "compaction_checkpoint.json_utf8_bytes", "compaction_checkpoint.max_json_utf8_bytes",
        "compaction_checkpoint.reason", "compaction_checkpoint.replay_utf8_bytes", "compaction_checkpoint.stage", "compaction_checkpoint.tier",
        "context_budget.context_window_tokens", "context_budget.explicit_max_output_tokens", "context_budget.input_utf8_bytes_observed",
        "context_budget.max_eligible_context_window_tokens", "context_budget.output_limit_enforced", "context_budget.output_limit_skip_reason",
        "context_budget.prepared_request_utf8_bytes_observed", "context_budget.tokenizer_estimate",
        "gateway.auto_review_route", "gateway.detailed_body_logging_enabled", "gateway.portable_context_enabled",
        "gateway.provider_queue_ms", "gateway.provider_timeout_seconds", "gateway.quota_protection_enabled",
        "gateway.session_title_replay_storage", "gateway.session_title_request_detected", "gateway.session_title_route",
        "quota_protection.remaining_percent", "quota_protection.smart_bypass", "quota_protection.threshold_percent", "quota_protection.window",
        "race.competition_timeout_seconds", "race.fallback_mode", "race.fallback_timeout_seconds", "race.public_model",
        "replay.agent_message.count", "replay.agent_message.encrypted_content_blocks", "replay.agent_message.input_text_blocks",
        "replay.native_agent_message_count", "replay.native_reasoning_attachment", "replay.portable_foreign_tool_count",
        "replay.recovery.account_sha256", "replay.recovery.encrypted_preserved", "replay.recovery.first_party_candidates",
        "replay.recovery.reason", "replay.recovery.third_party_sent", "replay.recovery.unavailable", "replay.recovery.upstream_sent",
        "replay.reject.input_type", "replay.reject.parameter", "replay.reject.reason", "replay.reject.tool_source", "replay.reject.upstream_sent",
        "replay.snapshot_rejected_code", "replay.snapshot_rejected_parameter",
        "replay.tool_round.call_index", "replay.tool_round.call_type", "replay.tool_round.custom_output_count",
        "replay.tool_round.function_output_count", "replay.tool_round.output_count", "replay.tool_round.output_type",
        "replay.tool_round.reason", "replay.tool_round.tool_source",
        "request_body.content_encoding", "request_body.content_length", "request_body.failure_phase", "request_body.gateway_code",
        "request_body.limit_bytes", "request_body.observed_bytes_lower_bound", "request_body.retry_after_compaction",
        "request_body.transfer_encoding", "request_body.upstream_sent",
        "workbuddy.business_code", "workbuddy.domain_present", "workbuddy.purpose", "workbuddy.retry_allowed",
        "workbuddy.uid_present", "workbuddy.upstream_request_id"
    };

    private static readonly HashSet<string> Values = new(StringComparer.Ordinal)
    {
        "none", "minimal", "low", "medium", "high", "xhigh", "max", "auto", "fast", "required", "structured",
        "None", "Minimal", "Low", "Medium", "High", "XHigh", "Max", "LOW", "MEDIUM", "HIGH",
        "Passthrough", "DefaultIfMissing", "ForceOverride", "text", "json_object", "json_schema",
        "24h", "5m", "1h", "in-memory", "enabled", "disabled", "ephemeral", "detailed", "concise",
        "unknown", "unrecognized", "not_available", "unavailable", "not_provided",
        "local_api_key", "codex_client_token", "native_oauth", "skipped", "Chat",
        "generateContent", "streamGenerateContent", "five_hour", "weekly", "timestamp",
        "gzip", "zstd", "identity", "chunked", "not_chunked", "serialized_body",
        "Competition", "Fallback", "competition", "fallback", "Conflict", "Native", "Portable",
        "Standard", "Expanded", "budget", "other", "non_object", "message", "reasoning",
        "function_call", "function_call_output", "custom_tool_call", "custom_tool_call_output",
        "agent_message", "compaction", "tool_search_call", "tool_search_output", "5-hour",
        "opaque_agent_message_not_portable",
        "tool_round_duplicate_call", "tool_round_mismatched_output", "tool_round_missing_call",
        "tool_round_missing_input", "tool_round_missing_output", "tool_round_output_before_call",
        "missing"
    };

    private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
    {
        "gateway_request_failed", "upstream_error", "stream_error", "error", "response.failed", "response.incomplete",
        "stream_ended_without_terminal", "upstream_error_body_too_large", "client_cancelled", "request_too_large",
        "upstream_response_too_large", "upstream_timeout", "upstream_stream_failed", "upstream_transport_error",
        "upstream_connection_error", "upstream_unavailable", "rate_limit_exceeded", "insufficient_quota",
        "invalid_api_key", "authentication_error", "invalid_request_error", "server_error",
        "provider_credential_missing", "provider_credential_unavailable", "native_credential_unavailable",
        "oauth_account_missing", "oauth_account_changed", "oauth_account_mismatch", "oauth_account_unavailable",
        "model_not_found", "invalid_request", "request_body_too_large", "codex_request_body_too_large",
        "codex_quota_protection_blocked", "compaction_checkpoint_too_large", "invalid_compaction_envelope",
        "unsupported_conversation_replay", "native_item_source_mismatch", "invalid_native_input_item",
        "invalid_protocol_parameter", "invalid_protocol_payload", "invalid_upstream_response",
        "opaque_compaction_not_portable", "non_portable_thinking", "non_portable_thinking_signature",
        "tool_source_conflict", "native_reasoning_unverified", "native_route_probe",
        "workbuddy_channel_rejected", "workbuddy_upstream_error", "workbuddy_upstream_stream_error",
        "race_no_meaningful_output", "race_output_failed", "native_response_replay_required",
        "codex_oauth_candidate_strips_max_output_tokens", "eligible_context_window_unavailable",
        "http_401", "http_403", "http_429", "http_500", "http_502", "http_503", "http_504",
        "-32700", "-32600", "-32601", "-32602", "-32603"
    };

    internal static string Identifier(string? value)
        => string.IsNullOrEmpty(value) || value.Length > 1024 ? "unknown" : "sha256:" + DiagnosticSession.Fingerprint(value)[..16];

    internal static string Code(string? value, string fallback = "upstream_error")
        => value is not null && Codes.Contains(value) ? value
            : SafeLogFields.ErrorCode(value) is { } known && known is not "unclassified_error" ? known : fallback;

    internal static string Value(string? value)
        => value is not null && (Values.Contains(value) || Codes.Contains(value)) ? value : "unrecognized";

    internal static string Method(string? value) => value is "GET" or "POST" or "DELETE" or "HEAD" or "OPTIONS" ? value : "other";

    internal static string Stage(string value) => value switch
    {
        "downstream" or "replay_prepared" or "replay_prepare" or "request_validation" or "route_prepared" or
        "upstream" or "upstream_stream" or "downstream_delivery" or "request_prepare" or "quota_protection" or
        "workbuddy_upstream_stream" or "workbuddy_upstream_business" or "workbuddy_upstream_http" or
        "compaction_checkpoint" or "compaction_delivery" => value,
        _ => "other"
    };

    internal static string Protocol(string? value)
        => value is "ChatCompletions" or "Responses" or "AnthropicMessages" or "SystemOne" ? value : "unknown";

    private static readonly HashSet<string> ProviderKinds = new(Enum.GetNames<LLMGateway.Core.ProviderKind>(),
        StringComparer.OrdinalIgnoreCase);
    internal static string ProviderKind(string value)
        => ProviderKinds.Contains(value) || value.Equals("ApiKey", StringComparison.Ordinal) ||
           value.Equals("codex", StringComparison.OrdinalIgnoreCase) || value.Equals("workbuddy", StringComparison.OrdinalIgnoreCase) ||
           value.Equals("antigravity", StringComparison.OrdinalIgnoreCase) ? value : "unknown";

    internal static string SafeEndpointSegment(string value) => value switch
    {
        "v1" or "v1beta" or "v1internal" or "v2" or "chat" or "completions" or "responses" or "messages" or "api" or
        "backend-api" or "codex" or "generateContent" or "streamGenerateContent" => value,
        _ => "[redacted]"
    };

    internal static string Parameter(string? value) => value switch
    {
        null => "unknown",
        "input" or "input.tools" or "messages" or "model" or "tools" or "tool_choice" or "previous_response_id" or
        "reasoning" or "prompt_cache_key" or "prompt_cache_retention" or "max_output_tokens" => value,
        { Length: <= 64 } valid when IndexedParameterPattern().IsMatch(valid) => valid,
        _ => "unrecognized"
    };

    internal static bool TryProject(string name, object? value, out string key, out string projected)
    {
        key = name;
        projected = "unknown";
        if (!Fields.Contains(name))
        {
            var prefix = new[] { "race.member.", "race.rejected.", "replay.recovery.detail.", "workbuddy.identity.", "workbuddy.instructions." }
                .FirstOrDefault(candidate => name.StartsWith(candidate, StringComparison.Ordinal));
            if (prefix is null) return false;
            key = prefix + Identifier(name[prefix.Length..]);
        }
        switch (value)
        {
            case string text:
                projected = name switch
                {
                    "antigravity.wire_model" or "race.public_model" or "workbuddy.upstream_request_id" => Identifier(text),
                    "auth.partition.sha256" or "auth.upstream_account.sha256" or "replay.recovery.account_sha256"
                        => text.Length == 64 && text.All(char.IsAsciiHexDigit) ? text : "unrecognized",
                    "replay.reject.parameter" or "replay.snapshot_rejected_parameter" => Parameter(text),
                    "request_body.content_length" when text.Length <= 20 && long.TryParse(text, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var number) => number.ToString(CultureInfo.InvariantCulture),
                    _ => Value(text)
                };
                break;
            case bool flag:
                projected = flag.ToString();
                break;
            case int or long or uint or ulong or short or ushort or byte or sbyte or decimal:
                projected = Convert.ToString(value, CultureInfo.InvariantCulture)!;
                break;
            case double number when double.IsFinite(number):
                projected = number.ToString(CultureInfo.InvariantCulture);
                break;
            case float number when float.IsFinite(number):
                projected = number.ToString(CultureInfo.InvariantCulture);
                break;
            case Enum entry when entry.GetType().Assembly == typeof(Provider).Assembly ||
                                 entry.GetType().Assembly == typeof(DiagnosticMetadata).Assembly:
                projected = Enum.GetName(entry.GetType(), entry) ?? "unrecognized";
                break;
        }
        return true;
    }

    [GeneratedRegex(@"\A(?:input|messages|tools)\[[0-9]{1,7}\](?:\.(?:type|call_id|name|arguments|output|content|role|id|encrypted_content))?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex IndexedParameterPattern();
}
