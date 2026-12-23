using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Store=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;
using Gate=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutConsent;

namespace LLMGateway.Infrastructure.Sync;

// Offline transport integration only: a verified synthetic vault & injected HTTP handler required.
// No registration, live HTTP fallback, real account, credential lookup or provider configuration writes.
internal sealed class WebDavKeyLayoutJournal : IDisposable
{
    private const int MaxSlots=40;
    private readonly Gate gate;
    internal Store.Scope Scope {get;}
    private readonly WebDavSyncTransport dav;
    private readonly byte[] key;
    private readonly string dir;
    private static readonly JsonSerializerOptions Strict=new(){
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,AllowDuplicateProperties=false,
        RespectRequiredConstructorParameters=true,RespectNullableAnnotations=true,MaxDepth=8};
    private sealed record Manifest(int Version,string Attempt,string? Parent,Store.Item[] Rows);
    internal sealed record Ledger(int Version,string Scope,Guid Device,string AuthorizationGeneration,string? Remote,string? Local,
        string? Pending,string? PendingLocal,bool UnknownHistory,string? ApprovedLocal);
    private sealed record Remote(string? Id,string? Tag,Manifest? Manifest);
    internal sealed record Result(string Status,IReadOnlyList<Store.Item> Local,IReadOnlyList<Store.Item> Remote);

    internal WebDavKeyLayoutJournal(Gate gate,string syntheticAddress,string actualAccount,VaultHeader vault,
        string syntheticPassphrase,HttpMessageHandler mock)
    {
        var uri=new Uri(syntheticAddress);ArgumentNullException.ThrowIfNull(mock);
        if(!uri.Host.EndsWith(".invalid",StringComparison.OrdinalIgnoreCase) || uri.Scheme!="https")
            throw new InvalidOperationException("Synthetic mock scope required.");
        // Do not silently normalize credentials differently from the HTTP authentication identity.
        if(actualAccount!=actualAccount.Trim())throw new ArgumentException("Ambiguous account spelling.");
        var space=LLMGateway.Core.Sync.SyncScopePolicy.ValidateSpaceId(vault.SpaceId);
        key=SyncVaultCrypto.UnlockDataKey(vault,syntheticPassphrase);
        Scope=Store.Scope.FromVerifiedIdentity(syntheticAddress,actualAccount,Hash(JsonSerializer.SerializeToUtf8Bytes(vault)));
        this.gate=gate;dav=new WebDavSyncTransport(syntheticAddress,actualAccount,"synthetic-only",mock);
        dir=$"LLMGateway/{space}/extensions/{Store.Extension}";
    }
    private static bool HashId(string? s)=>s is {Length:64} && s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string Hash(byte[] b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private byte[] Aad(string path)=>Encoding.UTF8.GetBytes($"{Scope.Id}/{dir}/{path}");
    private static bool Strong(string? tag)=>EntityTagHeaderValue.TryParse(tag,out var e) && !e.IsWeak && e.Tag!="*";
    private static bool ValidIdentifier(string s,int max)=>s is {Length:>0} && s.Length<=max && s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static void Validate(Manifest m)
    {
        if(m.Version!=1 || !Guid.TryParseExact(m.Attempt,"N",out _) || m.Parent!=null && !HashId(m.Parent) ||
           m.Rows is not {Length:>0 and <=MaxSlots} || m.Rows.Any(r=>r==null ||
               !ValidIdentifier(r.Provider,128)||!ValidIdentifier(r.Slot,64)||r.SuggestedOrder is <0 or >65535) ||
           !m.Rows.Select(r=>r.Slot).SequenceEqual(m.Rows.Select(r=>r.Slot).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Invalid or non-canonical layout manifest.");
    }
    private Task<WebDavFileResponse> Get(string path,WebDavObjectKind kind,Gate.Lease l,CancellationToken ct)=>
        gate.Admit(Scope,l,()=>dav.GetFileAsync(dir+"/"+path,kind,ct));
    private async Task<Remote> Read(Gate.Lease l,CancellationToken ct)
    {
        var h=await Get("head.bin",WebDavObjectKind.Head,l,ct);
        if(h.StatusCode==HttpStatusCode.NotFound)return new(null,null,null);
        if(!h.Success||h.Content==null||!Strong(h.ETag))throw new IOException("Cannot verify layout head and strong ETag.");
        var id=Encoding.ASCII.GetString(SyncVaultCrypto.DecryptBytes(h.Content,key,Aad("head.bin")));
        if(!HashId(id))throw new InvalidDataException("Invalid layout head.");
        var path=$"commits/{id}.bin";
        var obj=await Get(path,WebDavObjectKind.Preferences,l,ct);
        if(!obj.Success||obj.Content==null)throw new IOException("Referenced layout manifest is missing.");
        var bytes=SyncVaultCrypto.DecryptBytes(obj.Content,key,Aad(path));
        if(Hash(bytes)!=id)throw new InvalidDataException("Layout manifest ID mismatch.");
        var m=JsonSerializer.Deserialize<Manifest>(bytes,Strict)??throw new InvalidDataException();
        Validate(m);return new(id,h.ETag,m);
    }

    internal static string SeedLedger(Gate.Lease l)=>JsonSerializer.Serialize(new Ledger(1,l.Database.Grant.Space,
        l.Installation,l.Database.Grant.Generation,null,l.Database.Head,null,null,l.Database.Head!=null,null));
    private Ledger ParseLedger(string raw,Gate.Lease l)
    {
        var j=JsonSerializer.Deserialize<Ledger>(raw,Strict)??throw new InvalidDataException("Invalid receipt.");
        if(j.Version!=1||j.Scope!=Scope.Id||j.Device!=l.Installation||
           new[]{j.Remote,j.Local,j.Pending,j.PendingLocal,j.ApprovedLocal}.Any(x=>x!=null&&!HashId(x)) ||
           (j.Pending==null)!=(j.PendingLocal==null))
            throw new InvalidDataException("Layout receipt belongs to a different installation or scope.");
        return j;
    }
    // Separate user decision bound to the exact preview, verified scope, effective grant and head.
    // Not exposed to production. Unknown local history / in-flight receipts cannot be approved here.
    internal void ConfirmPublication(Gate.Lease shownGrant,string shownHead)
    {
        if(shownGrant.Database.Head!=shownHead||!HashId(shownHead))throw new InvalidOperationException("Stale layout preview.");
        var raw=gate.Ledger(Scope,shownGrant)??throw new InvalidOperationException("Layout history is unknown.");
        var j=ParseLedger(raw,shownGrant);
        if(j.UnknownHistory || j.Pending!=null || j.Local==shownHead || j.AuthorizationGeneration!=shownGrant.Database.Grant.Generation)
            throw new InvalidOperationException("Publication requires a new edit against known history.");
        gate.CompareLedger(Scope,shownGrant,raw,JsonSerializer.Serialize(j with{ApprovedLocal=shownHead}));
    }
    internal async Task<Result> Cycle(CancellationToken ct=default)
    {
        var l=gate.Current(Scope);
        if(l==null)return new("off",[],[]);
        var state=gate.Snapshot(Scope,l);var rows=state.UnboundTemplates.ToArray();
        string? raw=gate.Ledger(Scope,l);
        if(raw==null)return new("journal-missing",rows,[]);
        var j=ParseLedger(raw,l);
        void Save(Ledger next){var encoded=JsonSerializer.Serialize(next);gate.CompareLedger(Scope,l,raw,encoded);raw=encoded;j=next;}
        // Re-consenting after restoration is not a request to publish the restored data. Never discard
        // an earlier pending receipt or silently rebaseline the older local head under a new grant.
        if(j.AuthorizationGeneration!=l.Database.Grant.Generation)return new("review-after-reconsent",rows,[]);
        if(j.UnknownHistory)return new("review-unknown-local-history",rows,[]);
        if(j.Pending==null)
        {
            // An authenticated base vault is a prerequisite. Create each extension parent in order.
            // A 409 from ANY MKCOL, or a subsequent GET 409, is never treated as empty/404.
            foreach(var folder in new[]{dir[..dir.LastIndexOf('/')],dir,dir+"/commits"})
                if(!await gate.Admit(Scope,l,()=>dav.CreateDirectoryAsync(folder,ct)))throw new IOException("Layout collection unavailable.");
        }
        var remote=await Read(l,ct);
        var other=remote.Manifest?.Rows??[];
        Result Done(string s){gate.Admit(Scope,l,()=>true);return new(s,rows,other);}
        if(j.Pending!=null)
        {
            // Read-only recovery, never repeat an ambiguous CAS. An edit after capture or a branch
            // advance demands a decision; it is not evidence that the previous write failed.
            if(remote.Id==j.Pending && remote.Manifest?.Parent==j.Remote && state.Head==j.PendingLocal &&
               rows.SequenceEqual(other))
            {
                Save(j with{Remote=remote.Id,Local=state.Head,Pending=null,PendingLocal=null,ApprovedLocal=null});return Done("recovered");
            }
            return Done(remote.Id==j.Remote?"pending-unknown":"conflict-pending");
        }
        bool localChanged=state.Head!=j.Local, remoteChanged=remote.Id!=j.Remote;
        if(!localChanged&&!remoteChanged)return Done("current");
        if(localChanged&&remoteChanged)return Done("conflict");
        if(remoteChanged)
        {
            if(remote.Id==null || rows.Length!=0 && remote.Manifest!.Parent!=j.Remote ||
               j.Remote!=null && remote.Manifest!.Parent!=j.Remote ||
               rows.Any(r=>!other.Any(o=>o.Slot==r.Slot && o.Provider==r.Provider)))
                return Done("conflict");
            // Full signed-in-vault collection, including tombstones; omission is not a deletion.
            var confirmed=await Read(l,ct);
            if(confirmed.Id!=remote.Id || confirmed.Tag!=remote.Tag)
                return new("conflict",rows,confirmed.Manifest?.Rows??[]);
            l=gate.Apply(Scope,l,new(Scope.Id,state.Head,other));
            Save(j with{Remote=remote.Id,Local=l.Database.Head,ApprovedLocal=null});
            return new("pulled",other,other);
        }
        if(state.Head==null || rows.Length==0 || rows.Length>MaxSlots ||
           other.Any(o=>!rows.Any(r=>r.Slot==o.Slot && r.Provider==o.Provider)))
            return Done("conflict");
        // A nonempty local head or fresh authorization is NOT publication intent. In particular,
        // a remote pull not yet acknowledged in the ledger can never masquerade as a user edit.
        if(j.ApprovedLocal!=state.Head)return Done("awaiting-publication-confirmation");
        var manifest=new Manifest(1,Guid.NewGuid().ToString("N"),remote.Id,rows);
        Validate(manifest);
        var plain=JsonSerializer.SerializeToUtf8Bytes(manifest,Strict);
        if(plain.Length+SyncVaultCrypto.EncryptedPayloadOverheadBytes>WebDavSyncTransport.MaximumVaultBytes)
            throw new InvalidDataException("Layout manifest too large.");
        var id=Hash(plain);var objectPath=$"commits/{id}.bin";
        Save(j with{Pending=id,PendingLocal=state.Head}); // durable before the FIRST remote PUT
        var objectPut=await gate.Admit(Scope,l,()=>dav.PutFileAsync(dir+"/"+objectPath,
            SyncVaultCrypto.EncryptBytes(plain,key,Aad(objectPath)),ifNoneMatch:true,cancellationToken:ct));
        if(!objectPut.Success)return Done("pending-unknown");
        var put=await gate.Admit(Scope,l,()=>dav.PutFileAsync(dir+"/head.bin",
            SyncVaultCrypto.EncryptBytes(Encoding.ASCII.GetBytes(id),key,Aad("head.bin")),remote.Tag,
            ifNoneMatch:remote.Tag==null,cancellationToken:ct));
        if(!put.Success)
        {
            if(put.StatusCode!=HttpStatusCode.PreconditionFailed)return Done("pending-unknown");
            var winner=await Read(l,ct);
            return new("conflict-pending",rows,winner.Manifest?.Rows??[]);
        }
        var observed=await Read(l,ct);
        if(observed.Id!=id||!rows.SequenceEqual(observed.Manifest!.Rows))return Done("conflict-pending");
        Save(j with{Remote=id,Local=state.Head,Pending=null,PendingLocal=null,ApprovedLocal=null});
        return new("published",rows,rows);
    }
    public void Dispose(){dav.Dispose();CryptographicOperations.ZeroMemory(key);}
}
