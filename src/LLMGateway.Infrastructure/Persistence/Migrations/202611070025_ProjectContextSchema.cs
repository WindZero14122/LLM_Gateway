using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202611070025_ProjectContextSchema")]
public partial class ProjectContextSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "project_context_projects",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Revision = table.Column<int>(type: "INTEGER", nullable: false),
                DefaultWorkstreamId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                IsArchived = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_projects", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_workspaces",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                MachineId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                RootPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                NormalizedRootPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_workspaces", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_workstreams",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                Objective = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                Phase = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                AcceptanceCriteriaJson = table.Column<string>(type: "TEXT", nullable: false),
                TargetBranch = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                ConfirmedPlan = table.Column<string>(type: "TEXT", nullable: true),
                WorkspaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                Revision = table.Column<int>(type: "INTEGER", nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_workstreams", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_sessions",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                WorkspaceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                WorkstreamId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                CredentialId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ClientSessionKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                HarnessName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                SchemaVersion = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastActiveAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_sessions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_documents",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                SourceKind = table.Column<int>(type: "INTEGER", nullable: false),
                RelativePath = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                TextRevisionId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                ReadMode = table.Column<int>(type: "INTEGER", nullable: false),
                ApplicablePhasesJson = table.Column<string>(type: "TEXT", nullable: false),
                ApplicableModuleTagsJson = table.Column<string>(type: "TEXT", nullable: false),
                ApplicablePathPrefixesJson = table.Column<string>(type: "TEXT", nullable: false),
                Revision = table.Column<int>(type: "INTEGER", nullable: false),
                IsArchived = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_documents", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_text_revisions",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Content = table.Column<string>(type: "TEXT", nullable: false),
                ContentSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_text_revisions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_checkpoints",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                WorkstreamId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                SessionId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                SupersedesId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_checkpoints", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_proposals",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                WorkstreamId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                SessionId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                TargetKind = table.Column<int>(type: "INTEGER", nullable: false),
                TargetId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                ExpectedRevision = table.Column<int>(type: "INTEGER", nullable: false),
                ProposedPayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                Justification = table.Column<string>(type: "TEXT", nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ProcessedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_proposals", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_credentials",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                KeyHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                ScopesJson = table.Column<string>(type: "TEXT", nullable: false),
                IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_credentials", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "project_context_events",
            columns: table => new
            {
                Cursor = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                ProjectId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                WorkstreamId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                EventType = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                EntityId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                EntityRevision = table.Column<int>(type: "INTEGER", nullable: true),
                PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_project_context_events", x => x.Cursor);
            });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_projects_IsArchived",
            table: "project_context_projects",
            column: "IsArchived");

        migrationBuilder.CreateIndex(
            name: "IX_project_context_workspaces_MachineId_NormalizedRootPath",
            table: "project_context_workspaces",
            columns: new[] { "MachineId", "NormalizedRootPath" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_project_context_workspaces_ProjectId",
            table: "project_context_workspaces",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_project_context_workstreams_ProjectId_Status",
            table: "project_context_workstreams",
            columns: new[] { "ProjectId", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_sessions_CredentialId_ClientSessionKey",
            table: "project_context_sessions",
            columns: new[] { "CredentialId", "ClientSessionKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_project_context_documents_ProjectId_IsArchived",
            table: "project_context_documents",
            columns: new[] { "ProjectId", "IsArchived" });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_text_revisions_ProjectId_ContentSha256",
            table: "project_context_text_revisions",
            columns: new[] { "ProjectId", "ContentSha256" });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_checkpoints_SessionId_IdempotencyKey",
            table: "project_context_checkpoints",
            columns: new[] { "SessionId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_project_context_checkpoints_ProjectId_WorkstreamId_CreatedAtUtc",
            table: "project_context_checkpoints",
            columns: new[] { "ProjectId", "WorkstreamId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_proposals_SessionId_IdempotencyKey",
            table: "project_context_proposals",
            columns: new[] { "SessionId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_project_context_proposals_ProjectId_Status",
            table: "project_context_proposals",
            columns: new[] { "ProjectId", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_project_context_credentials_KeyHash",
            table: "project_context_credentials",
            column: "KeyHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_project_context_credentials_ProjectId",
            table: "project_context_credentials",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_project_context_events_ProjectId_Cursor",
            table: "project_context_events",
            columns: new[] { "ProjectId", "Cursor" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "project_context_events");
        migrationBuilder.DropTable(name: "project_context_credentials");
        migrationBuilder.DropTable(name: "project_context_proposals");
        migrationBuilder.DropTable(name: "project_context_checkpoints");
        migrationBuilder.DropTable(name: "project_context_text_revisions");
        migrationBuilder.DropTable(name: "project_context_documents");
        migrationBuilder.DropTable(name: "project_context_sessions");
        migrationBuilder.DropTable(name: "project_context_workstreams");
        migrationBuilder.DropTable(name: "project_context_workspaces");
        migrationBuilder.DropTable(name: "project_context_projects");
    }
}
