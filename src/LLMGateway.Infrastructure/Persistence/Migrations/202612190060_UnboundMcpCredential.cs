using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612190060_UnboundMcpCredential")]
public sealed class UnboundMcpCredential : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("project_context_unbound_credentials", table => new
        {
            Id = table.Column<string>("TEXT", nullable: false),
            Name = table.Column<string>("TEXT", nullable: false),
            KeyHash = table.Column<string>("TEXT", nullable: false),
            ProtectedRawKey = table.Column<string>("TEXT", nullable: false),
            ScopesJson = table.Column<string>("TEXT", nullable: false),
            CreatedAtUtc = table.Column<DateTime>("TEXT", nullable: false),
            ExpiresAtUtc = table.Column<DateTime>("TEXT", nullable: true)
        }, constraints: table => table.PrimaryKey("PK_project_context_unbound_credentials", x => x.Id));
        migrationBuilder.CreateIndex("IX_project_context_unbound_credentials_KeyHash", "project_context_unbound_credentials", "KeyHash", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("project_context_unbound_credentials");
}
