using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Server.Compatibility;

/// <summary>
/// Adapts Codex's native Responses request to the subset Command Code accepts.
/// The Provider API is OpenAI-compatible, but its Responses deployment rejects
/// forced tool choices and a few first-party-only fields.
/// </summary>
internal static class CommandCodeResponsesRequestNormalizer
{
    private const string CommandCodeHost = "api.commandcode.ai";

    internal static bool AppliesTo(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var endpoint) &&
               string.Equals(endpoint.Host, CommandCodeHost, StringComparison.OrdinalIgnoreCase);
    }

    internal static string Normalize(string rawJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);

        var root = JsonNode.Parse(rawJson);
        if (root is not JsonObject request)
        {
            return rawJson;
        }

        var changed = false;

        // The Provider API does not persist Responses state and has no
        // developer-role surface. The gateway already owns replay state.
        if (request.Remove("store"))
        {
            changed = true;
        }

        if (request["tool_choice"] is JsonObject)
        {
            request["tool_choice"] = "auto";
            changed = true;
        }
        else if (request["tool_choice"] is JsonValue choice &&
                 choice.TryGetValue<string>(out var choiceValue) &&
                 string.Equals(choiceValue, "required", StringComparison.OrdinalIgnoreCase))
        {
            request["tool_choice"] = "auto";
            changed = true;
        }

        if (request["input"] is JsonArray input)
        {
            foreach (var item in input)
            {
                if (item is JsonObject inputItem &&
                    inputItem["role"] is JsonValue role &&
                    role.TryGetValue<string>(out var roleValue) &&
                    string.Equals(roleValue, "developer", StringComparison.OrdinalIgnoreCase))
                {
                    inputItem["role"] = "system";
                    changed = true;
                }
            }

            // CommandCode rejects a system message between a function call and
            // its result. Replay inserts current instructions in that position;
            // keep all instructions, ahead of the otherwise unchanged transcript.
            if (input.OfType<JsonObject>().Any(item => ReadString(item, "type") == "function_call_output"))
            {
                var systemMessages = input.OfType<JsonObject>()
                    .Where(item => ReadString(item, "role") == "system" &&
                        (!item.ContainsKey("type") || ReadString(item, "type") == "message")).ToArray();
                var insertionIndex = 0;
                foreach (var message in systemMessages)
                {
                    var index = input.IndexOf(message);
                    if (index != insertionIndex)
                    {
                        input.RemoveAt(index);
                        input.Insert(insertionIndex, message);
                        changed = true;
                    }

                    insertionIndex++;
                }
            }
        }

        return changed ? root.ToJsonString() : rawJson;
    }

    private static string? ReadString(JsonObject item, string name)
        => item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
