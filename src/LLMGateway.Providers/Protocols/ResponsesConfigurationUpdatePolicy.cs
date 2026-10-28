using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Providers.Protocols;

/// <summary>Preserves Codex reasoning-effort controls in history and projects them for portable requests.</summary>
public static class ResponsesConfigurationUpdatePolicy
{
    private const int MaxEffortLength = 64;

    /// <summary>Validates every configuration update without changing the request.</summary>
    public static void ValidateInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var index = 0;
        foreach (var item in input.EnumerateArray())
        {
            if (ReadType(item) == "configuration_update")
            {
                Validate(item, $"input[{index}]");
            }
            index++;
        }
    }

    /// <summary>Validates a single typed input item and returns its effort.</summary>
    public static string ValidateItem(JsonElement item, string parameter)
        => Validate(item, parameter);

    /// <summary>
    /// Removes validated history controls from a portable request and applies
    /// the most recent effort to the request-level reasoning setting.
    /// </summary>
    public static string ProjectToRequestReasoning(string rawJson)
        => ProjectToRequestReasoning(rawJson, sourceItems: null);

    /// <summary>Projects controls from semantic history while removing only controls in the outbound request.</summary>
    public static string ProjectToRequestReasoning(string rawJson, JsonArray? sourceItems)
    {
        var request = JsonNode.Parse(rawJson) as JsonObject
            ?? throw new ProtocolAdapterException("invalid_protocol_payload", "The Responses request must be a JSON object.");
        var input = request["input"] as JsonArray;
        string? inheritedEffort = null;
        if (sourceItems is not null)
        {
            foreach (var item in sourceItems)
            {
                if (item is JsonObject configuration && ReadType(configuration) == "configuration_update")
                {
                    inheritedEffort = Validate(configuration, "input");
                }
            }
        }

        string? currentEffort = null;
        if (input is not null)
        {
            for (var index = input.Count - 1; index >= 0; index--)
            {
                if (input[index] is not JsonObject item || ReadType(item) != "configuration_update")
                {
                    continue;
                }

                var effort = Validate(item, $"input[{index}]");
                currentEffort ??= effort;
                input.RemoveAt(index);
            }
        }

        var latestEffort = currentEffort ?? inheritedEffort;
        if (latestEffort is null)
        {
            return rawJson;
        }

        JsonObject reasoning;
        if (request["reasoning"] is JsonObject existing)
        {
            reasoning = existing;
        }
        else if (request["reasoning"] is null)
        {
            reasoning = new JsonObject();
            request["reasoning"] = reasoning;
        }
        else
        {
            throw new ProtocolAdapterException("invalid_protocol_parameter", "The Responses reasoning setting must be an object.", "reasoning");
        }

        reasoning["effort"] = latestEffort;
        return request.ToJsonString();
    }

    private static string Validate(JsonElement item, string parameter)
    {
        if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2 ||
            ReadType(item) != "configuration_update" ||
            !item.TryGetProperty("reasoning", out var reasoning) || reasoning.ValueKind != JsonValueKind.Object ||
            reasoning.EnumerateObject().Count() != 1 ||
            !reasoning.TryGetProperty("effort", out var effortValue) || effortValue.ValueKind != JsonValueKind.String)
        {
            throw InvalidItem(parameter);
        }

        var effort = effortValue.GetString();
        if (string.IsNullOrWhiteSpace(effort) || effort.Length > MaxEffortLength || effort.Any(char.IsControl))
        {
            throw InvalidItem(parameter);
        }

        return effort;
    }

    private static string Validate(JsonObject item, string parameter)
    {
        if (item.Count != 2 || ReadType(item) != "configuration_update" || item["reasoning"] is not JsonObject reasoning || reasoning.Count != 1 ||
            reasoning["effort"] is not JsonValue effortValue || !effortValue.TryGetValue<string>(out var effort) ||
            string.IsNullOrWhiteSpace(effort) || effort.Length > MaxEffortLength || effort.Any(char.IsControl))
        {
            throw InvalidItem(parameter);
        }

        return effort;
    }

    private static string? ReadType(JsonElement item)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    private static string? ReadType(JsonObject item)
        => item["type"] is JsonValue value && value.TryGetValue<string>(out var type) ? type : null;

    private static ProtocolAdapterException InvalidItem(string parameter)
        => new("invalid_native_input_item", $"The native Responses item 'configuration_update' at {parameter} is malformed or contains unsupported fields.", parameter);
}
