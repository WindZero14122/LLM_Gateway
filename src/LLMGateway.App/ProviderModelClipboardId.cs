using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;

namespace LLMGateway.App;

internal static class ProviderModelClipboardId
{
    public static string? Resolve(StoredGatewaySnapshot snapshot, StoredProviderModel target)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var targetProviderId = target.ProviderId.Trim();
        var targetId = target.Id.Trim();
        var owner = snapshot.Providers.FirstOrDefault(provider => comparer.Equals(provider.Id.Trim(), targetProviderId));
        if (target.CustomConnectionJson is { } configuration)
        {
            var route = owner is null ? null : StoredCustomModelConnection.Read(configuration)?.Bind(target, owner);
            if (route is not { Enabled: true } || snapshot.Providers.Any(provider => comparer.Equals(provider.Id, route.Id))) return null;
            var mappings = snapshot.ExposedModels.Where(model => comparer.Equals(model.Kind, nameof(ExposedModelKind.Direct)) &&
                comparer.Equals(model.DirectProviderModelId, target.Id)).ToArray();
            var explicitId = mappings.FirstOrDefault(static model => model.Enabled)?.PublicModelId;
            if (explicitId is not null || mappings.Length > 0) return explicitId;
            if (BailianMediaProvider.IsNativeMedia(owner!.Kind))
                return snapshot.ExposedModels.Any(model => comparer.Equals(model.PublicModelId, target.Id)) ? null : target.Id;
        }
        if (owner is null || RacePoolPickerCatalog.IsRetiredSenseNovaBuiltIn(owner.Id) ||
            BailianMediaProvider.IsNativeMedia(owner.Kind))
        {
            return null;
        }

        // Preview a draft in its usual catalog order as if configured and enabled.
        // No Provider or upstream connection has to be created to allocate names.
        var providers = snapshot.Providers
            .Where(provider => comparer.Equals(provider.Id.Trim(), targetProviderId) || CanParticipateInCatalog(provider))
            .ToDictionary(provider => provider.Id.Trim(), comparer);
        var providerModelIds = snapshot.ProviderModels
            .Where(model => providers.ContainsKey(model.ProviderId.Trim()))
            .Select(static model => model.Id.Trim())
            .ToHashSet(comparer);
        var nativeMediaProviderIds = snapshot.Providers
            .Where(static provider => BailianMediaProvider.IsNativeMedia(provider.Kind))
            .Select(static provider => provider.Id.Trim())
            .ToHashSet(comparer);
        var nativeMediaModelIds = snapshot.ProviderModels
            .Where(model => nativeMediaProviderIds.Contains(model.ProviderId.Trim()))
            .Select(static model => model.Id.Trim())
            .ToHashSet(comparer);
        var usedIds = GatewayExplicitModelCatalog.Build(snapshot, providerModelIds, nativeMediaModelIds)
            .Where(static model => model.IsEnabled)
            .Select(static model => model.PublicModelId)
            .ToHashSet(comparer);

        foreach (var model in snapshot.ProviderModels
                     .OrderBy(static model => model.ProviderId.Trim(), comparer)
                     .ThenBy(static model => model.Id.Trim(), comparer))
        {
            var isTarget = comparer.Equals(model.Id.Trim(), targetId);
            if ((!isTarget && !model.Enabled) || !providers.TryGetValue(model.ProviderId.Trim(), out var provider) ||
                (!provider.Enabled && !comparer.Equals(provider.Id.Trim(), targetProviderId)))
            {
                continue;
            }

            var id = Allocate(usedIds, provider, model);
            if (isTarget)
            {
                return id;
            }
        }

        return null;
    }

    private static bool CanParticipateInCatalog(StoredProvider provider)
        => InternalModelPickerCatalog.Includes(provider) &&
           (string.IsNullOrWhiteSpace(provider.BaseUrl)
               ? provider.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or
                   ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent
               : Uri.TryCreate(provider.BaseUrl.Trim(), UriKind.Absolute, out _));

    private static string Allocate(HashSet<string> usedIds, StoredProvider provider, StoredProviderModel model)
        => ImplicitModelPublicId.Allocate(
            usedIds, provider.Id.Trim(), provider.Name.Trim(), model.Id.Trim(),
            string.IsNullOrWhiteSpace(model.DisplayName) ? model.UpstreamModelId.Trim() : model.DisplayName.Trim());
}
