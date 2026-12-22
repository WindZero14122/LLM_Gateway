using LLMGateway.Core.Sync;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Infrastructure.Persistence;

public sealed class SqliteSyncRepository
{
    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteSyncRepository(IDataDirectoryProvider directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        var databasePath = directories.GetFilePath("gateway.db");
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
    }

    public static string GetLocalSpaceKey(string serverIdentity, string spaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverIdentity);
        // Keep URL path and account casing: WebDAV paths and credentials can be case-sensitive.
        var identity = serverIdentity.TrimEnd('/') + "\n" + SyncScopePolicy.ValidateSpaceId(spaceId);
        return "webdav:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    public async Task<long> GetDataRevisionAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var state = await db.SyncDatabaseStates.AsNoTracking().FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return state?.DataRevision ?? 1L;
    }

    public async Task<SyncSpaceRow?> GetSyncSpaceAsync(string spaceId, CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        return await db.SyncSpaces.AsNoTracking().SingleOrDefaultAsync(s => s.SpaceId == spaceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveSyncSpaceAsync(SyncSpaceRow space, CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var existing = await db.SyncSpaces.FindAsync([space.SpaceId], cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            db.SyncSpaces.Add(space);
        }
        else
        {
            existing.DeviceId = space.DeviceId;
            existing.LastAppliedCommitId = space.LastAppliedCommitId;
            existing.ScopeOptionsJson = space.ScopeOptionsJson;
            existing.IsInitialized = space.IsInitialized;
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SyncConflictRecord>> ListConflictsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var rows = await db.SyncConflicts.AsNoTracking().Where(c => !c.ResolutionApplied).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToConflictRecord).ToArray();
    }

    public async Task<IReadOnlyList<SyncConflictRecord>> ListPendingConflictDecisionsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var rows = await db.SyncConflicts.AsNoTracking()
            .Where(c => c.Resolution != null && !c.ResolutionApplied)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToConflictRecord).ToArray();
    }

    public async Task AddConflictAsync(SyncConflictRecord conflict, CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var duplicate = await db.SyncConflicts.AnyAsync(row =>
            row.UnitKind == conflict.UnitKind.ToString() &&
            row.UnitKey == conflict.UnitKey &&
            row.BaseRevision == conflict.BaseRevision &&
            row.LocalRevision == conflict.LocalRevision &&
            row.RemoteRevision == conflict.RemoteRevision,
            cancellationToken).ConfigureAwait(false);
        if (duplicate) return;

        db.SyncConflicts.Add(new SyncConflictRow
        {
            ConflictId = conflict.ConflictId,
            UnitKind = conflict.UnitKind.ToString(),
            UnitKey = conflict.UnitKey,
            Reason = conflict.Reason,
            LocalSummary = conflict.LocalSummary,
            RemoteSummary = conflict.RemoteSummary,
            BaseRevision = conflict.BaseRevision,
            LocalRevision = conflict.LocalRevision,
            RemoteRevision = conflict.RemoteRevision,
            CreatedAtUtc = conflict.CreatedAtUtc
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ResolveConflictAsync(string conflictId, SyncConflictResolution resolution, CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var choice = resolution.ToString();
        var changed = await db.SyncConflicts.Where(c => c.ConflictId == conflictId && !c.ResolutionApplied)
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.Resolution, choice), cancellationToken);
        if (changed != 1) throw new InvalidOperationException("这项冲突已处理或不再有效，请刷新后重试。");
    }
    public async Task MarkConflictResolutionsAppliedAsync(
        IEnumerable<string> conflictIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflictIds);
        var ids = conflictIds.Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0) return;

        await using var db = new GatewayDbContext(_options);
        var rows = await db.SyncConflicts.Where(row => ids.Contains(row.ConflictId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in rows) row.ResolutionApplied = true;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkScopedConflictsHandledAsync(SyncScopeOptions scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var db = new GatewayDbContext(_options);
        var rows = await db.SyncConflicts.Where(row => !row.ResolutionApplied).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var kind = Enum.TryParse<SyncUnitKind>(row.UnitKind, out var parsed) ? parsed : SyncUnitKind.Inspiration;
            var inScope = kind switch
            {
                SyncUnitKind.ConfigurationGraph => scope.SyncConfiguration,
                SyncUnitKind.Setting => scope.SyncSettings,
                SyncUnitKind.Project => scope.SyncProjects,
                SyncUnitKind.Inspiration => scope.SyncInspirations,
                SyncUnitKind.Secret => scope.SyncApiKeys,
                _ => false
            };
            if (inScope) row.ResolutionApplied = true;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SyncConflictRecord ToConflictRecord(SyncConflictRow row)
        => new(
            row.ConflictId,
            Enum.TryParse<SyncUnitKind>(row.UnitKind, out var kind) ? kind : SyncUnitKind.Inspiration,
            row.UnitKey,
            row.Reason,
            row.LocalSummary,
            row.RemoteSummary,
            row.BaseRevision,
            row.LocalRevision,
            row.RemoteRevision,
            row.CreatedAtUtc,
            Enum.TryParse<SyncConflictResolution>(row.Resolution, out var resolution) ? resolution : null);
}
