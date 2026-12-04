using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server;

/// <summary>
/// Disambiguates tool call identifiers when stateless or cross-route Responses
/// input contains multiple strictly sequential, closed tool rounds that reuse
/// the same call_id (or duplicate tool item ids), preserving round order and content.
/// </summary>
internal static class ResponsesToolRoundDisambiguator
{
    internal static string DisambiguateRequestJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return rawJson;
        }

        using var document = JsonDocument.Parse(rawJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("input", out var input) ||
            input.ValueKind != JsonValueKind.Array ||
            !NeedsDisambiguation(input))
        {
            return rawJson;
        }

        var request = JsonNode.Parse(rawJson) as JsonObject;
        if (request?["input"] is not JsonArray inputArray || !DisambiguateInput(inputArray))
        {
            return rawJson;
        }

        return request.ToJsonString();
    }

    internal static bool DisambiguateInput(JsonArray input)
    {
        var callCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var itemIdCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var usedCallIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in input)
        {
            if (node is not JsonObject item)
            {
                continue;
            }

            var type = ReadString(item, "type");
            if (IsToolCallType(type))
            {
                if (ReadString(item, "call_id") is { Length: > 0 } callId)
                {
                    usedCallIds.Add(callId);
                    callCounts[callId] = callCounts.GetValueOrDefault(callId, 0) + 1;
                }
                if (ReadString(item, "id") is { Length: > 0 } itemId)
                {
                    itemIdCounts[itemId] = itemIdCounts.GetValueOrDefault(itemId, 0) + 1;
                }
            }
            else if (IsToolCallOutputType(type))
            {
                if (ReadString(item, "call_id") is { Length: > 0 } callId)
                {
                    usedCallIds.Add(callId);
                }
                if (ReadString(item, "id") is { Length: > 0 } itemId)
                {
                    itemIdCounts[itemId] = itemIdCounts.GetValueOrDefault(itemId, 0) + 1;
                }
            }
        }

        var hasCollidingCalls = callCounts.Values.Any(static count => count > 1);
        var hasCollidingIds = itemIdCounts.Values.Any(static count => count > 1);
        if (!hasCollidingCalls && !hasCollidingIds)
        {
            return false;
        }

        var eligibleCallIds = hasCollidingCalls
            ? FindEligibleSequentialCollidingCallIds(input, callCounts)
            : new HashSet<string>(StringComparer.Ordinal);
        var hasEligibleDuplicateIds = hasCollidingIds && HasEligibleCollidingItemIds(input, itemIdCounts);
        if (eligibleCallIds.Count == 0 && !hasEligibleDuplicateIds)
        {
            return false;
        }

        var roundByCallId = new Dictionary<string, int>(StringComparer.Ordinal);
        var activeReplacementByCallId = new Dictionary<string, string?>(StringComparer.Ordinal);
        var seenItemIds = new HashSet<string>(StringComparer.Ordinal);
        var changed = false;

        for (var index = 0; index < input.Count; index++)
        {
            if (input[index] is not JsonObject item)
            {
                continue;
            }

            var type = ReadString(item, "type");
            if (IsToolCallType(type))
            {
                var itemCallId = ReadString(item, "call_id");
                if (itemCallId is { Length: > 0 } && eligibleCallIds.Contains(itemCallId))
                {
                    var round = roundByCallId.GetValueOrDefault(itemCallId, 0) + 1;
                    roundByCallId[itemCallId] = round;
                    if (round == 1)
                    {
                        activeReplacementByCallId[itemCallId] = null;
                    }
                    else
                    {
                        var replacement = CreateUniqueCallId(itemCallId, round, usedCallIds);
                        activeReplacementByCallId[itemCallId] = replacement;
                        item["call_id"] = replacement;
                        changed = true;
                    }
                }

                if (ReadString(item, "id") is { Length: > 0 } existingId &&
                    !seenItemIds.Add(existingId) &&
                    !IsPrecededByOpaqueReasoning(input, index))
                {
                    var effectiveCallId = ReadString(item, "call_id") ?? existingId;
                    item["id"] = CreateUniqueToolItemId(type!, effectiveCallId, seenItemIds);
                    changed = true;
                }
            }
            else if (IsToolCallOutputType(type))
            {
                var itemCallId = ReadString(item, "call_id");
                if (itemCallId is { Length: > 0 } &&
                    activeReplacementByCallId.TryGetValue(itemCallId, out var replacement) &&
                    replacement is not null)
                {
                    item["call_id"] = replacement;
                    changed = true;
                }

                if (ReadString(item, "id") is { Length: > 0 } existingId &&
                    !seenItemIds.Add(existingId))
                {
                    var effectiveCallId = ReadString(item, "call_id") ?? existingId;
                    item["id"] = CreateUniqueToolOutputItemId(type!, effectiveCallId, seenItemIds);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool NeedsDisambiguation(JsonElement input)
    {
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
        var seenItemIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = ReadString(item, "type");
            if (IsToolCallType(type))
            {
                if (ReadString(item, "call_id") is { Length: > 0 } callId && !seenCallIds.Add(callId))
                {
                    return true;
                }
                if (ReadString(item, "id") is { Length: > 0 } itemId && !seenItemIds.Add(itemId))
                {
                    return true;
                }
            }
            else if (IsToolCallOutputType(type))
            {
                if (ReadString(item, "id") is { Length: > 0 } itemId && !seenItemIds.Add(itemId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static HashSet<string> FindEligibleSequentialCollidingCallIds(
        JsonArray input,
        Dictionary<string, int> callCounts)
    {
        var states = new Dictionary<string, SequentialRoundState>(StringComparer.Ordinal);
        foreach (var (callId, count) in callCounts)
        {
            if (count > 1)
            {
                states[callId] = new SequentialRoundState();
            }
        }

        if (states.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        for (var index = 0; index < input.Count; index++)
        {
            if (input[index] is not JsonObject item)
            {
                continue;
            }

            var type = ReadString(item, "type");
            var callId = ReadString(item, "call_id");
            if (string.IsNullOrEmpty(callId) || !states.TryGetValue(callId, out var state) || !state.Eligible)
            {
                continue;
            }

            if (IsToolCallType(type))
            {
                if (IsPrecededByOpaqueReasoning(input, index))
                {
                    // Native encrypted reasoning items remain bound to their exact original call_id.
                    state.Eligible = false;
                    continue;
                }

                if (state.HasOpenRound && !state.OpenRoundHasOutput)
                {
                    state.Eligible = false;
                    continue;
                }

                state.HasOpenRound = true;
                state.OpenRoundHasOutput = false;
                state.CurrentCallType = type!;
            }
            else if (IsToolCallOutputType(type))
            {
                if (!state.HasOpenRound)
                {
                    state.Eligible = false;
                    continue;
                }

                var expectedOutputType = state.CurrentCallType == "function_call"
                    ? "function_call_output"
                    : "custom_tool_call_output";
                if (!string.Equals(type, expectedOutputType, StringComparison.Ordinal))
                {
                    state.Eligible = false;
                    continue;
                }

                state.OpenRoundHasOutput = true;
            }
        }

        var eligible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (callId, state) in states)
        {
            if (state.Eligible && state.HasOpenRound && state.OpenRoundHasOutput)
            {
                eligible.Add(callId);
            }
        }

        return eligible;
    }

    private static bool HasEligibleCollidingItemIds(JsonArray input, Dictionary<string, int> itemIdCounts)
    {
        for (var index = 0; index < input.Count; index++)
        {
            if (input[index] is not JsonObject item)
            {
                continue;
            }

            var type = ReadString(item, "type");
            if (!IsToolCallType(type) && !IsToolCallOutputType(type))
            {
                continue;
            }

            if (ReadString(item, "id") is { Length: > 0 } itemId &&
                itemIdCounts.GetValueOrDefault(itemId, 0) > 1 &&
                (!IsToolCallType(type) || !IsPrecededByOpaqueReasoning(input, index)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPrecededByOpaqueReasoning(JsonArray input, int toolCallIndex)
    {
        var cursor = toolCallIndex - 1;
        while (cursor >= 0 && input[cursor] is JsonObject previousTool && IsToolCallType(ReadString(previousTool, "type")))
        {
            cursor--;
        }

        if (cursor < 0 || input[cursor] is not JsonObject reasoning ||
            !string.Equals(ReadString(reasoning, "type"), "reasoning", StringComparison.Ordinal))
        {
            return false;
        }

        return reasoning["encrypted_content"] is { } opaque &&
            (opaque is not JsonValue text || !text.TryGetValue<string>(out var encrypted) || !string.IsNullOrEmpty(encrypted));
    }

    private static string CreateUniqueCallId(string originalCallId, int round, HashSet<string> usedCallIds)
    {
        for (var salt = 0; ; salt++)
        {
            var seed = salt == 0 ? $"{originalCallId}\0{round}" : $"{originalCallId}\0{round}\0{salt}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
            var candidate = "call_" + Convert.ToHexString(hash)[..24].ToLowerInvariant();
            if (usedCallIds.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string CreateUniqueToolItemId(string type, string callId, HashSet<string> seenItemIds)
    {
        var prefix = string.Equals(type, "custom_tool_call", StringComparison.Ordinal) ? "ctc_" : "fc_";
        return CreateUniquePrefixedId(prefix, callId, seenItemIds);
    }

    private static string CreateUniqueToolOutputItemId(string type, string callId, HashSet<string> seenItemIds)
    {
        var prefix = string.Equals(type, "custom_tool_call_output", StringComparison.Ordinal) ? "ctco_" : "fco_";
        return CreateUniquePrefixedId(prefix, callId, seenItemIds);
    }

    private static string CreateUniquePrefixedId(string prefix, string seedBase, HashSet<string> seenItemIds)
    {
        for (var salt = 0; ; salt++)
        {
            var seed = salt == 0 ? $"{prefix}\0{seedBase}" : $"{prefix}\0{seedBase}\0{salt}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
            var candidate = prefix + Convert.ToHexString(hash)[..24].ToLowerInvariant();
            if (seenItemIds.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static bool IsToolCallType(string? type)
        => string.Equals(type, "function_call", StringComparison.Ordinal) ||
           string.Equals(type, "custom_tool_call", StringComparison.Ordinal);

    private static bool IsToolCallOutputType(string? type)
        => string.Equals(type, "function_call_output", StringComparison.Ordinal) ||
           string.Equals(type, "custom_tool_call_output", StringComparison.Ordinal);

    private static string? ReadString(JsonElement item, string property)
        => item.ValueKind == JsonValueKind.Object &&
           item.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadString(JsonObject item, string property)
        => item[property] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private sealed class SequentialRoundState
    {
        public bool Eligible { get; set; } = true;
        public bool HasOpenRound { get; set; }
        public bool OpenRoundHasOutput { get; set; }
        public string CurrentCallType { get; set; } = string.Empty;
    }
}
