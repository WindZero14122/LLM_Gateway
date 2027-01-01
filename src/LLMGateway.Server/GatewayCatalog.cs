using LLMGateway.Core;
using System.Collections.Immutable;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Server;

/// <summary>
/// Process-local configuration view used by the first server slice. It has no
/// routing policy: a public model remains mapped exactly as configured.
/// Persistence is intentionally outside this type.
/// </summary>
internal sealed class GatewayCatalogSnapshot : IExposedModelRegistry, IProviderModelRegistry
{
    private sealed record ImplicitModelCandidate(
        ProviderModel Model,
        string PublicModelId,
        string LegacyPublicModelId,
        int Order);

    private readonly object _sync = new();
    private readonly ImmutableDictionary<string, Provider> _providers;
    private readonly ImmutableDictionary<string, ProviderModel> _providerModels;
    private readonly ImmutableDictionary<string, ExposedModel> _exposedModels;
    private readonly ImmutableArray<Provider> _providerOrder;
    private readonly ImmutableArray<ProviderModel> _providerModelOrder;
    private readonly ImmutableArray<ExposedModel> _exposedModelOrder;
    private IReadOnlyList<ImplicitModelCandidate>? _implicitModelSnapshot;
    private Dictionary<string, ImplicitModelCandidate>? _implicitByPublicId;
    private Dictionary<string, ImplicitModelCandidate>? _implicitByLegacyId;
    private Dictionary<string, ImplicitModelCandidate>? _implicitByProviderModelId;
    private Dictionary<string, ImplicitModelCandidate>? _implicitBySlug;
    private IReadOnlyList<ExposedModel>? _enabledModelSnapshot;

    internal static GatewayCatalogSnapshot Empty { get; } = new([], [], []);

    public IEnumerable<ExposedModel> EnabledModels => GetEnabledModels();
    internal IEnumerable<Provider> Providers => _providers.Values;
    internal IEnumerable<ProviderModel> ProviderModels => _providerModels.Values;
    internal IEnumerable<ExposedModel> ExposedModels => _exposedModels.Values;

    internal GatewayCatalogSnapshot(
        IEnumerable<Provider> providers,
        IEnumerable<ProviderModel> providerModels,
        IEnumerable<ExposedModel> exposedModels)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(providerModels);
        ArgumentNullException.ThrowIfNull(exposedModels);

        _providerOrder = providers.ToImmutableArray();
        _providerModelOrder = providerModels.ToImmutableArray();
        _exposedModelOrder = exposedModels.ToImmutableArray();
        _providers = _providerOrder.ToImmutableDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        _providerModels = _providerModelOrder.ToImmutableDictionary(static providerModel => providerModel.Id, StringComparer.OrdinalIgnoreCase);
        _exposedModels = _exposedModelOrder.ToImmutableDictionary(static model => model.PublicModelId, StringComparer.OrdinalIgnoreCase);
    }

    public Provider? FindProviderById(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        lock (_sync)
        {
            return _providers.GetValueOrDefault(providerId);
        }
    }

    public ProviderModel? FindById(string providerModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerModelId);
        lock (_sync)
        {
            return _providerModels.GetValueOrDefault(providerModelId);
        }
    }

    public ExposedModel? FindEnabledByPublicModelId(string publicModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicModelId);
        lock (_sync)
        {
            if (_exposedModels.GetValueOrDefault(publicModelId) is { IsEnabled: true } exposed)
            {
                return exposed;
            }

            var implicitModels = GetImplicitModelsLocked();

            if (CodexModelIdAlias.TryExtractStableId(publicModelId, out var targetStableId))
            {
                var byStableId = _exposedModelOrder.FirstOrDefault(model =>
                    model.IsEnabled &&
                    !string.IsNullOrWhiteSpace(model.StableId) &&
                    string.Equals(model.StableId, targetStableId, StringComparison.OrdinalIgnoreCase));
                if (byStableId is not null)
                {
                    return byStableId;
                }

                if (_implicitByProviderModelId!.TryGetValue(targetStableId, out var implicitCandidate))
                {
                    return CreateDirectFromProviderModel(implicitCandidate.Model, implicitCandidate.PublicModelId);
                }
            }

            var isHashedCodexAlias = CodexModelIdAlias.IsHashedSlug(publicModelId);
            var hasDecodedCodexAlias = CodexModelIdAlias.TryDecode(publicModelId, out var decodedPublicModelId);
            if (hasDecodedCodexAlias &&
                _exposedModels.GetValueOrDefault(decodedPublicModelId) is { IsEnabled: true } decodedExposed)
            {
                return decodedExposed;
            }

            // 供应商模型天然暴露：下游 ID = "供应商名称/模型名称"（未配置公开 ID 时）。
            // 同时兼容旧格式（PublicModelId / 上游模型 ID），避免客户端升级后立刻失效。
            if (FindImplicitModelLocked(publicModelId, decodedPublicModelId, hasDecodedCodexAlias, isHashedCodexAlias) is { } implicitModel)
            {
                return CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId);
            }

            // 供应商改名后，旧别名里的“供应商名称”段会失配。别名的模型段（首个 '/' 之后）
            // 在只改名供应商时保持不变，可按稳定的模型身份唯一匹配；无法唯一确定时不猜测。
            if (hasDecodedCodexAlias &&
                ResolveRenamedImplicitModelLocked(decodedPublicModelId, implicitModels) is { } renamedImplicit)
            {
                return renamedImplicit;
            }

            if (isHashedCodexAlias)
            {
                var hashedExposed = _exposedModelOrder.FirstOrDefault(model =>
                    model.IsEnabled &&
                    (model.DirectMapping is { IsEnabled: true } ||
                     model.RaceConfig is not null) &&
                    string.Equals(CodexModelIdAlias.ToSlug(model.PublicModelId), publicModelId, StringComparison.Ordinal));
                if (hashedExposed is not null)
                {
                    return hashedExposed;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Resolves a decoded Codex alias whose provider display name has since changed.
    /// The alias only encodes provider/model display names, so the trailing model
    /// segment is matched against current implicit IDs; a stale
    /// " [providerId/providerModelId]" suffix resolves by stable identity instead.
    /// Ambiguous or unknown results fail closed.
    /// </summary>
    private ExposedModel? ResolveRenamedImplicitModelLocked(
        string decodedPublicModelId,
        IReadOnlyList<ImplicitModelCandidate> implicitModels)
    {
        var suffixStart = decodedPublicModelId.LastIndexOf(" [", StringComparison.Ordinal);
        if (suffixStart > 0 && decodedPublicModelId.EndsWith(']'))
        {
            var suffix = decodedPublicModelId[(suffixStart + 2)..^1];
            var separator = suffix.IndexOf('/');
            if (separator > 0 && separator < suffix.Length - 1)
            {
                var providerId = suffix[..separator];
                var providerModelId = suffix[(separator + 1)..];
                if (_providerModels.GetValueOrDefault(providerModelId) is { IsEnabled: true } model &&
                    string.Equals(model.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
                    _providers.GetValueOrDefault(model.ProviderId) is { IsEnabled: true })
                {
                    if (_implicitByProviderModelId!.TryGetValue(providerModelId, out var implicitModel) &&
                        string.Equals(implicitModel.Model.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                    {
                        return CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId);
                    }
                }

                return null;
            }
        }

        if (ModelSegmentOf(decodedPublicModelId) is not { } modelSegment)
        {
            return null;
        }

        var matches = implicitModels
            .Where(implicitModel => string.Equals(ModelSegmentOf(implicitModel.PublicModelId), modelSegment, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();
        return matches.Length == 1
            ? CreateDirectFromProviderModel(matches[0].Model, matches[0].PublicModelId)
            : null;
    }

    /// <summary>Returns the model portion of a public ID, or null when there is no separator.</summary>
    private static string? ModelSegmentOf(string publicModelId)
    {
        var separator = publicModelId.IndexOf('/');
        return separator > 0 && separator < publicModelId.Length - 1
            ? publicModelId[(separator + 1)..]
            : null;
    }

    private HashSet<string> BuildUsedIdsLocked() => new(
        _exposedModelOrder
            .Where(static model => model.IsEnabled)
            .Select(static model => model.PublicModelId),
        StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ProviderModel> GetAll()
    {
        lock (_sync)
        {
            return _providerModels.Values.ToArray();
        }
    }

    public IEnumerable<ExposedModel> GetEnabledModels()
    {
        lock (_sync)
        {
            if (_enabledModelSnapshot is not null)
            {
                return _enabledModelSnapshot;
            }

            var result = new List<ExposedModel>();
            foreach (var exposed in _exposedModelOrder.Where(static model => model.IsEnabled))
            {
                result.Add(exposed);
            }

            result.AddRange(GetImplicitModelsLocked()
                .Select(static implicitModel => CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId)));

            _enabledModelSnapshot = Array.AsReadOnly(result.ToArray());
            return _enabledModelSnapshot;
        }
    }

    /// <summary>Models trusted in-process callers may execute, preserving all enabled direct models.</summary>
    public IEnumerable<ExposedModel> GetInternalModels()
    {
        lock (_sync)
        {
            var result = new List<ExposedModel>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var exposed in _exposedModelOrder.Where(static model => model.IsEnabled))
            {
                if (exposed.IsDirect || exposed.RaceConfig is { EnableInternalReuse: true })
                {
                    result.Add(exposed);
                    seen.Add(exposed.PublicModelId);
                }
            }

            result.AddRange(BuildImplicitModelsLocked(seen)
                .Select(static implicitModel => CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId)));
            return result;
        }
    }

    private IReadOnlyList<ImplicitModelCandidate> GetImplicitModelsLocked()
    {
        if (_implicitModelSnapshot is null)
        {
            var generated = BuildImplicitModelsLocked(BuildUsedIdsLocked())
                .Select(static (item, order) => new ImplicitModelCandidate(
                    item.Model, item.PublicModelId, item.LegacyPublicModelId, order))
                .ToArray();
            _implicitModelSnapshot = Array.AsReadOnly(generated);
            _implicitByPublicId = new Dictionary<string, ImplicitModelCandidate>(StringComparer.OrdinalIgnoreCase);
            _implicitByLegacyId = new Dictionary<string, ImplicitModelCandidate>(StringComparer.OrdinalIgnoreCase);
            _implicitByProviderModelId = new Dictionary<string, ImplicitModelCandidate>(StringComparer.OrdinalIgnoreCase);
            _implicitBySlug = new Dictionary<string, ImplicitModelCandidate>(StringComparer.Ordinal);
            foreach (var item in generated)
            {
                _implicitByPublicId.TryAdd(item.PublicModelId, item);
                _implicitByPublicId.TryAdd(item.LegacyPublicModelId, item);
                _implicitByProviderModelId.TryAdd(item.Model.Id, item);
                var legacyId = string.IsNullOrWhiteSpace(item.Model.PublicModelId)
                    ? item.Model.ModelId
                    : item.Model.PublicModelId;
                _implicitByLegacyId.TryAdd(legacyId, item);
                _implicitBySlug.TryAdd(CodexModelIdAlias.ToSlug(item.PublicModelId), item);
                _implicitBySlug.TryAdd(CodexModelIdAlias.ToSlug(item.LegacyPublicModelId), item);
            }
        }

        return _implicitModelSnapshot;
    }

    private ImplicitModelCandidate? FindImplicitModelLocked(
        string publicModelId,
        string decodedPublicModelId,
        bool hasDecodedCodexAlias,
        bool isHashedCodexAlias)
    {
        ImplicitModelCandidate? match = null;
        Consider(_implicitByPublicId!, publicModelId);
        if (hasDecodedCodexAlias)
        {
            Consider(_implicitByPublicId!, decodedPublicModelId);
        }

        if (isHashedCodexAlias)
        {
            Consider(_implicitBySlug!, publicModelId);
        }

        Consider(_implicitByLegacyId!, publicModelId);
        return match;

        void Consider(Dictionary<string, ImplicitModelCandidate> index, string key)
        {
            if (index.TryGetValue(key, out var candidate) && (match is null || candidate.Order < match.Order))
            {
                match = candidate;
            }
        }
    }

    private IEnumerable<(ProviderModel Model, string PublicModelId, string LegacyPublicModelId)> BuildImplicitModelsLocked(
        HashSet<string> usedIds)
    {
        var legacyUsedIds = new HashSet<string>(usedIds, StringComparer.OrdinalIgnoreCase);
        foreach (var model in _providerModelOrder
                     .OrderBy(static model => model.CatalogOwnerId ?? model.ProviderId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static model => model.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (!model.IsEnabled || _providers.GetValueOrDefault(model.ProviderId) is not { IsEnabled: true } provider)
            {
                continue;
            }

            var catalogOwnerId = model.CatalogOwnerId ?? provider.Id;
            var legacyPublicModelId = ImplicitModelPublicId.Allocate(
                legacyUsedIds, catalogOwnerId, provider.Name, model.Id, model.DisplayName, applySmartFormatting: false);
            var publicModelId = ImplicitModelPublicId.Allocate(
                usedIds, catalogOwnerId, provider.Name, model.Id, model.DisplayName);
            yield return (model, publicModelId, legacyPublicModelId);
        }
    }

    /// <summary>Synthesizes an implicit direct exposed model for a provider model.</summary>
    private static ExposedModel CreateDirectFromProviderModel(ProviderModel model, string publicModelId)
    {
        return ExposedModel.Direct(
            publicModelId,
            ModelNameFormatter.Format(model.DisplayName) ?? model.DisplayName,
            new DirectModelMapping(model.Id, isEnabled: true, upstreamModelId: model.ModelId));
    }

    internal GatewayCatalogSnapshot WithProvider(Provider provider)
    {
        var index = FindIndex(_providerOrder, existing => string.Equals(existing.Id, provider.Id, StringComparison.OrdinalIgnoreCase));
        return new(index < 0 ? _providerOrder.Add(provider) : _providerOrder.SetItem(index, provider), _providerModelOrder, _exposedModelOrder);
    }

    internal GatewayCatalogSnapshot WithProviderModel(ProviderModel providerModel)
    {
        var index = FindIndex(_providerModelOrder, existing => string.Equals(existing.Id, providerModel.Id, StringComparison.OrdinalIgnoreCase));
        return new(_providerOrder, index < 0 ? _providerModelOrder.Add(providerModel) : _providerModelOrder.SetItem(index, providerModel), _exposedModelOrder);
    }

    internal GatewayCatalogSnapshot WithExposedModel(ExposedModel exposedModel)
    {
        var index = FindIndex(_exposedModelOrder, existing => string.Equals(existing.PublicModelId, exposedModel.PublicModelId, StringComparison.OrdinalIgnoreCase));
        return new(_providerOrder, _providerModelOrder, index < 0 ? _exposedModelOrder.Add(exposedModel) : _exposedModelOrder.SetItem(index, exposedModel));
    }

    private static int FindIndex<T>(ImmutableArray<T> values, Func<T, bool> predicate)
    {
        for (var index = 0; index < values.Length; index++)
            if (predicate(values[index])) return index;
        return -1;
    }
}

/// <summary>Stable registry facade over the currently published runtime catalog snapshot.</summary>
public sealed class GatewayCatalog : IExposedModelRegistry, IProviderModelRegistry
{
    private readonly GatewayRuntimeSnapshotStore _snapshots;

    public GatewayCatalog() : this(new GatewayRuntimeSnapshotStore(new HttpContextAccessor()))
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public GatewayCatalog(GatewayRuntimeSnapshotStore snapshots)
        => _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));

    public long Revision => _snapshots.Current.Revision;
    public IEnumerable<ExposedModel> EnabledModels => GetEnabledModels();

    public void ReplaceAll(IEnumerable<Provider> providers, IEnumerable<ProviderModel> providerModels, IEnumerable<ExposedModel> exposedModels)
        => _snapshots.ReplaceCatalog(new GatewayCatalogSnapshot(providers, providerModels, exposedModels));

    public void UpsertProvider(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _snapshots.ReplaceCatalog(_snapshots.Current.Catalog.WithProvider(provider));
    }

    public void UpsertProviderModel(ProviderModel providerModel)
    {
        ArgumentNullException.ThrowIfNull(providerModel);
        _snapshots.ReplaceCatalog(_snapshots.Current.Catalog.WithProviderModel(providerModel));
    }

    public void UpsertExposedModel(ExposedModel exposedModel)
    {
        ArgumentNullException.ThrowIfNull(exposedModel);
        _snapshots.ReplaceCatalog(_snapshots.Current.Catalog.WithExposedModel(exposedModel));
    }

    public Provider? FindProviderById(string providerId) => _snapshots.Current.Catalog.FindProviderById(providerId);
    public ProviderModel? FindById(string providerModelId) => _snapshots.Current.Catalog.FindById(providerModelId);
    public ExposedModel? FindEnabledByPublicModelId(string publicModelId) => _snapshots.Current.Catalog.FindEnabledByPublicModelId(publicModelId);
    public IEnumerable<ProviderModel> GetAll() => _snapshots.Current.Catalog.GetAll();
    public IEnumerable<ExposedModel> GetEnabledModels() => _snapshots.Current.Catalog.GetEnabledModels();
    public IEnumerable<ExposedModel> GetInternalModels() => _snapshots.Current.Catalog.GetInternalModels();
}
