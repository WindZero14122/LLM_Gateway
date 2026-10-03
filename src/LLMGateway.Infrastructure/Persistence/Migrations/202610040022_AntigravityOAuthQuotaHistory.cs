using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>Stores sanitized Antigravity OAuth quota observations scoped to the account identity.</summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202610040022_AntigravityOAuthQuotaHistory")]
public partial class AntigravityOAuthQuotaHistory : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "antigravity_oauth_quota_snapshots",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                AccountId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                AccountScopeKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                FetchedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                SnapshotJson = table.Column<string>(type: "TEXT", maxLength: 262144, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_antigravity_oauth_quota_snapshots", row => row.Id);
                table.ForeignKey(
                    name: "FK_antigravity_oauth_quota_snapshots_providers_ProviderId",
                    column: row => row.ProviderId,
                    principalTable: "providers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_antigravity_oauth_quota_snapshots_oauth_accounts_AccountId",
                    column: row => row.AccountId,
                    principalTable: "oauth_accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_antigravity_oauth_quota_snapshots_ProviderId_AccountId_AccountScopeKey_FetchedAtUtc",
            table: "antigravity_oauth_quota_snapshots",
            columns: new[] { "ProviderId", "AccountId", "AccountScopeKey", "FetchedAtUtc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable(name: "antigravity_oauth_quota_snapshots");
}
