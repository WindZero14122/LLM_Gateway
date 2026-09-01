using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>
/// Aligns the schema with the product design document "第一版" (Draft 0.1):
/// provider test concurrency/timeout, provider model public id + test results +
/// reasoning configuration; removes race member weight/upstream-id/timeout and
/// pool max-parallel fields that the document does not specify. SQLite cannot
/// DROP COLUMN, so the affected tables are rebuilt.
/// </summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202608100004_FirstVersionSpec")]
public partial class FirstVersionSpec : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "TestConcurrency",
            table: "providers",
            type: "INTEGER",
            nullable: false,
            defaultValue: 4);

        migrationBuilder.AddColumn<int>(
            name: "TimeoutSeconds",
            table: "providers",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PublicModelId",
            table: "provider_models",
            type: "TEXT",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TestResultsJson",
            table: "provider_models",
            type: "TEXT",
            maxLength: 16384,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ReasoningEffortsJson",
            table: "provider_models",
            type: "TEXT",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ReasoningHandlingJson",
            table: "provider_models",
            type: "TEXT",
            maxLength: 1024,
            nullable: true);

        // SQLite does not support DROP COLUMN. Keep the parent table in place
        // until its child has been rebuilt; dropping race_pools first violates
        // the race_pool_members foreign key whenever the pool is non-empty.
        migrationBuilder.Sql("""
            ALTER TABLE "race_pools" RENAME TO "race_pools_old";
            CREATE TABLE "race_pools" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_race_pools" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "AllowUnknownCapabilities" INTEGER NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL);
            INSERT INTO "race_pools" ("Id", "Name", "AllowUnknownCapabilities", "CreatedAtUtc", "UpdatedAtUtc")
                SELECT "Id", "Name", "AllowUnknownCapabilities", "CreatedAtUtc", "UpdatedAtUtc" FROM "race_pools_old";
            CREATE TABLE "race_pool_members_new" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_race_pool_members" PRIMARY KEY,
                "PoolId" TEXT NOT NULL,
                "ProviderModelId" TEXT NOT NULL,
                "Priority" INTEGER NOT NULL,
                "IsEnabled" INTEGER NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL,
                CONSTRAINT "FK_race_pool_members_race_pools_PoolId" FOREIGN KEY ("PoolId") REFERENCES "race_pools" ("Id") ON DELETE CASCADE);
            INSERT INTO "race_pool_members_new" ("Id", "PoolId", "ProviderModelId", "Priority", "IsEnabled", "CreatedAtUtc", "UpdatedAtUtc")
                SELECT "Id", "PoolId", "ProviderModelId", "Priority", "IsEnabled", "CreatedAtUtc", "UpdatedAtUtc" FROM "race_pool_members";
            DROP TABLE "race_pool_members";
            ALTER TABLE "race_pool_members_new" RENAME TO "race_pool_members";
            CREATE INDEX "IX_race_pool_members_PoolId" ON "race_pool_members" ("PoolId");
            CREATE INDEX "IX_race_pool_members_ProviderModelId" ON "race_pool_members" ("ProviderModelId");
            DROP TABLE "race_pools_old";
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Rebuild both tables while retaining a valid parent for every child.
        migrationBuilder.Sql("""
            ALTER TABLE "race_pools" RENAME TO "race_pools_old";
            CREATE TABLE "race_pools" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_race_pools" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "AllowUnknownCapabilities" INTEGER NOT NULL,
                "MaxParallelAttempts" INTEGER NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL);
            INSERT INTO "race_pools" ("Id", "Name", "AllowUnknownCapabilities", "CreatedAtUtc", "UpdatedAtUtc")
                SELECT "Id", "Name", "AllowUnknownCapabilities", "CreatedAtUtc", "UpdatedAtUtc" FROM "race_pools_old";
            CREATE TABLE "race_pool_members_new" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_race_pool_members" PRIMARY KEY,
                "PoolId" TEXT NOT NULL,
                "ProviderModelId" TEXT NOT NULL,
                "Priority" INTEGER NOT NULL,
                "IsEnabled" INTEGER NOT NULL,
                "Weight" INTEGER NOT NULL DEFAULT 1,
                "UpstreamModelId" TEXT NULL,
                "TimeoutMilliseconds" INTEGER NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL,
                CONSTRAINT "FK_race_pool_members_race_pools_PoolId" FOREIGN KEY ("PoolId") REFERENCES "race_pools" ("Id") ON DELETE CASCADE);
            INSERT INTO "race_pool_members_new" ("Id", "PoolId", "ProviderModelId", "Priority", "IsEnabled", "CreatedAtUtc", "UpdatedAtUtc")
                SELECT "Id", "PoolId", "ProviderModelId", "Priority", "IsEnabled", "CreatedAtUtc", "UpdatedAtUtc" FROM "race_pool_members";
            DROP TABLE "race_pool_members";
            ALTER TABLE "race_pool_members_new" RENAME TO "race_pool_members";
            CREATE INDEX "IX_race_pool_members_PoolId" ON "race_pool_members" ("PoolId");
            CREATE INDEX "IX_race_pool_members_ProviderModelId" ON "race_pool_members" ("ProviderModelId");
            DROP TABLE "race_pools_old";
            """);

        // SQLite has no portable DROP COLUMN support on all supported
        // versions. Rebuild the two affected tables while keeping the
        // provider-model foreign key pointed at the replacement provider table.
        migrationBuilder.Sql("""
            ALTER TABLE "providers" RENAME TO "providers_old";
            ALTER TABLE "provider_models" RENAME TO "provider_models_old";
            CREATE TABLE "providers" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_providers" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "BaseUrl" TEXT NOT NULL,
                "ProtectedApiKey" TEXT NOT NULL,
                "Enabled" INTEGER NOT NULL,
                "SortOrder" INTEGER NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL);
            INSERT INTO "providers" ("Id", "Name", "BaseUrl", "ProtectedApiKey", "Enabled", "SortOrder", "CreatedAtUtc", "UpdatedAtUtc")
                SELECT "Id", "Name", "BaseUrl", "ProtectedApiKey", "Enabled", "SortOrder", "CreatedAtUtc", "UpdatedAtUtc" FROM "providers_old";
            CREATE TABLE "provider_models" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_provider_models" PRIMARY KEY,
                "ProviderId" TEXT NOT NULL,
                "UpstreamModelId" TEXT NOT NULL,
                "DisplayName" TEXT NOT NULL,
                "CapabilitiesJson" TEXT NOT NULL,
                "PricingJson" TEXT NULL,
                "Enabled" INTEGER NOT NULL,
                "SortOrder" INTEGER NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL,
                CONSTRAINT "FK_provider_models_providers_ProviderId" FOREIGN KEY ("ProviderId") REFERENCES "providers" ("Id") ON DELETE CASCADE);
            INSERT INTO "provider_models" ("Id", "ProviderId", "UpstreamModelId", "DisplayName", "CapabilitiesJson", "PricingJson", "Enabled", "SortOrder", "CreatedAtUtc", "UpdatedAtUtc")
                SELECT "Id", "ProviderId", "UpstreamModelId", "DisplayName", "CapabilitiesJson", "PricingJson", "Enabled", "SortOrder", "CreatedAtUtc", "UpdatedAtUtc" FROM "provider_models_old";
            DROP TABLE "provider_models_old";
            DROP TABLE "providers_old";
            CREATE INDEX "IX_providers_SortOrder" ON "providers" ("SortOrder");
            CREATE INDEX "IX_provider_models_ProviderId_SortOrder" ON "provider_models" ("ProviderId", "SortOrder");
            """);
    }
}
