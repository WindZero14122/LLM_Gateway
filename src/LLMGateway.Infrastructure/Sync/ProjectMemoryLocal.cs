using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

// Isolated local phase. The coordinator must call Apply only after authenticating
// the correct space/head, validating the whole envelope and resolving its ancestry.
internal static class ProjectMemoryLocal
{
    internal sealed record Capture(long Clock, long Revision, ProjectMemoryWire.Entry? Value, bool Eligible);
    private static string Fingerprint(ProjectMemoryWire.Entry value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static Task<long> Clock(GatewayDbContext db,CancellationToken ct) =>
        db.Database.SqlQuery<long>($"SELECT rev AS Value FROM memory_sync_clock WHERE singleton=1").SingleAsync(ct);
    private static Task<long> Revision(GatewayDbContext db,string id,CancellationToken ct) =>
        db.Database.SqlQuery<long>($"SELECT rev AS Value FROM memory_sync_revision WHERE id={id}").SingleOrDefaultAsync(ct);
    private static Task<bool> Known(GatewayDbContext db,string parent,CancellationToken ct) =>
        (from p in db.InspirationProjects join l in db.InspirationProjectContextLinks on p.Id equals l.InspirationProjectId
         join c in db.ProjectContextProjects on l.ContextProjectId equals c.Id
         where p.Id==parent && c.Id==parent && !c.IsArchived && !l.IsSourceDeleted select p.Id).AnyAsync(ct);
    private static void Validate(ProjectMemoryWire.Entry e)
    {
        object row=e.IsTombstone ? new { id=e.Id,projectId=e.ProjectId,state="archived" } :
            new { id=e.Id,projectId=e.ProjectId,state="live",content=e.Content,tags=e.Tags };
        if(e.IsTombstone && e.Tags.Length!=0) throw new InvalidDataException("Invalid archived entry.");
        _=ProjectMemoryWire.Decode(JsonSerializer.SerializeToUtf8Bytes(new {version=1,records=new[]{row}}));
    }
    private static async Task<Capture> Read(GatewayDbContext db,string space,string parent,string id,CancellationToken ct)
    {
        var clock=await Clock(db,ct); var rev=await Revision(db,id,ct);
        if(!await Known(db,parent,ct)) return new(clock,rev,null,false);
        var row=await db.ProjectContextMemories.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(row==null) return new(clock,rev,null,rev==0);
        if(row.ProjectId!=parent || row.WorkspaceId!=null || row.WorkstreamId!=null) return new(clock,rev,null,false);
        if(row.TagsJson.Length>8192 || row.Content.Length>32768) return new(clock,rev,null,false);
        string[]? tags;
        try {tags=JsonSerializer.Deserialize<string[]>(row.TagsJson);}
        catch(JsonException) {return new(clock,rev,null,false);}
        if(tags==null || tags.Any(t=>t==null || ProjectMemoryWire.IsProtectedTag(t))) return new(clock,rev,null,false);
        var live=new ProjectMemoryWire.Entry(id,parent,row.Content,tags);
        try { Validate(live); } catch(InvalidDataException) {return new(clock,rev,null,false);}
        if(!row.IsArchived) return new(clock,rev,live,true);
        var tomb=new ProjectMemoryWire.Entry(id,parent,null,[]);
        var previous=Fingerprint(live); var archived=Fingerprint(tomb);
        var witnessed=await db.Database.SqlQuery<int>($"""
            SELECT 1 AS Value FROM memory_sync_receipt a JOIN memory_sync_revision r ON a.id=r.id
            WHERE a.space={space} AND a.id={id} AND a.parent={parent} AND
            ((a.rev=r.archived_from AND a.fingerprint={previous}) OR (a.rev=r.rev AND a.fingerprint={archived}))
            """).AnyAsync(ct);
        return new(clock,rev,witnessed?tomb:null,false);
    }
    internal static async Task<Capture> CaptureAsync(GatewayDbContext db,string space,string parent,string id,CancellationToken ct=default)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var capture=await Read(db,space,parent,id,ct); await tx.CommitAsync(ct); return capture;
    }
    private static Task Receipt(GatewayDbContext db,string space,ProjectMemoryWire.Entry value,long rev,CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR REPLACE INTO memory_sync_receipt(space,id,parent,rev,fingerprint) VALUES({space},{value.Id},{value.ProjectId},{rev},{Fingerprint(value)})",ct);

    internal static async Task AcknowledgeAsync(GatewayDbContext db,string space,ProjectMemoryWire.Entry published,long expectedClock,CancellationToken ct=default)
    {
        Validate(published);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var local=await Read(db,space,published.ProjectId,published.Id,ct);
        if(local.Clock!=expectedClock || local.Value==null || Fingerprint(local.Value)!=Fingerprint(published)) throw new InvalidOperationException("Local state changed.");
        await Receipt(db,space,published,local.Revision,ct); await tx.CommitAsync(ct);
    }
    internal static async Task<bool> ApplyAsync(GatewayDbContext db,string space,ProjectMemoryWire.Entry incoming,long expectedClock,CancellationToken ct=default)
    {
        Validate(incoming);
        // A fresh context is required; do not inadvertently persist unrelated tracked edits.
        if(db.ChangeTracker.Entries().Any()) throw new InvalidOperationException("Fresh sync context required.");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var state=await Read(db,space,incoming.ProjectId,incoming.Id,ct);
        if(state.Clock!=expectedClock) throw new InvalidOperationException("Local state changed.");
        if(!state.Eligible && state.Value==null) return false;
        if(state.Value!=null && Fingerprint(state.Value)==Fingerprint(incoming))
        {
            await Receipt(db,space,incoming,state.Revision,ct); await tx.CommitAsync(ct); return true;
        }
        if(!state.Eligible) return false;
        if(state.Value!=null)
        {
            var old=Fingerprint(state.Value);
            if(!await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_receipt WHERE space={space} AND id={incoming.Id} AND parent={incoming.ProjectId} AND rev={state.Revision} AND fingerprint={old}").AnyAsync(ct)) return false;
        }
        else if(incoming.IsTombstone || await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_receipt WHERE space={space} AND id={incoming.Id}").AnyAsync(ct)) return false;
        var row=await db.ProjectContextMemories.FindAsync([incoming.Id],ct);
        var time=DateTime.UtcNow;
        if(row==null) {row=new(){Id=incoming.Id,ProjectId=incoming.ProjectId,CreatedAtUtc=time};db.ProjectContextMemories.Add(row);}
        if(incoming.IsTombstone) row.IsArchived=true;
        else {row.Content=incoming.Content!;row.TagsJson=JsonSerializer.Serialize(incoming.Tags);}
        row.EmbeddingJson="[]";row.EmbeddingDimensions=0;row.EmbeddingModelKey=null; row.UpdatedAtUtc=time;
        await db.SaveChangesAsync(ct);
        await Receipt(db,space,incoming,await Revision(db,incoming.Id,ct),ct); await tx.CommitAsync(ct); return true;
    }
}

