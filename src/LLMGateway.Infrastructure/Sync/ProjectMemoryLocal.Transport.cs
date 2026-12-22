using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

// Not called by the application until independent synthetic and UI acceptance.
internal static partial class ProjectMemoryLocal
{
    internal const string Domain="extensions/project-memories-v1";
    internal sealed record Cycle(string Status,IReadOnlyList<Choice> Choices);
    sealed record Manifest(string? Parent,string Hash,string? DataId,bool Fence);
    static byte[] SerializeManifest(Manifest m)=>JsonSerializer.SerializeToUtf8Bytes(new{version=1,parent=m.Parent,hash=m.Hash,dataId=m.DataId,fence=m.Fence});
    static bool ValidId(string? id)=> id is {Length:32} && id.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static byte[] Aad(string vault,string which)=>Encoding.UTF8.GetBytes($"{vault}/{Domain}/{which}");
    static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
    static byte[] Encode(IEnumerable<ProjectMemoryWire.Entry> list)
    {
        var records=list.OrderBy(e=>e.Id,StringComparer.Ordinal).Select(e=>
            e.IsTombstone ? (object)new{id=e.Id,projectId=e.ProjectId,state="archived"} :
                new{id=e.Id,projectId=e.ProjectId,state="live",content=e.Content,tags=e.Tags,createdUtcTicks=e.CreatedUtcTicks});
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{version=1,records});
        _=ProjectMemoryWire.Decode(bytes);return bytes;
    }
    static Manifest ParseManifest(byte[] plain)
    {
        using var doc=JsonDocument.Parse(plain);
        var r=doc.RootElement;
        if(r.ValueKind!=JsonValueKind.Object || !r.EnumerateObject().Select(x=>x.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(new[]{"dataId","fence","hash","parent","version"}) || r.GetProperty("version").GetInt32()!=1)throw new InvalidDataException("Invalid commit manifest.");
        var p=r.GetProperty("parent").GetString();var h=r.GetProperty("hash").GetString();
        if((p!=null&&!ValidId(p)) || h is not {Length:64} || h.Any(c=>c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid commit manifest.");
        var data=r.GetProperty("dataId").GetString();if(data!=null && !ValidId(data))throw new InvalidDataException("Invalid record reference.");
        return new(p,h,data,r.GetProperty("fence").GetBoolean());
    }

    sealed class ConsentRevokedException : Exception {}
    internal static async Task<Cycle> RunTransportAsync(GatewayDbContext db,WebDavSyncTransport dav,string vault,byte[] key,CancellationToken ct=default)
    {try{return await RunAuthorizedAsync(db,dav,vault,key,ct);}catch(ConsentRevokedException){return new("disabled",[]);}}
    static async Task<Cycle> RunAuthorizedAsync(GatewayDbContext db,WebDavSyncTransport dav,string vault,byte[] key,CancellationToken ct=default)
    {
        vault=SyncScopePolicy.ValidateSpaceId(vault);var space=SpaceKey(dav,vault);
        if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
        var dir=$"LLMGateway/{vault}/{Domain}";var headPath=dir+"/head.bin";
        var baseline=await Baseline(db,space,ct);var intent=await InspectIntentAsync(db,space,ct);
        foreach(var parent in new[]{$"LLMGateway/{vault}/extensions",dir})
        {
            if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
            if(!await dav.CreateDirectoryAsync(parent,ct))throw new IOException("Cannot create project memory directory.");
        }
        if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
        var headResp=await dav.GetFileAsync(headPath,WebDavObjectKind.Head,ct);
        string? head=null,etag=null;
        if(headResp.Success && headResp.Content!=null)
        {
            if(!EntityTagHeaderValue.TryParse(headResp.ETag,out var tag) || tag.IsWeak || tag.Tag=="*")throw new IOException("Strong validator required.");
            etag=tag.ToString();head=Encoding.ASCII.GetString(SyncVaultCrypto.DecryptBytes(headResp.Content,key,Aad(vault,"head")));
            if(!ValidId(head))throw new InvalidDataException("Invalid project memory head.");
        }else if(headResp.StatusCode!=HttpStatusCode.NotFound)throw new IOException("Cannot read project memory head.");
        var reads=0;var manifests=new Dictionary<string,Manifest>(StringComparer.Ordinal);var links=new List<CommitLink>();
        for(var cursor=head;cursor!=null;)
        {
            if(manifests.ContainsKey(cursor))throw new InvalidDataException("Project memory ancestry is too deep or invalid.");
            // Cache only authenticated ciphertext. A cold long ancestry uses bounded GETs per run,
            // then resumes without trusting unverified links or resetting an existing baseline.
            var sealedManifest=await db.Database.SqlQuery<byte[]>($"SELECT manifest AS Value FROM memory_sync_ancestry WHERE space={space} AND id={cursor}").SingleOrDefaultAsync(ct);
            var fetched=sealedManifest==null;
            if(sealedManifest==null)
            {
                if(reads++>=128)return new("verifying-history",[]);
                if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
                var obj=await dav.GetFileAsync($"{dir}/commits/{cursor}.bin",WebDavObjectKind.Head,ct);
                if(!obj.Success || obj.Content==null)throw new IOException("Cannot read project memory ancestry.");
                sealedManifest=obj.Content;
            }
            var manifest=ParseManifest(SyncVaultCrypto.DecryptBytes(sealedManifest,key,Aad(vault,"commit/"+cursor)));
            if(!manifest.Fence && manifest.DataId!=cursor)throw new InvalidDataException("Invalid content reference.");
            if(manifest.Fence && manifest.Parent==null && (manifest.DataId!=null || manifest.Hash!=Hash(Encode([]))))throw new InvalidDataException("Invalid empty checkpoint.");
            if(fetched && await EnabledAsync(db,space,ct))await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO memory_sync_ancestry VALUES({space},{cursor},{sealedManifest})",ct);
            manifests.Add(cursor,manifest);links.Add(new(cursor,manifest.Parent));
            if(cursor==baseline) break;
            cursor=manifest.Parent;
        }
        foreach(var pair in manifests) if(pair.Value.Fence && pair.Value.Parent is {} parent && pair.Key!=baseline && (!manifests.TryGetValue(parent,out var prior) || prior.Hash!=pair.Value.Hash || prior.DataId!=pair.Value.DataId))throw new InvalidDataException("Invalid fence data reference.");
        var history=new History(space,head,links);ValidateChain(history,space);
        if(!Descends(history,head,baseline))return new("stale-or-unrelated-head",[]);
        var snapshots=new Dictionary<string,Dictionary<string,ProjectMemoryWire.Entry>>(StringComparer.Ordinal);
        async Task<Dictionary<string,ProjectMemoryWire.Entry>> Snapshot(string? id)
        {
            if(id==null)return new(StringComparer.Ordinal);
            if(snapshots.TryGetValue(id,out var hit)) return hit;
            if(!manifests.TryGetValue(id,out var m))throw new InvalidDataException("Unproven snapshot.");
            if(m.DataId==null)return new(StringComparer.Ordinal);
            if(!await EnabledAsync(db,space,ct))throw new ConsentRevokedException();
            var obj=await dav.GetFileAsync($"{dir}/records/{m.DataId}.bin",WebDavObjectKind.ProjectMemories,ct);
            if(!obj.Success||obj.Content==null)throw new IOException("Cannot read project memory snapshot.");
            var plain=SyncVaultCrypto.DecryptBytes(obj.Content,key,Aad(vault,"records/"+m.DataId));
            if(Hash(plain)!=m.Hash)throw new InvalidDataException("Snapshot does not match commit.");
            return snapshots[id]=ProjectMemoryWire.Decode(plain).ToDictionary(e=>e.Id,StringComparer.Ordinal);
        }
        if(intent!=null)
        {
            if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
            // A not-yet-marked write could still be in progress on another coordinator;
            // revoking the row atomically fences its later BeginHeadWrite.
            if(intent.Sent==0 && intent.Target!=intent.Observed && !manifests.ContainsKey(intent.Target))
            {
                if(!await AbandonUnsentAsync(db,space,intent.Digest,ct))return new("retry",[]);
            }
            else
            {
                var entries=manifests.ContainsKey(intent.Target)?(await Snapshot(intent.Target)).Values.ToArray():null;
                if(intent.Target==intent.Observed && head==intent.Target)
                {
                    if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
                    var check=await dav.GetFileAsync(headPath,WebDavObjectKind.Head,ct);
                    if(!check.Success || check.Content==null || check.ETag!=etag || Encoding.ASCII.GetString(SyncVaultCrypto.DecryptBytes(check.Content,key,Aad(vault,"head")))!=head)return new("remote-changed-during-pull",[]);
                }
                var recovered=await RecoverAsync(db,space,history,entries,ct);
                if(recovered==Recovery.Uncertain && intent.Sent==1 && intent.Observed==head && intent.Target!=head && await FenceAsync(db,dav,space,vault,dir,key,intent,head,etag,head==null?null:manifests[head],ct))return new("rechecking-fence",[]);
                return new(recovered.ToString(),[]);
            }
        }
        var remote=await Snapshot(head);var old=await Snapshot(baseline);
        // v1 never interprets absence or a missing ancestor as an instruction to delete.
        if(old.Any(p=>!remote.TryGetValue(p.Key,out var newer) || newer.ProjectId!=p.Value.ProjectId || p.Value.IsTombstone && !newer.IsTombstone))return new("incomplete-snapshot",[]);
        var result=new Dictionary<string,ProjectMemoryWire.Entry>(remote,StringComparer.Ordinal);
        var stamp=await Clock(db,ct);
        var locals=await db.ProjectContextMemories.AsNoTracking().Where(r=>r.WorkspaceId==null && r.WorkstreamId==null)
            .Select(r=>new{r.Id,r.ProjectId}).Take(4097).ToListAsync(ct);
        if(locals.Count>4096)throw new InvalidDataException("Project memory limit exceeded.");
        bool modified=false;
        foreach(var r in locals)
        {
            var local=await Read(db,space,r.ProjectId,r.Id,ct);
            if(local.Clock!=stamp)return new("retry",[]);
            if(local.Value==null)continue;
            var e=local.Value;
            if(await WrongOwner(db,space,e.Id,e.ProjectId,ct))return new("identity-collision",[]);
            if(remote.TryGetValue(e.Id,out var incoming))
            {
                if(incoming.ProjectId!=e.ProjectId)return new("identity-collision",[]);
                if(Fingerprint(incoming)==Fingerprint(e))continue;
                if(incoming.IsTombstone)continue; // A published tombstone is terminal, even if this device never materialized it.
                if(!old.TryGetValue(e.Id,out var prior))return new("identity-collision",[]);
                var divergent=await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_hold WHERE space={space} AND id={e.Id} AND reason={Diverged}").AnyAsync(ct);
                if(divergent || Fingerprint(incoming)!=Fingerprint(prior))
                {
                    // Remote changed too; defer to exact use-remote/local proof. Equal/ABA
                    // local content still goes through revision-aware CheckEntry during prepare.
                    var proof=new Choice(space,e.ProjectId,e.Id,baseline??"",head??"",stamp,local.Revision,Fingerprint(e),Fingerprint(incoming),e.IsTombstone?AllowedChoice.LocalOnly:AllowedChoice.Both);
                    var approvedLocal=await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM memory_sync_decision WHERE proof={Proof(proof)} AND approved=2").AnyAsync(ct);
                    if(!approvedLocal)continue;

                }
            }
            result[e.Id]=e;modified=true;
        }
        if(await Clock(db,ct)!=stamp || !await EnabledAsync(db,space,ct)) return new("retry",[]);
        if(head==null && !modified)return new("empty",[]);
        var target=modified?Guid.NewGuid().ToString("N"):head!;
        var b=new Batch(baseline,head,target,stamp,result.Values.ToArray());
        var prepared=await PrepareAsync(db,space,b,history,ct);
        if(prepared.Status!=PrepareResult.Ready)return new(prepared.Status.ToString(),prepared.Conflicts);
        if(!modified)
        {
            if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
            var again=await dav.GetFileAsync(headPath,WebDavObjectKind.Head,ct);
            if(!again.Success || again.Content==null || again.ETag!=etag || Encoding.ASCII.GetString(SyncVaultCrypto.DecryptBytes(again.Content,key,Aad(vault,"head")))!=head)return new("remote-changed-during-pull",[]);
            return new(await FinalizeAsync(db,space,b,target,ct)?"applied":"retry",[]);
        }
        var digest=PlanHash(b);async Task<bool> Gate(bool isHead)
        {
            if(await AuthorizeWriteAsync(db,space,digest,isHead,ct,isHead?etag??"*":null))return true;
            await AbandonUnsentAsync(db,space,digest,ct);return false;
        }
        foreach(var segment in new[]{dir+"/records",dir+"/commits"})
        {
            if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
            if(!await dav.CreateDirectoryAsync(segment,ct))throw new IOException("Cannot create project memory directory.");
        }
        var payload=Encode(result.Values);
        var encrypted=SyncVaultCrypto.EncryptBytes(payload,key,Aad(vault,"records/"+target));
        var manifestBytes=SyncVaultCrypto.EncryptBytes(SerializeManifest(new(head,Hash(payload),target,false)),key,Aad(vault,"commit/"+target));
        var newHead=SyncVaultCrypto.EncryptBytes(Encoding.ASCII.GetBytes(target),key,Aad(vault,"head"));
        if(!await Gate(false))return new("write-gate-closed",[]);
        if(!(await dav.PutFileAsync($"{dir}/records/{target}.bin",encrypted,ifNoneMatch:true,cancellationToken:ct)).Success)throw new IOException("Cannot write immutable snapshot.");
        if(!await Gate(false))return new("write-gate-closed",[]);
        if(!(await dav.PutFileAsync($"{dir}/commits/{target}.bin",manifestBytes,ifNoneMatch:true,cancellationToken:ct)).Success)throw new IOException("Cannot write immutable manifest.");
        if(!await Gate(true))return new("write-gate-closed",[]);
        var advance=await dav.PutFileAsync(headPath,newHead,ifMatchETag:etag,ifNoneMatch:head==null,cancellationToken:ct);
        if(!advance.Success)return new("publication-needs-reconciliation",[]);
        if(!await EnabledAsync(db,space,ct))return new("disabled",[]);
        return new(await FinalizeAsync(db,space,b,target,ct)?"applied":"publication-needs-reconciliation",[]);
    }
}
