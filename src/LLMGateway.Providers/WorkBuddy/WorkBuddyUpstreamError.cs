using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Providers.WorkBuddy;

public enum WorkBuddyFailureKind { ChannelRejected, UpstreamError }
public sealed record WorkBuddyUpstreamError(WorkBuddyFailureKind Kind, string GatewayCode,
    int? BusinessCode, string? UpstreamRequestId, bool? RetryAllowed)
{
    public string Message => Kind == WorkBuddyFailureKind.ChannelRejected
        ? "WorkBuddy 拒绝了此请求的渠道或请求格式校验。" : "WorkBuddy upstream request failed.";
    public JsonObject ToErrorObject()
    {
        var error = new JsonObject { ["type"] = "upstream_error", ["code"] = GatewayCode, ["message"] = Message };
        if (BusinessCode is int code) error["upstream_code"] = code;
        if (UpstreamRequestId is not null) error["upstream_request_id"] = UpstreamRequestId;
        if (RetryAllowed is bool retry) error["retry_policy"] = new JsonObject { ["retry"] = retry };
        return error;
    }
    public string ToJson() => new JsonObject { ["error"] = ToErrorObject() }.ToJsonString();
}

public static class WorkBuddyUpstreamErrorParser
{
    public static bool TryParse(string json, out WorkBuddyUpstreamError? error)
    {
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var candidates = new List<JsonElement> { root };
            var hasError = root.TryGetProperty("error", out var nested) && nested.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
            if (hasError && nested.ValueKind == JsonValueKind.Object)
            {
                if (nested.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) candidates.Insert(0, data);
                candidates.Add(nested);
            }
            if (root.TryGetProperty("data", out var rootData) && rootData.ValueKind == JsonValueKind.Object) candidates.Add(rootData);
            int? code = null;
            foreach (var candidate in candidates)
                if (candidate.TryGetProperty("code", out var value) && int.TryParse(value.ToString(), out var number) && number != 0) { code = number; break; }
            if (code is null && !hasError) return false;
            string? requestId = null;
            bool? retry = null;
            foreach (var candidate in candidates)
            {
                if (requestId is null && candidate.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    var text = id.GetString();
                    if (text is { Length: > 0 and <= 128 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) requestId = text;
                }
                if (retry is null && candidate.TryGetProperty("retry_policy", out var policy) && policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("retry", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False) retry = flag.GetBoolean();
            }
            error = new(code == 11128 ? WorkBuddyFailureKind.ChannelRejected : WorkBuddyFailureKind.UpstreamError,
                code == 11128 ? "workbuddy_channel_rejected" : "workbuddy_upstream_error", code, requestId, retry);
            return true;
        }
        catch (JsonException) { return false; }
    }
}
