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

        try
        {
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
        catch (InvalidOperationException)
        {
            // JsonDocument can accept an escaped unpaired surrogate and reject it when decoded.
            // Optional telemetry must not change request delivery or response settlement.
            return null;
        }
    }
}
