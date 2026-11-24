using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611230051_CodexOAuthQuotaAccountScope")]
public sealed class CodexOAuthQuotaAccountScope : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AccountScopeKey",
            table: "codex_oauth_quota_snapshots",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.DropIndex(
            name: "IX_codex_oauth_quota_snapshots_ProviderId_AccountId_FetchedAtUtc",
            table: "codex_oauth_quota_snapshots");

        migrationBuilder.CreateIndex(
            name: "IX_codex_oauth_quota_snapshots_ProviderId_AccountId_AccountScopeKey_FetchedAtUtc",
            table: "codex_oauth_quota_snapshots",
            columns: new[] { "ProviderId", "AccountId", "AccountScopeKey", "FetchedAtUtc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_codex_oauth_quota_snapshots_ProviderId_AccountId_AccountScopeKey_FetchedAtUtc",
            table: "codex_oauth_quota_snapshots");

        migrationBuilder.DropColumn(
            name: "AccountScopeKey",
            table: "codex_oauth_quota_snapshots");

        migrationBuilder.CreateIndex(
            name: "IX_codex_oauth_quota_snapshots_ProviderId_AccountId_FetchedAtUtc",
            table: "codex_oauth_quota_snapshots",
            columns: new[] { "ProviderId", "AccountId", "FetchedAtUtc" });
    }
}
