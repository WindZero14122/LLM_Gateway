using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202608100003_RacePools")]
public partial class RacePools : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "race_pools",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                AllowUnknownCapabilities = table.Column<bool>(type: "INTEGER", nullable: false),
                MaxParallelAttempts = table.Column<int>(type: "INTEGER", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_race_pools", x => x.Id));

        migrationBuilder.CreateTable(
            name: "race_pool_members",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                PoolId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderModelId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: false),
                IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                Weight = table.Column<int>(type: "INTEGER", nullable: false),
                UpstreamModelId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                TimeoutMilliseconds = table.Column<long>(type: "INTEGER", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_race_pool_members", x => x.Id);
                table.ForeignKey("FK_race_pool_members_race_pools_PoolId", x => x.PoolId, "race_pools", "Id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.AddColumn<string>(
            name: "RacePoolId",
            table: "exposed_models",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.CreateIndex(name: "IX_race_pool_members_PoolId", table: "race_pool_members", column: "PoolId");
        migrationBuilder.CreateIndex(name: "IX_race_pool_members_ProviderModelId", table: "race_pool_members", column: "ProviderModelId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "RacePoolId", table: "exposed_models");
        migrationBuilder.DropTable(name: "race_pool_members");
        migrationBuilder.DropTable(name: "race_pools");
    }
}
