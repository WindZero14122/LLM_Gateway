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
    private static readonly HashSet<string> RetiredProviderIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "provider-builtin-sensenova",
        "provider-builtin-sensenova-legacy"
    };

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
            .Where(model => !providers.TryGetValue(model.ProviderId, out var provider) || !RetiredProviderIds.Contains(provider.Id))
            .Select(model =>
            {
                providers.TryGetValue(model.ProviderId, out var provider);
                var inPool = existingMembers.Contains(model.Id);
                var canSelect = provider is not null &&
                                RacePoolUiRules.IsSelectableForRacePool(
                                    modelEnabled: true,
                                    modelId: model.Id,
                                    excludedMemberModelIds: existingMembers,
                                    providerEnabled: true,
                                    providerId: provider.Id);
                var status = provider is null
                    ? "供应商不存在"
                    : inPool
                        ? "已在此竞争池"
                        : !provider.Enabled
                            ? "供应商已停用"
                            : !model.Enabled
                                ? "模型已停用"
                                : canSelect
                                    ? "可添加"
                                    : "不可添加";
                return new RacePoolPickerCandidate(model, provider?.Name ?? "未知供应商", canSelect, status);
            })
            .OrderBy(static candidate => candidate.ProviderName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static candidate => candidate.Model.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static candidate => candidate.Model.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
