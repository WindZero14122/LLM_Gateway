using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202701020086_ProviderModelDefaultParameters")]
public sealed class ProviderModelDefaultParameters : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE provider_models ADD COLUMN DefaultParametersJson TEXT;
            CREATE TRIGGER cfg_revision_model_default_parameters_update AFTER UPDATE OF DefaultParametersJson ON provider_models
            WHEN OLD.DefaultParametersJson IS NOT NEW.DefaultParametersJson
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS cfg_revision_model_default_parameters_update;
            ALTER TABLE provider_models DROP COLUMN DefaultParametersJson;
            """);
    }
}
