using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>
/// 搜索请求历史：只保存入口、命中搜索源、状态、耗时和结果数，不保存查询词正文。
/// </summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609080013_SearchRequestHistory")]
public partial class SearchRequestHistory : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "search_requests",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                Channel = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                ElapsedMilliseconds = table.Column<long>(type: "INTEGER", nullable: false),
                ResultCount = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_search_requests", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_search_requests_StartedAtUtc",
            table: "search_requests",
            column: "StartedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_search_requests_ProviderId",
            table: "search_requests",
            column: "ProviderId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "search_requests");
    }
}
