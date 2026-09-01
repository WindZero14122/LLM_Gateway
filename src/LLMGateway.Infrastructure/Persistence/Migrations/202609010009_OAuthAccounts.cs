using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202609010009_OAuthAccounts")]
public sealed class OAuthAccounts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "oauth_accounts",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                DisplayName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Email = table.Column<string>(type: "TEXT", maxLength: 320, nullable: true),
                SubjectId = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                State = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastRefreshAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastSuccessAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastFailureAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastErrorCode = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                CooldownUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                MetadataJson = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_oauth_accounts", x => x.Id);
                table.ForeignKey(
                    name: "FK_oauth_accounts_providers_ProviderId",
                    column: x => x.ProviderId,
                    principalTable: "providers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "oauth_credentials",
            columns: table => new
            {
                AccountId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProtectedAccessToken = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: false),
                ProtectedRefreshToken = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: true),
                ProtectedIdToken = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: true),
                TokenType = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                Scope = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: true),
                Revision = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_oauth_credentials", x => x.AccountId);
                table.ForeignKey(
                    name: "FK_oauth_credentials_oauth_accounts_AccountId",
                    column: x => x.AccountId,
                    principalTable: "oauth_accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_oauth_accounts_ProviderId_Enabled",
            table: "oauth_accounts",
            columns: new[] { "ProviderId", "Enabled" });

        migrationBuilder.CreateIndex(
            name: "IX_oauth_accounts_ProviderId_SubjectId",
            table: "oauth_accounts",
            columns: new[] { "ProviderId", "SubjectId" },
            unique: true,
            filter: "SubjectId IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "oauth_credentials");
        migrationBuilder.DropTable(name: "oauth_accounts");
    }
}
