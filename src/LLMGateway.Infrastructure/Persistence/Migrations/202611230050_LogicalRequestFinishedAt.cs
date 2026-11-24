using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611230050_LogicalRequestFinishedAt")]
public sealed class LogicalRequestFinishedAt : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "FinishedAtUtc",
            table: "logical_requests",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_logical_requests_FinishedAtUtc",
            table: "logical_requests",
            column: "FinishedAtUtc");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_logical_requests_FinishedAtUtc",
            table: "logical_requests");

        migrationBuilder.DropColumn(
            name: "FinishedAtUtc",
            table: "logical_requests");
    }
}
