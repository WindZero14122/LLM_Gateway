using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611090028_ProjectContextVectorMemoryIntegrity")]
public partial class ProjectContextVectorMemoryIntegrity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "EmbeddingModelKey",
            table: "project_context_memories",
            type: "TEXT",
            maxLength: 512,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "EmbeddingDimensions",
            table: "project_context_memories",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<bool>(
            name: "IsArchived",
            table: "project_context_memories",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "IX_project_context_memories_ProjectId_EmbeddingModelKey_IsArchived",
            table: "project_context_memories",
            columns: new[] { "ProjectId", "EmbeddingModelKey", "IsArchived" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_project_context_memories_ProjectId_EmbeddingModelKey_IsArchived",
            table: "project_context_memories");

        migrationBuilder.DropColumn(name: "EmbeddingModelKey", table: "project_context_memories");
        migrationBuilder.DropColumn(name: "EmbeddingDimensions", table: "project_context_memories");
        migrationBuilder.DropColumn(name: "IsArchived", table: "project_context_memories");
    }
}
