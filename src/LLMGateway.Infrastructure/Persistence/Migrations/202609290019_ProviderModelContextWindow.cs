using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>Persists each provider model's declared context-window size.</summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609290019_ProviderModelContextWindow")]
public partial class ProviderModelContextWindow : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ContextWindowTokens",
            table: "provider_models",
            type: "INTEGER",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ContextWindowTokens",
            table: "provider_models");
    }
}
