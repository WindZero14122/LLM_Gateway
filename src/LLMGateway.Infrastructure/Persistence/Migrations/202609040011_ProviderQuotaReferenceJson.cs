using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>
/// v0.9.10 限额参考：providers 表新增 QuotaReferenceJson 展示配置列。
/// 仅新增可空列，旧数据（NULL）等价于功能关闭，已有供应商行为完全不变。
/// </summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609040011_ProviderQuotaReferenceJson")]
public partial class ProviderQuotaReferenceJson : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "QuotaReferenceJson",
            table: "providers",
            type: "TEXT",
            maxLength: 8192,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // SQLite has no DROP COLUMN. Rebuild providers while preserving the
        // post-migration-010 columns and its dependent indexes/FKs.
        migrationBuilder.Sql("PRAGMA foreign_keys=OFF;");
        migrationBuilder.Sql("CREATE TABLE providers_rollback_backup_011 (Id TEXT NOT NULL CONSTRAINT PK_providers PRIMARY KEY, Name TEXT NOT NULL, BaseUrl TEXT NOT NULL, ProtectedApiKey TEXT NOT NULL, Kind TEXT NOT NULL, Enabled INTEGER NOT NULL, TestConcurrency INTEGER NOT NULL, TimeoutSeconds INTEGER NULL, SortOrder INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL);");
        migrationBuilder.Sql("INSERT INTO providers_rollback_backup_011 (Id, Name, BaseUrl, ProtectedApiKey, Kind, Enabled, TestConcurrency, TimeoutSeconds, SortOrder, CreatedAtUtc, UpdatedAtUtc) SELECT Id, Name, BaseUrl, ProtectedApiKey, Kind, Enabled, TestConcurrency, TimeoutSeconds, SortOrder, CreatedAtUtc, UpdatedAtUtc FROM providers;");
        migrationBuilder.Sql("DROP TABLE providers;");
        migrationBuilder.Sql("ALTER TABLE providers_rollback_backup_011 RENAME TO providers;");
        migrationBuilder.Sql("CREATE INDEX IX_providers_SortOrder ON providers (SortOrder);");
        migrationBuilder.Sql("PRAGMA foreign_keys=ON;");
    }
}
