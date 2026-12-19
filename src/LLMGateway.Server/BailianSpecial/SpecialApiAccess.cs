using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server;

/// <summary>Reads explicit operation grants for a strict Local API Key partition; missing or malformed means no access.</summary>
internal sealed class SpecialApiAccess(IStoredGatewayConfigurationRepository repository)
{
    internal async Task<IReadOnlyList<SpecialApiModelGrant>> ReadAsync(
        GatewayAuthenticationPartition? partition, string operation, CancellationToken cancellationToken)
    {
        if (partition is not { IsLocalApiKey: true } || !SpecialApiModelGrants.IsKnownOperation(operation)) return [];
        var json = await repository.GetAppSettingAsync(SpecialApiModelGrants.SettingKey, cancellationToken).ConfigureAwait(false);
        if (!SpecialApiModelGrants.TryRead(json, out var grants)) return [];
        return grants.Where(grant => grant.Operation == operation &&
            GatewayAuthenticationPartition.ForLocalApiKey(grant.LocalKeyId) == partition).ToArray();
    }

    internal async Task<SpecialApiModelGrant?> ResolveModelGrantAsync(
        GatewayAuthenticationPartition? partition, string operation, string publicModelId, CancellationToken cancellationToken)
    {
        if (!SpecialApiModelGrants.IsCanonicalId(publicModelId)) return null;
        var grants = await ReadAsync(partition, operation, cancellationToken).ConfigureAwait(false);
        return grants.SingleOrDefault(grant => string.Equals(grant.PublicModelId, publicModelId, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool MatchesModel(SpecialApiModelGrant grant, string alias, string providerId, string providerModelId)
        => string.Equals(grant.PublicModelId, alias, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(grant.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(grant.ProviderModelId, providerModelId, StringComparison.OrdinalIgnoreCase);
}
