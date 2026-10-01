using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

/// <summary>Resolves historical Codex routing aliases to names suitable for request logs.</summary>
public static class RequestLogModelText
{
    public static string Resolve(UsageRecord record, StoredGatewaySnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(record);

        var requestedId = record.PublicModelId;
        if (snapshot is null)
        {
            return requestedId;
        }

        // An exact exposed ID is meaningful as configured, including race pool IDs.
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
