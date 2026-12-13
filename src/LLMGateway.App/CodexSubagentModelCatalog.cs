using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public enum CodexSubagentCandidateKind
{
    GatewayExposed,
    GatewayDirect,
    GatewayRace,
}

/// <summary>A selectable subagent model in the current Gateway snapshot.</summary>
public sealed record CodexSubagentModelCandidate(
    string DisplayName,
    string PublicModelId,
    string CatalogSlug,
    CodexSubagentCandidateKind Kind,
    string? ExposedModelId,
    string? ProviderModelId,
    IReadOnlyList<ReasoningEffort> ReasoningEfforts,
    string? DisplayLabel = null)
{
    public string EffectiveDisplayLabel => string.IsNullOrWhiteSpace(DisplayLabel) ? DisplayName : DisplayLabel;
}

/// <summary>Builds the connected subagent picker from every model Codex can route.</summary>
public static class CodexSubagentModelCatalog
{
    // Only presentation metadata is joined here. Account eligibility, reserved
    // names, disabled-model handling and collision slugs belong to the server.
    internal static IReadOnlyList<CodexSubagentModelCandidate> FromStatistics(
        StoredGatewaySnapshot snapshot,
        IEnumerable<(string ProviderId, string ProviderModelId, string Slug, string DisplayName)> approved)
    {
        var providers = snapshot.Providers.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var models = snapshot.ProviderModels.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<CodexSubagentModelCandidate>();
        foreach (var entry in approved)
        {
            if (!providers.TryGetValue(entry.ProviderId, out var provider) ||
                !models.TryGetValue(entry.ProviderModelId, out var model) ||
                !string.Equals(model.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new(entry.DisplayName, entry.Slug, entry.Slug,
                CodexSubagentCandidateKind.GatewayDirect, null, model.Id, ResolveEfforts(model, provider),
                DisplayLabel: $"{provider.Name}/{entry.DisplayName}"));
        }
        return result;
    }

    public static IReadOnlyList<CodexSubagentModelCandidate> Build(StoredGatewaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var providers = snapshot.Providers
            .Where(static provider => provider.Enabled)
            .ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var models = snapshot.ProviderModels
            .Where(model => model.Enabled && providers.ContainsKey(model.ProviderId))
            .ToDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);
        var pools = snapshot.RacePools.ToDictionary(static pool => pool.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<CodexSubagentModelCandidate>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Match GatewayCatalog.GetEnabledModels: explicit rows first, in snapshot order.
        foreach (var row in snapshot.ExposedModels.Where(static row => row.Enabled))
        {
            if (!usedIds.Add(row.PublicModelId)) continue;
            if (string.Equals(row.Kind, nameof(ExposedModelKind.Direct), StringComparison.OrdinalIgnoreCase))
            {
                if (row.DirectProviderModelId is not { } directId || !models.TryGetValue(directId, out var direct))
                    continue;
                var provider = providers[direct.ProviderId];
                var label = row.DisplayName.Contains('/')
                    ? row.DisplayName
                    : $"{provider.Name}/{row.DisplayName}";
                result.Add(new(
                    row.DisplayName,
                    row.PublicModelId,
                    ResolveDirectCatalogSlug(snapshot, provider, direct, row.PublicModelId, row.Id),
                    CodexSubagentCandidateKind.GatewayExposed,
                    row.Id,
                    directId,
                    ResolveEfforts(direct, provider),
                    DisplayLabel: label));
                continue;
            }

            if (string.Equals(row.Kind, nameof(ExposedModelKind.Race), StringComparison.OrdinalIgnoreCase))
            {
                IReadOnlyList<ReasoningEffort>? efforts;
                if (row.RacePoolId is { } poolId)
                {
                    if (!pools.TryGetValue(poolId, out var pool)) continue;
                    efforts = ResolveRaceEfforts(
                        pool.Members.Where(static member => member.IsEnabled).Select(static member => member.ProviderModelId),
                        models,
                        providers);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(row.RaceConfigJson)) continue;
                    RaceModelConfig race;
                    try { race = GatewayConfigurationJson.DeserializeRace(row.RaceConfigJson); }
                    catch (Exception exception) when (exception is InvalidDataException or ArgumentException or NullReferenceException) { continue; }
                    efforts = ResolveRaceEfforts(
                        race.Members.Where(static member => member.IsEnabled).Select(static member => member.ProviderModelId),
                        models,
                        providers);
                }

                if (efforts is null) continue;
                var label = row.DisplayName.Contains('/')
                    ? row.DisplayName
                    : $"竞争池/{row.DisplayName}";
                result.Add(new(
                    row.DisplayName,
                    row.PublicModelId,
                    CodexModelIdAlias.ToCatalogSlug(row.PublicModelId, row.Id),
                    CodexSubagentCandidateKind.GatewayRace,
                    row.Id,
                    null,
                    efforts,
                    DisplayLabel: label));
            }
        }

        foreach (var pair in models
                     .OrderBy(static item => item.Value.ProviderId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            var model = pair.Value;
            var provider = providers[model.ProviderId];
            var baseId = $"{provider.Name}/{model.DisplayName}";
            var publicId = baseId;
            if (usedIds.Add(publicId))
            {
                // First candidate retains the friendly ID.
            }
            else
            {
                publicId = $"{baseId} [{provider.Id}/{model.Id}]";
                var suffix = 2;
                while (!usedIds.Add(publicId))
                    publicId = $"{baseId} [{provider.Id}/{model.Id}-{suffix++}]";
            }

            result.Add(new(
                model.DisplayName,
                publicId,
                ResolveDirectCatalogSlug(snapshot, provider, model, publicId, null),
                CodexSubagentCandidateKind.GatewayDirect,
                null,
                model.Id,
                ResolveEfforts(model, provider),
                DisplayLabel: publicId));
        }

        return result.AsReadOnly();
    }

    private static string ResolveDirectCatalogSlug(
        StoredGatewaySnapshot snapshot,
        StoredProvider provider,
        StoredProviderModel model,
        string publicModelId,
        string? stableId)
    {
        if (stableId is null &&
            provider.Kind == ProviderKind.CodexOAuth &&
            !string.IsNullOrWhiteSpace(model.UpstreamModelId))
        {
            var nativeSlug = ResolveNativeCodexOAuthRouteSlug(snapshot, model);
            if (nativeSlug is not null)
                return nativeSlug;
        }
        return CodexModelIdAlias.ToCatalogSlug(publicModelId, stableId);
    }

    private static string? ResolveNativeCodexOAuthRouteSlug(
        StoredGatewaySnapshot snapshot,
        StoredProviderModel model)
    {
        // Mirror GatewayCatalog's exact, legacy and implicit lookup order so a
        // shared native slug is claimed by only the route that actually wins.
        var nativeSlug = model.UpstreamModelId.Trim();
        var exact = snapshot.ExposedModels.FirstOrDefault(row =>
            row.Enabled && string.Equals(row.PublicModelId, nativeSlug, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return string.Equals(exact.Kind, nameof(ExposedModelKind.Direct), StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(exact.DirectProviderModelId, model.Id, StringComparison.OrdinalIgnoreCase)
                ? CodexModelIdAlias.ToStableSlug(exact.Id)
                : null;
        }

        var enabledProviders = snapshot.Providers
            .Where(static provider => provider.Enabled)
            .Select(static provider => provider.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var winner = snapshot.ProviderModels
            .Where(candidate => candidate.Enabled && enabledProviders.Contains(candidate.ProviderId))
            .OrderBy(static candidate => candidate.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static candidate => candidate.Id, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(candidate => string.Equals(
                string.IsNullOrWhiteSpace(candidate.PublicModelId) ? candidate.UpstreamModelId : candidate.PublicModelId,
                nativeSlug,
                StringComparison.OrdinalIgnoreCase));
        return string.Equals(winner?.Id, model.Id, StringComparison.OrdinalIgnoreCase)
            ? CodexModelIdAlias.ToSlug(nativeSlug)
            : null;
    }

    private static IReadOnlyList<ReasoningEffort> ResolveEfforts(
        StoredProviderModel model,
        StoredProvider provider)
    {
        try
        {
            var capabilities = GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson);
            var configured = GatewayConfigurationJson.DeserializeReasoningEfforts(model.ReasoningEffortsJson);
            return ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
                capabilities.GetState(Capability.Reasoning),
                configured,
                provider.Kind);
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }

    private static IReadOnlyList<ReasoningEffort>? ResolveRaceEfforts(
        IEnumerable<string> memberIds,
        IReadOnlyDictionary<string, StoredProviderModel> models,
        IReadOnlyDictionary<string, StoredProvider> providers)
    {
        var ladders = new List<IReadOnlyList<ReasoningEffort>>();
        foreach (var id in memberIds)
        {
            if (models.TryGetValue(id, out var model))
                ladders.Add(ResolveEfforts(model, providers[model.ProviderId]));
        }
        if (ladders.Count == 0) return null;
        return ladders[0].Where(effort => ladders.Skip(1).All(other => other.Contains(effort))).ToArray();
    }
}
