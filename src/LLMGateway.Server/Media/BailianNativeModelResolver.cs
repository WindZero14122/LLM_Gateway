using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.Media;

internal static class BailianNativeModelResolver
{
    internal static bool IsProviderAvailable(StoredProvider provider)
        => provider.Enabled && provider.Kind == ProviderKind.BailianTokenPlan &&
           BailianMediaProvider.HasFixedEndpoint(provider.Kind, provider.BaseUrl) &&
           provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle;

    internal static bool TryResolve(GatewayRuntimeSnapshot snapshot, StoredProvider provider,
        BailianNativeModel native, string? requestedId, out StoredProviderModel? model)
    {
        model = null;
        if (!IsProviderAvailable(provider)) return false;
        var canonicalId = native.GetProviderModelId(provider.Id);
        if (requestedId is not null && !MatchesId(requestedId, canonicalId)) return false;
        if (!snapshot.NativeMediaModels.TryGetValue(canonicalId, out var stored))
            return requestedId is null && native.AllowsImplicitLegacy;
        if (!MatchesExplicitModel(stored, provider, native)) return false;

        model = stored;
        return true;
    }

    internal static bool MatchesExplicitModel(StoredProviderModel stored, StoredProvider provider, BailianNativeModel native)
        => stored.CustomConnectionJson is null && stored.Enabled && MatchesId(stored.ProviderId, provider.Id) && stored.PrimaryModelType == native.ModelType &&
           string.Equals(stored.UpstreamModelId, native.UpstreamModelId, StringComparison.Ordinal) &&
           (native.ModelType != ModelType.SpeechRecognition ||
            GatewayConfigurationJson.DeserializeCapabilities(stored.CapabilitiesJson).GetState(Capability.Audio) != CapabilityState.Unsupported);

    internal static bool MatchesId(string? first, string? second)
        => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    internal static bool TryReadOptionalProviderModelId(JsonElement body, out string? id)
    {
        id = null;
        if (!body.TryGetProperty("provider_model_id", out var value)) return true;
        if (value.ValueKind != JsonValueKind.String) return false;
        try
        {
            id = value.GetString();
            return id is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(id) &&
                   id == id.Trim() && !id.Any(char.IsControl);
        }
        catch (InvalidOperationException) // JSON can parse a surrogate escape which cannot be decoded as a string.
        {
            return false;
        }
    }
}
