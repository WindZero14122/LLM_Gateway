using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>Creates the local inspiration library, independent AI review record, and image metadata.</summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609230017_Inspirations")]
public partial class Inspirations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "inspiration_items",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                WorkspaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                Body = table.Column<string>(type: "TEXT", nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: true),
                IsReviewing = table.Column<bool>(type: "INTEGER", nullable: false),
                Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ArchivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_inspiration_items", row => row.Id));

        migrationBuilder.CreateTable(
            name: "inspiration_reviews",
            columns: table => new
            {
                ItemId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Text = table.Column<string>(type: "TEXT", nullable: false),
                SuggestedPriority = table.Column<int>(type: "INTEGER", nullable: true),
                ModelId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                ReviewedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastError = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inspiration_reviews", row => row.ItemId);
                table.ForeignKey(
                    name: "FK_inspiration_reviews_inspiration_items_ItemId",
                    column: row => row.ItemId,
                    principalTable: "inspiration_items",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inspiration_attachments",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ItemId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                RelativePath = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                FileName = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                MediaType = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Length = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inspiration_attachments", row => row.Id);
                table.ForeignKey(
                    name: "FK_inspiration_attachments_inspiration_items_ItemId",
                    column: row => row.ItemId,
                    principalTable: "inspiration_items",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_inspiration_items_WorkspaceId_ArchivedAtUtc_UpdatedAtUtc",
            table: "inspiration_items",
            columns: new[] { "WorkspaceId", "ArchivedAtUtc", "UpdatedAtUtc" });
        migrationBuilder.CreateIndex(
            name: "IX_inspiration_attachments_ItemId",
            table: "inspiration_attachments",
            column: "ItemId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "inspiration_attachments");
        migrationBuilder.DropTable(name: "inspiration_reviews");
        migrationBuilder.DropTable(name: "inspiration_items");
    }
}
