using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>
/// 使用统计/请求日志性能优化：为 logical_requests 增加
/// (StartedAtUtc, PublicModelId) 复合索引，加速窗口 + 竞争池过滤查询。
/// </summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("20260831_008_UsageLedgerPerformance")]
public sealed class UsageLedgerPerformance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_logical_requests_StartedAtUtc_PublicModelId",
            table: "logical_requests",
            columns: new[] { "StartedAtUtc", "PublicModelId" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_logical_requests_StartedAtUtc_PublicModelId",
            table: "logical_requests");
    }
}
