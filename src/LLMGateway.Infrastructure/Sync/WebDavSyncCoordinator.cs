using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

public sealed record SyncCycleResult(
    bool Succeeded,
    string? CommitId,
    int ConflictsCount,
    string? ErrorMessage,
    IReadOnlyList<SyncConflictRecord>? Conflicts = null);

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

    public Task<IReadOnlyList<SyncConflictRecord>> ListConflictsAsync(CancellationToken cancellationToken = default)
        => _syncRepository.ListConflictsAsync(cancellationToken);

    public Task ResolveConflictAsync(
        string conflictId,
        SyncConflictResolution resolution,
        CancellationToken cancellationToken = default)
        => _syncRepository.ResolveConflictAsync(conflictId, resolution, cancellationToken);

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
            spaceId = SyncScopePolicy.ValidateSpaceId(spaceId);
            var localSpaceKey = SqliteSyncRepository.GetLocalSpaceKey(transport.ServerIdentity, spaceId);
            // Some WebDAV servers return 409 for a GET whose parent collection is missing.
            // Ensure collections from parent to child before probing files; a real GET conflict
            // must still fail rather than being mistaken for an empty vault.
            if (!await transport.CreateDirectoryAsync("LLMGateway", cancellationToken).ConfigureAwait(false) ||
                !await transport.CreateDirectoryAsync($"LLMGateway/{spaceId}", cancellationToken).ConfigureAwait(false) ||
                !await transport.CreateDirectoryAsync($"LLMGateway/{spaceId}/commits", cancellationToken).ConfigureAwait(false) ||
                !await transport.CreateDirectoryAsync($"LLMGateway/{spaceId}/objects", cancellationToken).ConfigureAwait(false))
            {
                return new SyncCycleResult(false, null, 0, "初始化 WebDAV 同步目录失败。");
            }

            var vaultPath = $"LLMGateway/{spaceId}/vault.json";
            var vaultResp = await transport.GetFileAsync(vaultPath, cancellationToken).ConfigureAwait(false);
            VaultHeader vault;
            if (!vaultResp.Success && vaultResp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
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
                if (!vaultResp.Success || vaultResp.Content is null)
                {
                    return new SyncCycleResult(false, null, 0, "读取 WebDAV 同步空间失败：" + vaultResp.ErrorMessage);
                }
                vault = System.Text.Json.JsonSerializer.Deserialize<VaultHeader>(System.Text.Encoding.UTF8.GetString(vaultResp.Content))
                    ?? throw new InvalidOperationException("Failed to parse vault.json");
                if (vault.Version != 1 || !string.Equals(vault.SpaceId, spaceId, StringComparison.Ordinal))
                {
                    return new SyncCycleResult(false, null, 0, "同步空间版本或标识不匹配。");
                }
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

            var localSnapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, _secretProtector, cancellationToken, _dataDirectories).ConfigureAwait(false);

            var spaceRow = await _syncRepository.GetSyncSpaceAsync(localSpaceKey, cancellationToken).ConfigureAwait(false);
            LocalSyncSnapshot? baseSnapshot = null;
            if (!string.IsNullOrWhiteSpace(spaceRow?.LastAppliedCommitId))
            {
                baseSnapshot = await ReadCommitAsync(transport, spaceId, spaceRow.LastAppliedCommitId!, dataKey, loadAttachments: false, cancellationToken).ConfigureAwait(false);
                if (baseSnapshot is null)
                {
                    return new SyncCycleResult(false, null, 0, "读取此设备上次同步基线失败，已停止本轮同步以保护本地数据。");
                }
            }

            var headPath = $"LLMGateway/{spaceId}/head.bin";
            var headResp = await transport.GetFileAsync(headPath, cancellationToken).ConfigureAwait(false);

            LocalSyncSnapshot? remoteSnapshot = null;
            if (!headResp.Success && headResp.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                return new SyncCycleResult(false, null, 0, "读取云端同步入口失败：" + headResp.ErrorMessage);
            }

            if (headResp.Success && (headResp.Content is null || headResp.Content.Length == 0))
            {
                return new SyncCycleResult(false, null, 0, "云端同步入口为空或损坏，已停止同步以避免覆盖云端数据。");
            }
            if (headResp.Success && !IsStrongETag(headResp.ETag))
            {
                return new SyncCycleResult(false, null, 0, "WebDAV 服务器未为同步入口提供强 ETag，无法安全进行并发条件写入。");
            }

            if (headResp.Success && headResp.Content is not null && headResp.Content.Length > 0)
            {
                try
                {
                    var headBytes = SyncVaultCrypto.DecryptBytes(headResp.Content, dataKey);
                    var headCommitId = System.Text.Encoding.UTF8.GetString(headBytes).Trim();
                    if (headCommitId.Length != 32 || !headCommitId.All(Uri.IsHexDigit))
                    {
                        return new SyncCycleResult(false, null, 0, "云端同步入口中的版本标识格式无效。");
                    }

                    remoteSnapshot = await ReadCommitAsync(transport, spaceId, headCommitId, dataKey, loadAttachments: true, cancellationToken).ConfigureAwait(false);
                    if (remoteSnapshot is null)
                    {
                        return new SyncCycleResult(false, null, 0, "读取云端当前版本失败，已停止同步以避免覆盖数据。");
                    }
                }
                catch (Exception ex)
                {
                    return new SyncCycleResult(false, null, 0, "读取远端当前版本清单失败：" + ex.Message);
                }
            }

            LocalSyncSnapshot merged;
            int conflictsCount = 0;
            var revisionToPublish = localSnapshot.DataRevision;
            var conflicts = new List<SyncConflictRecord>();
            var pendingDecisions = await _syncRepository.ListPendingConflictDecisionsAsync(cancellationToken).ConfigureAwait(false);
            var appliedDecisionIds = new HashSet<string>(StringComparer.Ordinal);
            merged = SyncSnapshotMerger.Merge(baseSnapshot, localSnapshot, remoteSnapshot, scope, conflict =>
            {
                conflictsCount++;
                conflicts.Add(conflict);
            }, pendingDecisions, appliedDecisionIds);
            foreach (var conflict in conflicts)
            {
                await _syncRepository.AddConflictAsync(conflict, cancellationToken).ConfigureAwait(false);
            }
            SyncDocumentValidator.ValidateSnapshot(merged.ConfigurationGraph, merged.Projects, merged.Inspirations, merged.Settings, merged.Secrets);

            if (conflictsCount > 0)
            {
                return new SyncCycleResult(false, null, conflictsCount,
                    $"发现 {conflictsCount} 个数据冲突。为保留两端版本，本轮没有应用或发布新的云端版本。请在任一设备上将冲突项调整为目标内容后重试。",
                    conflicts.AsReadOnly());
            }

            foreach (var (hash, bytes) in merged.AttachmentObjects)
            {
                var objectPath = $"LLMGateway/{spaceId}/objects/{hash}.bin";
                var existingObject = await transport.GetFileAsync(objectPath, cancellationToken).ConfigureAwait(false);
                if (existingObject.Success && existingObject.Content is not null)
                {
                    var existingBytes = SyncVaultCrypto.DecryptBytes(existingObject.Content, dataKey, System.Text.Encoding.UTF8.GetBytes(hash));
                    if (!string.Equals(SyncMergeEngine.ComputeSha256(existingBytes), hash, StringComparison.OrdinalIgnoreCase))
                    {
                        return new SyncCycleResult(false, null, conflictsCount, "云端灵感附件对象校验失败：" + hash);
                    }
                    continue;
                }
                if (existingObject.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    return new SyncCycleResult(false, null, conflictsCount, "检查云端灵感附件对象失败：" + existingObject.ErrorMessage);
                }
                var encryptedObject = SyncVaultCrypto.EncryptBytes(bytes, dataKey, System.Text.Encoding.UTF8.GetBytes(hash));
                var uploadedObject = await transport.PutFileAsync(objectPath, encryptedObject, ifNoneMatch: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!uploadedObject.Success && uploadedObject.StatusCode != System.Net.HttpStatusCode.PreconditionFailed)
                {
                    return new SyncCycleResult(false, null, conflictsCount, "上传灵感附件对象失败：" + uploadedObject.ErrorMessage);
                }
            }

            if (remoteSnapshot is not null)
            {
                var applied = await SyncImportWriter.TryApplySnapshotAsync(db, merged, _secretProtector, localSnapshot.DataRevision, cancellationToken, _dataDirectories).ConfigureAwait(false);
                if (!applied)
                {
                    return new SyncCycleResult(false, null, conflictsCount, "应用远端数据时发生本地并发修改，请重试。");
                }
                revisionToPublish = await _syncRepository.GetDataRevisionAsync(cancellationToken).ConfigureAwait(false);
            }

            var newCommitId = Guid.NewGuid().ToString("N");
            var serializedMerged = System.Text.Json.JsonSerializer.Serialize(merged);
            var encryptedCommit = SyncVaultCrypto.EncryptBytes(System.Text.Encoding.UTF8.GetBytes(serializedMerged), dataKey, System.Text.Encoding.UTF8.GetBytes(newCommitId));

            var commitPutPath = $"LLMGateway/{spaceId}/commits/{newCommitId}.bin";
            var putCommit = await transport.PutFileAsync(commitPutPath, encryptedCommit, ifNoneMatch: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!putCommit.Success)
            {
                return new SyncCycleResult(false, null, conflictsCount, "上传版本清单失败：" + putCommit.ErrorMessage);
            }

            var currentRevisionBeforePublish = await _syncRepository.GetDataRevisionAsync(cancellationToken).ConfigureAwait(false);
            if (currentRevisionBeforePublish != revisionToPublish)
            {
                return new SyncCycleResult(false, null, 0, "同步期间本地数据发生了变化，已取消发布；请重试。");
            }

            var encryptedHead = SyncVaultCrypto.EncryptBytes(System.Text.Encoding.UTF8.GetBytes(newCommitId), dataKey);
            var putHead = await transport.PutFileAsync(headPath, encryptedHead, ifMatchETag: headResp.ETag, ifNoneMatch: headResp.ETag is null, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!putHead.Success)
            {
                return new SyncCycleResult(false, null, conflictsCount, "条件发布云端入口失败（可能存在并发更新）：" + putHead.ErrorMessage);
            }

            var updatedSpaceRow = spaceRow ?? new SyncSpaceRow { SpaceId = localSpaceKey, DeviceId = Environment.MachineName };
            updatedSpaceRow.LastAppliedCommitId = newCommitId;
            updatedSpaceRow.IsInitialized = true;
            updatedSpaceRow.ScopeOptionsJson = System.Text.Json.JsonSerializer.Serialize(scope);
            await _syncRepository.SaveSyncSpaceAsync(updatedSpaceRow, cancellationToken).ConfigureAwait(false);
            await _syncRepository.MarkConflictResolutionsAppliedAsync(appliedDecisionIds, cancellationToken).ConfigureAwait(false);
            await _syncRepository.MarkScopedConflictsHandledAsync(scope, cancellationToken).ConfigureAwait(false);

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

    private static async Task<LocalSyncSnapshot?> ReadCommitAsync(
        WebDavSyncTransport transport,
        string spaceId,
        string commitId,
        byte[] dataKey,
        bool loadAttachments,
        CancellationToken cancellationToken)
    {
        var commitPath = $"LLMGateway/{spaceId}/commits/{commitId}.bin";
        var commitResp = await transport.GetFileAsync(commitPath, cancellationToken).ConfigureAwait(false);
        if (!commitResp.Success || commitResp.Content is null) return null;
        var commitBytes = SyncVaultCrypto.DecryptBytes(commitResp.Content, dataKey, System.Text.Encoding.UTF8.GetBytes(commitId));
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<LocalSyncSnapshot>(System.Text.Encoding.UTF8.GetString(commitBytes));
        if (snapshot is null) return null;
        SyncDocumentValidator.ValidateSnapshot(snapshot.ConfigurationGraph, snapshot.Projects, snapshot.Inspirations, snapshot.Settings, snapshot.Secrets);
        if (loadAttachments)
        {
            var objects = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var hashes = snapshot.Inspirations.SelectMany(static item => item.Attachments)
                .Select(static attachment => attachment.ObjectRefSha256)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var hash in hashes)
            {
                var objectPath = $"LLMGateway/{spaceId}/objects/{hash}.bin";
                var response = await transport.GetFileAsync(objectPath, cancellationToken).ConfigureAwait(false);
                if (!response.Success || response.Content is null) return null;
                var bytes = SyncVaultCrypto.DecryptBytes(response.Content, dataKey, System.Text.Encoding.UTF8.GetBytes(hash));
                if (!string.Equals(SyncMergeEngine.ComputeSha256(bytes), hash, StringComparison.OrdinalIgnoreCase)) return null;
                objects.Add(hash, bytes);
            }
            snapshot = snapshot with { AttachmentObjects = objects };
        }
        return snapshot;
    }

    private static bool IsStrongETag(string? etag)
        => !string.IsNullOrWhiteSpace(etag) && !etag.StartsWith("W/", StringComparison.OrdinalIgnoreCase);
}
