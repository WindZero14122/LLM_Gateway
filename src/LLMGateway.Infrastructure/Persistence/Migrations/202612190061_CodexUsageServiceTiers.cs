using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612190061_CodexUsageServiceTiers")]
public sealed class CodexUsageServiceTiers : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("RequestedServiceTier", "upstream_attempts", type: "TEXT", maxLength: 16, nullable: true);
        migrationBuilder.AddColumn<string>("ReportedServiceTier", "upstream_attempts", type: "TEXT", maxLength: 16, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("RequestedServiceTier", "upstream_attempts");
        migrationBuilder.DropColumn("ReportedServiceTier", "upstream_attempts");
    }
}
