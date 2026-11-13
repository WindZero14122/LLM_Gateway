using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Core;

/// <summary>Versioned, credential-free app_settings encoding for provider transport.</summary>
public static class ProviderNetworkSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
    public static string Key(string providerId) => "Provider.Network." + providerId;
    public static string Serialize(ProviderNetworkOptions options) => JsonSerializer.Serialize(options.Normalize(), JsonOptions);
    public static ProviderNetworkOptions Deserialize(string? json)
        => string.IsNullOrWhiteSpace(json) ? ProviderNetworkOptions.Direct
            : (JsonSerializer.Deserialize<ProviderNetworkOptions>(json, JsonOptions)
                ?? throw new JsonException("Provider network settings must be an object.")).Normalize();
}
