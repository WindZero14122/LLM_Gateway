using LLMGateway.Core;
using LLMGateway.Core.Integrations;

namespace LLMGateway.Infrastructure.Persistence;

public static class StoredGatewayReasoningCatalog
{
    public static IReadOnlyList<DshReasoningEffortModel> Build(StoredGatewaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var providers = snapshot.Providers
            .Where(static provider => provider.Enabled)
            .ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var providerModels = snapshot.ProviderModels
            .Where(model => model.Enabled && providers.ContainsKey(model.ProviderId))
            .ToDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);
        var racePools = snapshot.RacePools.ToDictionary(static pool => pool.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<DshReasoningEffortModel>();
        var seenPublicIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var exposed in snapshot.ExposedModels)
        {
            if (!exposed.Enabled || !seenPublicIds.Add(exposed.PublicModelId))
            {
                continue;
            }

            IReadOnlyList<ReasoningEffort>? efforts = exposed.Kind switch
            {
                nameof(ExposedModelKind.Direct) => ResolveDirect(exposed, providerModels, providers),
                nameof(ExposedModelKind.Race) => ResolveRace(exposed, racePools, providerModels, providers),
                _ => null
            };

            if (efforts is not null)
            {
                result.Add(new DshReasoningEffortModel(exposed.PublicModelId, efforts));
            }
            else
            {
                seenPublicIds.Remove(exposed.PublicModelId);
            }
        }

        // Provider models are exposed implicitly by the gateway, using the same
        // stable ID generation as GatewayCatalog.GetEnabledModels. They must be
        // included here or syncing only explicit mappings would miss the common
        // "Provider Name/Model Name" IDs used by DSH custom providers.
        foreach (var model in snapshot.ProviderModels
                     .Where(model => model.Enabled && providers.ContainsKey(model.ProviderId))
                     .OrderBy(static model => model.ProviderId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static model => model.Id, StringComparer.OrdinalIgnoreCase))
        {
            var provider = providers[model.ProviderId];
            var baseId = $"{provider.Name}/{model.DisplayName}";
            var publicId = baseId;
            if (!seenPublicIds.Add(publicId))
            {
                publicId = $"{baseId} [{provider.Id}/{model.Id}]";
                var suffix = 2;
                while (!seenPublicIds.Add(publicId))
                {
                    publicId = $"{baseId} [{provider.Id}/{model.Id}-{suffix++}]";
                }
            }

            var efforts = ResolveEfforts(model, providers[model.ProviderId]);
            if (efforts is not null)
            {
                result.Add(new DshReasoningEffortModel(publicId, efforts));
            }
            else
            {
                seenPublicIds.Remove(publicId);
            }
        }

        return result.AsReadOnly();
    }

    private static IReadOnlyList<ReasoningEffort>? ResolveDirect(
        StoredExposedModel exposed,
        IReadOnlyDictionary<string, StoredProviderModel> providerModels,
        IReadOnlyDictionary<string, StoredProvider> providers)
    {
        if (string.IsNullOrWhiteSpace(exposed.DirectProviderModelId) ||
            !providerModels.TryGetValue(exposed.DirectProviderModelId, out var model))
        {
            return null;
        }

        return ResolveEfforts(model, providers[model.ProviderId]);
    }

    private static IReadOnlyList<ReasoningEffort>? ResolveRace(
        StoredExposedModel exposed,
        IReadOnlyDictionary<string, StoredRacePool> racePools,
        IReadOnlyDictionary<string, StoredProviderModel> providerModels,
        IReadOnlyDictionary<string, StoredProvider> providers)
    {
        IReadOnlyList<(string ProviderModelId, bool IsEnabled)> members;
        if (!string.IsNullOrWhiteSpace(exposed.RacePoolId))
        {
            if (!racePools.TryGetValue(exposed.RacePoolId, out var pool))
            {
                return null;
            }

            members = pool.Members
                .OrderBy(static member => member.Priority)
                .Select(static member => (member.ProviderModelId, member.IsEnabled))
                .ToArray();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(exposed.RaceConfigJson))
            {
                return null;
            }

            try
            {
                members = GatewayConfigurationJson.DeserializeRace(exposed.RaceConfigJson)
                    .Members
                    .Select(static member => (member.ProviderModelId, member.IsEnabled))
                    .ToArray();
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or NullReferenceException)
            {
                return null;
            }
        }

        var resolved = new List<IReadOnlyList<ReasoningEffort>>();
        foreach (var member in members)
        {
            if (!member.IsEnabled || !providerModels.TryGetValue(member.ProviderModelId, out var model))
            {
                continue;
            }

            var efforts = ResolveEfforts(model, providers[model.ProviderId]);
            if (efforts is null)
            {
                continue;
            }

            resolved.Add(efforts);
        }

        if (resolved.Count == 0)
        {
            return null;
        }

        var intersection = resolved[0]
            .Where(effort => resolved.Skip(1).All(other => other.Contains(effort)))
            .ToArray();
        return Array.AsReadOnly(intersection);
    }

    private static IReadOnlyList<ReasoningEffort>? ResolveEfforts(
        StoredProviderModel model,
        StoredProvider provider)
    {
        try
        {
            var capabilities = GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson);
            var configuredEfforts = GatewayConfigurationJson.DeserializeReasoningEfforts(model.ReasoningEffortsJson);
            return ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
                capabilities.GetState(Capability.Reasoning),
                configuredEfforts,
                provider.Kind);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
