using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public sealed record RacePoolPickerCandidate(
    StoredProviderModel Model,
    string ProviderName,
    bool CanSelect,
    string StatusText);

public static class RacePoolPickerCatalog
{
    /// <summary>Shared retired-provider filter so the picker, import entry, and save validation agree.</summary>
    public static bool IsRetiredSenseNovaBuiltIn(string providerId)
        => string.Equals(providerId, "provider-builtin-sensenova", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(providerId, "provider-builtin-sensenova-legacy", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<RacePoolPickerCandidate> Build(StoredGatewaySnapshot snapshot, string? poolId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var providers = snapshot.Providers.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var existingMembers = poolId is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : snapshot.RacePools.FirstOrDefault(pool => string.Equals(pool.Id, poolId, StringComparison.OrdinalIgnoreCase))?.Members
                .Select(static member => member.ProviderModelId).ToHashSet(StringComparer.OrdinalIgnoreCase)
              ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return snapshot.ProviderModels
            .Where(model => providers.TryGetValue(model.ProviderId, out var provider) &&
                            provider.Enabled &&
                            !IsRetiredSenseNovaBuiltIn(provider.Id) && !IsDecisionModel(provider, model) &&
                            !CompatibleModelProtocolPolicy.IsDedicated(model.Protocol ?? provider.Protocol))
            .Select(model =>
            {
                var provider = providers[model.ProviderId];
                var inPool = existingMembers.Contains(model.Id);
                var canSelect = RacePoolUiRules.IsSelectableForRacePool(
                                    modelEnabled: model.Enabled,
                                    modelId: model.Id,
                                    excludedMemberModelIds: existingMembers,
                                    providerEnabled: provider.Enabled,
                                    providerId: provider.Id);
                var status = inPool
                        ? "已在此竞争池"
                            : !model.Enabled
                                ? "模型已停用"
                                : canSelect
                                    ? "可添加"
                                    : "不可添加";
                return new RacePoolPickerCandidate(model, provider.Name, canSelect, status);
            })
            .OrderBy(static candidate => candidate.ProviderName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static candidate => candidate.Model.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static candidate => candidate.Model.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsDecisionModel(StoredProvider provider, StoredProviderModel model)
    {
        var modelTypes = GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson);
        var protocol = model.Protocol ?? provider.Protocol;
        return DecisionModelProtocolPolicy.IsDecisionModel(modelTypes, model.PrimaryModelType) ||
            DecisionModelProtocolPolicy.IsSupported(protocol ?? UpstreamProtocol.ChatCompletions);
    }

    /// <summary>Shared search predicate so filtering stays consistent across picker redraws.</summary>
    public static bool MatchesQuery(RacePoolPickerCandidate candidate, string query)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var model = candidate.Model;
        return candidate.ProviderName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            model.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            model.UpstreamModelId.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            (model.PublicModelId?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false);
    }
}
