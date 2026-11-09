using System.Text;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// SQLite triggers keep the sync revision and unit change log current for every
/// database writer, including ExecuteUpdate/ExecuteDelete and older code paths.
/// </summary>
public static class SyncChangeTrackingSql
{
    private sealed record TrackedTable(string Table, string KeyColumn, string UnitKind, string UnitPrefix, bool DeleteMeansUnitDeleted = true);

    private static readonly TrackedTable[] Tables =
    [
        new("providers", "Id", "ConfigurationGraph", "config/provider/"),
        new("provider_models", "Id", "ConfigurationGraph", "config/provider-model/"),
        new("exposed_models", "Id", "ConfigurationGraph", "config/exposed-model/"),
        new("race_pools", "Id", "ConfigurationGraph", "config/race-pool/"),
        new("race_pool_members", "Id", "ConfigurationGraph", "config/race-pool-member/"),
        new("search_providers", "Id", "ConfigurationGraph", "config/search-provider/"),
        new("app_settings", "Key", "Setting", "setting/"),
        new("inspiration_projects", "Id", "Project", "project/"),
        new("inspiration_items", "Id", "Inspiration", "inspiration/"),
        new("inspiration_reviews", "ItemId", "Inspiration", "inspiration/", DeleteMeansUnitDeleted: false),
        new("inspiration_attachments", "ItemId", "Inspiration", "inspiration/", DeleteMeansUnitDeleted: false)
    ];

    public static string BuildCreateTriggersSql()
    {
        var sql = new StringBuilder();
        foreach (var table in Tables)
        {
            AppendTrigger(sql, table, "insert", "NEW", "Upsert");
            AppendTrigger(sql, table, "update", "NEW", "Upsert");
            AppendTrigger(sql, table, "delete", "OLD", table.DeleteMeansUnitDeleted ? "Delete" : "Upsert");
        }
        return sql.ToString();
    }

    public static string BuildDropTriggersSql()
    {
        var sql = new StringBuilder();
        foreach (var table in Tables)
        {
            sql.Append("DROP TRIGGER IF EXISTS \"sync_").Append(table.Table).Append("_insert\";\n")
                .Append("DROP TRIGGER IF EXISTS \"sync_").Append(table.Table).Append("_update\";\n")
                .Append("DROP TRIGGER IF EXISTS \"sync_").Append(table.Table).Append("_delete\";\n");
        }
        return sql.ToString();
    }

    private static void AppendTrigger(StringBuilder sql, TrackedTable table, string action, string row, string operation)
    {
        var triggerName = $"sync_{table.Table}_{action}";
        var unitKey = $"'{table.UnitPrefix}' || {row}.\"{table.KeyColumn}\"";
        var actualOperation = operation;
        if (action == "delete" && !table.DeleteMeansUnitDeleted)
        {
            actualOperation = $"CASE WHEN EXISTS (SELECT 1 FROM inspiration_items WHERE Id = {row}.\"{table.KeyColumn}\") THEN 'Upsert' ELSE 'Delete' END";
        }
        var operationSql = actualOperation is "Upsert" or "Delete" ? $"'{actualOperation}'" : actualOperation;
        sql.Append("CREATE TRIGGER IF NOT EXISTS \"").Append(triggerName).Append("\" AFTER ")
            .Append(action.ToUpperInvariant()).Append(" ON \"").Append(table.Table).Append("\" BEGIN\n")
            .Append("  UPDATE sync_database_state SET DataRevision = DataRevision + 1, UpdatedAtUtc = strftime('%Y-%m-%dT%H:%M:%fZ','now') WHERE Id = 1;\n")
            .Append("  INSERT INTO sync_changes (UnitKind, UnitKey, Operation, Origin, CreatedAtUtc) VALUES ('")
            .Append(table.UnitKind).Append("', ").Append(unitKey).Append(", ").Append(operationSql)
            .Append(", 'Database', strftime('%Y-%m-%dT%H:%M:%fZ','now'));\n")
            .Append("  INSERT INTO sync_units (UnitKey, UnitKind, Revision, IsDeleted, UpdatedAtUtc) VALUES (")
            .Append(unitKey).Append(", '").Append(table.UnitKind).Append("', 1, ")
            .Append(actualOperation == "Delete" ? "1" : actualOperation == "Upsert" ? "0" : "CASE WHEN " + actualOperation + " = 'Delete' THEN 1 ELSE 0 END")
            .Append(", strftime('%Y-%m-%dT%H:%M:%fZ','now')) ON CONFLICT(UnitKey) DO UPDATE SET ")
            .Append("UnitKind = excluded.UnitKind, Revision = sync_units.Revision + 1, IsDeleted = excluded.IsDeleted, UpdatedAtUtc = excluded.UpdatedAtUtc;\n")
            .Append("END;\n");
    }
}
