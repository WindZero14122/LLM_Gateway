using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202610020020_RacePoolFallback")]
public partial class RacePoolFallback : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "FallbackMode", table: "race_pools", type: "TEXT", maxLength: 32,
            nullable: false, defaultValue: "Serial");
        migrationBuilder.AddColumn<bool>(
            name: "EnableInternalReuse", table: "race_pools", type: "INTEGER",
            nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<int>(
            name: "CompetitionFirstOutputTimeoutSeconds", table: "race_pools", type: "INTEGER",
            nullable: false, defaultValue: 30);
        migrationBuilder.AddColumn<int>(
            name: "FallbackFirstOutputTimeoutSeconds", table: "race_pools", type: "INTEGER",
            nullable: false, defaultValue: 30);
        migrationBuilder.AddColumn<string>(
            name: "Stage", table: "race_pool_members", type: "TEXT", maxLength: 32,
            nullable: false, defaultValue: "Competition");
        migrationBuilder.AddColumn<string>(
            name: "PoolStage", table: "upstream_attempts", type: "TEXT", maxLength: 32,
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "FailureReason", table: "upstream_attempts", type: "TEXT", maxLength: 64,
            nullable: true);

        migrationBuilder.Sql("""
            UPDATE race_pools
            SET EnableInternalReuse = 1
            WHERE EXISTS (
                SELECT 1
                FROM exposed_models AS exposed
                JOIN app_settings AS setting
                  ON setting.Value = exposed.PublicModelId COLLATE NOCASE
                 AND setting.Key IN ('Inspiration.ReviewModel', 'Mcp.VisionModel')
                WHERE exposed.RacePoolId = race_pools.Id
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "FailureReason", table: "upstream_attempts");
        migrationBuilder.DropColumn(name: "PoolStage", table: "upstream_attempts");
        migrationBuilder.DropColumn(name: "Stage", table: "race_pool_members");
        migrationBuilder.DropColumn(name: "FallbackFirstOutputTimeoutSeconds", table: "race_pools");
        migrationBuilder.DropColumn(name: "CompetitionFirstOutputTimeoutSeconds", table: "race_pools");
        migrationBuilder.DropColumn(name: "EnableInternalReuse", table: "race_pools");
        migrationBuilder.DropColumn(name: "FallbackMode", table: "race_pools");
    }
}
