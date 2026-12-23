using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612220083_ProviderKeyLayoutLocal")]
public sealed class ProviderKeyLayoutLocal : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE dav_key_layout_scope (
            scope TEXT PRIMARY KEY NOT NULL,
            enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
            generation TEXT NOT NULL,
            head TEXT
        );
        CREATE TABLE dav_key_layout_template (
            scope TEXT NOT NULL REFERENCES dav_key_layout_scope(scope) ON DELETE CASCADE,
            slot TEXT NOT NULL,
            provider TEXT NOT NULL,
            suggested_order INTEGER CHECK(suggested_order BETWEEN 0 AND 65535),
            PRIMARY KEY (scope,slot)
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE dav_key_layout_template;
        DROP TABLE dav_key_layout_scope;
        """);
}
