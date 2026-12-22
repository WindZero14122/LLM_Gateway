using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http.Headers;
using System.Text;
using System.Security.Cryptography;
using LLMGateway.Core.Sync;
using Store=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Infrastructure.Sync;

// Not registered with the scheduler. Only a new explicit device enrollment can create this
// record; its inputs are typed values from enrollment, never imported ordinary sync settings.
internal sealed class WebDavKeyLayoutFixedGrant(KeyLayoutWitness installation)
{
    private const string Cell="key-layout-fixed-download/v1";
    private static readonly JsonSerializerOptions Strict=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties=false,RespectRequiredConstructorParameters=true,RespectNullableAnnotations=true,MaxDepth=8};
    internal sealed record Lease(Guid Device,Guid Generation,string Scope,string Space);
    // Deliberately not a record: diagnostics must not acquire generated ToString() with secrets.
    private sealed class Entry
    {
        public required Evidence Evidence{get;set;}
        public required string Domain{get;init;}
        public required Lease Lease{get;init;}
        public required string Address{get;init;}
        public required string User{get;init;}
        public required string Password{get;init;}
        public required string Passphrase{get;init;}
        public required string VaultFingerprint{get;init;}
    }
    internal sealed record LocalPair(string Provider,string Slot);
    private sealed record Evidence(LocalPair[] Pairs,string? LastObserved,Guid Ticket,bool Quarantined);
    private static bool Id(string? s)=>s is {Length:32}&&Guid.TryParseExact(s,"N",out var id)&&id!=Guid.Empty&&id.ToString("N")==s;
    // An observation is NOT a trusted current baseline. No automatic read/apply path exists.
    private readonly Guid instance=Guid.NewGuid();
    private static bool Hash(string? s)=>s is {Length:64} && s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Secret(string? s)=>s is {Length:>0 and <=4096} && !s.Any(char.IsControl);
    private static string Scope(string address,string user,string space,string fingerprint)
    {
        if(!Uri.TryCreate(address,UriKind.Absolute,out var u)||u.Scheme!="https"||u.UserInfo!=""||u.Query!=""||u.Fragment!=""||
            address!=u.AbsoluteUri||!address.EndsWith('/')||address.Contains('%')||address.Contains('\\')||u.AbsolutePath.Contains("//")||
            string.IsNullOrWhiteSpace(user)||user!=user.Trim()||user.Contains(':')||!Hash(fingerprint)||SyncScopePolicy.ValidateSpaceId(space)!=space)
            throw new InvalidDataException("Invalid fixed download destination.");
        return Store.Scope.FromVerifiedIdentity(address,user,fingerprint).Id;
    }
    internal Lease Enroll(string address,string user,string newlyEnteredPassword,string space,string vaultFingerprint,string newlyEnteredPassphrase)
    {
        var scope=Scope(address,user,space,vaultFingerprint);
        if(!Secret(newlyEnteredPassword)||!Secret(newlyEnteredPassphrase))throw new InvalidDataException("Explicit independent credentials required.");
        var lease=new Lease(installation.Installation,Guid.NewGuid(),scope,space);
        var entry=new Entry{Evidence=new([],null,Guid.Empty,false),Domain=Cell,Lease=lease,Address=address,User=user,Password=newlyEnteredPassword,
            Passphrase=newlyEnteredPassphrase,VaultFingerprint=vaultFingerprint};
        return installation.Locked(true,c=>{c.Write(Cell,JsonSerializer.Serialize(entry));pending=null;return lease;},lease);
    }
    internal void Revoke()=>installation.Locked(false,c=>{c.Write(Cell,null);pending=null;return true;},false);
    private T Access<T>(Lease expected,Func<Entry,KeyLayoutWitness.Cell,T> admitted)
    {
        return installation.Locked<Func<T>?>(false,c=>{
            if(c.Read(Cell) is not {} text)return null;
            var e=JsonSerializer.Deserialize<Entry>(text,Strict);
            if(e==null||e.Domain!=Cell||e.Lease!=expected||expected.Device!=installation.Installation||expected.Generation==Guid.Empty||
                !Secret(e.Password)||!Secret(e.Passphrase)||Scope(e.Address,e.User,expected.Space,e.VaultFingerprint)!=expected.Scope)return null;
            if(e.Evidence is not {} w||w.Quarantined||w.Pairs is not {Length:<=1024}||w.LastObserved!=null&&!Hash(w.LastObserved)||
                w.Pairs.Any(p=>p==null||!Id(p.Provider)||!Id(p.Slot))||w.Pairs.Distinct().Count()!=w.Pairs.Length)throw new InvalidDataException("Invalid protected local evidence.");
            var result=admitted(e,c);return ()=>result;
        },null) is {} get ? get() : throw new InvalidOperationException("No current fixed download grant.");
    }
    private T Checked<T>(Lease l,Func<Entry,T> f)=>Access(l,(e,c)=>f(e));
    internal bool IsCurrent(Lease l)=>Checked(l,_=>true);
    private static void Save(Entry e,KeyLayoutWitness.Cell c)=>c.Write(Cell,JsonSerializer.Serialize(e));
    internal LocalPair AllocateLocalPair(Lease l)=>Access(l,(e,c)=>{
        if(e.Evidence.Pairs.Length>=1024)throw new InvalidOperationException();
        // Neither caller nor remote supplies these IDs. No provider/API credential is consulted.
        var pair=new LocalPair(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"));
        e.Evidence=e.Evidence with{Pairs=[..e.Evidence.Pairs,pair],Ticket=Guid.Empty};Save(e,c);return pair;
    });
    internal Guid BeginManualObservation(Lease l)=>Access(l,(e,c)=>{
        pending=null;var ticket=Guid.NewGuid();e.Evidence=e.Evidence with{Ticket=ticket};Save(e,c);return ticket;
    });
    // Only the actor that has just verified the current head can emit a one-shot callback,
    // under the same installation lock as local revoke/re-enrollment. No display data or raw
    // remote identifier is stored in the handle; copied handles cannot revive spent tickets.
    internal sealed record Handle(Guid Instance,Lease Lease,Guid Ticket,Guid Revision,string Digest);
    internal sealed record LocalSuggestion(int LocalSlotNumber,int? SuggestedOrder);
    internal sealed record Display(bool UnverifiedHistory,IReadOnlyList<LocalSuggestion> Suggestions);
    internal bool PresentManual(Handle h,Action<Display> present)=>Access(h.Lease,(e,c)=>{
        if(h.Instance!=instance||h.Ticket==Guid.Empty||e.Evidence.Ticket!=h.Ticket||e.Evidence.LastObserved!=h.Digest||
           pending is not {} p||p.Handle!=h)throw new InvalidOperationException("Stale preview.");
        e.Evidence=e.Evidence with{Ticket=Guid.Empty};Save(e,c);pending=null;
        present(new(true,Array.AsReadOnly(p.Rows)));return true;
    });
    private (Handle Handle,LocalSuggestion[] Rows)? pending;
    private sealed class Admission(WebDavKeyLayoutFixedGrant owner,Lease lease):WebDavKeyLayoutLoopbackProof.IContext
    {
        public T Checked<T>(Guid generation,Func<T> action)=>generation==lease.Generation?
            owner.Checked(lease,_=>action()):throw new InvalidOperationException("Stale grant.");
    }
    // Test-volume client only. Does not register a scheduler, accept redirects, write remotely,
    // process remote provider settings, or modify the local journal. Missing journal => preview only.
    internal async Task<bool> PresentManualLoopback(Lease lease,Action<Display> present,
        System.Security.Cryptography.X509Certificates.X509Certificate2 fixtureRoot,CancellationToken ct)
    {
        var ticket=BeginManualObservation(lease);
        var e=Checked(lease,stored=>stored);
        var address=new Uri(e.Address);var admission=new Admission(this,lease);Handle? preview=null;
        var scope=await WebDavKeyLayoutLoopbackProof.Verify(address,e.User,e.Password,lease.Space,e.Passphrase,
            e.VaultFingerprint,lease.Generation,admission,fixtureRoot,ct,verifiedLoopbackRead:async (http,auth,vault)=>{
                var path=new Uri(address,$"LLMGateway/{lease.Space}/extensions/{Store.Extension}/download-authority-v1.bin");
                using var req=new HttpRequestMessage(HttpMethod.Get,path);
                req.Headers.Authorization=auth;
                req.Headers.CacheControl=new(){NoCache=true,NoStore=true};
                using var response=await admission.Checked(lease.Generation,()=>http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct));
                if(response.StatusCode!=System.Net.HttpStatusCode.OK||response.Headers.ETag is not {} tag||tag.IsWeak||
                    response.Headers.Age>TimeSpan.Zero||response.Content.Headers.ContentLength>262144)throw new InvalidDataException("Unqualified authority head.");
                await response.Content.LoadIntoBufferAsync(262144,ct);
                preview=InspectManual(lease,ticket,vault,await response.Content.ReadAsByteArrayAsync(ct),tag.ToString());
            });
        return scope?.Id==lease.Scope && preview!=null && PresentManual(preview,present);
    }
    // Authenticated transport must supply the current combined head and vault key. No network
    // action, DB mutation or scheduler enrollment here. Preview is NEVER proof for auto-apply.
    internal sealed record Permit(Guid Device,Guid Generation,bool Revoked);
    internal sealed record Receipt(Guid Operation,Guid Device,Guid Generation,string Parent,string Payload);
    internal sealed record Head(int Version,string Scope,string Space,Guid Revision,string? Parent,Permit[] Permits,Store.Item[] Templates,Receipt[] Receipts);
    internal Handle InspectManual(Lease lease,Guid ticket,VaultHeader verifiedHeader,byte[] encrypted,string etag)
    {
        return Access(lease,(e,c)=>{
            if(ticket==Guid.Empty||e.Evidence.Ticket!=ticket)throw new InvalidOperationException("Obsolete manual request.");
            // Consume the network-attempt ticket even when authentication or schema validation
            // fails. Never let an earlier asynchronous response reopen a newer manual request.
            e.Evidence=e.Evidence with{Ticket=Guid.Empty};Save(e,c);
            var observed=e.Evidence.LastObserved;
            if(verifiedHeader.SpaceId!=lease.Space||Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(verifiedHeader)))!=e.VaultFingerprint||encrypted.Length is <1 or >262144||
                !EntityTagHeaderValue.TryParse(etag,out var tag)||tag.IsWeak||tag.Tag=="*"||tag.Tag=="\"\"")throw new InvalidDataException("Unproven remote head.");
            var aad=Encoding.UTF8.GetBytes(Cell+"/"+lease.Scope+"/"+lease.Space+"/head");
            var key=SyncVaultCrypto.UnlockDataKey(verifiedHeader,e.Passphrase); byte[] bytes;
            try{bytes=SyncVaultCrypto.DecryptBytes(encrypted,key,aad);}finally{CryptographicOperations.ZeroMemory(key);}
            try{
                var h=JsonSerializer.Deserialize<Head>(bytes,Strict);
                var digest=Convert.ToHexStringLower(SHA256.HashData(bytes));
                if(h==null||h.Version!=1||h.Revision==Guid.Empty||h.Scope!=lease.Scope||h.Space!=lease.Space||
                    h.Parent!=null&&!Hash(h.Parent)||observed!=null&&observed!=digest&&observed!=h.Parent||
                    h.Permits is not {Length:>0 and <=256}||h.Permits.Any(p=>p==null||p.Device==Guid.Empty||p.Generation==Guid.Empty)||
                    h.Permits.Select(p=>p.Device).Distinct().Count()!=h.Permits.Length||
                    h.Receipts is not {Length:0}||
                    !h.Permits.Contains(new Permit(lease.Device,lease.Generation,false))||h.Templates is not {Length:<=1024}||
                    h.Templates.Any(r=>r==null||!e.Evidence.Pairs.Contains(new(r.Provider,r.Slot))||r.SuggestedOrder is <0 or >65535)||
                    !h.Templates.Select(r=>r.Slot).SequenceEqual(h.Templates.Select(r=>r.Slot).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
                {
                    // A once-observed revocation, conflicting branch, unrecognized receipt or
                    // invalid template cannot be undone by replaying a former remote head.
                    e.Evidence=e.Evidence with{Quarantined=true,Ticket=Guid.Empty};Save(e,c);pending=null;
                    throw new InvalidDataException("Remote head is not authorized for this preview.");
                }
                var handle=new Handle(instance,lease,Guid.NewGuid(),h.Revision,digest);
                e.Evidence=e.Evidence with{LastObserved=digest,Ticket=handle.Ticket};Save(e,c);
                pending=(handle,h.Templates.Select(r=>new LocalSuggestion(1+Array.IndexOf(e.Evidence.Pairs,new LocalPair(r.Provider,r.Slot)),r.SuggestedOrder)).ToArray());
                return handle;
            }finally{CryptographicOperations.ZeroMemory(bytes);}
        });
    }
}
