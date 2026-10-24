using System.Reflection;
using System.Text.Json;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

internal static class ResponsesReplayDiagnostics
{
    internal static void LogRejected(ILogger logger, string requestJson, ProtocolAdapterException exception,
        string requestId, bool firstParty, bool portable, string routeKey)
    {
        using var document = JsonDocument.Parse(requestJson);
        var root = document.RootElement;
        var types = root.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array
            ? string.Join(",", input.EnumerateArray().Take(32).Select(item =>
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    ? ResponsesNativeItemPolicy.DescribeType(type.GetString())
                    : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("role", out _) ? "message" : "unrecognized"))
            : "text-or-absent";
        var build = typeof(ResponsesReplayDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        logger.LogWarning("Responses preparation rejected request={RequestId} stage=prepare code={Code} parameter={Parameter} input_types={InputTypes} first_party={FirstParty} portable={Portable} previous={HasPrevious} route={Route} build={Build}",
            requestId, exception.Code, exception.Parameter, types, firstParty, portable,
            root.TryGetProperty("previous_response_id", out var previous) && previous.ValueKind == JsonValueKind.String,
            routeKey, build);
    }
}
