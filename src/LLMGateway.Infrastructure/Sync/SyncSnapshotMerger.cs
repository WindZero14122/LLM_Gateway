using LLMGateway.Core.Sync;

namespace LLMGateway.Infrastructure.Sync;

public static class SyncSnapshotMerger
{
    public static LocalSyncSnapshot Merge(
        LocalSyncSnapshot? @base,
        LocalSyncSnapshot local,
        LocalSyncSnapshot? remote,
        SyncScopeOptions scope,
        Action<SyncConflictRecord>? onConflict = null,
        IReadOnlyList<SyncConflictRecord>? pendingDecisions = null,
        ISet<string>? appliedDecisionIds = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(scope);

        var empty = new LocalSyncSnapshot(0, null, [], [], [], []);
        var baseSnapshot = @base ?? empty;
        var remoteSnapshot = remote ?? empty;
        var remoteConfig = remoteSnapshot.ConfigurationGraph;
        var remoteProjects = remoteSnapshot.Projects;
        var remoteInspirations = remoteSnapshot.Inspirations;
        var remoteSettings = remoteSnapshot.Settings;
        var remoteSecrets = remoteSnapshot.Secrets;

        PortableConfigurationGraph? configuration;
        if (scope.SyncConfiguration)
        {
            if (@base is null && IsConfigurationEmpty(local.ConfigurationGraph))
            {
                configuration = remoteConfig ?? local.ConfigurationGraph;
            }
            else if (@base is null && IsConfigurationEmpty(remoteConfig))
            {
                configuration = local.ConfigurationGraph;
            }
            else
            {
                var result = SyncMergeEngine.MergeConfiguration(
                    @base?.ConfigurationGraph,
                    local.ConfigurationGraph,
                    remoteConfig);
                configuration = result.MergedValue;
                if (result.HasConflict && result.Conflict is not null)
                {
                    var decision = FindMatchingDecision(result.Conflict, pendingDecisions);
                    if (decision?.Resolution is { } resolution && resolution is SyncConflictResolution.KeepLocal or SyncConflictResolution.UseRemote)
                    {
                        configuration = resolution == SyncConflictResolution.KeepLocal ? local.ConfigurationGraph : remoteConfig;
                        appliedDecisionIds?.Add(decision.ConflictId);
                    }
                    else
                    {
                        onConflict?.Invoke(result.Conflict);
                    }
                }
            }
        }
        else
        {
            configuration = remoteConfig ?? baseSnapshot.ConfigurationGraph;
        }

        var projects = scope.SyncProjects
            ? SyncMergeEngine.MergeByKey(baseSnapshot.Projects, local.Projects, remoteProjects,
                static item => item.Id, SyncMergeEngine.MergeProject, onConflict, pendingDecisions, appliedDecisionIds)
            : remoteProjects.Count > 0 || remote is not null ? remoteProjects : baseSnapshot.Projects;
        if (scope.SyncProjects) projects = PreserveTombstones(baseSnapshot.Projects, projects, static item => item.Id, static item => item with { IsDeleted = true });

        var inspirations = scope.SyncInspirations
            ? SyncMergeEngine.MergeByKey(baseSnapshot.Inspirations, local.Inspirations, remoteInspirations,
                static item => item.Id, SyncMergeEngine.MergeInspiration, onConflict, pendingDecisions, appliedDecisionIds,
                static (localItem, remoteItem) =>
                {
                    if (localItem is null || remoteItem is null || localItem.IsDeleted || remoteItem.IsDeleted) return null;
                    var copyFingerprint = SyncMergeEngine.ComputeSha256(
                        SyncMergeEngine.ComputeObjectHash(localItem) + "|" + SyncMergeEngine.ComputeObjectHash(remoteItem));
                    var copyId = "sync_copy_" + copyFingerprint[..32];
                    var copiedAttachments = remoteItem.Attachments.Select(attachment =>
                        attachment with
                        {
                            Id = "sync_copy_" + SyncMergeEngine.ComputeSha256(copyId + "|" + attachment.Id + "|" + attachment.ObjectRefSha256)[..32]
                        }).ToArray();
                    return [localItem, remoteItem with { Id = copyId, Attachments = copiedAttachments }];
                })
            : remoteInspirations.Count > 0 || remote is not null ? remoteInspirations : baseSnapshot.Inspirations;
        if (scope.SyncInspirations) inspirations = PreserveTombstones(baseSnapshot.Inspirations, inspirations, static item => item.Id, static item => item with { IsDeleted = true });

        var settings = scope.SyncSettings
            ? SyncMergeEngine.MergeByKey(baseSnapshot.Settings, local.Settings, remoteSettings,
                static item => item.Key, SyncMergeEngine.MergeSetting, onConflict, pendingDecisions, appliedDecisionIds)
            : remoteSettings.Count > 0 || remote is not null ? remoteSettings : baseSnapshot.Settings;
        if (scope.SyncSettings) settings = PreserveTombstones(baseSnapshot.Settings, settings, static item => item.Key, static item => item with { IsDeleted = true, Value = string.Empty });

        var secrets = scope.SyncApiKeys
            ? SyncMergeEngine.MergeByKey(baseSnapshot.Secrets, local.Secrets, remoteSecrets,
                static item => item.Key, SyncMergeEngine.MergeSecret, onConflict, pendingDecisions, appliedDecisionIds)
            : Array.Empty<PortableSecret>();
        if (scope.SyncApiKeys) secrets = PreserveTombstones(baseSnapshot.Secrets, secrets, static item => item.Key,
            static item => new PortableSecret(item.Key, SyncSecretDisposition.Clear, null));

        var merged = new LocalSyncSnapshot(local.DataRevision, configuration, projects, inspirations, settings, secrets, scope);
        var requiredObjects = inspirations.SelectMany(static item => item.Attachments)
            .Select(static attachment => attachment.ObjectRefSha256)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var objectSource = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var objectMap in new[] { local.AttachmentObjects, remoteSnapshot.AttachmentObjects })
        {
            foreach (var (hash, bytes) in objectMap)
            {
                if (requiredObjects.Contains(hash)) objectSource.TryAdd(hash, bytes);
            }
        }
        if (requiredObjects.Any(hash => !objectSource.ContainsKey(hash)))
        {
            throw new InvalidDataException("合并结果引用了缺失的灵感附件数据。");
        }
        return merged with { AttachmentObjects = objectSource };
    }

    private static bool IsConfigurationEmpty(PortableConfigurationGraph? graph)
        => graph is null || (graph.Providers.Count == 0 && graph.ProviderModels.Count == 0 &&
            graph.ExposedModels.Count == 0 && graph.RacePools.Count == 0 && graph.SearchProviders.Count == 0);

    private static IReadOnlyList<T> PreserveTombstones<T>(
        IReadOnlyList<T> baseItems,
        IReadOnlyList<T> mergedItems,
        Func<T, string> keySelector,
        Func<T, T> tombstoneFactory)
    {
        var mergedKeys = mergedItems.Select(keySelector).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var output = new List<T>(mergedItems);
        foreach (var baseItem in baseItems)
        {
            var key = keySelector(baseItem);
            if (!mergedKeys.Contains(key)) output.Add(tombstoneFactory(baseItem));
        }
        return output;
    }

    private static SyncConflictRecord? FindMatchingDecision(
        SyncConflictRecord conflict,
        IReadOnlyList<SyncConflictRecord>? pendingDecisions)
    {
        if (pendingDecisions is null) return null;
        return pendingDecisions.FirstOrDefault(decision =>
            decision.Resolution is not null &&
            decision.UnitKind == conflict.UnitKind &&
            string.Equals(decision.UnitKey, conflict.UnitKey, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(decision.BaseRevision, conflict.BaseRevision, StringComparison.Ordinal) &&
            string.Equals(decision.LocalRevision, conflict.LocalRevision, StringComparison.Ordinal) &&
            string.Equals(decision.RemoteRevision, conflict.RemoteRevision, StringComparison.Ordinal));
    }
}
