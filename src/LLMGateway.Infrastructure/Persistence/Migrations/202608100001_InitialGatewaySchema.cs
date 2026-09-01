using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202608100001_InitialGatewaySchema")]
public sealed class InitialGatewaySchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "exposed_models",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                PublicModelId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                DisplayName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                DirectProviderModelId = table.Column<string>(type: "TEXT", nullable: true),
                RaceConfigJson = table.Column<string>(type: "TEXT", nullable: true),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_exposed_models", x => x.Id));

        migrationBuilder.CreateTable(
            name: "local_api_keys",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                KeyHash = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastUsedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_local_api_keys", x => x.Id));

        migrationBuilder.CreateTable(
            name: "providers",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                BaseUrl = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                ProtectedApiKey = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_providers", x => x.Id));

        migrationBuilder.CreateTable(
            name: "provider_models",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UpstreamModelId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                DisplayName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                CapabilitiesJson = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_provider_models", x => x.Id);
                table.ForeignKey("FK_provider_models_providers_ProviderId", x => x.ProviderId, "providers", "Id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(name: "IX_exposed_models_PublicModelId", table: "exposed_models", column: "PublicModelId", unique: true);
        migrationBuilder.CreateIndex(name: "IX_exposed_models_SortOrder", table: "exposed_models", column: "SortOrder");
        migrationBuilder.CreateIndex(name: "IX_local_api_keys_KeyHash", table: "local_api_keys", column: "KeyHash", unique: true);
        migrationBuilder.CreateIndex(name: "IX_provider_models_ProviderId_SortOrder", table: "provider_models", columns: new[] { "ProviderId", "SortOrder" });
        migrationBuilder.CreateIndex(name: "IX_providers_SortOrder", table: "providers", column: "SortOrder");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "exposed_models");
        migrationBuilder.DropTable(name: "local_api_keys");
        migrationBuilder.DropTable(name: "provider_models");
        migrationBuilder.DropTable(name: "providers");
    }
}
