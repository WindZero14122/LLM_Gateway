using LLMGateway.Core.Sync;
using Microsoft.EntityFrameworkCore;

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
        var rows = await db.SyncConflicts.AsNoTracking().Where(c => c.Resolution == null).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => new SyncConflictRecord(
            r.ConflictId,
            Enum.TryParse<SyncUnitKind>(r.UnitKind, out var k) ? k : SyncUnitKind.Inspiration,
            r.UnitKey,
            r.Reason,
            r.LocalSummary,
            r.RemoteSummary,
            r.BaseRevision,
            r.LocalRevision,
            r.RemoteRevision,
            r.CreatedAtUtc,
            null)).ToArray();
    }

    public async Task AddConflictAsync(SyncConflictRecord conflict, CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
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
        var row = await db.SyncConflicts.FindAsync([conflictId], cancellationToken).ConfigureAwait(false);
        if (row is not null)
        {
            row.Resolution = resolution.ToString();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
