using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public sealed class RacePoolMutationCoordinator
{
    private readonly IStoredGatewayConfigurationRepository _repository;
    private readonly SemaphoreSlim _singleConsumer = new(1, 1);

    public RacePoolMutationCoordinator(IStoredGatewayConfigurationRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    public async Task<T> ExecuteAsync<T>(Func<StoredGatewaySnapshot, Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _singleConsumer.WaitAsync().ConfigureAwait(false);
        try
        {
            await _repository.InitializeAsync().ConfigureAwait(false);
            var snapshot = await _repository.LoadAsync().ConfigureAwait(false);
            return await operation(snapshot).ConfigureAwait(false);
        }
        finally
        {
            _singleConsumer.Release();
        }
    }

    public Task<StoredGatewaySnapshot> ReorderPoolsAsync(IReadOnlyList<string> exposedModelIds)
    {
        ArgumentNullException.ThrowIfNull(exposedModelIds);
        var requested = exposedModelIds.ToArray();
        return ExecuteAsync(async snapshot =>
        {
            var raceMappings = snapshot.ExposedModels
                .Where(static model => string.Equals(model.Kind, "Race", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            ValidateExposedPermutation(requested, raceMappings);
            await _repository.ReorderRacePoolsAsync(requested).ConfigureAwait(false);
            return await _repository.LoadAsync().ConfigureAwait(false);
        });
    }

    public Task DeletePoolAsync(string exposedModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedModelId);
        return ExecuteAsync<object?>(async snapshot =>
        {
            var exposed = snapshot.ExposedModels.FirstOrDefault(model => string.Equals(model.Id, exposedModelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Exposed model '{exposedModelId}' was not found.");
            if (string.IsNullOrWhiteSpace(exposed.RacePoolId) || !snapshot.RacePools.Any(pool => string.Equals(pool.Id, exposed.RacePoolId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Exposed model '{exposedModelId}' does not reference an existing race pool.");
            await _repository.DeleteRacePoolAsync(exposed.RacePoolId).ConfigureAwait(false);
            return null;
        });
    }

    public Task DeleteProviderAsync(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        return ExecuteAsync<object?>(async _ =>
        {
            await _repository.DeleteProviderAsync(providerId).ConfigureAwait(false);
            return null;
        });
    }

    public Task DeleteProviderModelAsync(string providerModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerModelId);
        return ExecuteAsync<object?>(async _ =>
        {
            await _repository.DeleteProviderModelAsync(providerModelId).ConfigureAwait(false);
            return null;
        });
    }

    public Task<StoredGatewaySnapshot> AddMembersAsync(string poolId, IReadOnlyList<string> providerModelIds, RaceMemberStage stage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolId);
        ArgumentNullException.ThrowIfNull(providerModelIds);
        var requested = providerModelIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return ExecuteAsync(async snapshot =>
        {
            var pool = snapshot.RacePools.FirstOrDefault(candidate => string.Equals(candidate.Id, poolId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Race pool '{poolId}' was not found.");
            var exposed = GetRaceExposed(snapshot, pool.Id);
            var existing = pool.Members.Select(static member => member.ProviderModelId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Re-check every request against the latest snapshot with the same rules the picker applies,
            // so models disabled or moved between picking and saving are rejected instead of silently added.
            var modelsById = snapshot.ProviderModels.ToDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);
            var providersById = snapshot.Providers.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var id in requested)
            {
                if (existing.Contains(id))
                    throw new InvalidOperationException($"Provider model '{id}' already belongs to the race pool.");
                if (!modelsById.TryGetValue(id, out var model))
                    throw new InvalidOperationException($"Provider model '{id}' was not found.");
                if (!providersById.TryGetValue(model.ProviderId, out var provider))
                    throw new InvalidOperationException($"Provider '{model.ProviderId}' for model '{id}' no longer exists.");
                if (RacePoolPickerCatalog.IsDecisionModel(provider, model))
                    throw new InvalidOperationException("判断模型不能加入对话竞争池。");
                if (CompatibleModelProtocolPolicy.IsDedicated(model.Protocol ?? provider.Protocol))
                    throw new InvalidOperationException("使用专用请求协议的模型不能加入对话竞争池。");
                if (!RacePoolUiRules.IsSelectableForRacePool(
                        modelEnabled: model.Enabled,
                        modelId: model.Id,
                        excludedMemberModelIds: existing,
                        providerEnabled: provider.Enabled,
                        providerId: provider.Id))
                    throw new InvalidOperationException($"Provider model '{id}' is disabled or its provider is unavailable.");
            }

            var nextPriority = pool.Members.Count(member => member.Stage == stage) * 10;
            var additions = requested.Select((id, index) => new StoredRacePoolMember(
                "race-pool-member-" + Guid.NewGuid().ToString("N"), pool.Id, id, nextPriority + index * 10, true, stage));
            var updated = pool with
            {
                Members = pool.Members.Concat(additions)
                    .OrderBy(static member => member.Stage)
                    .ThenBy(static member => member.Priority)
                    .ToArray()
            };
            await _repository.SaveRacePoolAsync(updated, exposed).ConfigureAwait(false);
            return await _repository.LoadAsync().ConfigureAwait(false);
        });
    }

    public Task<StoredGatewaySnapshot> RemoveMemberAsync(string exposedModelId, string memberId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedModelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        return ExecuteAsync(async snapshot =>
        {
            var exposed = FindRaceExposed(snapshot, exposedModelId);
            var pool = FindPool(snapshot, exposed.RacePoolId);
            var members = pool.Members.Where(member => !string.Equals(member.Id, memberId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (members.Length == pool.Members.Count)
                throw new InvalidOperationException($"Race-pool member '{memberId}' was not found.");
            var updated = pool with { Members = members };
            await _repository.SaveRacePoolAsync(updated, exposed with
            {
                Enabled = exposed.Enabled && updated.Members.Any(static member => member.IsEnabled)
            }).ConfigureAwait(false);
            return await _repository.LoadAsync().ConfigureAwait(false);
        });
    }

    public Task<StoredGatewaySnapshot> SetPoolSettingAsync(string exposedModelId, bool unknownCapabilities, bool? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedModelId);
        ArgumentNullException.ThrowIfNull(value);
        return ExecuteAsync(async snapshot =>
        {
            var exposed = FindRaceExposed(snapshot, exposedModelId);
            var pool = FindPool(snapshot, exposed.RacePoolId);
            var updated = unknownCapabilities
                ? pool with { AllowUnknownCapabilities = value.Value }
                : pool with { EnableInternalReuse = value.Value };
            await _repository.SaveRacePoolAsync(updated, exposed).ConfigureAwait(false);
            return await _repository.LoadAsync().ConfigureAwait(false);
        });
    }

    public Task<StoredGatewaySnapshot> SetPoolEnabledAsync(string exposedModelId, bool enabled)
        => ExecuteAsync(async snapshot =>
        {
            var exposed = FindRaceExposed(snapshot, exposedModelId);
            var pool = FindPool(snapshot, exposed.RacePoolId);
            if (enabled && !pool.Members.Any(static member => member.IsEnabled))
                throw new InvalidOperationException("The race pool has no enabled members.");
            await _repository.SaveRacePoolAsync(pool, exposed with { Enabled = enabled }).ConfigureAwait(false);
            return await _repository.LoadAsync().ConfigureAwait(false);
        });

    public Task<StoredGatewaySnapshot> ReorderMembersAsync(string exposedModelId, RaceMemberStage stage, IReadOnlyList<string> memberIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedModelId);
        ArgumentNullException.ThrowIfNull(memberIds);
        var requested = memberIds.ToArray();
        return ExecuteAsync(async snapshot =>
        {
            var exposed = FindRaceExposed(snapshot, exposedModelId);
            var pool = FindPool(snapshot, exposed.RacePoolId);
            var group = pool.Members.Where(member => member.Stage == stage).OrderBy(static member => member.Priority).ToArray();
            if (!requested.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(group.Select(static member => member.Id)) ||
                requested.Distinct(StringComparer.OrdinalIgnoreCase).Count() != requested.Length)
                throw new InvalidOperationException("The submitted member order is not a complete permutation of the current group.");
            var priorities = requested.Select((id, index) => (Id: id, Priority: index * 10)).ToDictionary(static item => item.Id, static item => item.Priority, StringComparer.OrdinalIgnoreCase);
            var updated = pool with
            {
                Members = pool.Members.Select(member => member.Stage == stage ? member with { Priority = priorities[member.Id] } : member).ToArray()
            };
            await _repository.SaveRacePoolAsync(updated, exposed).ConfigureAwait(false);
            return await _repository.LoadAsync().ConfigureAwait(false);
        });
    }

    private static StoredExposedModel FindRaceExposed(StoredGatewaySnapshot snapshot, string exposedModelId)
        => snapshot.ExposedModels.FirstOrDefault(model =>
               string.Equals(model.Id, exposedModelId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(model.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
           ?? throw new InvalidOperationException($"Race exposed model '{exposedModelId}' was not found.");

    private static StoredExposedModel GetRaceExposed(StoredGatewaySnapshot snapshot, string poolId)
        => snapshot.ExposedModels.FirstOrDefault(model =>
               string.Equals(model.RacePoolId, poolId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(model.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
           ?? throw new InvalidOperationException($"Race exposed model for pool '{poolId}' was not found.");

    private static StoredRacePool FindPool(StoredGatewaySnapshot snapshot, string? poolId)
        => snapshot.RacePools.FirstOrDefault(pool => string.Equals(pool.Id, poolId, StringComparison.OrdinalIgnoreCase))
           ?? throw new InvalidOperationException($"Race pool '{poolId}' was not found.");

    private static void ValidateExposedPermutation(IReadOnlyList<string> requested, IReadOnlyList<StoredExposedModel> current)
    {
        var known = new HashSet<string>(current.Select(static model => model.Id), StringComparer.OrdinalIgnoreCase);
        if (known.Count != current.Count)
            throw new InvalidOperationException("The stored exposed-model IDs are not unique.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in requested)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("The exposed-model order contains an empty ID.");
            if (!known.Contains(id))
                throw new InvalidOperationException($"Unknown exposed-model ID '{id}'.");
            if (!seen.Add(id))
                throw new InvalidOperationException($"Duplicate exposed-model ID '{id}'.");
        }
        if (seen.Count != known.Count)
            throw new InvalidOperationException("The exposed-model order is missing one or more IDs.");
    }
}
