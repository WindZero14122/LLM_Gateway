using LLMGateway.Core.ProjectContext;
using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

// Isolated local phase. The coordinator must call Apply only after authenticating
// the correct space/head, validating the whole envelope and resolving its ancestry.
internal static partial class ProjectMemoryLocal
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
            new { id=e.Id,projectId=e.ProjectId,state="live",content=e.Content,tags=e.Tags,createdUtcTicks=e.CreatedUtcTicks };
        if(e.IsTombstone && (e.Tags.Length!=0 || e.CreatedUtcTicks!=null)) throw new InvalidDataException("Invalid archived entry.");
        _=ProjectMemoryWire.Decode(JsonSerializer.SerializeToUtf8Bytes(new {version=1,records=new[]{row}}));
    }
    private static async Task<Capture> Read(GatewayDbContext db,string space,string parent,string id,CancellationToken ct)
    {
        var clock=await Clock(db,ct); var rev=await Revision(db,id,ct);
        if(!await Known(db,parent,ct)) return new(clock,rev,null,false);
        var row=await db.ProjectContextMemories.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(row==null) return new(clock,rev,null,rev==0);
        if(row.ProjectId!=parent || row.WorkspaceId!=null || row.WorkstreamId!=null) return new(clock,rev,null,false);
        if(row.TagsJson.Length>ProjectContextConstants.MaxMemoryTags*(6*ProjectContextConstants.MaxMemoryTagLength+4)+2 || row.Content.Length>ProjectContextConstants.MaxMemoryContentBytes) return new(clock,rev,null,false);
        string[]? tags;
        try {tags=JsonSerializer.Deserialize<string[]>(row.TagsJson);}
        catch(JsonException) {return new(clock,rev,null,false);}
        if(tags==null || tags.Any(t=>t==null || ProjectMemoryWire.IsProtectedTag(t))) return new(clock,rev,null,false);
        var live=new ProjectMemoryWire.Entry(id,parent,row.Content,tags,row.CreatedAtUtc.Ticks);
        try { Validate(live); } catch(InvalidDataException) {return new(clock,rev,null,false);}
        if(!row.IsArchived) return new(clock,rev,live,true);
        var tomb=new ProjectMemoryWire.Entry(id,parent,null,[],null);
        var previous=Fingerprint(live); var archived=Fingerprint(tomb);
        var witnessed=await db.Database.SqlQuery<int>($"""
            SELECT 1 AS Value FROM memory_sync_receipt a JOIN memory_sync_revision r ON a.id=r.id
            WHERE a.space={space} AND a.id={id} AND a.parent={parent} AND
            ((r.archived_from>0 AND a.rev>=r.born AND a.rev<=r.archived_from AND a.fingerprint<>{archived}) OR (a.rev=r.rev AND a.fingerprint={archived}))
            """).AnyAsync(ct);
        return new(clock,rev,witnessed?tomb:null,false);
    }
    internal static async Task<Capture> CaptureAsync(GatewayDbContext db,string space,string parent,string id,CancellationToken ct=default)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        CheckSpace(space); var capture=await Read(db,space,parent,id,ct); await tx.CommitAsync(ct); return capture;
    }
    private static Task Receipt(GatewayDbContext db,string space,ProjectMemoryWire.Entry value,long rev,CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR REPLACE INTO memory_sync_receipt(space,id,parent,rev,fingerprint) VALUES({space},{value.Id},{value.ProjectId},{rev},{Fingerprint(value)})",ct);
}
