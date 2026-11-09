using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Core.Sync;

public sealed record MergeResult<T>(
    T? MergedValue,
    bool HasConflict,
    SyncConflictRecord? Conflict);

public static class SyncMergeEngine
{
    public static string ComputeSha256(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeSha256(ReadOnlySpan<byte> content)
        => Convert.ToHexStringLower(SHA256.HashData(content));

    public static string ComputeObjectHash<T>(T obj)
    {
        if (obj is null) return string.Empty;
        var json = JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = false });
        return ComputeSha256(json);
    }

    public static MergeResult<PortableConfigurationGraph> MergeConfiguration(
        PortableConfigurationGraph? baseGraph,
        PortableConfigurationGraph? localGraph,
        PortableConfigurationGraph? remoteGraph)
    {
        var baseHash = ComputeObjectHash(baseGraph);
        var localHash = ComputeObjectHash(localGraph);
        var remoteHash = ComputeObjectHash(remoteGraph);

        if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableConfigurationGraph>(localGraph, false, null);
        }

        if (string.Equals(localHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableConfigurationGraph>(remoteGraph, false, null);
        }

        if (string.Equals(remoteHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableConfigurationGraph>(localGraph, false, null);
        }

        var conflict = new SyncConflictRecord(
            Guid.NewGuid().ToString("N"),
            SyncUnitKind.ConfigurationGraph,
            "configuration/main",
            "两端同时修改了网关路由与模型选择器配置。",
            "本地配置修改",
            "远端配置修改",
            baseHash,
            localHash,
            remoteHash,
            DateTime.UtcNow);

        return new MergeResult<PortableConfigurationGraph>(localGraph, true, conflict);
    }

    public static MergeResult<PortableInspiration> MergeInspiration(
        PortableInspiration? baseItem,
        PortableInspiration? localItem,
        PortableInspiration? remoteItem)
    {
        var baseHash = ComputeObjectHash(baseItem);
        var localHash = ComputeObjectHash(localItem);
        var remoteHash = ComputeObjectHash(remoteItem);

        if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableInspiration>(localItem, false, null);
        }

        if (string.Equals(localHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableInspiration>(remoteItem, false, null);
        }

        if (string.Equals(remoteHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableInspiration>(localItem, false, null);
        }

        var id = localItem?.Id ?? remoteItem?.Id ?? baseItem?.Id ?? string.Empty;
        var conflict = new SyncConflictRecord(
            Guid.NewGuid().ToString("N"),
            SyncUnitKind.Inspiration,
            $"inspiration/{id}",
            "两端同时修改或删除了同一条灵感卡片。",
            localItem?.Title ?? (localItem is null ? "(已删除)" : "未命名灵感"),
            remoteItem?.Title ?? (remoteItem is null ? "(已删除)" : "未命名灵感"),
            baseHash,
            localHash,
            remoteHash,
            DateTime.UtcNow);

        return new MergeResult<PortableInspiration>(localItem, true, conflict);
    }

    public static MergeResult<PortableSetting> MergeSetting(
        PortableSetting? baseSetting,
        PortableSetting? localSetting,
        PortableSetting? remoteSetting)
    {
        var baseHash = ComputeSettingStateHash(baseSetting);
        var localHash = ComputeSettingStateHash(localSetting);
        var remoteHash = ComputeSettingStateHash(remoteSetting);

        if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
        {
            // A row absent from the local database and a portable tombstone both
            // mean "deleted". Preserve the explicit tombstone when one exists.
            return new MergeResult<PortableSetting>(localSetting ?? remoteSetting, false, null);
        }

        if (string.Equals(localHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSetting>(remoteSetting, false, null);
        }

        if (string.Equals(remoteHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSetting>(localSetting, false, null);
        }

        var key = localSetting?.Key ?? remoteSetting?.Key ?? baseSetting?.Key ?? string.Empty;
        var baseVal = GetSettingSummary(baseSetting);
        var localVal = GetSettingSummary(localSetting);
        var remoteVal = GetSettingSummary(remoteSetting);
        var conflict = new SyncConflictRecord(
            Guid.NewGuid().ToString("N"),
            SyncUnitKind.Setting,
            $"setting/{key}",
            $"两端同时修改了设置项 '{key}'。",
            localVal,
            remoteVal,
            baseVal,
            localVal,
            remoteVal,
            DateTime.UtcNow);

        return new MergeResult<PortableSetting>(localSetting, true, conflict);
    }

    public static MergeResult<PortableProject> MergeProject(
        PortableProject? baseProj,
        PortableProject? localProj,
        PortableProject? remoteProj)
    {
        var baseHash = ComputeObjectHash(baseProj);
        var localHash = ComputeObjectHash(localProj);
        var remoteHash = ComputeObjectHash(remoteProj);

        if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableProject>(localProj, false, null);
        }

        if (string.Equals(localHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableProject>(remoteProj, false, null);
        }

        if (string.Equals(remoteHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableProject>(localProj, false, null);
        }

        var id = localProj?.Id ?? remoteProj?.Id ?? baseProj?.Id ?? string.Empty;
        var conflict = new SyncConflictRecord(
            Guid.NewGuid().ToString("N"),
            SyncUnitKind.Project,
            $"project/{id}",
            "两端同时修改了项目信息。",
            localProj?.Name,
            remoteProj?.Name,
            baseHash,
            localHash,
            remoteHash,
            DateTime.UtcNow);

        return new MergeResult<PortableProject>(localProj, true, conflict);
    }

    public static MergeResult<PortableSecret> MergeSecret(
        PortableSecret? baseSecret,
        PortableSecret? localSecret,
        PortableSecret? remoteSecret)
    {
        if (baseSecret is null)
        {
            var localMissing = localSecret is null || localSecret.Disposition == SyncSecretDisposition.Omitted;
            var remoteMissing = remoteSecret is null || remoteSecret.Disposition == SyncSecretDisposition.Omitted;
            if (!localMissing && remoteMissing) return new MergeResult<PortableSecret>(localSecret, false, null);
            if (!remoteMissing && localMissing) return new MergeResult<PortableSecret>(remoteSecret, false, null);
            if (localMissing && remoteMissing) return new MergeResult<PortableSecret>(localSecret ?? remoteSecret, false, null);
        }

        var baseHash = ComputeObjectHash(baseSecret);
        var localHash = ComputeObjectHash(localSecret);
        var remoteHash = ComputeObjectHash(remoteSecret);

        // Missing key data means "unavailable/omitted", not an explicit delete.
        // A deliberate clear is represented by a PortableSecret with Clear disposition.
        if (localSecret is null && remoteSecret is null)
            return new MergeResult<PortableSecret>(null, false, null);
        if (baseSecret is null && localSecret is null)
            return new MergeResult<PortableSecret>(remoteSecret, false, null);
        if (baseSecret is null && remoteSecret is null)
            return new MergeResult<PortableSecret>(localSecret, false, null);
        if (localSecret is null && string.Equals(remoteHash, baseHash, StringComparison.Ordinal))
            return new MergeResult<PortableSecret>(remoteSecret, false, null);
        if (remoteSecret is null && string.Equals(localHash, baseHash, StringComparison.Ordinal))
            return new MergeResult<PortableSecret>(localSecret, false, null);

        if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSecret>(localSecret, false, null);
        }
        if (string.Equals(localHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSecret>(remoteSecret, false, null);
        }
        if (string.Equals(remoteHash, baseHash, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSecret>(localSecret, false, null);
        }

        var key = localSecret?.Key ?? remoteSecret?.Key ?? baseSecret?.Key ?? string.Empty;
        var conflict = new SyncConflictRecord(
            Guid.NewGuid().ToString("N"),
            SyncUnitKind.Secret,
            $"secret/{key}",
            "两端同时修改了同一项 API Key。",
            DescribeSecret(localSecret),
            DescribeSecret(remoteSecret),
            baseHash,
            localHash,
            remoteHash,
            DateTime.UtcNow);
        return new MergeResult<PortableSecret>(localSecret, true, conflict);
    }

    public static IReadOnlyList<T> MergeByKey<T>(
        IReadOnlyList<T>? baseItems,
        IReadOnlyList<T>? localItems,
        IReadOnlyList<T>? remoteItems,
        Func<T, string> keySelector,
        Func<T?, T?, T?, MergeResult<T>> merge,
        Action<SyncConflictRecord>? onConflict = null,
        IReadOnlyList<SyncConflictRecord>? pendingDecisions = null,
        ISet<string>? appliedDecisionIds = null,
        Func<T?, T?, IReadOnlyList<T>?>? keepBothFactory = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(merge);

        var baseMap = ToMap(baseItems, keySelector);
        var localMap = ToMap(localItems, keySelector);
        var remoteMap = ToMap(remoteItems, keySelector);
        var keys = baseMap.Keys.Concat(localMap.Keys).Concat(remoteMap.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static key => key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static key => key, StringComparer.Ordinal)
            .ToArray();
        var result = new List<T>(keys.Length);

        foreach (var key in keys)
        {
            baseMap.TryGetValue(key, out var baseValue);
            localMap.TryGetValue(key, out var localValue);
            remoteMap.TryGetValue(key, out var remoteValue);
            var merged = merge(baseValue, localValue, remoteValue);
            if (merged.HasConflict && merged.Conflict is not null)
            {
                var decision = FindMatchingDecision(merged.Conflict, pendingDecisions);
                if (decision?.Resolution is { } resolution)
                {
                    IReadOnlyList<T>? resolvedValues = resolution switch
                    {
                        SyncConflictResolution.KeepLocal => localValue is null ? Array.Empty<T>() : [localValue],
                        SyncConflictResolution.UseRemote => remoteValue is null ? Array.Empty<T>() : [remoteValue],
                        SyncConflictResolution.KeepBoth => keepBothFactory?.Invoke(localValue, remoteValue),
                        _ => null
                    };

                    if (resolvedValues is not null)
                    {
                        result.AddRange(resolvedValues);
                        appliedDecisionIds?.Add(decision.ConflictId);
                        continue;
                    }
                }

                onConflict?.Invoke(merged.Conflict);
            }
            if (merged.MergedValue is not null)
            {
                result.Add(merged.MergedValue);
            }
        }

        return result;
    }

    private static Dictionary<string, T> ToMap<T>(IReadOnlyList<T>? values, Func<T, string> keySelector)
        where T : class
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        if (values is null) return map;
        foreach (var value in values)
        {
            if (value is null) continue;
            var key = keySelector(value);
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Sync unit key cannot be empty.", nameof(values));
            if (!map.TryAdd(key, value)) throw new ArgumentException($"Duplicate sync unit key: {key}", nameof(values));
        }
        return map;
    }

    private static string DescribeSecret(PortableSecret? secret)
        => secret is null || secret.Disposition == SyncSecretDisposition.Clear ? "未配置" : "已配置";

    private static string ComputeSettingStateHash(PortableSetting? setting)
    {
        if (setting is null || setting.IsDeleted) return "deleted";
        return "value:" + ComputeSha256(setting.Value ?? string.Empty);
    }

    private static string? GetSettingSummary(PortableSetting? setting)
        => setting is null || setting.IsDeleted ? "(已删除)" : setting.Value;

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
