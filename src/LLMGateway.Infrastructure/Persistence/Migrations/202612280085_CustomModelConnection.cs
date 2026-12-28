using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612280085_CustomModelConnection")]
public sealed class CustomModelConnection : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE provider_models ADD COLUMN CustomConnectionJson TEXT;
            CREATE TRIGGER cfg_revision_custom_model_connection_update AFTER UPDATE OF CustomConnectionJson ON provider_models
            WHEN OLD.CustomConnectionJson IS NOT NEW.CustomConnectionJson
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS cfg_revision_custom_model_connection_update;
            ALTER TABLE provider_models DROP COLUMN CustomConnectionJson;
            """);
    }
}
