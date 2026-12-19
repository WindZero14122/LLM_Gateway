using System.Text.Json;

namespace LLMGateway.Core.Usage;

/// <summary>Canonical, allowlisted facts from an OAuth wire payload, not a billing inference.</summary>
public static class UsageServiceTier
{
    public static string? Normalize(string? value) => value switch
    {
        "default" or "priority" or "fast" or "auto" or "flex" or "scale" => value,
        _ => null
    };

    public static string? Read(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;

        string? tier = null;
        var found = false;
        foreach (var property in obj.EnumerateObject())
        {
            if (!property.NameEquals("service_tier")) continue;
            if (found || property.Value.ValueKind != JsonValueKind.String) return null;
            found = true;
            tier = Normalize(property.Value.GetString());
        }

        return tier;
    }
}
