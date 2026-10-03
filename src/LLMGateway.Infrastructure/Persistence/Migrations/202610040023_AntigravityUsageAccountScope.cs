using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202610040023_AntigravityUsageAccountScope")]
public partial class AntigravityUsageAccountScope : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "OAuthAccountScopeKey",
            table: "upstream_attempts",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_upstream_attempts_ProviderId_OAuthAccountScopeKey_LogicalRequestId",
            table: "upstream_attempts",
            columns: new[] { "ProviderId", "OAuthAccountScopeKey", "LogicalRequestId" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_upstream_attempts_ProviderId_OAuthAccountScopeKey_LogicalRequestId",
            table: "upstream_attempts");

        migrationBuilder.DropColumn(
            name: "OAuthAccountScopeKey",
            table: "upstream_attempts");
    }
}
