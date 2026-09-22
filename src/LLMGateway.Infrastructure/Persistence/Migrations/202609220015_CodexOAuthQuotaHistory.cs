using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>Stores non-secret Codex OAuth quota observations for display-only inference.</summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609220015_CodexOAuthQuotaHistory")]
public partial class CodexOAuthQuotaHistory : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "codex_oauth_quota_snapshots",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                AccountId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                FetchedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LimitId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                PlanType = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                PrimaryUsedPercent = table.Column<decimal>(type: "TEXT", nullable: true),
                PrimaryWindowMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                PrimaryResetsAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                SecondaryUsedPercent = table.Column<decimal>(type: "TEXT", nullable: true),
                SecondaryWindowMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                SecondaryResetsAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                CreditsHasCredits = table.Column<bool>(type: "INTEGER", nullable: true),
                CreditsUnlimited = table.Column<bool>(type: "INTEGER", nullable: true),
                CreditsBalance = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_codex_oauth_quota_snapshots", x => x.Id);
                table.ForeignKey(
                    name: "FK_codex_oauth_quota_snapshots_providers_ProviderId",
                    column: x => x.ProviderId,
                    principalTable: "providers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_codex_oauth_quota_snapshots_oauth_accounts_AccountId",
                    column: x => x.AccountId,
                    principalTable: "oauth_accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_codex_oauth_quota_snapshots_ProviderId_AccountId_FetchedAtUtc",
            table: "codex_oauth_quota_snapshots",
            columns: new[] { "ProviderId", "AccountId", "FetchedAtUtc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable(name: "codex_oauth_quota_snapshots");
}
