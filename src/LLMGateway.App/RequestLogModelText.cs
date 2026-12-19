using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

/// <summary>Resolves historical Codex routing aliases to names suitable for request logs.</summary>
public static class RequestLogModelText
{
    public static bool IsRaceRequest(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (record.Attempts.Any(static attempt => !string.IsNullOrWhiteSpace(attempt.PoolStage)))
        {
            return true;
        }

        return snapshot is not null && FindExposedModel(record.PublicModelId, snapshot) is { Kind: "Race" };
    }

    public static bool HasRaceDetails(UsageRecord record, StoredGatewaySnapshot? snapshot)
        => IsRaceRequest(record, snapshot) && record.Attempts.Count > 0;

    /// <summary>Builds the compact title for a race request from its persisted attempts.</summary>
    public static string ResolveRaceTitle(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        var poolName = ResolveRacePoolName(record, snapshot);
        if (record.Attempts.Count == 0)
        {
            return $"({poolName})未调用上游";
        }

        var titles = new List<string>();
        var seen = new HashSet<RaceTitleIdentity>(RaceTitleIdentityComparer.Instance);
        foreach (var attempt in record.Attempts)
        {
            var modelIdentity = string.IsNullOrWhiteSpace(attempt.ProviderModelId)
                ? attempt.UpstreamModelId
                : attempt.ProviderModelId;
            if (!string.IsNullOrWhiteSpace(modelIdentity) &&
                !seen.Add(new RaceTitleIdentity(attempt.ProviderId, modelIdentity)))
            {
                continue;
            }

            var providerName = ResolveProviderName(attempt, snapshot);
            var modelName = ResolveProviderModelName(attempt, snapshot);
            titles.Add($"({poolName}){providerName}/{modelName}");
        }

        return string.Join(" · ", titles);
    }

    /// <summary>Builds detailed model and attempt text for a race request tooltip.</summary>
    public static string ResolveRaceTooltip(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        var lines = new List<string>();
        if (record.Attempts.Count == 0)
        {
            lines.Add("未调用上游");
        }
        else
        {
            for (var index = 0; index < record.Attempts.Count; index++)
            {
                var attempt = record.Attempts[index];
                var previousAttempts = record.Attempts
                    .Take(index)
                    .Count(previous => SameAttemptIdentity(previous, attempt));
                var providerName = snapshot?.Providers.FirstOrDefault(provider =>
                    string.Equals(provider.Id, attempt.ProviderId, StringComparison.OrdinalIgnoreCase))?.Name;
                var stageText = string.Equals(attempt.PoolStage, nameof(RaceMemberStage.Competition), StringComparison.OrdinalIgnoreCase)
                    ? "竞争"
                    : string.Equals(attempt.PoolStage, nameof(RaceMemberStage.Fallback), StringComparison.OrdinalIgnoreCase)
                        ? "保底"
                        : "上游";
                var status = attempt.WasCancelled ? "已取消" : attempt.IsWinner ? "胜出" : $"{attempt.StatusCode}";
                var retryText = previousAttempts > 0 ? $" 第{previousAttempts + 1}轮" : string.Empty;
                lines.Add($"{providerName ?? "未知供应商"} · {attempt.UpstreamModelId} · {stageText} · {status}{retryText}");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Shows persisted service-tier facts without substituting request intent for the upstream report.</summary>
    public static string ResolveServiceTierDetails(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        var lines = new List<string>();
        for (var index = 0; index < record.Attempts.Count; index++)
        {
            var attempt = record.Attempts[index];
            var requestedTier = UsageServiceTier.Normalize(attempt.RequestedServiceTier);
            var reportedTier = UsageServiceTier.Normalize(attempt.ReportedServiceTier);
            var provider = snapshot?.Providers.FirstOrDefault(item =>
                string.Equals(item.Id, attempt.ProviderId, StringComparison.OrdinalIgnoreCase));

            if (requestedTier is null && reportedTier is null && provider?.Kind != ProviderKind.CodexOAuth)
            {
                continue;
            }

            lines.Add($"尝试 {index + 1} · {provider?.Name ?? "未知供应商"}/{attempt.UpstreamModelId}");
            lines.Add($"请求档位：{FormatServiceTier(requestedTier)}");
            lines.Add($"上游报告：{FormatServiceTier(reportedTier)}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatServiceTier(string? tier) => tier switch
    {
        "default" => "Standard",
        "priority" or "fast" => "Fast",
        "auto" or "flex" or "scale" => tier,
        _ => "未知"
    };

    public static string Resolve(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (IsRaceRequest(record, snapshot))
        {
            return ResolveRaceTitle(record, snapshot);
        }

        var requestedId = record.PublicModelId;
        if (snapshot is null)
        {
            return requestedId;
        }

        // An exact exposed ID is meaningful as configured for direct models.
        var exposed = snapshot.ExposedModels.FirstOrDefault(model =>
            string.Equals(model.PublicModelId, requestedId, StringComparison.OrdinalIgnoreCase));
        if (exposed is not null)
        {
            return exposed.PublicModelId;
        }

        // Hashed Codex aliases have no reversible payload. Match them against
        // explicit exposed IDs before consulting an attempt, including race IDs.
        exposed = snapshot.ExposedModels.FirstOrDefault(model =>
            string.Equals(CodexModelIdAlias.ToSlug(model.PublicModelId), requestedId, StringComparison.Ordinal));
        if (exposed is not null)
        {
            return exposed.PublicModelId;
        }

        var hasDecodedAlias = CodexModelIdAlias.TryDecode(requestedId, out var decodedId);
        if (hasDecodedAlias)
        {
            exposed = snapshot.ExposedModels.FirstOrDefault(model =>
                string.Equals(model.PublicModelId, decodedId, StringComparison.OrdinalIgnoreCase));
            if (exposed is not null)
            {
                return exposed.PublicModelId;
            }

            // Preserve the readable payload even when its model has since been
            // removed and no attempt/configuration remains to provide a label.
            return decodedId;
        }

        var implicitId = FindImplicitProviderModelId(requestedId, snapshot);
        if (implicitId is not null)
        {
            return implicitId;
        }

        // Historical hashed aliases cannot be decoded. The saved winning attempt
        // still identifies its configured provider model, so render its friendly name.
        if (CodexModelIdAlias.IsHashedSlug(requestedId))
        {
            var attempt = record.Attempts.FirstOrDefault(static item => item.IsWinner)
                          ?? record.Attempts.FirstOrDefault();
            var providerModel = attempt is null
                ? null
                : snapshot.ProviderModels.FirstOrDefault(model =>
                    string.Equals(model.Id, attempt.ProviderModelId, StringComparison.OrdinalIgnoreCase));
            if (providerModel is not null)
            {
                var provider = snapshot.Providers.FirstOrDefault(item =>
                    string.Equals(item.Id, providerModel.ProviderId, StringComparison.OrdinalIgnoreCase));
                var providerName = string.IsNullOrWhiteSpace(provider?.Name) ? "已删除的供应商" : provider.Name;
                var modelName = string.IsNullOrWhiteSpace(providerModel.DisplayName) ? "未命名模型" : providerModel.DisplayName;
                return $"{providerName}/{modelName}";
            }

        }

        return requestedId;
    }

    private static bool SameAttemptIdentity(UsageAttempt left, UsageAttempt right)
        => string.Equals(left.ProviderId, right.ProviderId, StringComparison.OrdinalIgnoreCase)
           && string.Equals(left.UpstreamModelId, right.UpstreamModelId, StringComparison.OrdinalIgnoreCase)
           && string.Equals(left.PoolStage, right.PoolStage, StringComparison.OrdinalIgnoreCase);

    private static string ResolveRacePoolName(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        if (snapshot is null || FindExposedModel(record.PublicModelId, snapshot) is not { Kind: "Race", RacePoolId: not null } exposed)
        {
            return "未知竞争池";
        }

        var poolName = snapshot.RacePools.FirstOrDefault(pool =>
            string.Equals(pool.Id, exposed.RacePoolId, StringComparison.OrdinalIgnoreCase))?.Name;
        return string.IsNullOrWhiteSpace(poolName) ? "未知竞争池" : poolName;
    }

    private static string ResolveProviderName(UsageAttempt attempt, StoredGatewaySnapshot? snapshot)
    {
        var name = snapshot?.Providers.FirstOrDefault(provider =>
            string.Equals(provider.Id, attempt.ProviderId, StringComparison.OrdinalIgnoreCase))?.Name;
        return string.IsNullOrWhiteSpace(name) ? "未知供应商" : name;
    }

    private static string ResolveProviderModelName(UsageAttempt attempt, StoredGatewaySnapshot? snapshot)
    {
        var providerModel = snapshot?.ProviderModels.FirstOrDefault(model =>
            string.Equals(model.Id, attempt.ProviderModelId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(model.ProviderId, attempt.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(providerModel?.DisplayName))
        {
            return providerModel.DisplayName;
        }

        return string.IsNullOrWhiteSpace(attempt.UpstreamModelId) ? "未知模型" : attempt.UpstreamModelId;
    }

    private readonly record struct RaceTitleIdentity(string ProviderId, string ModelId);

    private sealed class RaceTitleIdentityComparer : IEqualityComparer<RaceTitleIdentity>
    {
        public static RaceTitleIdentityComparer Instance { get; } = new();

        public bool Equals(RaceTitleIdentity left, RaceTitleIdentity right)
            => StringComparer.OrdinalIgnoreCase.Equals(left.ProviderId, right.ProviderId)
               && StringComparer.OrdinalIgnoreCase.Equals(left.ModelId, right.ModelId);

        public int GetHashCode(RaceTitleIdentity identity)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(identity.ProviderId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(identity.ModelId));
    }

    private static StoredExposedModel? FindExposedModel(string requestedId, StoredGatewaySnapshot snapshot)
    {
        var exposed = snapshot.ExposedModels.FirstOrDefault(model =>
            string.Equals(model.PublicModelId, requestedId, StringComparison.OrdinalIgnoreCase));
        if (exposed is not null)
        {
            return exposed;
        }

        if (CodexModelIdAlias.TryExtractStableId(requestedId, out var stableId))
        {
            exposed = snapshot.ExposedModels.FirstOrDefault(model =>
                string.Equals(model.Id, stableId, StringComparison.OrdinalIgnoreCase));
            if (exposed is not null)
            {
                return exposed;
            }
        }

        exposed = snapshot.ExposedModels.FirstOrDefault(model =>
            string.Equals(CodexModelIdAlias.ToSlug(model.PublicModelId), requestedId, StringComparison.Ordinal));
        if (exposed is not null)
        {
            return exposed;
        }

        if (CodexModelIdAlias.TryDecode(requestedId, out var decodedId))
        {
            exposed = snapshot.ExposedModels.FirstOrDefault(model =>
                string.Equals(model.PublicModelId, decodedId, StringComparison.OrdinalIgnoreCase));
        }

        return exposed;
    }

    private static string? FindImplicitProviderModelId(string requestId, StoredGatewaySnapshot snapshot)
    {
        var usedIds = snapshot.ExposedModels
            .Select(static model => model.PublicModelId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var providerModel in snapshot.ProviderModels
                     .OrderBy(static model => model.ProviderId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static model => model.Id, StringComparer.OrdinalIgnoreCase))
        {
            var provider = snapshot.Providers.FirstOrDefault(item =>
                string.Equals(item.Id, providerModel.ProviderId, StringComparison.OrdinalIgnoreCase));
            if (provider is null)
            {
                continue;
            }

            var baseId = $"{provider.Name}/{providerModel.DisplayName}";
            var candidate = baseId;
            if (!usedIds.Add(candidate))
            {
                candidate = $"{baseId} [{provider.Id}/{providerModel.Id}]";
                var suffix = 2;
                while (!usedIds.Add(candidate))
                {
                    candidate = $"{baseId} [{provider.Id}/{providerModel.Id}-{suffix++}]";
                }
            }

            if (string.Equals(CodexModelIdAlias.ToSlug(candidate), requestId, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }
}
