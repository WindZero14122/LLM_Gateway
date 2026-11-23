using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611210049_ProjectCatalogLinks")]
public sealed class ProjectCatalogLinks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "inspiration_project_context_links",
            columns: table => new
            {
                InspirationProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ContextProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ContextWorkspaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                IsSourceDeleted = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey(
                "PK_inspiration_project_context_links", row => row.InspirationProjectId));

        migrationBuilder.CreateIndex(
            name: "IX_inspiration_project_context_links_ContextProjectId",
            table: "inspiration_project_context_links",
            column: "ContextProjectId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_inspiration_project_context_links_ContextWorkspaceId",
            table: "inspiration_project_context_links",
            column: "ContextWorkspaceId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "inspiration_project_context_links");
    }
}
