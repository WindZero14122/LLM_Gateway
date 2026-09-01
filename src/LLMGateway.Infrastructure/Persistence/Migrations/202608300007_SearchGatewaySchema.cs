using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202608300007_SearchGatewaySchema")]
public sealed class SearchGatewaySchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "search_providers",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                EndpointUrl = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                ProtectedApiKey = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: false),
                Weight = table.Column<int>(type: "INTEGER", nullable: false),
                CostPerSearch = table.Column<decimal>(type: "TEXT", nullable: true),
                DailyLimit = table.Column<int>(type: "INTEGER", nullable: true),
                MonthlyLimit = table.Column<int>(type: "INTEGER", nullable: true),
                TotalLimit = table.Column<long>(type: "INTEGER", nullable: true),
                RequestsPerMinute = table.Column<int>(type: "INTEGER", nullable: true),
                CustomJsonConfig = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: true),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_search_providers", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "search_quotas",
            columns: table => new
            {
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UsedToday = table.Column<int>(type: "INTEGER", nullable: false),
                UsedThisMonth = table.Column<int>(type: "INTEGER", nullable: false),
                TotalUsed = table.Column<long>(type: "INTEGER", nullable: false),
                LastResetDate = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                ConsecutiveFailures = table.Column<int>(type: "INTEGER", nullable: false),
                CircuitBreakerUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_search_quotas", x => x.ProviderId);
                table.ForeignKey(
                    name: "FK_search_quotas_search_providers_ProviderId",
                    column: x => x.ProviderId,
                    principalTable: "search_providers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_search_providers_Priority",
            table: "search_providers",
            column: "Priority");

        migrationBuilder.CreateIndex(
            name: "IX_search_providers_SortOrder",
            table: "search_providers",
            column: "SortOrder");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "search_quotas");
        migrationBuilder.DropTable(name: "search_providers");
    }
}
