using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

internal static partial class ProjectMemoryLocal
{
    internal sealed record Fence(string Id,string? Parent,string Condition,string Digest);
    // Fence only against the ORIGINAL strong write precondition, never a newer ETag bearing the same body.
    static async Task<Fence?> FencePlan(GatewayDbContext db,string space,Intent expected,string? observed,string? etag,CancellationToken ct)
    {
        var condition=etag??"*";await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(!await EnabledAsync(db,space,ct) || await InspectIntentAsync(db,space,ct)!=expected || expected.Sent!=1 ||
           expected.Target==observed || expected.Observed!=observed || condition!=expected.Condition)return null;
        var id=Guid.NewGuid().ToString("N");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO memory_sync_fence VALUES({space},{id},{observed},{condition},{expected.Digest})",ct);
        var f=await db.Database.SqlQuery<Fence>($"SELECT id AS Id,parent AS Parent,condition AS Condition,digest AS Digest FROM memory_sync_fence WHERE space={space}").SingleAsync(ct);
        if(f.Parent!=observed || f.Condition!=condition || f.Digest!=expected.Digest) return null;
        await tx.CommitAsync(ct);return f;
    }
    static async Task<bool> FenceAsync(GatewayDbContext db,WebDavSyncTransport dav,string space,string vault,string dir,byte[] key,
        Intent i,string? head,string? etag,Manifest? origin,CancellationToken ct)
    {
        var f=await FencePlan(db,space,i,head,etag,ct);if(f==null)return false;
        var info=new Manifest(head,origin?.Hash??Hash(Encode([])),origin?.DataId,true);
        var raw=SerializeManifest(info);var manifestPath=$"{dir}/commits/{f.Id}.bin";
        if(!await EnabledAsync(db,space,ct))return false;
        var upload=await dav.PutFileAsync(manifestPath,SyncVaultCrypto.EncryptBytes(raw,key,Aad(vault,"commit/"+f.Id)),ifNoneMatch:true,cancellationToken:ct);
        if(!upload.Success)
        {
            if(upload.StatusCode!=HttpStatusCode.PreconditionFailed)return false;
            if(!await EnabledAsync(db,space,ct))return false;
            var existing=await dav.GetFileAsync(manifestPath,WebDavObjectKind.Head,ct);
            if(!existing.Success || existing.Content==null || ParseManifest(SyncVaultCrypto.DecryptBytes(existing.Content,key,Aad(vault,"commit/"+f.Id)))!=info)return false;
        }
        // Gated no-op: references ONLY an already-published body, or explicit empty state.
        var framed=SyncVaultCrypto.EncryptBytes(Encoding.ASCII.GetBytes(f.Id),key,Aad(vault,"head"));
        if(await FencePlan(db,space,i,head,etag,ct)!=f)return false;
        _=await dav.PutFileAsync(dir+"/head.bin",framed,ifMatchETag:etag,ifNoneMatch:head==null,cancellationToken:ct);
        // Even a 2xx is not proof by itself. Re-read authenticated HEAD/ancestry next cycle.
        return true;
    }
}
