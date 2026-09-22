using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>Stores the upstream wire protocol while keeping old rows inheriting their provider-kind default.</summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609220014_UpstreamProtocol")]
public partial class UpstreamProtocol : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Protocol",
            table: "providers",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Protocol",
            table: "provider_models",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        // Make the inherited default explicit for existing rows so that the
        // persisted snapshot and the runtime catalog expose the same value.
        migrationBuilder.Sql("UPDATE providers SET Protocol = CASE WHEN Kind = 'CodexOAuth' THEN 'Responses' ELSE 'ChatCompletions' END;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // SQLite has no DROP COLUMN. Rebuild both tables while preserving the
        // current columns, indexes, and the provider-model foreign key.
        migrationBuilder.Sql("PRAGMA foreign_keys=OFF;");
        migrationBuilder.Sql("CREATE TABLE providers_rollback_backup_014 (Id TEXT NOT NULL CONSTRAINT PK_providers PRIMARY KEY, Name TEXT NOT NULL, BaseUrl TEXT NOT NULL, ProtectedApiKey TEXT NOT NULL, Kind TEXT NOT NULL, Enabled INTEGER NOT NULL, TestConcurrency INTEGER NOT NULL, TimeoutSeconds INTEGER NULL, QuotaReferenceJson TEXT NULL, SortOrder INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL);");
        migrationBuilder.Sql("INSERT INTO providers_rollback_backup_014 (Id, Name, BaseUrl, ProtectedApiKey, Kind, Enabled, TestConcurrency, TimeoutSeconds, QuotaReferenceJson, SortOrder, CreatedAtUtc, UpdatedAtUtc) SELECT Id, Name, BaseUrl, ProtectedApiKey, Kind, Enabled, TestConcurrency, TimeoutSeconds, QuotaReferenceJson, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM providers;");
        migrationBuilder.Sql("DROP TABLE providers;");
        migrationBuilder.Sql("ALTER TABLE providers_rollback_backup_014 RENAME TO providers;");
        migrationBuilder.Sql("CREATE INDEX IX_providers_SortOrder ON providers (SortOrder);");
        migrationBuilder.Sql("CREATE TABLE provider_models_rollback_backup_014 (Id TEXT NOT NULL CONSTRAINT PK_provider_models PRIMARY KEY, ProviderId TEXT NOT NULL, UpstreamModelId TEXT NOT NULL, DisplayName TEXT NOT NULL, PublicModelId TEXT NULL, CapabilitiesJson TEXT NOT NULL, PricingJson TEXT NULL, TestResultsJson TEXT NULL, ReasoningEffortsJson TEXT NULL, ReasoningHandlingJson TEXT NULL, Enabled INTEGER NOT NULL, SortOrder INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL);");
        migrationBuilder.Sql("INSERT INTO provider_models_rollback_backup_014 (Id, ProviderId, UpstreamModelId, DisplayName, PublicModelId, CapabilitiesJson, PricingJson, TestResultsJson, ReasoningEffortsJson, ReasoningHandlingJson, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc) SELECT Id, ProviderId, UpstreamModelId, DisplayName, PublicModelId, CapabilitiesJson, PricingJson, TestResultsJson, ReasoningEffortsJson, ReasoningHandlingJson, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM provider_models;");
        migrationBuilder.Sql("DROP TABLE provider_models;");
        migrationBuilder.Sql("ALTER TABLE provider_models_rollback_backup_014 RENAME TO provider_models;");
        migrationBuilder.Sql("CREATE INDEX IX_provider_models_ProviderId_SortOrder ON provider_models (ProviderId, SortOrder);");
        migrationBuilder.Sql("PRAGMA foreign_keys=ON;");
    }
}
