using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Providers.WorkBuddy;

/// <summary>
/// Normalizes the WorkBuddy chat protocol while preserving business content.
/// </summary>
public sealed record WorkBuddyNormalizationResult(string Json, IReadOnlyDictionary<string, int> IdentityRuleHits)
{
    public IReadOnlyDictionary<string, int> InstructionRuleHits { get; init; } = new Dictionary<string, int>();
}

public static class WorkBuddyRequestAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Normalizes OpenAI Chat Completions JSON to comply with WorkBuddy upstream requirements:
    /// 1. Force stream: true
    /// 2. Rewrites role: "developer" to "system"
    /// 3. Adapts explicit system/assistant identity declarations
    /// 4. Ensures tool_choice is string or null
    /// </summary>
    public static string NormalizeRequest(string rawJson, string? targetModelId = null)
        => NormalizeRequestDetailed(rawJson, targetModelId).Json;

    public static WorkBuddyNormalizationResult NormalizeRequestDetailed(string rawJson, string? targetModelId = null)
    {
        var hits = new Dictionary<string, int>();
        var instructionHits = new Dictionary<string, int>();
        var node = JsonNode.Parse(rawJson);
        if (node is not JsonObject root)
        {
            return new(rawJson, hits);
        }

        // 1. Force streaming
        root["stream"] = true;
        if (!root.ContainsKey("stream_options")) root["stream_options"] = new JsonObject { ["include_usage"] = true };

        // 2. Map model if specified
        if (!string.IsNullOrWhiteSpace(targetModelId))
        {
            root["model"] = targetModelId;
        }

        // 3. Process messages array
        if (root["messages"] is JsonArray messages)
        {
            foreach (var msgNode in messages)
            {
                if (msgNode is not JsonObject msg) continue;

                // Rewrite developer -> system
                if (msg["role"]?.GetValue<string>() is "developer")
                {
                    msg["role"] = "system";
                }

                if (msg["role"]?.GetValue<string>() is not ("system" or "assistant")) continue;
                // Adapt only explicit identity declarations.
                if (msg["content"] is JsonValue contentVal && contentVal.TryGetValue<string>(out var contentStr))
                {
                    msg["content"] = AdaptText(contentStr, msg["role"]?.GetValue<string>() == "system");
                }
                else if (msg["content"] is JsonArray contentArr)
                {
                    foreach (var part in contentArr)
                    {
                        if (part is JsonObject partObj && partObj["text"] is JsonValue textVal && textVal.TryGetValue<string>(out var textStr))
                        {
                            partObj["text"] = AdaptText(textStr, msg["role"]?.GetValue<string>() == "system");
                        }
                    }
                }
            }
            if (messages.Count > 0 && messages[0] is JsonObject first &&
                !string.Equals(first["role"]?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase))
                messages.Insert(0, new JsonObject { ["role"] = "system", ["content"] = "You are a helpful assistant." });
        }

        // 4. Sanitize tool_choice (upstream only accepts string, not object)
        if (root["tool_choice"] is JsonObject choice)
        {
            var type = choice["type"]?.GetValue<string>();
            if (type == "function") root["tool_choice"] = choice["function"]?["name"]?.GetValue<string>() ?? "auto";
            else if (type == "none") { root.Remove("tool_choice"); root.Remove("tools"); root.Remove("functions"); }
            else if (type is "auto" or "required") root["tool_choice"] = type;
            else root.Remove("tool_choice");
        }
        else if (root["tool_choice"] is JsonValue choiceValue && choiceValue.TryGetValue<string>(out var choiceText) &&
                 string.Equals(choiceText, "none", StringComparison.OrdinalIgnoreCase))
        {
            root.Remove("tool_choice");
            root.Remove("tools");
            root.Remove("functions");
        }

        return new(root.ToJsonString(JsonOptions), hits) { InstructionRuleHits = instructionHits };

        string AdaptText(string text, bool system)
        {
            if (system) text = WorkBuddyHostInstructionAdapter.AdaptDshSystem(text, instructionHits);
            return WorkBuddyIdentityAdapter.Adapt(text, hits);
        }
    }

    /// <summary>
    /// Filters out invalid SSE lines like empty "tool_calls": [] to prevent fragmentation
    /// </summary>
    public static string? SanitizeSseChunk(string ssePayload)
    {
        if (string.IsNullOrWhiteSpace(ssePayload)) return null;

        try
        {
            using var doc = JsonDocument.Parse(ssePayload);
            var root = doc.RootElement;
            if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("delta", out var delta))
                {
                    if (delta.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array && tc.GetArrayLength() == 0)
                    {
                        // Clean empty tool_calls array
                        var node = JsonNode.Parse(ssePayload);
                        if (node?["choices"]?[0]?["delta"] is JsonObject deltaObj)
                        {
                            deltaObj.Remove("tool_calls");
                            return node.ToJsonString(JsonOptions);
                        }
                    }
                }
            }
        }
        catch
        {
            // If json parse fails, return raw payload safely
        }

        return ssePayload;
    }
}
