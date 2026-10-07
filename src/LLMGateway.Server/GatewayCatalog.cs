using LLMGateway.Core;

namespace LLMGateway.Server;

/// <summary>
/// Process-local configuration view used by the first server slice. It has no
/// routing policy: a public model remains mapped exactly as configured.
/// Persistence is intentionally outside this type.
/// </summary>
public sealed class GatewayCatalog : IExposedModelRegistry, IProviderModelRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Provider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProviderModel> _providerModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ExposedModel> _exposedModels = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ExposedModel> EnabledModels => GetEnabledModels();

    /// <summary>Atomically replaces the complete configured catalog.</summary>
    public void ReplaceAll(
        IEnumerable<Provider> providers,
        IEnumerable<ProviderModel> providerModels,
        IEnumerable<ExposedModel> exposedModels)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(providerModels);
        ArgumentNullException.ThrowIfNull(exposedModels);

        var providerSnapshot = providers.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var providerModelSnapshot = providerModels.ToDictionary(static providerModel => providerModel.Id, StringComparer.OrdinalIgnoreCase);
        var exposedModelSnapshot = exposedModels.ToDictionary(static model => model.PublicModelId, StringComparer.OrdinalIgnoreCase);
        lock (_sync)
        {
            _providers.Clear();
            _providerModels.Clear();
            _exposedModels.Clear();
            foreach (var provider in providerSnapshot)
            {
                _providers.Add(provider.Key, provider.Value);
            }

            foreach (var providerModel in providerModelSnapshot)
            {
                _providerModels.Add(providerModel.Key, providerModel.Value);
            }

            foreach (var exposedModel in exposedModelSnapshot)
            {
                _exposedModels.Add(exposedModel.Key, exposedModel.Value);
            }
        }
    }

    public void UpsertProvider(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_sync)
        {
            _providers[provider.Id] = provider;
        }
    }

    public void UpsertProviderModel(ProviderModel providerModel)
    {
        ArgumentNullException.ThrowIfNull(providerModel);
        lock (_sync)
        {
            _providerModels[providerModel.Id] = providerModel;
        }
    }

    public void UpsertExposedModel(ExposedModel exposedModel)
    {
        ArgumentNullException.ThrowIfNull(exposedModel);
        lock (_sync)
        {
            _exposedModels[exposedModel.PublicModelId] = exposedModel;
        }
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

            if (CodexModelIdAlias.TryExtractStableId(publicModelId, out var targetStableId))
            {
                var byStableId = _exposedModels.Values.FirstOrDefault(model =>
                    model.IsEnabled &&
                    !string.IsNullOrWhiteSpace(model.StableId) &&
                    string.Equals(model.StableId, targetStableId, StringComparison.OrdinalIgnoreCase));
                if (byStableId is not null)
                {
                    return byStableId;
                }

                foreach (var implicitCandidate in BuildImplicitModelsLocked(BuildUsedIdsLocked()))
                {
                    if (string.Equals(implicitCandidate.Model.Id, targetStableId, StringComparison.OrdinalIgnoreCase))
                    {
                        return CreateDirectFromProviderModel(implicitCandidate.Model, implicitCandidate.PublicModelId);
                    }
                }
            }

            var isHashedCodexAlias = CodexModelIdAlias.IsHashedSlug(publicModelId);
            var hasDecodedCodexAlias = CodexModelIdAlias.TryDecode(publicModelId, out var decodedPublicModelId);
            if (hasDecodedCodexAlias &&
                _exposedModels.GetValueOrDefault(decodedPublicModelId) is { IsEnabled: true } decodedExposed)
            {
                return decodedExposed;
            }

            var usedIds = BuildUsedIdsLocked();

            // 供应商模型天然暴露：下游 ID = "供应商名称/模型名称"（未配置公开 ID 时）。
            // 同时兼容旧格式（PublicModelId / 上游模型 ID），避免客户端升级后立刻失效。
            foreach (var implicitModel in BuildImplicitModelsLocked(usedIds))
            {
                if (string.Equals(implicitModel.PublicModelId, publicModelId, StringComparison.OrdinalIgnoreCase) ||
                    (hasDecodedCodexAlias && string.Equals(implicitModel.PublicModelId, decodedPublicModelId, StringComparison.OrdinalIgnoreCase)) ||
                    (isHashedCodexAlias && string.Equals(CodexModelIdAlias.ToSlug(implicitModel.PublicModelId), publicModelId, StringComparison.Ordinal)))
                {
                    return CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId);
                }

                var legacyId = string.IsNullOrWhiteSpace(implicitModel.Model.PublicModelId)
                    ? implicitModel.Model.ModelId
                    : implicitModel.Model.PublicModelId;
                if (string.Equals(legacyId, publicModelId, StringComparison.OrdinalIgnoreCase))
                {
                    return CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId);
                }
            }

            // 供应商改名后，旧别名里的“供应商名称”段会失配。别名的模型段（首个 '/' 之后）
            // 在只改名供应商时保持不变，可按稳定的模型身份唯一匹配；无法唯一确定时不猜测。
            if (hasDecodedCodexAlias &&
                ResolveRenamedImplicitModelLocked(decodedPublicModelId) is { } renamedImplicit)
            {
                return renamedImplicit;
            }

            if (isHashedCodexAlias)
            {
                var hashedExposed = _exposedModels.Values.FirstOrDefault(model =>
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
    private ExposedModel? ResolveRenamedImplicitModelLocked(string decodedPublicModelId)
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
                    foreach (var implicitModel in BuildImplicitModelsLocked(BuildUsedIdsLocked()))
                    {
                        if (string.Equals(implicitModel.Model.Id, providerModelId, StringComparison.OrdinalIgnoreCase))
                        {
                            return CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId);
                        }
                    }
                }

                return null;
            }
        }

        if (ModelSegmentOf(decodedPublicModelId) is not { } modelSegment)
        {
            return null;
        }

        var matches = BuildImplicitModelsLocked(BuildUsedIdsLocked())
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
        _exposedModels.Values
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
            var result = new List<ExposedModel>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var exposed in _exposedModels.Values.Where(static model => model.IsEnabled))
            {
                result.Add(exposed);
                seen.Add(exposed.PublicModelId);
            }

            result.AddRange(BuildImplicitModelsLocked(seen)
                .Select(static implicitModel => CreateDirectFromProviderModel(implicitModel.Model, implicitModel.PublicModelId)));

            return result;
        }
    }

    /// <summary>Models trusted in-process callers may execute, preserving all enabled direct models.</summary>
    public IEnumerable<ExposedModel> GetInternalModels()
    {
        lock (_sync)
        {
            var result = new List<ExposedModel>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var exposed in _exposedModels.Values.Where(static model => model.IsEnabled))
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

    private IEnumerable<(ProviderModel Model, string PublicModelId)> BuildImplicitModelsLocked(HashSet<string> usedIds)
    {
        foreach (var model in _providerModels.Values
                     .OrderBy(static model => model.ProviderId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static model => model.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (!model.IsEnabled || _providers.GetValueOrDefault(model.ProviderId) is not { IsEnabled: true } provider)
            {
                continue;
            }

            var baseId = $"{provider.Name}/{model.DisplayName}";
            var exposedId = baseId;
            if (!usedIds.Add(exposedId))
            {
                // Provider/model database IDs are stable, so the suffix remains stable while
                // preserving the historical friendly ID for the first non-conflicting model.
                exposedId = $"{baseId} [{provider.Id}/{model.Id}]";
                var suffix = 2;
                while (!usedIds.Add(exposedId))
                {
                    exposedId = $"{baseId} [{provider.Id}/{model.Id}-{suffix++}]";
                }
            }

            yield return (model, exposedId);
        }
    }

    /// <summary>Synthesizes an implicit direct exposed model for a provider model.</summary>
    private static ExposedModel CreateDirectFromProviderModel(ProviderModel model, string publicModelId)
    {
        return ExposedModel.Direct(
            publicModelId,
            model.DisplayName,
            new DirectModelMapping(model.Id, isEnabled: true, upstreamModelId: model.ModelId));
    }
}
