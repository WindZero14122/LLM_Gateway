using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Codex statistics mode projects registered and account-discovered first-party models.
/// Never consult public mappings, implicit aliases or pools here: any of those could
/// shadow a native GPT slug and send the user's conversation to a third party.
/// </summary>
public static class CodexStatisticsCatalog
{
    private const string AliasPrefix = "llmgw_stats_";
    internal sealed record Entry(ExposedModel Exposed, ProviderModel Model, Provider Provider);

    /// <summary>
    /// Preflight the desktop mode switch without starting the server or changing configuration.
    /// Codex rejects an explicit empty model_catalog_json. Use the same projection as local
    /// synchronization, hydrating only the routing fields needed to decide membership.
    /// </summary>
    public static async Task<bool> HasUsableModelsAsync(
        IStoredGatewayConfigurationRepository repository, IOAuthCredentialRepository accounts,
        CancellationToken cancellationToken = default)
    {
        var stored = await repository.LoadRuntimeSnapshotAsync([], cancellationToken).ConfigureAwait(false);
        return (await GetUsableModelsAsync(stored, accounts, cancellationToken).ConfigureAwait(false)).Count != 0;
    }

    public sealed record UsableModel(string ProviderId, string ProviderModelId, string Slug, string DisplayName);

    /// <summary>
    /// Project the desktop's stored snapshot exactly as local Codex catalog synchronization does.
    /// Keep disabled providers until Candidates reserves their native slugs. Account availability
    /// is rechecked at dispatch; this list grants no routing permission.
    /// </summary>
    public static async Task<IReadOnlyList<UsableModel>> GetUsableModelsAsync(
        StoredGatewaySnapshot stored, IOAuthCredentialRepository accounts, CancellationToken cancellationToken = default)
    {
        var providers = stored.Providers.Where(p => p.Kind == ProviderKind.CodexOAuth)
            .Select(p => new Provider(p.Id, p.Name, p.BaseUrl, p.Kind, p.Enabled, protocol: p.Protocol))
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        if (!providers.Values.Any(p => p.IsEnabled)) return [];
        var models = stored.ProviderModels.Where(m => providers.ContainsKey(m.ProviderId))
            .Select(m => new ProviderModel(m.Id, m.ProviderId, m.UpstreamModelId,
                GatewayConfigurationJson.DeserializeCapabilities(m.CapabilitiesJson), m.Enabled, m.DisplayName,
                protocolOverride: m.Protocol, modelTypes: GatewayConfigurationJson.DeserializeModelTypes(m.ModelTypesJson)));
        var snapshot = new GatewayCatalogSnapshot(providers.Values, models, []);
        var entries = await BuildAsync(snapshot, new CodexAccountResolver(accounts), null, cancellationToken)
            .ConfigureAwait(false);
        return entries.Select(e => new UsableModel(e.Provider.Id, e.Model.Id,
            e.Exposed.PublicModelId, e.Exposed.DisplayName)).ToArray();
    }

    private static IEnumerable<Entry> Candidates(GatewayCatalogSnapshot catalog)
    {
        var slugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Reserve identities before filtering by account, so a stale selection can
        // never shift between providers just because one of them is signed out.
        foreach (var model in catalog.ProviderModels.OrderBy(m => m.ProviderId, StringComparer.Ordinal)
                     .ThenBy(m => m.Id, StringComparer.Ordinal))
        {
            if (catalog.FindProviderById(model.ProviderId) is not { Kind: ProviderKind.CodexOAuth } provider ||
                string.Equals(model.ModelId, "gpt-reserve", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(model.ModelId, CodexInternalModels.AutoReview, StringComparison.OrdinalIgnoreCase) ||
                !model.ModelTypes.Contains(ModelType.TextGeneration) ||
                model.Capabilities.GetState(Capability.TextGeneration) == CapabilityState.Unsupported ||
                (model.ProtocolOverride ?? provider.Protocol) == UpstreamProtocol.OpenAiDecisions)
                continue;

            var slug = CodexModelIdAlias.ToSlug(model.ModelId);
            var label = model.DisplayName;
            if (slug.StartsWith(AliasPrefix, StringComparison.OrdinalIgnoreCase) || !slugs.Add(slug))
            {
                var identity = JsonSerializer.SerializeToUtf8Bytes(new[] { provider.Id, model.Id, model.ModelId });
                var hash = Convert.ToHexString(SHA256.HashData(identity)).ToLowerInvariant();
                slug = AliasPrefix + hash;
                label = $"{provider.Name} · {label} ({hash[..6]})";
            }

            if (!provider.IsEnabled) continue;
            if (slug.Contains('/') || string.Equals(slug, label, StringComparison.OrdinalIgnoreCase))
                label = slug;
            var exposed = ExposedModel.Direct(slug, label, new DirectModelMapping(model.Id, upstreamModelId: model.ModelId));
            yield return new Entry(exposed, model, provider);
        }
    }

    internal static IEnumerable<Provider> FeatureProviders(GatewayCatalogSnapshot catalog) =>
        catalog.Providers.Where(static provider => provider is { IsEnabled: true, Kind: ProviderKind.CodexOAuth });

    public static async Task<bool> HasUsableAccountAsync(
        IStoredGatewayConfigurationRepository repository, IOAuthCredentialRepository accounts)
    {
        var stored = await repository.LoadRuntimeSnapshotAsync([], CancellationToken.None).ConfigureAwait(false);
        var providers = stored.Providers.Where(p => p.Enabled && p.Kind == ProviderKind.CodexOAuth)
            .Select(p => new Provider(p.Id, p.Name, p.BaseUrl, p.Kind, true)).ToArray();
        var lookup = await new CodexAccountResolver(accounts)
            .GetUsableCatalogAccountsAsync(providers, CancellationToken.None).ConfigureAwait(false);
        return providers.Any(provider => lookup.ContainsKey(provider.Id));
    }

    internal static string? ReadClientVersion(HttpContext context)
    {
        var versions = context.Request.Headers["Version"];
        return versions.Count == 1 ? CodexClientVersion.Normalize(versions[0]) : null;
    }

    private static string DiscoveredAlias(string providerId, string modelId) =>
        AliasPrefix + Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "official-model", providerId, modelId }))).ToLowerInvariant();

    private static bool IsSelectableGpt(string id) =>
        id.Length is > 4 and <= 128 && id.StartsWith("gpt-", StringComparison.Ordinal) &&
        id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_') &&
        !string.Equals(id, "gpt-reserve", StringComparison.OrdinalIgnoreCase) &&
        !CodexOAuthModelPresets.IsRetired(id);

    private static Entry MakeDiscoveredEntry(Provider provider, DiscoveredOAuthModel discovered, string slug)
    {
        var id = discovered.UpstreamModelId;
        var preset = CodexOAuthModelPresets.TryGet(provider.Kind, id);
        var alias = DiscoveredAlias(provider.Id, id);
        var model = new ProviderModel(alias, provider.Id, id, discovered.Capabilities, true,
            discovered.DisplayName, preset?.Pricing, reasoningEfforts: discovered.ReasoningEfforts,
            contextWindowTokens: preset?.ContextTokens, preserveContextWindow: true);
        var label = slug == id ? discovered.DisplayName : $"{provider.Name} · {discovered.DisplayName}";
        return new Entry(ExposedModel.Direct(slug, label,
            new DirectModelMapping(model.Id, upstreamModelId: id)), model, provider);
    }

    private static async Task<(Provider Provider, IReadOnlyList<DiscoveredOAuthModel> Models)> DiscoverAsync(
        ICodexStatisticsModelDiscovery discovery, Provider provider, OAuthAccount account,
        string? version, CancellationToken cancellationToken) =>
        (provider, await discovery.ReadAsync(account, version, cancellationToken).ConfigureAwait(false));

    internal static async Task<IReadOnlyList<Entry>> BuildAsync(
        GatewayCatalogSnapshot catalog, CodexAccountResolver accounts, CodexClientToken? token,
        CancellationToken cancellationToken, ICodexStatisticsModelDiscovery? discovery = null, string? version = null)
    {
        var entries = Candidates(catalog).ToArray();
        var providers = FeatureProviders(catalog).OrderBy(provider => provider.Id, StringComparer.Ordinal).ToArray();
        IReadOnlyDictionary<string, OAuthAccount> usable;
        if (token is null)
        {
            usable = await accounts.GetUsableCatalogAccountsAsync(providers, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var exact = new Dictionary<string, OAuthAccount>(StringComparer.Ordinal);
            foreach (var provider in providers)
                if (await accounts.ResolveExactAccountAsync(provider, token, cancellationToken).ConfigureAwait(false) is { } account &&
                    account.IsUsable(DateTimeOffset.UtcNow))
                    exact.Add(provider.Id, account);
            usable = exact;
        }

        var results = entries.Where(e => usable.ContainsKey(e.Provider.Id)).ToList();
        if (discovery is null) return results;

        var reserved = new HashSet<string>(entries.Select(e => e.Exposed.PublicModelId), StringComparer.OrdinalIgnoreCase);
        // Preserve registered identities even if their source is temporarily unavailable.
        foreach (var id in catalog.ProviderModels.Where(m =>
                     catalog.FindProviderById(m.ProviderId)?.Kind == ProviderKind.CodexOAuth).Select(m => m.ModelId))
            if (IsSelectableGpt(id)) reserved.Add(id);
        var known = entries.ToLookup(e => e.Provider.Id, e => e.Model.ModelId, StringComparer.Ordinal);
        var discovered = await Task.WhenAll(providers.Where(p => usable.ContainsKey(p.Id) &&
                p.Protocol != UpstreamProtocol.OpenAiDecisions)
            .Select(p => DiscoverAsync(discovery, p, usable[p.Id], version, cancellationToken))).ConfigureAwait(false);
        foreach (var group in discovered)
            foreach (var model in group.Models.Where(m => IsSelectableGpt(m.UpstreamModelId))
                         .DistinctBy(m => m.UpstreamModelId, StringComparer.OrdinalIgnoreCase))
            {
                var id = model.UpstreamModelId;
                if (known[group.Provider.Id].Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
                var slug = reserved.Add(id) ? id : DiscoveredAlias(group.Provider.Id, id);
                results.Add(MakeDiscoveredEntry(group.Provider, model, slug));
            }
        return results;
    }

    internal static async Task<CodexInternalModelRoute?> ResolveAsync(
        GatewayCatalogSnapshot catalog, CodexAccountResolver accounts, CodexClientToken token,
        string slug, CancellationToken cancellationToken, ICodexStatisticsModelDiscovery? discovery = null, string? version = null)
    {
        var entry = Candidates(catalog).FirstOrDefault(e => string.Equals(e.Exposed.PublicModelId, slug, StringComparison.Ordinal));
        if (entry is null && discovery is not null &&
            (IsSelectableGpt(slug) || (slug.Length == AliasPrefix.Length + 64 && slug.StartsWith(AliasPrefix, StringComparison.Ordinal))))
        {
            var discovered = await BuildAsync(catalog, accounts, token, cancellationToken, discovery, version).ConfigureAwait(false);
            var matches = discovered.Where(e => e.Model.Id.StartsWith(AliasPrefix, StringComparison.Ordinal) &&
                (string.Equals(e.Exposed.PublicModelId, slug, StringComparison.Ordinal) ||
                 string.Equals(DiscoveredAlias(e.Provider.Id, e.Model.ModelId), slug, StringComparison.Ordinal))).Take(2).ToArray();
            if (matches.Length == 1)
            {
                entry = matches[0];
                if (!string.Equals(entry.Exposed.PublicModelId, slug, StringComparison.Ordinal))
                    entry = entry with { Exposed = ExposedModel.Direct(slug, entry.Exposed.DisplayName,
                        new DirectModelMapping(entry.Model.Id, upstreamModelId: entry.Model.ModelId)) };
            }
        }
        if (entry is null ||
            await accounts.ResolveExactAccountAsync(entry.Provider, token, cancellationToken).ConfigureAwait(false) is not { } account ||
            !account.IsUsable(DateTimeOffset.UtcNow))
            return null;

        // A disabled model is available to this authenticated first-party session only.
        // The stored entry and the normal catalog remain untouched.
        var m = entry.Model;
        var target = m.IsEnabled ? m : new ProviderModel(m.Id, m.ProviderId, m.ModelId, m.Capabilities, true,
            m.DisplayName, m.Pricing, m.PublicModelId, m.ReasoningEfforts, m.ReasoningHandling, m.DefaultReasoningEffort,
            m.ProtocolOverride, m.UseFastMode, m.ContextWindowTokens, m.ModelTypes, m.PrimaryModelType, preserveContextWindow: true);
        return new CodexInternalModelRoute(entry.Exposed, target, entry.Provider, account.Id)
        {
            AccountBinding = CodexReplayAccountBinding.FromAccount(account)
        };
    }
}
