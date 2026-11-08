using LLMGateway.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

public static class SyncChangeWriter
{
    public static async Task RecordChangeAsync(
        GatewayDbContext db,
        SyncUnitKind kind,
        string unitKey,
        string operation,
        string origin = "Local",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(unitKey);

        var now = DateTime.UtcNow;

        var state = await db.SyncDatabaseStates.FindAsync([1], cancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            state = new SyncDatabaseStateRow { Id = 1, DataRevision = 1, UpdatedAtUtc = now };
            db.SyncDatabaseStates.Add(state);
        }
        else
        {
            state.DataRevision++;
            state.UpdatedAtUtc = now;
        }

        var change = new SyncChangeRow
        {
            UnitKind = kind.ToString(),
            UnitKey = unitKey,
            Operation = operation,
            Origin = origin,
            CreatedAtUtc = now
        };
        db.SyncChanges.Add(change);

        var unit = await db.SyncUnits.FindAsync([unitKey], cancellationToken).ConfigureAwait(false);
        if (unit is null)
        {
            unit = new SyncUnitRow
            {
                UnitKey = unitKey,
                UnitKind = kind.ToString(),
                Revision = 1,
                IsDeleted = string.Equals(operation, "Delete", StringComparison.OrdinalIgnoreCase),
                UpdatedAtUtc = now
            };
            db.SyncUnits.Add(unit);
        }
        else
        {
            unit.Revision++;
            unit.IsDeleted = string.Equals(operation, "Delete", StringComparison.OrdinalIgnoreCase);
            unit.UpdatedAtUtc = now;
        }
    }
}
