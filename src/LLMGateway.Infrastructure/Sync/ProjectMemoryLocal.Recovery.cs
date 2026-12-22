using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

internal static partial class ProjectMemoryLocal
{
    internal sealed record Intent(string Digest,string Target,string? Base,string? Observed,long Clock,long ParentClock,int Sent,string? Condition);
    internal sealed record Mark(string Id,string Parent,long Rev,string Before,string After,int Kind);
    // Each link must be authenticated/decrypted in this exact extension and space by the transport.
    internal sealed record CommitLink(string Id,string? Parent);
    internal sealed record History(string Space,string? Head,IReadOnlyList<CommitLink> Links);
    internal enum Recovery { NoIntent, Uncertain, Abandoned, Applied, AppliedWithLocalEdits, AppliedWithHeldRecords }
    internal const int WaitingParent=1, RemoteTombstone=2, Diverged=3, DirtyAfterPublish=4;
    static Task<bool> WrongOwner(GatewayDbContext db,string space,string id,string parent,CancellationToken ct)=>
        db.Database.SqlQuery<int>($"""
            SELECT 1 AS Value FROM (
              SELECT parent FROM memory_sync_owner WHERE space={space} AND id={id} UNION ALL
              SELECT parent FROM memory_sync_capture WHERE space={space} AND id={id} UNION ALL
              SELECT parent FROM memory_sync_receipt WHERE space={space} AND id={id} UNION ALL
              SELECT parent FROM memory_sync_hold WHERE space={space} AND id={id}
            ) WHERE parent<>{parent}
            """).AnyAsync(ct);
    static async Task BindOwner(GatewayDbContext db,string space,string id,string parent,CancellationToken ct)
    {
        if(await WrongOwner(db,space,id,parent,ct)) throw new InvalidDataException("Memory identity does not match its established parent.");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO memory_sync_owner VALUES({space},{id},{parent})",ct);
    }
    static Task<long> ParentClock(GatewayDbContext db,CancellationToken ct)=>
        db.Database.SqlQueryRaw<long>("SELECT parent_rev AS Value FROM memory_sync_clock").SingleAsync(ct);
    internal static Task<Intent?> InspectIntentAsync(GatewayDbContext db,string space,CancellationToken ct=default)
    {
        CheckSpace(space);
        return db.Database.SqlQuery<Intent>($"SELECT digest AS Digest,target AS Target,base AS Base,observed AS Observed,clock AS Clock,parent_clock AS ParentClock,sent AS Sent,(SELECT condition FROM memory_sync_condition WHERE space={space}) AS Condition FROM memory_sync_pending WHERE space={space}").SingleOrDefaultAsync(ct);
    }
    static Task<List<Mark>> Marks(GatewayDbContext db,string space,CancellationToken ct)=>
        db.Database.SqlQuery<Mark>($"SELECT id AS Id,parent AS Parent,rev AS Rev,before_fp AS Before,after_fp AS After,kind AS Kind FROM memory_sync_capture WHERE space={space}").ToListAsync(ct);
    internal static Task<bool> EnabledAsync(GatewayDbContext db,string space,CancellationToken ct=default)
    {
        CheckSpace(space);return db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_scope WHERE space={space} AND enabled=1").AnyAsync(ct);
    }
    internal static Task<int> SetEnabledAsync(GatewayDbContext db,string space,bool enabled,CancellationToken ct=default)
    {
        CheckSpace(space);return db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO memory_sync_scope VALUES({space},{enabled}) ON CONFLICT(space) DO UPDATE SET enabled=excluded.enabled WHERE enabled<>excluded.enabled",ct);
    }
    internal static Task<bool> BeginHeadWriteAsync(GatewayDbContext db,string space,string digest,CancellationToken ct=default)=>
        AuthorizeWriteAsync(db,space,digest,true,ct);
    internal static async Task<bool> AuthorizeWriteAsync(GatewayDbContext db,string space,string digest,bool head,CancellationToken ct=default,string? condition=null)
    {
        // Database is the authority, not a UI-captured bool. No await/work between successful authorization and dispatch.
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var i=await InspectIntentAsync(db,space,ct);
        if(i?.Digest!=digest || i.Sent!=0 || !await EnabledAsync(db,space,ct) || await Clock(db,ct)!=i.Clock) return false;
        foreach(var m in await Marks(db,space,ct))
        {
            var local=await Read(db,space,m.Parent,m.Id,ct);
            if(await WrongOwner(db,space,m.Id,m.Parent,ct) || local.Revision!=m.Rev ||
               (local.Value==null?"":Fingerprint(local.Value))!=m.Before) return false;
        }
        if(head && condition!=null) await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR REPLACE INTO memory_sync_condition VALUES({space},{condition})",ct);
        if(head && await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE memory_sync_pending SET sent=1 WHERE space={space} AND digest={digest} AND sent=0",ct)!=1) return false;
        await tx.CommitAsync(ct);return true;
    }
    static async Task<int> HoldKind(GatewayDbContext db,string space,ProjectMemoryWire.Entry e,Capture state,CancellationToken ct)
    {
        var row=await db.ProjectContextMemories.AsNoTracking().Where(x=>x.Id==e.Id).Select(x=>new{x.ProjectId,x.WorkspaceId,x.WorkstreamId,x.TagsJson,x.IsArchived}).SingleOrDefaultAsync(ct);
        if(row!=null && (row.ProjectId!=e.ProjectId || row.WorkspaceId!=null || row.WorkstreamId!=null)) return 0;
        if(row!=null)
        {
            if(row.TagsJson.Length>32*(6*64+4)+2) return 0;
            try {var tags=System.Text.Json.JsonSerializer.Deserialize<string[]>(row.TagsJson);if(tags==null || tags.Any(t=>t==null || ProjectMemoryWire.IsProtectedTag(t))) return 0;}
            catch(System.Text.Json.JsonException){return 0;}
        }
        if(!await Known(db,e.ProjectId,ct)) return e.IsTombstone ? RemoteTombstone : WaitingParent;
        if(e.IsTombstone && row==null && state.Revision==0) return RemoteTombstone;
        return 0;
    }
    static Task<int> SetHold(GatewayDbContext db,string space,ProjectMemoryWire.Entry e,string head,int reason,CancellationToken ct)=>
        db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR REPLACE INTO memory_sync_hold VALUES({space},{e.Id},{e.ProjectId},{Fingerprint(e)},{head},{reason})",ct);

    static async Task SaveIntent(GatewayDbContext db,string space,Batch b,string digest,CancellationToken ct)
    {
        var pc=await ParentClock(db,ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO memory_sync_pending VALUES({space},{digest},{b.Target},{b.Base},{b.ObservedHead},{b.Clock},{pc},0)",ct);
        foreach(var e in b.Entries)
        {
            var s=await Read(db,space,e.ProjectId,e.Id,ct);
            var kind=await HoldKind(db,space,e,s,ct);
            var before=s.Value==null?"":Fingerprint(s.Value);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO memory_sync_capture VALUES({space},{e.Id},{e.ProjectId},{s.Revision},{before},{Fingerprint(e)},{kind})",ct);
        }
    }
    static async Task ClearIntent(GatewayDbContext db,string space,CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_fence WHERE space={space}",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_condition WHERE space={space}",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_capture WHERE space={space}",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_pending WHERE space={space}",ct);
    }
    // Call only after all pending senders drained. An unmarked intent guarantees no CAS was dispatched.
    internal static async Task<bool> AbandonUnsentAsync(GatewayDbContext db,string space,string digest,CancellationToken ct=default)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var intent=await InspectIntentAsync(db,space,ct);
        if(intent?.Digest!=digest || intent.Sent!=0 || intent.Target==intent.Observed) return false;
        await ClearIntent(db,space,ct);await tx.CommitAsync(ct);return true;
    }
    static bool Descends(History h,string? child,string? ancestor)
    {
        if(child==null) return ancestor==null;
        if(child==ancestor) return true;
        bool started=false;
        foreach(var l in h.Links)
        {
            started|=l.Id==child;
            if(started && l.Parent==ancestor) return true;
        }
        return false;
    }
    static void ValidateChain(History h,string space)
    {
        if(h.Space!=space || h.Head!=h.Links.FirstOrDefault()?.Id) throw new InvalidDataException("Invalid history.");
        var next=h.Head;var seen=new HashSet<string>(StringComparer.Ordinal);
        static bool Id(string s)=>s.Length==32 && s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
        foreach(var l in h.Links)
        {
            if(l.Id!=next || !Id(l.Id) || (l.Parent!=null && !Id(l.Parent)) || !seen.Add(l.Id) || l.Parent!=null && seen.Contains(l.Parent)) throw new InvalidDataException("Invalid history.");
            next=l.Parent;
        }
    }
    // Target entries are reloaded from its exact immutable authenticated object; never trust cached raw content.
    internal static async Task<Recovery> RecoverAsync(GatewayDbContext db,string space,History history,
        IReadOnlyList<ProjectMemoryWire.Entry>? authenticatedTarget,CancellationToken ct=default)
    {
        CheckSpace(space);ValidateChain(history,space);
        if(db.ChangeTracker.Entries().Any()) throw new InvalidOperationException("Fresh sync context required.");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var intent=await InspectIntentAsync(db,space,ct);
        if(intent==null)return Recovery.NoIntent;
        if(!await EnabledAsync(db,space,ct))return Recovery.Uncertain;
        if(await Baseline(db,space,ct)!=intent.Base)return Recovery.Uncertain;
        if(!Descends(history,intent.Observed,intent.Base)) return Recovery.Uncertain;
        if(intent.Target==intent.Observed && intent.Sent==0 && history.Head!=intent.Target && Descends(history,history.Head,intent.Target))
        {
            // A read-only adoption has no remote write to recover. Do not apply an obsolete user choice.
            await ClearIntent(db,space,ct);await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_decision WHERE space={space}",ct);await tx.CommitAsync(ct);return Recovery.Abandoned;
        }
        var link=history.Links.FirstOrDefault(l=>l.Id==intent.Target);
        if(link==null)
        {
            // A competing committed child fences our old If-Match, even after a lost response/412.
            // An unchanged head, 404, timeout or truncated unrelated chain proves NOTHING.
            if(intent.Target==intent.Observed || history.Head==null || history.Head==intent.Observed ||
                !history.Links.Any(l=>l.Parent==intent.Observed)) return Recovery.Uncertain;
            await ClearIntent(db,space,ct);await tx.CommitAsync(ct);return Recovery.Abandoned;
        }
        if(intent.Target!=intent.Observed && link.Parent!=intent.Observed || authenticatedTarget==null) return Recovery.Uncertain;
        var marks=await Marks(db,space,ct);
        var byId=authenticatedTarget.ToDictionary(e=>e.Id,StringComparer.Ordinal);
        var entries=new List<ProjectMemoryWire.Entry>();
        foreach(var m in marks)
        {
            if(!byId.TryGetValue(m.Id,out var e) || e.ProjectId!=m.Parent || Fingerprint(e)!=m.After)return Recovery.Uncertain;
            entries.Add(e);
        }
        var b=new Batch(intent.Base,intent.Observed,intent.Target,intent.Clock,entries);CheckBatch(b);
        if(PlanHash(b)!=intent.Digest) return Recovery.Uncertain;
        var parentChanged=await ParentClock(db,ct)!=intent.ParentClock;var dirty=false;var held=false;
        foreach(var m in marks)
        {
            if(await WrongOwner(db,space,m.Id,m.Parent,ct))return Recovery.Uncertain;
            await BindOwner(db,space,m.Id,m.Parent,ct);
            var e=byId[m.Id];var s=await Read(db,space,m.Parent,m.Id,ct);
            var hold=m.Kind;
            if(hold==0 && parentChanged)hold=Diverged;
            if(hold==0 && (s.Revision!=m.Rev || (s.Value==null?"":Fingerprint(s.Value))!=m.Before))
                hold=m.Before==m.After && s.Eligible && s.Value!=null ? DirtyAfterPublish : Diverged;
            if(hold==Diverged && !parentChanged && m.Kind==0 && intent.Sent==1 && intent.Target!=intent.Observed &&
                m.Before==m.After && !e.IsTombstone && await Known(db,e.ProjectId,ct))
            {
                // First publication may win remotely before any live receipt exists locally.
                // Only a continuous generation with an explicit later archive can borrow the
                // *captured live revision*, never the later local revision or body.
                var continuity=await db.Database.SqlQuery<int>($"""
                    SELECT 1 AS Value FROM project_context_memories n JOIN memory_sync_revision r ON r.id=n.Id
                    WHERE n.Id={m.Id} AND n.ProjectId={m.Parent} AND n.WorkspaceId IS NULL AND n.WorkstreamId IS NULL
                    AND n.IsArchived=1 AND r.born<={m.Rev} AND r.archived_from>={m.Rev}
                    AND r.archived_from<r.rev AND r.rev>{m.Rev}
                    """).AnyAsync(ct);
                if(continuity)hold=DirtyAfterPublish;
            }
            if(hold!=0)
            {
                // Record precisely what reached remote and which old generation it represented; never
                // acknowledge intervening local edits or resurrect an ineligible/archived row.
                await SetHold(db,space,e,intent.Target,hold,ct);
                if(hold==DirtyAfterPublish){await Receipt(db,space,e,m.Rev,ct);dirty=true;} else held=true;
                continue;
            }
            if(m.Before!=m.After) await ApplyRow(db,e,ct);
            await db.SaveChangesAsync(ct);
            await Receipt(db,space,e,await Revision(db,m.Id,ct),ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_hold WHERE space={space} AND id={m.Id}",ct);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR REPLACE INTO memory_sync_baseline VALUES({space},{intent.Target})",ct);
        await ClearIntent(db,space,ct);await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM memory_sync_decision WHERE space={space}",ct);
        await tx.CommitAsync(ct);return held?Recovery.AppliedWithHeldRecords:dirty?Recovery.AppliedWithLocalEdits:Recovery.Applied;
    }
}
