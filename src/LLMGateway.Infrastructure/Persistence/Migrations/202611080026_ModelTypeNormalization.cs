using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611080026_ModelTypeNormalization")]
public partial class ModelTypeNormalization : Migration{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ModelTypesJson",
            table: "provider_models",
            type: "TEXT",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PrimaryModelType",
            table: "provider_models",
            type: "TEXT",
            maxLength: 64,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "PrimaryModelType",
            table: "provider_models");

        migrationBuilder.DropColumn(
            name: "ModelTypesJson",
            table: "provider_models");
    }
}
