using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Server;

/// <summary>Builds explicit catalog entries without requiring upstream endpoint objects.</summary>
public static class GatewayExplicitModelCatalog
{
    public static IReadOnlyList<ExposedModel> Build(
        StoredGatewaySnapshot stored,
        IReadOnlySet<string> providerModelIds,
        IReadOnlySet<string> nativeMediaModelIds,
        ILogger? logger = null)
    {
        var pools = new Dictionary<string, RaceModelConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var pool in stored.RacePools)
        {
            var members = pool.Members.Where(member => !nativeMediaModelIds.Contains(member.ProviderModelId)).Select(member => new RaceModelMember(
                member.ProviderModelId, member.Priority, member.IsEnabled, stage: member.Stage)).ToArray();
            if (members.Length == 0 && pool.Members.Any(member => nativeMediaModelIds.Contains(member.ProviderModelId))) continue;
            pools.Add(pool.Id, new RaceModelConfig(members, pool.AllowUnknownCapabilities, pool.FallbackMode,
                pool.EnableInternalReuse, pool.CompetitionFirstOutputTimeoutSeconds, pool.FallbackFirstOutputTimeoutSeconds,
                pool.DefaultReasoningEffort));
        }

        var exposedModels = new List<ExposedModel>();
        foreach (var model in stored.ExposedModels)
        {
            if (string.Equals(model.Kind, ExposedModelKind.Direct.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(model.DirectProviderModelId) || !providerModelIds.Contains(model.DirectProviderModelId))
                {
                    logger?.LogWarning("Ignoring direct exposed model {PublicModelId} because its target is not configured.", model.PublicModelId);
                    continue;
                }
                exposedModels.Add(ExposedModel.Direct(model.PublicModelId, model.DisplayName,
                    new DirectModelMapping(model.DirectProviderModelId), model.Enabled, stableId: model.Id));
                continue;
            }

            if (string.Equals(model.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                RaceModelConfig? config = null;
                if (!string.IsNullOrWhiteSpace(model.RacePoolId)) pools.TryGetValue(model.RacePoolId, out config);
                if (config is null && !string.IsNullOrWhiteSpace(model.RaceConfigJson))
                    config = GatewayConfigurationJson.DeserializeRace(model.RaceConfigJson);
                if (config is null)
                {
                    logger?.LogWarning("Ignoring race exposed model {PublicModelId} because its pool is not configured.", model.PublicModelId);
                    continue;
                }
                if (config.Members.Any(member => nativeMediaModelIds.Contains(member.ProviderModelId))) continue;
                exposedModels.Add(ExposedModel.Race(model.PublicModelId, model.DisplayName, config, model.Enabled, stableId: model.Id));
                continue;
            }

            logger?.LogWarning("Ignoring exposed model {PublicModelId} with unknown kind {Kind}.", model.PublicModelId, model.Kind);
        }

        return exposedModels;
    }
}
