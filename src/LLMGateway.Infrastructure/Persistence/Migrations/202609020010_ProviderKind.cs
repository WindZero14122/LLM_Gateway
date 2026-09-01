using LLMGateway.Core;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202609020010_ProviderKind")]
public partial class ProviderKind : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Kind",
            table: "providers",
            type: "TEXT",
            maxLength: 64,
            nullable: false,
            defaultValue: "OpenAiCompatibleApiKey");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // SQLite has no DROP COLUMN. Rebuild providers while preserving the
        // pre-migration columns and its dependent indexes/FKs.
        migrationBuilder.Sql("PRAGMA foreign_keys=OFF;");
        migrationBuilder.Sql("CREATE TABLE providers_rollback_backup (Id TEXT NOT NULL CONSTRAINT PK_providers PRIMARY KEY, Name TEXT NOT NULL, BaseUrl TEXT NOT NULL, ProtectedApiKey TEXT NOT NULL, Enabled INTEGER NOT NULL, TestConcurrency INTEGER NOT NULL, TimeoutSeconds INTEGER NULL, SortOrder INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL);");
        migrationBuilder.Sql("INSERT INTO providers_rollback_backup (Id, Name, BaseUrl, ProtectedApiKey, Enabled, TestConcurrency, TimeoutSeconds, SortOrder, CreatedAtUtc, UpdatedAtUtc) SELECT Id, Name, BaseUrl, ProtectedApiKey, Enabled, TestConcurrency, TimeoutSeconds, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM providers;");
        migrationBuilder.Sql("DROP TABLE providers;");
        migrationBuilder.Sql("ALTER TABLE providers_rollback_backup RENAME TO providers;");
        migrationBuilder.Sql("CREATE INDEX IX_providers_SortOrder ON providers (SortOrder);");
        migrationBuilder.Sql("PRAGMA foreign_keys=ON;");
    }
}
