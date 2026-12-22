using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

internal static partial class ProjectMemoryLocal
{
    internal sealed record Batch(string? Base, string? ObservedHead, string Target, long Clock, IReadOnlyList<ProjectMemoryWire.Entry> Entries);
    internal enum PrepareResult { Ready, Conflict, Ineligible }
    internal enum AllowedChoice { Both, LocalOnly, RemoteOnly }
    internal sealed record Choice(string Space,string Parent,string Id,string Base,string Head,long Clock,long Revision,string Local,string Remote,AllowedChoice Allowed=AllowedChoice.Both);
    internal static string SpaceKey(WebDavSyncTransport transport,string vault) => SqliteSyncRepository.GetLocalSpaceKey(transport.ServerIdentity,vault);
    static void CheckSpace(string space)
    {
        if(space.Length!=71 || !space.StartsWith("webdav:",StringComparison.Ordinal) || !space.AsSpan(7).ToString().All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new InvalidDataException("Canonical sync space required.");
    }
    static void CheckBatch(Batch batch)
    {
        static bool Id(string? s)=>s is {Length:32} && s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
        if((batch.Base!=null && !Id(batch.Base)) || (batch.ObservedHead!=null && !Id(batch.ObservedHead)) || !Id(batch.Target) ||
            batch.Entries.Count>4096 || batch.Entries.Select(e=>e.Id).Distinct().Count()!=batch.Entries.Count)
            throw new InvalidDataException("Invalid batch.");
        long bytes=0;
        foreach(var e in batch.Entries) {Validate(e); bytes+=JsonSerializer.SerializeToUtf8Bytes(e).Length;if(bytes>ProjectMemoryWire.MaxBytes) throw new InvalidDataException("Batch too large.");}
    }
    static string PlanHash(Batch batch)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
        batch.Base,batch.ObservedHead,batch.Target,batch.Clock,items=batch.Entries.OrderBy(e=>e.Id,StringComparer.Ordinal).Select(e=>new {e.Id,fp=Fingerprint(e)})})));
    static string Proof(Choice p)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(p)));
    static Task<string?> Baseline(GatewayDbContext db,string space,CancellationToken ct)=>
        db.Database.SqlQuery<string>($"SELECT head AS Value FROM memory_sync_baseline WHERE space={space}").SingleOrDefaultAsync(ct);
    static Task<string?> Pending(GatewayDbContext db,string space,CancellationToken ct)=>
        db.Database.SqlQuery<string>($"SELECT digest AS Value FROM memory_sync_pending WHERE space={space}").SingleOrDefaultAsync(ct);

    static async Task<(PrepareResult Status,Choice? Choice)> CheckEntry(GatewayDbContext db,string space,Batch b,ProjectMemoryWire.Entry e,CancellationToken ct)
    {
        var state=await Read(db,space,e.ProjectId,e.Id,ct);
        if(await WrongOwner(db,space,e.Id,e.ProjectId,ct)) return (PrepareResult.Ineligible,null);
        var hold=await db.Database.SqlQuery<int>($"SELECT reason AS Value FROM memory_sync_hold WHERE space={space} AND id={e.Id}").SingleOrDefaultAsync(ct);
        if(hold==RemoteTombstone && !e.IsTombstone) return (PrepareResult.Ineligible,null);
        if(await HoldKind(db,space,e,state,ct)!=0) return (PrepareResult.Ready,null);
        if(state.Value is { IsTombstone:true } localTomb && !e.IsTombstone)
        {
            // The local row is terminal. Accepting remote would revive it. Only permit publishing the tombstone.
            return (PrepareResult.Conflict,new Choice(space,e.ProjectId,e.Id,b.Base??"",b.ObservedHead??"",b.Clock,state.Revision,Fingerprint(localTomb),Fingerprint(e),AllowedChoice.LocalOnly));
        }
        if(hold==Diverged)
        {
            if(!state.Eligible || state.Value==null || (!e.IsTombstone && state.Value.CreatedUtcTicks!=e.CreatedUtcTicks)) return (PrepareResult.Ineligible,null);
            if(Fingerprint(state.Value)==Fingerprint(e) && await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_decision WHERE space={space} AND approved=2 AND id={e.Id} AND parent={e.ProjectId} AND base={b.Base??""} AND head={b.ObservedHead??""} AND clock={b.Clock} AND rev={state.Revision} AND local_fp={Fingerprint(e)}").AnyAsync(ct)) return (PrepareResult.Ready,null);
            var proof0=new Choice(space,e.ProjectId,e.Id,b.Base??"",b.ObservedHead??"",b.Clock,state.Revision,Fingerprint(state.Value),Fingerprint(e),e.IsTombstone?AllowedChoice.RemoteOnly:AllowedChoice.Both);
            var k=Proof(proof0);
            if(!await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_decision WHERE proof={k} AND approved=1").AnyAsync(ct))return (PrepareResult.Conflict,proof0);
            return (PrepareResult.Ready,null);
        }
        if(state.Value!=null && Fingerprint(state.Value)==Fingerprint(e)) return (PrepareResult.Ready,null);
        if(!state.Eligible || (e.IsTombstone && state.Value==null) ||
           (!e.IsTombstone && state.Value!=null && state.Value.CreatedUtcTicks!=e.CreatedUtcTicks)) return (PrepareResult.Ineligible,null);
        var previous=await db.Database.SqlQuery<string>($"SELECT fingerprint AS Value FROM memory_sync_receipt WHERE space={space} AND id={e.Id} AND parent={e.ProjectId}").SingleOrDefaultAsync(ct);
        if(state.Value==null) return (previous==null?PrepareResult.Ready:PrepareResult.Ineligible,null);
        if(previous==null) return (PrepareResult.Ineligible,null); // Unproven identity collision.
        var fp=Fingerprint(state.Value);
        if(previous==fp && await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_receipt WHERE space={space} AND id={e.Id} AND rev={state.Revision}").AnyAsync(ct)) return (PrepareResult.Ready,null);
        var proof=new Choice(space,e.ProjectId,e.Id,b.Base??"",b.ObservedHead??"",b.Clock,state.Revision,fp,Fingerprint(e),e.IsTombstone?AllowedChoice.RemoteOnly:AllowedChoice.Both);
        var key=Proof(proof);
        var ok=await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_decision WHERE proof={key} AND approved=1").AnyAsync(ct);
        return (ok?PrepareResult.Ready:PrepareResult.Conflict,proof);
    }

    // Called after an authenticated remote read. No remote writes are allowed before Ready.
    internal static async Task<(PrepareResult Status,IReadOnlyList<Choice> Conflicts)> PrepareAsync(GatewayDbContext db,string space,Batch batch,History history,CancellationToken ct=default)
    {
        CheckSpace(space);CheckBatch(batch);ValidateChain(history,space); if(history.Head!=batch.ObservedHead || !Descends(history,batch.ObservedHead,batch.Base)) throw new InvalidDataException("Unproven or stale remote head.");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(await Clock(db,ct)!=batch.Clock || await Baseline(db,space,ct)!=batch.Base) throw new InvalidOperationException("Local snapshot changed.");
        var digest=PlanHash(batch);var pending=await Pending(db,space,ct);
        if(pending!=null && pending!=digest) throw new InvalidOperationException("Previous publication requires reconciliation.");
        var conflicts=new List<Choice>();
        foreach(var e in batch.Entries)
        {
            var r=await CheckEntry(db,space,batch,e,ct);
            if(r.Status==PrepareResult.Ineligible) return (r.Status,[]);
            if(r.Status==PrepareResult.Conflict) conflicts.Add(r.Choice!);
        }
        foreach(var p in conflicts) await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO memory_sync_decision VALUES({Proof(p)},{space},0,{p.Id},{p.Parent},{p.Base},{p.Head},{p.Clock},{p.Revision},{p.Local},{p.Remote},{(int)p.Allowed})",ct);
        if(conflicts.Count==0 && pending==null)
            await SaveIntent(db,space,batch,digest,ct);
        await tx.CommitAsync(ct);return (conflicts.Count==0?PrepareResult.Ready:PrepareResult.Conflict,conflicts);
    }

    internal static Task<bool> ChooseRemoteAsync(GatewayDbContext db,Choice displayed,CancellationToken ct=default)=>ChooseAsync(db,displayed,false,ct);
    internal static Task<bool> ChooseLocalAsync(GatewayDbContext db,Choice displayed,CancellationToken ct=default)=>ChooseAsync(db,displayed,true,ct);
    static async Task<bool> ChooseAsync(GatewayDbContext db,Choice displayed,bool local,CancellationToken ct)
    {
        CheckSpace(displayed.Space);
        if((local && displayed.Allowed==AllowedChoice.RemoteOnly) || (!local && displayed.Allowed==AllowedChoice.LocalOnly))return false;
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(await Clock(db,ct)!=displayed.Clock || (await Baseline(db,displayed.Space,ct)??"")!=displayed.Base) return false;
        var count=await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE memory_sync_decision SET approved={(local?2:1)} WHERE space={displayed.Space} AND proof={Proof(displayed)} AND approved=0",ct);
        await tx.CommitAsync(ct);return count==1;
    }

    // Only after the transport confirms the target as the authenticated remote head.
    // One transaction covers every record, receipt, baseline, decision and pending retirement.
    internal static async Task<bool> FinalizeAsync(GatewayDbContext db,string space,Batch batch,string confirmedHead,CancellationToken ct=default)
    {
        CheckSpace(space);CheckBatch(batch);
        if(db.ChangeTracker.Entries().Any()) throw new InvalidOperationException("Fresh sync context required.");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(!await EnabledAsync(db,space,ct) || confirmedHead!=batch.Target || await Clock(db,ct)!=batch.Clock || await Baseline(db,space,ct)!=batch.Base || await Pending(db,space,ct)!=PlanHash(batch)) return false;
        var writes=new List<ProjectMemoryWire.Entry>();var held=new Dictionary<string,int>();
        foreach(var e in batch.Entries)
        {
            if((await CheckEntry(db,space,batch,e,ct)).Status!=PrepareResult.Ready) return false;
            var s=await Read(db,space,e.ProjectId,e.Id,ct);
            var kind=await HoldKind(db,space,e,s,ct);if(kind!=0) held.Add(e.Id,kind); else if(s.Value==null || Fingerprint(s.Value)!=Fingerprint(e)) writes.Add(e);
        }
        foreach(var e in writes) await ApplyRow(db,e,ct);
        await db.SaveChangesAsync(ct);
        foreach(var e in batch.Entries) {await BindOwner(db,space,e.Id,e.ProjectId,ct);if(held.TryGetValue(e.Id,out var kind))await SetHold(db,space,e,batch.Target,kind,ct);else {await Receipt(db,space,e,await Revision(db,e.Id,ct),ct);await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_hold WHERE space={space} AND id={e.Id}",ct);}}
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR REPLACE INTO memory_sync_baseline VALUES({space},{batch.Target})",ct);
        await ClearIntent(db,space,ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_decision WHERE space={space}",ct);
        await tx.CommitAsync(ct);return true;
    }
    static async Task ApplyRow(GatewayDbContext db,ProjectMemoryWire.Entry e,CancellationToken ct)
    {
            var row=await db.ProjectContextMemories.FindAsync([e.Id],ct);
            if(row==null) {row=new(){Id=e.Id,ProjectId=e.ProjectId,CreatedAtUtc=new DateTime(e.CreatedUtcTicks!.Value,DateTimeKind.Utc)};db.ProjectContextMemories.Add(row);}
            if(e.IsTombstone) row.IsArchived=true; else {row.Content=e.Content!;row.TagsJson=JsonSerializer.Serialize(e.Tags);}
            row.EmbeddingJson="[]";row.EmbeddingModelKey=null;row.EmbeddingDimensions=0;row.UpdatedAtUtc=DateTime.UtcNow;
    }
}
