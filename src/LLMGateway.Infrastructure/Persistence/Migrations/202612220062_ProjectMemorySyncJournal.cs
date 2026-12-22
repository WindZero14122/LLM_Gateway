using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Infrastructure.Persistence.Migrations;

[DbContext(typeof(GatewayDbContext))]
[Migration("202612220062_ProjectMemorySyncJournal")]
public sealed class ProjectMemorySyncJournal : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        m.Sql("""
          CREATE TABLE memory_sync_owner (space TEXT NOT NULL,id TEXT NOT NULL,parent TEXT NOT NULL,PRIMARY KEY(space,id));
          CREATE TABLE memory_sync_fence (space TEXT PRIMARY KEY NOT NULL,id TEXT NOT NULL,parent TEXT,condition TEXT NOT NULL,digest TEXT NOT NULL);
          CREATE TABLE memory_sync_condition (space TEXT PRIMARY KEY NOT NULL,condition TEXT NOT NULL);
          CREATE TABLE memory_sync_ancestry (space TEXT NOT NULL,id TEXT NOT NULL,manifest BLOB NOT NULL,PRIMARY KEY(space,id));
          CREATE TABLE memory_sync_scope (space TEXT PRIMARY KEY NOT NULL,enabled INTEGER NOT NULL CHECK(enabled IN(0,1)));
          CREATE TABLE memory_sync_baseline (space TEXT PRIMARY KEY NOT NULL,head TEXT NOT NULL);
          CREATE TABLE memory_sync_pending (space TEXT PRIMARY KEY NOT NULL,digest TEXT NOT NULL,target TEXT NOT NULL, base TEXT, observed TEXT, clock INTEGER NOT NULL, parent_clock INTEGER NOT NULL,sent INTEGER NOT NULL);
          CREATE TABLE memory_sync_capture (space TEXT NOT NULL,id TEXT NOT NULL,parent TEXT NOT NULL, rev INTEGER NOT NULL, before_fp TEXT NOT NULL, after_fp TEXT NOT NULL, kind INTEGER NOT NULL, PRIMARY KEY(space,id));
          CREATE TABLE memory_sync_hold (space TEXT NOT NULL,id TEXT NOT NULL,parent TEXT NOT NULL, fingerprint TEXT NOT NULL, head TEXT NOT NULL, reason INTEGER NOT NULL,PRIMARY KEY(space,id));
          CREATE TABLE memory_sync_decision (proof TEXT PRIMARY KEY NOT NULL,space TEXT NOT NULL,approved INTEGER NOT NULL,id TEXT NOT NULL,parent TEXT NOT NULL,base TEXT NOT NULL,head TEXT NOT NULL,clock INTEGER NOT NULL,rev INTEGER NOT NULL,local_fp TEXT NOT NULL,remote_fp TEXT NOT NULL,allowed INTEGER NOT NULL);
          CREATE TABLE memory_sync_clock (singleton INTEGER PRIMARY KEY CHECK(singleton=1), rev INTEGER NOT NULL, parent_rev INTEGER NOT NULL);
          INSERT INTO memory_sync_clock VALUES(1,1,1);
          CREATE TABLE memory_sync_revision (id TEXT PRIMARY KEY NOT NULL, rev INTEGER NOT NULL, archived_from INTEGER NOT NULL,born INTEGER NOT NULL);
          INSERT INTO memory_sync_revision SELECT Id,1,0,1 FROM project_context_memories;
          CREATE TABLE memory_sync_receipt (space TEXT NOT NULL, id TEXT NOT NULL, parent TEXT NOT NULL, rev INTEGER NOT NULL, fingerprint TEXT NOT NULL, PRIMARY KEY(space,id));
          """);
        const string tick = "UPDATE memory_sync_clock SET rev=rev+1 WHERE singleton=1;";
        const string now = "(SELECT rev FROM memory_sync_clock WHERE singleton=1)";
        const string archive = "CASE WHEN OLD.Id=NEW.Id AND OLD.ProjectId=NEW.ProjectId AND OLD.WorkspaceId IS NULL AND NEW.WorkspaceId IS NULL AND OLD.WorkstreamId IS NULL AND NEW.WorkstreamId IS NULL AND OLD.IsArchived=0 AND NEW.IsArchived=1 AND OLD.Content=NEW.Content AND OLD.TagsJson=NEW.TagsJson THEN COALESCE((SELECT rev FROM memory_sync_revision WHERE id=OLD.Id),0) ELSE 0 END";
        foreach (var action in new[]{"INSERT","UPDATE","DELETE"})
        {
            m.Sql($"CREATE TRIGGER memsync_scope_{action} AFTER {action} ON memory_sync_scope BEGIN {tick} END;");
            m.Sql($"CREATE TRIGGER memsync_receipt_{action} AFTER {action} ON memory_sync_receipt BEGIN {tick} END;");
            var body = tick;
            if(action=="UPDATE") body += $" INSERT OR REPLACE INTO memory_sync_revision SELECT OLD.Id,{now},0,{now} WHERE OLD.Id<>NEW.Id;";
            var key=action=="DELETE"?"OLD.Id":"NEW.Id";
            var born=action=="UPDATE" ? $"CASE WHEN OLD.Id=NEW.Id AND OLD.ProjectId=NEW.ProjectId AND OLD.WorkspaceId IS NEW.WorkspaceId AND OLD.WorkstreamId IS NEW.WorkstreamId AND OLD.TagsJson=NEW.TagsJson AND OLD.CreatedAtUtc=NEW.CreatedAtUtc AND NOT(OLD.IsArchived=1 AND NEW.IsArchived=0) THEN COALESCE((SELECT born FROM memory_sync_revision WHERE id=OLD.Id),{now}) ELSE {now} END" : now;
            body += $" INSERT OR REPLACE INTO memory_sync_revision VALUES({key},{now},{(action=="UPDATE"?archive:"0")},{born});";
            var when=action=="UPDATE" ? " WHEN OLD.Id IS NOT NEW.Id OR OLD.ProjectId IS NOT NEW.ProjectId OR OLD.WorkspaceId IS NOT NEW.WorkspaceId OR OLD.WorkstreamId IS NOT NEW.WorkstreamId OR OLD.CreatedAtUtc IS NOT NEW.CreatedAtUtc OR OLD.Content IS NOT NEW.Content OR OLD.TagsJson IS NOT NEW.TagsJson OR OLD.IsArchived IS NOT NEW.IsArchived" : "";
            m.Sql($"CREATE TRIGGER memsync_note_{action} AFTER {action} ON project_context_memories{when} BEGIN {body} END;");
            foreach(var table in new[]{"inspiration_projects","inspiration_project_context_links","project_context_projects"})
                m.Sql($"CREATE TRIGGER memsync_{table}_{action} AFTER {action} ON {table} BEGIN {tick} UPDATE memory_sync_clock SET parent_rev=rev WHERE singleton=1; END;");
        }
    }

    protected override void Down(MigrationBuilder m)
    {
        foreach(var action in new[]{"INSERT","UPDATE","DELETE"})
            foreach(var table in new[]{"note","scope","receipt","inspiration_projects","inspiration_project_context_links","project_context_projects"})
                m.Sql($"DROP TRIGGER memsync_{table}_{action};");
        m.Sql("DROP TABLE memory_sync_ancestry; DROP TABLE memory_sync_fence; DROP TABLE memory_sync_condition; DROP TABLE memory_sync_scope; DROP TABLE memory_sync_owner; DROP TABLE memory_sync_hold; DROP TABLE memory_sync_capture; DROP TABLE memory_sync_decision; DROP TABLE memory_sync_pending; DROP TABLE memory_sync_baseline; DROP TABLE memory_sync_receipt; DROP TABLE memory_sync_revision; DROP TABLE memory_sync_clock;");
    }
}
