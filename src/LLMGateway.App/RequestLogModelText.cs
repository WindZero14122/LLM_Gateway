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
    public static string ResolveRaceTitle(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var attempts = record.Attempts
            .Where(static attempt => !string.IsNullOrWhiteSpace(attempt.UpstreamModelId))
            .ToArray();
        if (attempts.Length == 0)
        {
            return "无上游尝试";
        }

        var winnerId = attempts.FirstOrDefault(static attempt => attempt.IsWinner)?.UpstreamModelId;
        var orderedIds = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attempt in attempts)
        {
            if (seen.Add(attempt.UpstreamModelId))
            {
                orderedIds.Add(attempt.UpstreamModelId);
            }
        }

        return string.Join(" · ", orderedIds.Select(id =>
            string.Equals(id, winnerId, StringComparison.OrdinalIgnoreCase) ? $"{id}（胜出）" : id));
    }

    /// <summary>Builds detailed model and attempt text for a race request tooltip.</summary>
    public static string ResolveRaceTooltip(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        var lines = new List<string>();
        if (record.Attempts.Count == 0)
        {
            lines.Add("无上游尝试");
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

    public static string Resolve(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (IsRaceRequest(record, snapshot))
        {
            return ResolveRaceTitle(record);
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
