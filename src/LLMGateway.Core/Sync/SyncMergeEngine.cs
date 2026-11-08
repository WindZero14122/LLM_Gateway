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
        var baseVal = baseSetting?.Value;
        var localVal = localSetting?.Value;
        var remoteVal = remoteSetting?.Value;

        if (string.Equals(localVal, remoteVal, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSetting>(localSetting, false, null);
        }

        if (string.Equals(localVal, baseVal, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSetting>(remoteSetting, false, null);
        }

        if (string.Equals(remoteVal, baseVal, StringComparison.Ordinal))
        {
            return new MergeResult<PortableSetting>(localSetting, false, null);
        }

        var key = localSetting?.Key ?? remoteSetting?.Key ?? baseSetting?.Key ?? string.Empty;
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
}
