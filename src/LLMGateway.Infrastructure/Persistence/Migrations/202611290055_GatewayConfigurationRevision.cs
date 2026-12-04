using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611290055_GatewayConfigurationRevision")]
public sealed class GatewayConfigurationRevision : Migration
{
    // Keep this migration's lists frozen. A future migration should extend the
    // triggers when new inputs to GatewayRuntimeConfiguration are persisted.
    private static readonly (string Table, string[] Columns)[] ConfigurationTables =
    [
        ("providers", ["Id", "Name", "BaseUrl", "ProtectedApiKey", "PrimaryCredentialId", "CredentialStrategy",
            "CredentialRevision", "Kind", "Protocol", "Enabled", "TestConcurrency", "TimeoutSeconds", "SortOrder"]),
        ("provider_credentials", ["Id", "ProviderId", "Alias", "ProtectedApiKey", "BaseUrlBinding", "ProtocolBinding", "Enabled", "SortOrder"]),
        ("provider_models", ["Id", "ProviderId", "UpstreamModelId", "DisplayName", "PublicModelId",
            "CapabilitiesJson", "PricingJson", "ReasoningEffortsJson", "ReasoningHandlingJson", "Protocol",
            "UseFastMode", "ContextWindowTokens", "ModelTypesJson", "PrimaryModelType", "Enabled", "SortOrder"]),
        ("exposed_models", ["Id", "PublicModelId", "DisplayName", "Kind", "DirectProviderModelId", "RaceConfigJson", "RacePoolId", "Enabled", "SortOrder"]),
        ("race_pools", ["Id", "Name", "AllowUnknownCapabilities", "FallbackMode", "EnableInternalReuse",
            "CompetitionFirstOutputTimeoutSeconds", "FallbackFirstOutputTimeoutSeconds"]),
        ("race_pool_members", ["Id", "PoolId", "ProviderModelId", "Priority", "IsEnabled", "Stage"]),
        ("local_api_keys", ["Id", "Name", "KeyHash", "ProtectedRawKey", "Enabled"]),
        ("search_providers", ["Id", "Name", "Kind", "EndpointUrl", "ProtectedApiKey", "Priority", "Weight",
            "CostPerSearch", "DailyLimit", "MonthlyLimit", "TotalLimit", "RequestsPerMinute", "CustomJsonConfig",
            "Enabled", "SortOrder"]),
    ];

    private static string RuntimeSetting(string row) => $$"""
        ({{row}}."Key" IN (
            'Diagnostics.Enabled', 'DetailedRequestLogging', 'Mcp.Enabled', 'Mcp.VisionModel',
            'ProjectContext.EmbeddingModel', 'Search.Enabled', 'Search.Strategy', 'Upstream.ThinkingReplayHosts',
            'Codex.AcceptClientToken', 'Codex.PortableContextEnabled', 'Codex.ModelSelectorOrder',
            'Codex.UnifiedContextWindowEnabled', 'Codex.UnifiedContextWindowTokens',
            'Codex.QuotaProtectionEnabled', 'Codex.QuotaProtection.FiveHourThresholdPercent',
            'Codex.QuotaProtection.WeeklyThresholdPercent',
            'Video.AnalysisModel', 'Video.MaxInlineBytes', 'Video.MaxConcurrentRequests',
            'Video.TimeoutSeconds', 'Video.ModelProfiles', 'Video.AudioVerifiedModels')
        OR {{row}}."Key" GLOB 'Provider.Network.*'
        OR {{row}}."Key" GLOB 'OAuth.Codex.*')
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE gateway_configuration_revision (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                SavedRevision INTEGER NOT NULL CHECK (typeof(SavedRevision) = 'integer' AND SavedRevision >= 0)
            );
            INSERT INTO gateway_configuration_revision (Id, SavedRevision) VALUES (1, 0);
            """);

        foreach (var (table, columns) in ConfigurationTables)
        {
            CreateTrigger(migrationBuilder, table, "insert", "INSERT");
            CreateTrigger(migrationBuilder, table, "delete", "DELETE");
            CreateTrigger(migrationBuilder, table, "update",
                $"UPDATE OF {string.Join(", ", columns.Select(column => $"\"{column}\""))}",
                string.Join(" OR ", columns.Select(column => $"OLD.\"{column}\" IS NOT NEW.\"{column}\"")));
        }

        CreateTrigger(migrationBuilder, "app_settings", "insert", "INSERT", RuntimeSetting("NEW"));
        CreateTrigger(migrationBuilder, "app_settings", "delete", "DELETE", RuntimeSetting("OLD"));
        CreateTrigger(migrationBuilder, "app_settings", "update", """UPDATE OF "Key", "Value" """,
            $"""({RuntimeSetting("OLD")} OR {RuntimeSetting("NEW")}) AND (OLD."Key" IS NOT NEW."Key" OR OLD."Value" IS NOT NEW."Value")""");
    }

    private static void CreateTrigger(MigrationBuilder migrationBuilder, string table, string operation, string sqlEvent,
        string? condition = null)
    {
        var whenClause = condition is null ? string.Empty : $"WHEN {condition}";
        migrationBuilder.Sql($"""
            CREATE TRIGGER "cfg_revision_{table}_{operation}" AFTER {sqlEvent} ON "{table}"
            {whenClause}
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var table in ConfigurationTables.Select(entry => entry.Table).Append("app_settings"))
        {
            foreach (var operation in new[] { "insert", "delete", "update" })
                migrationBuilder.Sql($"DROP TRIGGER IF EXISTS \"cfg_revision_{table}_{operation}\";");
        }

        migrationBuilder.Sql("DROP TABLE gateway_configuration_revision;");
    }
}
