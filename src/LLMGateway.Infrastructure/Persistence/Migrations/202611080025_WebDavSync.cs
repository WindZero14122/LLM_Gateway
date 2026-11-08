using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611080025_WebDavSync")]
public partial class WebDavSync : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "sync_database_state",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                DataRevision = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_sync_database_state", x => x.Id));

        migrationBuilder.Sql("INSERT OR IGNORE INTO sync_database_state (Id, DataRevision, UpdatedAtUtc) VALUES (1, 1, '2026-11-08T00:00:00Z');");

        migrationBuilder.CreateTable(
            name: "sync_changes",
            columns: table => new
            {
                Sequence = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                UnitKind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                UnitKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Operation = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Origin = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_sync_changes", x => x.Sequence));

        migrationBuilder.CreateIndex(
            name: "IX_sync_changes_UnitKey",
            table: "sync_changes",
            column: "UnitKey");

        migrationBuilder.CreateTable(
            name: "sync_units",
            columns: table => new
            {
                UnitKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                UnitKind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Revision = table.Column<long>(type: "INTEGER", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_sync_units", x => x.UnitKey));

        migrationBuilder.CreateTable(
            name: "sync_spaces",
            columns: table => new
            {
                SpaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                DeviceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                LastAppliedCommitId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                ScopeOptionsJson = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                IsInitialized = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_sync_spaces", x => x.SpaceId));

        migrationBuilder.CreateTable(
            name: "sync_baselines",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                SpaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UnitKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                BaselineHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_sync_baselines", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_sync_baselines_Space_Unit",
            table: "sync_baselines",
            columns: new[] { "SpaceId", "UnitKey" },
            unique: true);

        migrationBuilder.CreateTable(
            name: "sync_conflicts",
            columns: table => new
            {
                ConflictId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UnitKind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                UnitKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Reason = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                LocalSummary = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                RemoteSummary = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                BaseRevision = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                LocalRevision = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                RemoteRevision = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                Resolution = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_sync_conflicts", x => x.ConflictId));

        migrationBuilder.CreateTable(
            name: "sync_pending_publications",
            columns: table => new
            {
                CommitId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                SpaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ExpectedRemoteETag = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                Phase = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                SnapshotRevision = table.Column<long>(type: "INTEGER", nullable: false),
                PayloadRef = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_sync_pending_publications", x => x.CommitId));

        migrationBuilder.CreateTable(
            name: "inspiration_project_bindings",
            columns: table => new
            {
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                FolderPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                NormalizedFolderPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                BoundAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_inspiration_project_bindings", x => x.ProjectId));

        migrationBuilder.CreateIndex(
            name: "IX_inspiration_project_bindings_NormalizedFolderPath",
            table: "inspiration_project_bindings",
            column: "NormalizedFolderPath",
            unique: true);

        migrationBuilder.Sql(
            "INSERT INTO inspiration_project_bindings (ProjectId, FolderPath, NormalizedFolderPath, BoundAtUtc) " +
            "SELECT Id, FolderPath, NormalizedFolderPath, CreatedAtUtc FROM inspiration_projects WHERE LENGTH(FolderPath) > 0;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "inspiration_project_bindings");
        migrationBuilder.DropTable(name: "sync_pending_publications");
        migrationBuilder.DropTable(name: "sync_conflicts");
        migrationBuilder.DropTable(name: "sync_baselines");
        migrationBuilder.DropTable(name: "sync_spaces");
        migrationBuilder.DropTable(name: "sync_units");
        migrationBuilder.DropTable(name: "sync_changes");
        migrationBuilder.DropTable(name: "sync_database_state");
    }
}
