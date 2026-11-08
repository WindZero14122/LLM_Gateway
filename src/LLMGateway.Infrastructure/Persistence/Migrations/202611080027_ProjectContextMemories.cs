using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611080027_ProjectContextMemories")]
public partial class ProjectContextMemories : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "project_context_memories",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                WorkspaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                WorkstreamId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                Content = table.Column<string>(type: "TEXT", maxLength: 65536, nullable: false),
                EmbeddingJson = table.Column<string>(type: "TEXT", maxLength: 65536, nullable: false),
                TagsJson = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_memories", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_memories_ProjectId_CreatedAtUtc",
            table: "project_context_memories",
            columns: new[] { "ProjectId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_memories_ProjectId_WorkspaceId",
            table: "project_context_memories",
            columns: new[] { "ProjectId", "WorkspaceId" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "project_context_memories");
    }
}
