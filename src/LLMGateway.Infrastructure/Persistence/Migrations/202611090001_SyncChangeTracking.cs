using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611090001_SyncChangeTracking")]
public sealed class SyncChangeTracking : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(SyncChangeTrackingSql.BuildCreateTriggersSql());

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(SyncChangeTrackingSql.BuildDropTriggersSql());
}
