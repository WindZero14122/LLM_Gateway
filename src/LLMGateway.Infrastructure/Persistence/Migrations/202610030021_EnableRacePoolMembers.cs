using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202610030021_EnableRacePoolMembers")]
public partial class EnableRacePoolMembers : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Member enable switches were removed from the race-pool UI. Membership
        // now means participation, so previously disabled members become active.
        migrationBuilder.Sql("UPDATE race_pool_members SET IsEnabled = 1 WHERE IsEnabled = 0;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The previous per-member state cannot be reconstructed safely.
    }
}
