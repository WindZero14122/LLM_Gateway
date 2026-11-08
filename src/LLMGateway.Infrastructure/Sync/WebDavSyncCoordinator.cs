using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

public sealed record SyncCycleResult(
    bool Succeeded,
    string? CommitId,
    int ConflictsCount,
    string? ErrorMessage);

public sealed class WebDavSyncCoordinator
{
    private readonly SqliteSyncRepository _syncRepository;
    private readonly IDataDirectoryProvider _dataDirectories;
    private readonly IReversibleSecretProtector _secretProtector;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public WebDavSyncCoordinator(
        SqliteSyncRepository syncRepository,
        IDataDirectoryProvider dataDirectories,
        IReversibleSecretProtector secretProtector)
    {
        _syncRepository = syncRepository ?? throw new ArgumentNullException(nameof(syncRepository));
        _dataDirectories = dataDirectories ?? throw new ArgumentNullException(nameof(dataDirectories));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
    }

    public async Task<SyncCycleResult> ExecuteSyncAsync(
        WebDavSyncTransport transport,
        string spaceId,
        string passphrase,
        SyncScopeOptions scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentException.ThrowIfNullOrWhiteSpace(spaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(passphrase);

        if (!await _syncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new SyncCycleResult(false, null, 0, "同步任务正在执行中。");
        }

        try
        {
            var vaultPath = $"LLMGateway/{spaceId}/vault.json";
            var vaultResp = await transport.GetFileAsync(vaultPath, cancellationToken).ConfigureAwait(false);
            VaultHeader vault;
            if (!vaultResp.Success || vaultResp.Content is null)
            {
                await transport.CreateDirectoryAsync("LLMGateway", cancellationToken).ConfigureAwait(false);
                await transport.CreateDirectoryAsync($"LLMGateway/{spaceId}", cancellationToken).ConfigureAwait(false);
                await transport.CreateDirectoryAsync($"LLMGateway/{spaceId}/commits", cancellationToken).ConfigureAwait(false);
                await transport.CreateDirectoryAsync($"LLMGateway/{spaceId}/objects", cancellationToken).ConfigureAwait(false);

                vault = SyncVaultCrypto.CreateVault(spaceId, passphrase);
                var vaultBytes = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(vault));
                var putVault = await transport.PutFileAsync(vaultPath, vaultBytes, ifNoneMatch: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!putVault.Success)
                {
                    return new SyncCycleResult(false, null, 0, "初始化云端同步空间失败：" + putVault.ErrorMessage);
                }
            }
            else
            {
                vault = System.Text.Json.JsonSerializer.Deserialize<VaultHeader>(System.Text.Encoding.UTF8.GetString(vaultResp.Content))
                    ?? throw new InvalidOperationException("Failed to parse vault.json");
            }

            byte[] dataKey;
            try
            {
                dataKey = SyncVaultCrypto.UnlockDataKey(vault, passphrase);
            }
            catch (Exception ex)
            {
                return new SyncCycleResult(false, null, 0, "解锁同步空间密钥失败（密码错误或文件损坏）：" + ex.Message);
            }

            var dbPath = _dataDirectories.GetFilePath("gateway.db");
            var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<GatewayDbContext>()
                .UseSqlite($"Data Source={dbPath}").Options;
            await using var db = new GatewayDbContext(options);

            var localSnapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, _secretProtector, cancellationToken).ConfigureAwait(false);

            var headPath = $"LLMGateway/{spaceId}/head.bin";
            var headResp = await transport.GetFileAsync(headPath, cancellationToken).ConfigureAwait(false);

            LocalSyncSnapshot? remoteSnapshot = null;
            string? currentHeadCommitId = null;

            if (headResp.Success && headResp.Content is not null && headResp.Content.Length > 0)
            {
                try
                {
                    var headBytes = SyncVaultCrypto.DecryptBytes(headResp.Content, dataKey);
                    currentHeadCommitId = System.Text.Encoding.UTF8.GetString(headBytes).Trim();

                    var commitPath = $"LLMGateway/{spaceId}/commits/{currentHeadCommitId}.bin";
                    var commitResp = await transport.GetFileAsync(commitPath, cancellationToken).ConfigureAwait(false);
                    if (commitResp.Success && commitResp.Content is not null)
                    {
                        var commitBytes = SyncVaultCrypto.DecryptBytes(commitResp.Content, dataKey);
                        remoteSnapshot = System.Text.Json.JsonSerializer.Deserialize<LocalSyncSnapshot>(System.Text.Encoding.UTF8.GetString(commitBytes));
                    }
                }
                catch (Exception ex)
                {
                    return new SyncCycleResult(false, null, 0, "读取远端当前版本清单失败：" + ex.Message);
                }
            }

            LocalSyncSnapshot merged = localSnapshot;
            int conflictsCount = 0;

            if (remoteSnapshot is not null)
            {
                var cfgMerge = SyncMergeEngine.MergeConfiguration(null, localSnapshot.ConfigurationGraph, remoteSnapshot.ConfigurationGraph);
                if (cfgMerge.HasConflict && cfgMerge.Conflict is not null)
                {
                    await _syncRepository.AddConflictAsync(cfgMerge.Conflict, cancellationToken).ConfigureAwait(false);
                    conflictsCount++;
                }

                var mergedItems = new List<PortableInspiration>();
                var remoteItemMap = remoteSnapshot.Inspirations.ToDictionary(i => i.Id, i => i);
                foreach (var loc in localSnapshot.Inspirations)
                {
                    if (remoteItemMap.TryGetValue(loc.Id, out var rem))
                    {
                        var m = SyncMergeEngine.MergeInspiration(null, loc, rem);
                        if (m.HasConflict && m.Conflict is not null)
                        {
                            await _syncRepository.AddConflictAsync(m.Conflict, cancellationToken).ConfigureAwait(false);
                            conflictsCount++;
                        }
                        mergedItems.Add(m.MergedValue ?? loc);
                        remoteItemMap.Remove(loc.Id);
                    }
                    else
                    {
                        mergedItems.Add(loc);
                    }
                }
                mergedItems.AddRange(remoteItemMap.Values);

                var mergedProjects = new List<PortableProject>();
                var remoteProjMap = remoteSnapshot.Projects.ToDictionary(p => p.Id, p => p);
                foreach (var loc in localSnapshot.Projects)
                {
                    if (remoteProjMap.TryGetValue(loc.Id, out var rem))
                    {
                        var m = SyncMergeEngine.MergeProject(null, loc, rem);
                        mergedProjects.Add(m.MergedValue ?? loc);
                        remoteProjMap.Remove(loc.Id);
                    }
                    else
                    {
                        mergedProjects.Add(loc);
                    }
                }
                mergedProjects.AddRange(remoteProjMap.Values);

                var mergedSettings = new List<PortableSetting>();
                var remoteSettingMap = remoteSnapshot.Settings.ToDictionary(s => s.Key, s => s);
                foreach (var loc in localSnapshot.Settings)
                {
                    if (remoteSettingMap.TryGetValue(loc.Key, out var rem))
                    {
                        var m = SyncMergeEngine.MergeSetting(null, loc, rem);
                        mergedSettings.Add(m.MergedValue ?? loc);
                        remoteSettingMap.Remove(loc.Key);
                    }
                    else
                    {
                        mergedSettings.Add(loc);
                    }
                }
                mergedSettings.AddRange(remoteSettingMap.Values);

                merged = new LocalSyncSnapshot(
                    localSnapshot.DataRevision,
                    cfgMerge.MergedValue ?? localSnapshot.ConfigurationGraph,
                    mergedProjects,
                    mergedItems,
                    mergedSettings,
                    localSnapshot.Secrets);

                var applied = await SyncImportWriter.TryApplySnapshotAsync(db, merged, _secretProtector, localSnapshot.DataRevision, cancellationToken).ConfigureAwait(false);
                if (!applied)
                {
                    return new SyncCycleResult(false, null, conflictsCount, "应用远端数据时发生本地并发修改，请重试。");
                }
            }

            var newCommitId = Guid.NewGuid().ToString("N");
            var serializedMerged = System.Text.Json.JsonSerializer.Serialize(merged);
            var encryptedCommit = SyncVaultCrypto.EncryptBytes(System.Text.Encoding.UTF8.GetBytes(serializedMerged), dataKey);

            var commitPutPath = $"LLMGateway/{spaceId}/commits/{newCommitId}.bin";
            var putCommit = await transport.PutFileAsync(commitPutPath, encryptedCommit, ifNoneMatch: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!putCommit.Success)
            {
                return new SyncCycleResult(false, null, conflictsCount, "上传版本清单失败：" + putCommit.ErrorMessage);
            }

            var encryptedHead = SyncVaultCrypto.EncryptBytes(System.Text.Encoding.UTF8.GetBytes(newCommitId), dataKey);
            var putHead = await transport.PutFileAsync(headPath, encryptedHead, ifMatchETag: headResp.ETag, ifNoneMatch: headResp.ETag is null, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!putHead.Success)
            {
                return new SyncCycleResult(false, null, conflictsCount, "条件发布云端入口失败（可能存在并发更新）：" + putHead.ErrorMessage);
            }

            var spaceRow = await _syncRepository.GetSyncSpaceAsync(spaceId, cancellationToken).ConfigureAwait(false)
                ?? new SyncSpaceRow { SpaceId = spaceId, DeviceId = Environment.MachineName };
            spaceRow.LastAppliedCommitId = newCommitId;
            spaceRow.IsInitialized = true;
            spaceRow.ScopeOptionsJson = System.Text.Json.JsonSerializer.Serialize(scope);
            await _syncRepository.SaveSyncSpaceAsync(spaceRow, cancellationToken).ConfigureAwait(false);

            return new SyncCycleResult(true, newCommitId, conflictsCount, null);
        }
        catch (Exception ex)
        {
            return new SyncCycleResult(false, null, 0, "同步发生未处理异常：" + ex.Message);
        }
        finally
        {
            _syncLock.Release();
        }
    }
}
