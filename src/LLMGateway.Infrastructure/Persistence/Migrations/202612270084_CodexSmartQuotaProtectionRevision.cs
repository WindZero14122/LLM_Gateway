using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612270084_CodexSmartQuotaProtectionRevision")]
public sealed class CodexSmartQuotaProtectionRevision : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TRIGGER cfg_revision_codex_smart_quota_insert AFTER INSERT ON app_settings
            WHEN NEW.Key = 'Codex.QuotaProtection.SmartEnabled'
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            CREATE TRIGGER cfg_revision_codex_smart_quota_delete AFTER DELETE ON app_settings
            WHEN OLD.Key = 'Codex.QuotaProtection.SmartEnabled'
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            CREATE TRIGGER cfg_revision_codex_smart_quota_update AFTER UPDATE OF Key, Value ON app_settings
            WHEN (OLD.Key = 'Codex.QuotaProtection.SmartEnabled' OR NEW.Key = 'Codex.QuotaProtection.SmartEnabled')
                 AND (OLD.Key IS NOT NEW.Key OR OLD.Value IS NOT NEW.Value)
            BEGIN
                UPDATE gateway_configuration_revision SET SavedRevision = SavedRevision + 1 WHERE Id = 1;
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS cfg_revision_codex_smart_quota_insert;
            DROP TRIGGER IF EXISTS cfg_revision_codex_smart_quota_delete;
            DROP TRIGGER IF EXISTS cfg_revision_codex_smart_quota_update;
            """);
    }
}
