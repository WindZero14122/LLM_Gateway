using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611290052_ProviderMultiApiKeys")]
public sealed class ProviderMultiApiKeys : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "PrimaryCredentialId",
            table: "providers",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "CredentialStrategy",
            table: "providers",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "CredentialRevision",
            table: "providers",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.CreateTable(
            name: "provider_credentials",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Alias = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProtectedApiKey = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                BaseUrlBinding = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                ProtocolBinding = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, defaultValue: "ChatCompletions"),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                LastTestedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastTestSucceeded = table.Column<bool>(type: "INTEGER", nullable: true),
                LastTestCode = table.Column<string>(type: "TEXT", maxLength: 96, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_provider_credentials", x => x.Id);
                table.ForeignKey(
                    name: "FK_provider_credentials_providers_ProviderId",
                    column: x => x.ProviderId,
                    principalTable: "providers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_provider_credentials_ProviderId_SortOrder",
            table: "provider_credentials",
            columns: new[] { "ProviderId", "SortOrder" });

        migrationBuilder.Sql("UPDATE providers SET PrimaryCredentialId = lower(hex(randomblob(16))) WHERE length(ProtectedApiKey) > 0;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "provider_credentials");
        migrationBuilder.DropColumn(name: "PrimaryCredentialId", table: "providers");
        migrationBuilder.DropColumn(name: "CredentialStrategy", table: "providers");
        migrationBuilder.DropColumn(name: "CredentialRevision", table: "providers");
    }
}
