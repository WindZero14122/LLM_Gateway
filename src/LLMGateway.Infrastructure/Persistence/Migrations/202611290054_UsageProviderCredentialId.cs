using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611290054_UsageProviderCredentialId")]
public sealed class UsageProviderCredentialId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.AddColumn<string>(
            name: "ProviderCredentialId",
            table: "upstream_attempts",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropColumn(name: "ProviderCredentialId", table: "upstream_attempts");
}
