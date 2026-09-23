using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>Persists an optional Codex OAuth fast service tier per provider model.</summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609230016_ProviderModelFastMode")]
public partial class ProviderModelFastMode : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "UseFastMode",
            table: "provider_models",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // SQLite column removal is handled by rebuilding the table so the
        // model index and provider foreign key remain intact.
        migrationBuilder.Sql("PRAGMA foreign_keys=OFF;");
        migrationBuilder.Sql("CREATE TABLE provider_models_rollback_backup_016 (Id TEXT NOT NULL CONSTRAINT PK_provider_models PRIMARY KEY, ProviderId TEXT NOT NULL, UpstreamModelId TEXT NOT NULL, DisplayName TEXT NOT NULL, PublicModelId TEXT NULL, CapabilitiesJson TEXT NOT NULL, PricingJson TEXT NULL, TestResultsJson TEXT NULL, ReasoningEffortsJson TEXT NULL, ReasoningHandlingJson TEXT NULL, Protocol TEXT NULL, Enabled INTEGER NOT NULL, SortOrder INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL, CONSTRAINT FK_provider_models_providers_ProviderId FOREIGN KEY (ProviderId) REFERENCES providers (Id) ON DELETE CASCADE);");
        migrationBuilder.Sql("INSERT INTO provider_models_rollback_backup_016 (Id, ProviderId, UpstreamModelId, DisplayName, PublicModelId, CapabilitiesJson, PricingJson, TestResultsJson, ReasoningEffortsJson, ReasoningHandlingJson, Protocol, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc) SELECT Id, ProviderId, UpstreamModelId, DisplayName, PublicModelId, CapabilitiesJson, PricingJson, TestResultsJson, ReasoningEffortsJson, ReasoningHandlingJson, Protocol, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM provider_models;");
        migrationBuilder.Sql("DROP TABLE provider_models;");
        migrationBuilder.Sql("ALTER TABLE provider_models_rollback_backup_016 RENAME TO provider_models;");
        migrationBuilder.Sql("CREATE INDEX IX_provider_models_ProviderId_SortOrder ON provider_models (ProviderId, SortOrder);");
        migrationBuilder.Sql("PRAGMA foreign_keys=ON;");
    }
}
