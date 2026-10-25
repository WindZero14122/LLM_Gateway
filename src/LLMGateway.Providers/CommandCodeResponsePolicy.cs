using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Providers;

/// <summary>
/// Applies the narrow Responses completion correction needed by CommandCode's
/// DeepSeek-V4.1-Flash route after the client has returned a tool result.
/// </summary>
public static class CommandCodeResponsePolicy
{
    public static bool TryRequireContinuation(string payload, bool streaming, out string rewritten)
    {
        rewritten = payload;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(payload);
        }
        catch (JsonException)
        {
            return false;
        }

        if (root is not JsonObject responseEnvelope)
        {
            return false;
        }

        JsonObject? response = responseEnvelope;
        if (streaming)
        {
            var eventType = ReadString(responseEnvelope["type"]);
            if (eventType is not ("response.completed" or "response.done") ||
                responseEnvelope["response"] is not JsonObject nestedResponse)
            {
                return false;
            }

            response = nestedResponse;
        }

        var status = ReadString(response["status"]);
        if (!streaming &&
            !string.Equals(ReadString(response["object"]), "response", StringComparison.Ordinal) &&
            status is null)
        {
            return false;
        }

        if (status is not null && !string.Equals(status, "completed", StringComparison.Ordinal))
        {
            return false;
        }

        if (response["end_turn"] is not null &&
            (response["end_turn"] is not JsonValue endTurn ||
             !endTurn.TryGetValue<bool>(out var explicitlyEndsTurn) ||
             !explicitlyEndsTurn))
        {
            return false;
        }

        response["end_turn"] = false;
        rewritten = root.ToJsonString();
        return true;
    }

    private static string? ReadString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
