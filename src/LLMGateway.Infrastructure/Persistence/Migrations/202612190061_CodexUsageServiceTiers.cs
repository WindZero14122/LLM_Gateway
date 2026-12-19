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
        // Hand-authored migrations have no target model for EF's SQLite table rebuild.
        // The bundled SQLite supports native DROP COLUMN (also used by migration 059).
        migrationBuilder.Sql("ALTER TABLE upstream_attempts DROP COLUMN RequestedServiceTier;");
        migrationBuilder.Sql("ALTER TABLE upstream_attempts DROP COLUMN ReportedServiceTier;");
    }
}
