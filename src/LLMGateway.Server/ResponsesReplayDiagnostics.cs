using System.Reflection;
using System.Text.Json;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

internal static class ResponsesReplayDiagnostics
{
    internal static void LogRejected(ILogger logger, string requestJson, ProtocolAdapterException exception,
        string requestId, bool firstParty, bool portable, string routeKey)
    {
        try
        {
            using var document = JsonDocument.Parse(requestJson);
            var root = document.RootElement;
            var types = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array
                ? string.Join(",", input.EnumerateArray().Take(32).Select(item =>
                    item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                        ? ResponsesNativeItemPolicy.DescribeType(type.GetString())
                        : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("role", out _) ? "message" : "unrecognized"))
                : "text-or-absent";
            var build = typeof(ResponsesReplayDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            logger.LogWarning("Responses preparation rejected request={RequestId} stage=prepare code={Code} parameter={Parameter} input_types={InputTypes} first_party={FirstParty} portable={Portable} previous={HasPrevious} route={Route} build={Build}",
                requestId, exception.Code, SafeParameter(exception.Parameter), types, firstParty, portable,
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty("previous_response_id", out var previous) && previous.ValueKind == JsonValueKind.String,
                routeKey, build);
        }
        catch (Exception logException) when (logException is JsonException or InvalidOperationException)
        {
            // Rejection diagnostics are auxiliary: malformed or unusual input must
            // never replace the original protocol error with a logging exception.
            logger.LogWarning("Responses preparation rejected request={RequestId} stage=prepare code={Code} diagnostics=unavailable",
                requestId, exception.Code);
        }
    }

    private static string SafeParameter(string? parameter)
    {
        if (parameter is null) return "unknown";
        return parameter switch
        {
            "input" or "input.tools" or "instructions" or "previous_response_id" or "output" or "choices" => parameter,
            _ when System.Text.RegularExpressions.Regex.IsMatch(parameter, "\\A(?:input|output)\\[[0-9]{1,9}\\](?:\\.type)?\\z") => parameter,
            _ when parameter.Length <= 64 && parameter.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '[' or ']') => parameter,
            _ => "unrecognized"
        };
    }
}
