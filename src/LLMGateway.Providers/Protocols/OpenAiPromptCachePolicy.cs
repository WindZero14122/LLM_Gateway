using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Providers.Protocols;

internal static class OpenAiPromptCachePolicy
{
    internal static void Copy(JsonElement source, JsonObject target, bool toChat)
    {
        if (source.TryGetProperty("prompt_cache_key", out var key))
        {
            if (key.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw Invalid("prompt_cache_key");
            target["prompt_cache_key"] = JsonNode.Parse(key.GetRawText());
        }
        if (source.TryGetProperty("prompt_cache_retention", out var retention))
        {
            if (retention.ValueKind != JsonValueKind.Null &&
                (retention.ValueKind != JsonValueKind.String || retention.GetString() is not ("in_memory" or "24h")))
                throw Invalid("prompt_cache_retention");
            target["prompt_cache_retention"] = JsonNode.Parse(retention.GetRawText());
        }
        if (source.TryGetProperty("prompt_cache_options", out var options))
        {
            if (options.ValueKind != JsonValueKind.Object) throw Invalid("prompt_cache_options");
            foreach (var property in options.EnumerateObject())
            {
                if (property.Name == "mode" && property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is "implicit" or "explicit") continue;
                if (property.Name == "ttl" && property.Value.ValueKind == JsonValueKind.String &&
                    (property.Value.GetString() == "30m" || (!toChat && property.Value.GetString() == "12h"))) continue;
                throw Invalid("prompt_cache_options." + property.Name);
            }
            target["prompt_cache_options"] = JsonNode.Parse(options.GetRawText());
        }
    }

    internal static void CopyBreakpoint(JsonElement source, JsonObject target)
    {
        if (!source.TryGetProperty("prompt_cache_breakpoint", out var breakpoint)) return;
        if (breakpoint.ValueKind != JsonValueKind.Object ||
            !breakpoint.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() != "explicit")
            throw Invalid("prompt_cache_breakpoint");
        foreach (var property in breakpoint.EnumerateObject())
        {
            if (property.Name == "mode") continue;
            // Per-block overrides support both values on both protocols, even though
            // Chat's request-wide default TTL currently only accepts 30m.
            if (property.Name == "ttl" && property.Value.ValueKind == JsonValueKind.String &&
                property.Value.GetString() is "30m" or "12h") continue;
            throw Invalid("prompt_cache_breakpoint." + property.Name);
        }
        target["prompt_cache_breakpoint"] = JsonNode.Parse(breakpoint.GetRawText());
    }

    private static ProtocolAdapterException Invalid(string parameter)
        => new("unsupported_protocol_parameter", $"The cache parameter '{parameter}' has an invalid value or no equivalent on the selected protocol.", parameter);
}
