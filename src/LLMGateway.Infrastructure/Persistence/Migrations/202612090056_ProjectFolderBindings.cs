using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612090056_ProjectFolderBindings")]
public sealed class ProjectFolderBindings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "CatalogRevision", table: "inspiration_projects", type: "INTEGER",
            nullable: false, defaultValue: 1L);
        migrationBuilder.AddColumn<bool>(
            name: "IsCatalogManaged", table: "project_context_workspaces", type: "INTEGER",
            nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<string>(
            name: "CatalogDefaultWorkstreamId", table: "inspiration_project_context_links",
            type: "TEXT", maxLength: 128, nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "CatalogDetachedWorkstreamRevision", table: "inspiration_project_context_links",
            type: "INTEGER", nullable: true);

        // Legacy rows did not record catalog ownership explicitly. Infer the built-in
        // focus only if it matches the exact template and lacks a manual creation event.
        // Infer workspace ownership from the matching create/rebind timestamp.
        migrationBuilder.Sql("""
            UPDATE inspiration_project_context_links
            SET CatalogDefaultWorkstreamId = (
                SELECT ws.Id FROM project_context_workstreams AS ws
                INNER JOIN project_context_projects AS p ON p.Id = ws.ProjectId AND p.DefaultWorkstreamId = ws.Id
                WHERE ws.ProjectId = inspiration_project_context_links.ContextProjectId
                  AND ws.WorkspaceId = inspiration_project_context_links.ContextWorkspaceId
                  AND ws.Title = 'Main Development' AND ws.Phase = 'Development'
                  AND ws.Objective LIKE 'Active focus for %'
                  AND ws.ScopeJson = '["general"]'
                  AND ws.AcceptanceCriteriaJson = '["Focused verification complete","Changes documented"]'
                  AND NOT EXISTS (
                      SELECT 1 FROM project_context_events AS e
                      WHERE e.ProjectId = ws.ProjectId AND e.EntityId = ws.Id AND e.EventType = 'WorkstreamCreated'
                  )
            )
            WHERE IsSourceDeleted = 0;
            UPDATE project_context_workspaces
            SET IsCatalogManaged = 1
            WHERE EXISTS (
                SELECT 1 FROM inspiration_project_context_links AS l
                WHERE l.ContextWorkspaceId = project_context_workspaces.Id
                  AND l.ContextProjectId = project_context_workspaces.ProjectId
                  AND (project_context_workspaces.CreatedAtUtc = l.CreatedAtUtc OR EXISTS (
                      SELECT 1 FROM inspiration_project_bindings AS b
                      WHERE b.ProjectId = l.InspirationProjectId
                        AND b.NormalizedFolderPath = project_context_workspaces.NormalizedRootPath
                        AND b.BoundAtUtc = project_context_workspaces.CreatedAtUtc
                  ))
            );
            CREATE TABLE inspiration_project_bindings_ordered (
                Id TEXT NOT NULL PRIMARY KEY,
                ProjectId TEXT NOT NULL REFERENCES inspiration_projects (Id) ON DELETE CASCADE,
                FolderPath TEXT NOT NULL,
                NormalizedFolderPath TEXT NOT NULL,
                SortOrder INTEGER NOT NULL,
                BoundAtUtc TEXT NOT NULL,
                ContextWorkspaceId TEXT NULL
            );
            INSERT INTO inspiration_project_bindings_ordered
                (Id, ProjectId, FolderPath, NormalizedFolderPath, SortOrder, BoundAtUtc, ContextWorkspaceId)
            SELECT lower(hex(randomblob(16))), p.Id,
                CASE WHEN b.ProjectId IS NULL THEN p.FolderPath ELSE b.FolderPath END,
                CASE WHEN b.ProjectId IS NULL THEN p.NormalizedFolderPath ELSE b.NormalizedFolderPath END,
                0, COALESCE(b.BoundAtUtc, p.CreatedAtUtc), w.Id
            FROM inspiration_projects AS p
            LEFT JOIN inspiration_project_bindings AS b ON b.ProjectId = p.Id
                AND trim(b.FolderPath) <> '' AND trim(b.NormalizedFolderPath) <> ''
                AND lower(b.NormalizedFolderPath) NOT LIKE 'unbound://%'
            LEFT JOIN inspiration_project_context_links AS l ON l.InspirationProjectId = p.Id
                AND l.IsSourceDeleted = 0
            LEFT JOIN project_context_workspaces AS w ON w.Id = l.ContextWorkspaceId
                AND w.ProjectId = l.ContextProjectId AND w.IsCatalogManaged = 1
                AND w.NormalizedRootPath = CASE WHEN b.ProjectId IS NULL THEN p.NormalizedFolderPath ELSE b.NormalizedFolderPath END
            WHERE b.ProjectId IS NOT NULL OR (trim(p.FolderPath) <> '' AND trim(p.NormalizedFolderPath) <> ''
                AND lower(p.NormalizedFolderPath) NOT LIKE 'unbound://%');
            UPDATE inspiration_projects
            SET FolderPath = COALESCE((SELECT b.FolderPath FROM inspiration_project_bindings_ordered AS b WHERE b.ProjectId = inspiration_projects.Id), ''),
                NormalizedFolderPath = COALESCE((SELECT b.NormalizedFolderPath FROM inspiration_project_bindings_ordered AS b WHERE b.ProjectId = inspiration_projects.Id), 'unbound://' || Id);
            DROP TABLE inspiration_project_bindings;
            ALTER TABLE inspiration_project_bindings_ordered RENAME TO inspiration_project_bindings;
            CREATE UNIQUE INDEX IX_inspiration_project_bindings_NormalizedFolderPath
                ON inspiration_project_bindings (NormalizedFolderPath);
            CREATE INDEX IX_inspiration_project_bindings_ProjectId_SortOrder
                ON inspiration_project_bindings (ProjectId, SortOrder);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The old schema can express only the primary binding. Keep secondary
        // workspace history, but do not leave dropped catalog bindings active.
        migrationBuilder.Sql("""
            UPDATE project_context_workspaces
            SET IsActive = 0
            WHERE IsCatalogManaged = 1 AND IsActive = 1 AND EXISTS (
                SELECT 1 FROM inspiration_project_context_links AS l
                WHERE l.ContextProjectId = project_context_workspaces.ProjectId
                  AND NOT EXISTS (
                    SELECT 1 FROM inspiration_project_bindings AS b
                    WHERE b.ProjectId = l.InspirationProjectId AND b.SortOrder = 0
                      AND b.NormalizedFolderPath = project_context_workspaces.NormalizedRootPath
                  )
            );
            CREATE TABLE inspiration_project_bindings_legacy (
                ProjectId TEXT NOT NULL PRIMARY KEY,
                FolderPath TEXT NOT NULL,
                NormalizedFolderPath TEXT NOT NULL,
                BoundAtUtc TEXT NOT NULL
            );
            INSERT INTO inspiration_project_bindings_legacy (ProjectId, FolderPath, NormalizedFolderPath, BoundAtUtc)
            SELECT ProjectId, FolderPath, NormalizedFolderPath, BoundAtUtc
            FROM inspiration_project_bindings WHERE SortOrder = 0;
            DROP TABLE inspiration_project_bindings;
            ALTER TABLE inspiration_project_bindings_legacy RENAME TO inspiration_project_bindings;
            CREATE UNIQUE INDEX IX_inspiration_project_bindings_NormalizedFolderPath
                ON inspiration_project_bindings (NormalizedFolderPath);
            ALTER TABLE inspiration_projects DROP COLUMN CatalogRevision;
            ALTER TABLE project_context_workspaces DROP COLUMN IsCatalogManaged;
            ALTER TABLE inspiration_project_context_links DROP COLUMN CatalogDefaultWorkstreamId;
            ALTER TABLE inspiration_project_context_links DROP COLUMN CatalogDetachedWorkstreamRevision;
            """);
    }
}
