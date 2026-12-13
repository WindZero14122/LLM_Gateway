using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612130057_RoutingReasoningDefaults")]
public sealed class RoutingReasoningDefaults : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "DefaultReasoningEffort", table: "race_pools", type: "INTEGER", nullable: true);

        // Extend, rather than replace, the historical runtime configuration triggers.
        migrationBuilder.Sql("""
            CREATE TRIGGER cfg_revision_pool_effort AFTER UPDATE OF DefaultReasoningEffort ON race_pools
            WHEN OLD.DefaultReasoningEffort IS NOT NEW.DefaultReasoningEffort
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            CREATE TRIGGER cfg_revision_vision_effort_insert AFTER INSERT ON app_settings
            WHEN NEW.Key = 'Mcp.VisionDefaultReasoningEffort'
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            CREATE TRIGGER cfg_revision_vision_effort_delete AFTER DELETE ON app_settings
            WHEN OLD.Key = 'Mcp.VisionDefaultReasoningEffort'
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            CREATE TRIGGER cfg_revision_vision_effort_update AFTER UPDATE OF Key, Value ON app_settings
            WHEN (OLD.Key = 'Mcp.VisionDefaultReasoningEffort' OR NEW.Key = 'Mcp.VisionDefaultReasoningEffort')
                 AND (OLD.Key IS NOT NEW.Key OR OLD.Value IS NOT NEW.Value)
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS cfg_revision_pool_effort;
            DROP TRIGGER IF EXISTS cfg_revision_vision_effort_insert;
            DROP TRIGGER IF EXISTS cfg_revision_vision_effort_delete;
            DROP TRIGGER IF EXISTS cfg_revision_vision_effort_update;
            ALTER TABLE race_pools DROP COLUMN DefaultReasoningEffort;
            """);
    }
}
