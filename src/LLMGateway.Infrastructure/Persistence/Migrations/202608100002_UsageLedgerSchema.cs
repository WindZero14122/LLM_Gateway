using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202608100002_UsageLedgerSchema")]
public partial class UsageLedgerSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "PricingJson",
            table: "provider_models",
            type: "TEXT",
            maxLength: 8192,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "logical_requests",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                PublicModelId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                IsStreaming = table.Column<bool>(type: "INTEGER", nullable: false),
                FinalStatus = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                FinalStatusCode = table.Column<int>(type: "INTEGER", nullable: false),
                DurationMilliseconds = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_logical_requests", x => x.Id));

        migrationBuilder.CreateTable(
            name: "upstream_attempts",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                LogicalRequestId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderModelId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UpstreamModelId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                AttemptNumber = table.Column<int>(type: "INTEGER", nullable: false),
                StatusCode = table.Column<int>(type: "INTEGER", nullable: false),
                IsWinner = table.Column<bool>(type: "INTEGER", nullable: false),
                WasCancelled = table.Column<bool>(type: "INTEGER", nullable: false),
                InputTokens = table.Column<long>(type: "INTEGER", nullable: true),
                CachedReadTokens = table.Column<long>(type: "INTEGER", nullable: true),
                CacheWriteTokens = table.Column<long>(type: "INTEGER", nullable: true),
                OutputTokens = table.Column<long>(type: "INTEGER", nullable: true),
                ReasoningTokens = table.Column<long>(type: "INTEGER", nullable: true),
                TotalTokens = table.Column<long>(type: "INTEGER", nullable: true),
                TimeToFirstMeaningfulOutputMilliseconds = table.Column<long>(type: "INTEGER", nullable: true),
                DurationMilliseconds = table.Column<long>(type: "INTEGER", nullable: false),
                InputPricePerMillionTokens = table.Column<decimal>(type: "TEXT", nullable: true),
                CachedReadPricePerMillionTokens = table.Column<decimal>(type: "TEXT", nullable: true),
                CacheWritePricePerMillionTokens = table.Column<decimal>(type: "TEXT", nullable: true),
                OutputPricePerMillionTokens = table.Column<decimal>(type: "TEXT", nullable: true),
                Currency = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                CalculatedCost = table.Column<decimal>(type: "TEXT", nullable: true),
                CostSource = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_upstream_attempts", x => x.Id);
                table.ForeignKey("FK_upstream_attempts_logical_requests_LogicalRequestId", x => x.LogicalRequestId, "logical_requests", "Id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(name: "IX_logical_requests_StartedAtUtc", table: "logical_requests", column: "StartedAtUtc");
        migrationBuilder.CreateIndex(name: "IX_logical_requests_PublicModelId", table: "logical_requests", column: "PublicModelId");
        migrationBuilder.CreateIndex(name: "IX_upstream_attempts_LogicalRequestId", table: "upstream_attempts", column: "LogicalRequestId");
        migrationBuilder.CreateIndex(name: "IX_upstream_attempts_ProviderId", table: "upstream_attempts", column: "ProviderId");
        migrationBuilder.CreateIndex(name: "IX_upstream_attempts_ProviderModelId", table: "upstream_attempts", column: "ProviderModelId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "upstream_attempts");
        migrationBuilder.DropTable(name: "logical_requests");
        migrationBuilder.DropColumn(name: "PricingJson", table: "provider_models");
    }
}
