using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Infrastructure.Persistence;

public sealed record StoredCustomModelConnection(string OwnerId, string ModelId, string UpstreamModelId,
    ModelType ModelType, UpstreamProtocol Protocol, string BaseUrl, string CredentialId, string ProtectedApiKey)
{
    public string Serialize() => JsonSerializer.Serialize(this);

    public static StoredCustomModelConnection? Read(string? value)
    {
        if (value is not { Length: > 0 and <= 32768 }) return null;
        try { return JsonSerializer.Deserialize<StoredCustomModelConnection>(value); }
        catch (JsonException) { return null; }
    }

    public static bool TryGetModelId(string routeId, out string modelId)
    {
        modelId = CustomModelProtocolPolicy.IsRouteId(routeId) ? routeId[CustomModelProtocolPolicy.RoutePrefix.Length..] : string.Empty;
        return modelId.Length > 0;
    }

    public static StoredProvider? FindProvider(StoredGatewaySnapshot snapshot, string routeId)
    {
        if (!TryGetModelId(routeId, out var modelId))
            return snapshot.Providers.FirstOrDefault(provider => provider.Id == routeId);
        if (snapshot.Providers.Any(provider => string.Equals(provider.Id, routeId, StringComparison.OrdinalIgnoreCase)))
            return null;
        var model = snapshot.ProviderModels.FirstOrDefault(model => model.Id == modelId);
        var owner = model is null ? null : snapshot.Providers.FirstOrDefault(provider => provider.Id == model.ProviderId);
        return model is null || owner is null ? null : Read(model.CustomConnectionJson)?.Bind(model, owner);
    }

    public StoredProvider? Bind(StoredProviderModel model, StoredProvider owner)
    {
        if (OwnerId != owner.Id || model.ProviderId != owner.Id || ModelId != model.Id ||
            UpstreamModelId != model.UpstreamModelId || ModelType != (model.PrimaryModelType ?? LLMGateway.Core.ModelType.TextGeneration) ||
            !Guid.TryParseExact(CredentialId, "N", out _) ||
            string.IsNullOrEmpty(ProtectedApiKey) || !WindowsDpapiSecretProtector.IsProtectedEnvelope(ProtectedApiKey) ||
            !CustomModelProtocolPolicy.TryValidate(ModelType, Protocol, BaseUrl, out var address)) return null;

        // Synthetic route identity keeps auth, retries and continuation state separate from the owner.
        return new StoredProvider(CustomModelProtocolPolicy.RoutePrefix + model.Id, owner.Name, address!.AbsoluteUri, ProtectedApiKey,
            owner.Enabled && model.Enabled, owner.SortOrder, owner.TestConcurrency, owner.TimeoutSeconds,
            Protocol: Protocol, PrimaryCredentialId: CredentialId);
    }
}
