using System.Collections.Frozen;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Core.Diagnostics;

/// <summary>Projects default operational log fields without retaining arbitrary text.</summary>
public static class SafeLogFields
{
    private static readonly FrozenSet<string> KnownErrorCodes = new[]
    {
        "unclassified_error", "internal_error", "internal_server_error", "bad_request",
        "invalid_request", "invalid_request_error", "invalid_model", "invalid_json", "model_not_found",
        "model_disabled", "no_upstream", "upstream_failed", "upstream_error", "upstream_http_error",
        "upstream_request_failed", "upstream_response_too_large", "upstream_stream_error",
        "upstream_transport_error", "invalid_upstream_response", "upstream_incomplete",
        "incomplete_response", "no_meaningful_output", "provider_timeout", "response_too_large",
        "request_too_large", "client_cancelled", "cancelled", "cleanup_failed", "first_output_timeout",
        "race_lost", "race_output_failed", "race_no_meaningful_output", "usage_record_failed",
        "priority_decision_failed", "rate_limit_exceeded", "rate_limit_error", "too_many_requests",
        "upstream_rate_limit", "provider_key_auth_rejected", "provider_credentials_unavailable",
        "native_credential_unavailable", "unsupported_conversation_replay", "invalid_protocol_payload",
        "invalid_protocol_parameter", "non_portable_thinking_signature", "non_portable_thinking",
        "native_item_source_mismatch", "opaque_compaction_not_portable", "invalid_native_input_item",
        "invalid_request_error_transient", "compaction_server_error_transient",
        "compaction_rate_limit_transient", "responses_rate_limit_transient", "tls_socket_reset",
        "responses_adapter", "anthropic_messages_adapter", "cloud_code_assist", "workbuddy_oauth",
        "codex_quota_protection_blocked", "codex_protocol_profile_unconfigured", "codex_oauth_not_configured",
        "codex_identity_claims_missing", "codex_identity_failed", "codex_identity_invalid",
        "codex_token_response_invalid", "codex_device_code_response_invalid", "codex_device_code_endpoint_missing",
        "codex_device_code_use_dedicated_flow", "codex_models_response_invalid", "codex_models_response_too_large",
        "codex_usage_response_invalid", "codex_siwc_state_invalid", "codex_transport_failed",
        "oauth_account_missing", "oauth_account_disabled", "oauth_account_changed", "oauth_account_mismatch",
        "oauth_refresh_token_missing", "oauth_credential_missing", "oauth_project_missing",
        "oauth_provider_missing", "oauth_provider_unsupported", "oauth_models_invalid",
        "oauth_login_transaction_exists", "oauth_login_transaction_invalid", "oauth_authorization_denied",
        "oauth_state_mismatch", "oauth_code_missing", "authorization_pending", "slow_down",
        "access_denied", "expired_token", "invalid_grant", "invalid_token", "refresh_token_missing",
        "token_refresh_failed", "token_expired", "refresh_token_reused",
        "antigravity_account_identity_missing", "antigravity_account_changed", "antigravity_transport_failed",
        "antigravity_project_missing", "antigravity_identity_invalid", "antigravity_onboard_timeout",
        "antigravity_response_too_large", "antigravity_token_invalid", "antigravity_browser_login_required",
        "antigravity_quota_history_missing", "workbuddy_channel_rejected", "acp_connection_closed",
        "acp_prompt_failed", "acp_timeout", "acp_invalid_response", "acp_error", "acp_unavailable",
        "acp_not_configured", "acp_protocol_unsupported", "acp_api_key_missing", "acp_authentication_failed",
        "acp_authentication_required", "acp_catalog_timeout", "acp_input_too_large", "acp_busy",
        "acp_session_mismatch", "acp_unexpected_tool", "acp_output_unsupported", "acp_output_too_large",
        "acp_turn_incomplete", "acp_parameter_unsupported", "acp_tools_unverified", "acp_media_unsupported",
        "acp_model_unconfirmed", "acp_model_unavailable", "acp_invalid_profile", "acp_isolated_profile_required",
        "acp_tool_state_too_large", "acp_tool_state_full", "invalid_messages", "invalid_content",
        "workbuddy_upstream_error", "workbuddy_upstream_stream_error", "upstream_connection_failed",
        "upstream_connection_error", "upstream_response_invalid", "upstream_unavailable", "upstream_timeout",
        "upstream_stream_failed", "upstream_stream_incomplete", "upstream_error_body_too_large",
        "gateway_request_failed", "provider_credential_missing", "provider_credential_unavailable",
        "none", "unknown", "dns", "tls", "connect", "proxy", "timeout", "http_error",
        "tls_authentication_failed", "tls_unclassified", "inference_rate_limit_retry", "compaction_rate_limit_retry",
        "invalid_api_key", "authentication_error", "permission_error", "api_error", "server_error",
        "insufficient_quota", "tool_call_failed", "acp_start_failed", "acp_request_failed", "acp_catalog_invalid",
        "asr_insufficient_balance", "asr_rate_limited", "asr_auth_rejected", "asr_upstream_rejected",
        "asr_invalid_response", "asr_timeout", "asr_upstream_failed", "asr_internal_error", "request_cancelled",
    }
    .Concat(Enum.GetNames<HttpRequestError>())
    .Concat(Enum.GetNames<SocketError>().Select(static name => "Socket_" + name))
    .Concat(Enum.GetNames<OAuthInvalidationReason>())
    .ToFrozenSet(StringComparer.Ordinal);

    public static string? ErrorCode(string? value) =>
        value is null ? null : value.Length <= 64 && KnownErrorCodes.Contains(value) ? value : "unclassified_error";

    // Request IDs are normally gateway-generated, but emit only their correlation fingerprint:
    // a string that resembles a trace ID can still carry an upstream or caller secret.
    public static string? RequestId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 256) return null;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
    }
}
