using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612130058_CodexConnectionModeRevision")]
public sealed class CodexConnectionModeRevision : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TRIGGER cfg_revision_codex_mode_insert AFTER INSERT ON app_settings
            WHEN NEW.Key = 'Codex.ConnectionMode'
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            CREATE TRIGGER cfg_revision_codex_mode_delete AFTER DELETE ON app_settings
            WHEN OLD.Key = 'Codex.ConnectionMode'
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            CREATE TRIGGER cfg_revision_codex_mode_update AFTER UPDATE OF Key, Value ON app_settings
            WHEN (OLD.Key = 'Codex.ConnectionMode' OR NEW.Key = 'Codex.ConnectionMode')
                 AND (OLD.Key IS NOT NEW.Key OR OLD.Value IS NOT NEW.Value)
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS cfg_revision_codex_mode_insert;
            DROP TRIGGER IF EXISTS cfg_revision_codex_mode_delete;
            DROP TRIGGER IF EXISTS cfg_revision_codex_mode_update;
            """);
    }
}
