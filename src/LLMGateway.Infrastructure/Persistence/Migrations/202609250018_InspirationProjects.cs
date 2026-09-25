using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>Stores registered project folders for workspace-scoped inspirations.</summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609250018_InspirationProjects")]
public partial class InspirationProjects : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "inspiration_projects",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                FolderPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                NormalizedFolderPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_inspiration_projects", row => row.Id));

        migrationBuilder.CreateIndex(
            name: "IX_inspiration_projects_NormalizedFolderPath",
            table: "inspiration_projects",
            column: "NormalizedFolderPath",
            unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_inspiration_projects_SortOrder",
            table: "inspiration_projects",
            column: "SortOrder");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable(name: "inspiration_projects");
}
