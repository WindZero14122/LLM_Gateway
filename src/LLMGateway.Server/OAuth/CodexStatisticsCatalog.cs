using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Codex statistics mode is a separate projection of registered first-party models.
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
        Candidates(catalog).Select(static entry => entry.Provider).DistinctBy(static provider => provider.Id);

    internal static async Task<IReadOnlyList<Entry>> BuildAsync(
        GatewayCatalogSnapshot catalog, CodexAccountResolver accounts, CodexClientToken? token,
        CancellationToken cancellationToken)
    {
        var entries = Candidates(catalog).ToArray();
        var providers = entries.Select(e => e.Provider).DistinctBy(p => p.Id).ToArray();
        if (token is null)
        {
            // Only the dedicated /models/codex sync endpoint accepts a local API key here.
            var usable = await accounts.GetUsableCatalogProvidersAsync(providers, cancellationToken).ConfigureAwait(false);
            return entries.Where(e => usable.Contains(e.Provider.Id)).ToArray();
        }

        var matching = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in providers)
            if (await accounts.ResolveExactAccountAsync(provider, token, cancellationToken).ConfigureAwait(false) is { } account &&
                account.IsUsable(DateTimeOffset.UtcNow))
                matching.Add(provider.Id);
        return entries.Where(e => matching.Contains(e.Provider.Id)).ToArray();
    }

    internal static async Task<CodexInternalModelRoute?> ResolveAsync(
        GatewayCatalogSnapshot catalog, CodexAccountResolver accounts, CodexClientToken token,
        string slug, CancellationToken cancellationToken)
    {
        var entry = Candidates(catalog).FirstOrDefault(e => string.Equals(e.Exposed.PublicModelId, slug, StringComparison.Ordinal));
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
