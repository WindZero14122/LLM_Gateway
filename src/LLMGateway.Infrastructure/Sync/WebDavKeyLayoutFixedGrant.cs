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
internal sealed partial class WebDavKeyLayoutFixedGrant(KeyLayoutWitness installation)
{
    private const string Cell="key-layout-fixed-download/v1";
    private static readonly JsonSerializerOptions Strict=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties=false,RespectRequiredConstructorParameters=true,RespectNullableAnnotations=true,MaxDepth=8};
    internal sealed record Lease(Guid Device,Guid Generation,string Scope,string Space);
    // Deliberately not a record: diagnostics must not acquire generated ToString() with secrets.
    private sealed class Entry
    {
        public PublisherState? Publishing{get;set;}
        public PeerTrust? TrustedPublisher{get;set;}
        public InboxState? Inbox{get;set;}
        public LocalPair[] PairedForInbox{get;set;}=[];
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
    private sealed record Evidence(LocalPair[] Pairs,string? LastObserved,Guid Ticket,bool Quarantined,string? PrefixHash=null);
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
    internal static void ValidateEnrollmentInputs(string address, string user, string newlyEnteredPassword, string space, string vaultFingerprint, string newlyEnteredPassphrase)
    {
        _ = Scope(address, user, space, vaultFingerprint);
        if (!Secret(newlyEnteredPassword) || !Secret(newlyEnteredPassphrase))
            throw new InvalidDataException("Explicit independent credentials required.");
    }
    internal Lease Enroll(string address,string user,string newlyEnteredPassword,string space,string vaultFingerprint,string newlyEnteredPassphrase)
    {
        var scope=Scope(address,user,space,vaultFingerprint);
        if(!Secret(newlyEnteredPassword)||!Secret(newlyEnteredPassphrase))throw new InvalidDataException("Explicit independent credentials required.");
        var lease=new Lease(installation.Installation,Guid.NewGuid(),scope,space);
        var entry=new Entry{Evidence=new([],null,Guid.Empty,false),Domain=Cell,Lease=lease,Address=address,User=user,Password=newlyEnteredPassword,
            Passphrase=newlyEnteredPassphrase,VaultFingerprint=vaultFingerprint};
        return installation.Locked(true,c=>{c.Write(Cell,JsonSerializer.Serialize(entry));pending=null;InvalidateBindings(installation.Installation);return lease;},lease);
    }
    internal void Revoke()=>installation.Locked(false,c=>{c.Write(Cell,null);pending=null;InvalidateBindings(installation.Installation);return true;},false);
    private Entry? ReadValidated(KeyLayoutWitness.Cell c)
    {
        if(c.Read(Cell) is not {} text)return null;
        var e=JsonSerializer.Deserialize<Entry>(text,Strict);
        if(e==null||e.Domain!=Cell||e.Lease.Device!=installation.Installation||e.Lease.Generation==Guid.Empty||
            !Secret(e.Password)||!Secret(e.Passphrase)||Scope(e.Address,e.User,e.Lease.Space,e.VaultFingerprint)!=e.Lease.Scope)return null;
        if(e.Evidence is not {} w||w.Quarantined||w.Pairs is not {Length:<=1024}||w.LastObserved!=null&&!Hash(w.LastObserved)||
            w.Pairs.Any(p=>p==null||!Id(p.Provider)||!Id(p.Slot))||w.Pairs.Distinct().Count()!=w.Pairs.Length)
            throw new InvalidDataException("Invalid protected local evidence.");
        return e;
    }
    private T Access<T>(Lease expected,Func<Entry,KeyLayoutWitness.Cell,T> admitted)
    {
        return installation.Locked<Func<T>?>(false,c=>{
            if(ReadValidated(c) is not {} e||e.Lease!=expected)return null;
            var result=admitted(e,c);return ()=>result;
        },null) is {} get ? get() : throw new InvalidOperationException("No current fixed download grant.");
    }    private T Checked<T>(Lease l,Func<Entry,T> f)=>Access(l,(e,c)=>f(e));
    internal async Task<T> WithVerifiedVaultAsync<T>(Lease lease, IWebDavKeyLayoutTransport transport, Func<VaultHeader, T> useVault, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var e = Checked(lease, stored => stored);
        var address = new Uri(e.Address);
        var admission = new Admission(this, lease, null, Guid.Empty);
        T result = default!;
        var scope = await transport.VerifyAsync(address, e.User, e.Password, lease.Space, e.Passphrase,
            e.VaultFingerprint, lease.Generation, admission, deadline.Token,
            verifiedOperation: (_, _, vault) =>
            {
                result = useVault(vault);
                return Task.CompletedTask;
            });
        if (scope?.Id != lease.Scope)
            throw new InvalidOperationException("Fixed vault verification failed.");
        return result;
    }
    internal Lease? RecoverExistingLease()
    {
        try
        {
            return installation.Locked<Lease?>(false, c => ReadValidated(c)?.Lease, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or CryptographicException or FormatException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }
    internal bool HasActivePublisher(Lease lease) => Access(lease, (e, _) => e.Publishing is { Reader: not null });
    internal bool IsInboxAutoEnabled(Lease lease) => RecoverExistingInboxGrant() is { } g && g.Lease == lease;
    internal bool IsCurrent(Lease l)=>Checked(l,_=>true);
    private static void Save(Entry e,KeyLayoutWitness.Cell c)=>c.Write(Cell,JsonSerializer.Serialize(e));
    internal LocalPair AllocateLocalPair(Lease l)=>Access(l,(e,c)=>{
        if(e.Evidence.Pairs.Length>=1024)throw new InvalidOperationException();
        // Neither caller nor remote supplies these IDs. No provider/API credential is consulted.
        var pair=new LocalPair(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"));
        e.Evidence=e.Evidence with{Pairs=[..e.Evidence.Pairs,pair],Ticket=Guid.Empty};Save(e,c);return pair;
    });
    internal Guid BeginManualObservation(Lease l)=>Access(l,(e,c)=>{
        pending=null;if(e.Inbox is {} box)e.Inbox=box with{Queued=null};InvalidateBindings(installation.Installation);var ticket=Guid.NewGuid();e.Evidence=e.Evidence with{Ticket=ticket};Save(e,c);return ticket;
    });
    // Only the actor that has just verified the current head can emit a one-shot callback,
    // under the same installation lock as local revoke/re-enrollment. No display data or raw
    // remote identifier is stored in the handle; copied handles cannot revive spent tickets.
    internal sealed record Handle(Guid Instance,Lease Lease,Guid Ticket,Guid Revision,string Digest);
    internal sealed record LocalSuggestion(int LocalSlotNumber,int? SuggestedOrder);
    internal readonly ref struct Display(bool unverified,LocalSuggestion[] suggestions) {
        internal bool UnverifiedHistory=>unverified;internal ReadOnlySpan<LocalSuggestion> Suggestions=>suggestions; }
    internal delegate void Paint(Display view);
    internal bool PresentManual(Handle h,Paint present)=>Access(h.Lease,(e,c)=>{
        if(h.Instance!=instance||h.Ticket==Guid.Empty||e.Evidence.Ticket!=h.Ticket||e.Evidence.LastObserved!=h.Digest||
           pending is not {} p||p.Handle!=h)throw new InvalidOperationException("Stale preview.");
        e.Evidence=e.Evidence with{Ticket=Guid.Empty};Save(e,c);pending=null;
        present(new(true,p.Rows));return true;
    });
    private (Handle Handle,LocalSuggestion[] Rows)? pending;
    private sealed class Admission(WebDavKeyLayoutFixedGrant owner,Lease lease,InboxGrant? auto,Guid cycle):WebDavKeyLayoutLoopbackProof.IContext
    {
        // Start HttpClient.SendAsync itself inside the same installation lock as disable/regrant,
        // not after checking a cached grant. Revocation cannot recall an already-issued request.
        public T Checked<T>(Guid generation,Func<T> start)=>owner.Checked(lease,e=>{
            if(generation!=lease.Generation)throw new InvalidOperationException("Stale grant.");
            if(auto!=null){
                RequireBox(e,auto);
                if(cycle==Guid.Empty||e.Inbox!.InFlight!=cycle||e.Evidence.Ticket!=cycle)
                    throw new InvalidOperationException("Stale automatic read cycle.");
            }
            return start();
        });
        public T Finish<T>(Guid generation,Func<T> result)=>owner.Checked(lease,e=>{
            if(generation!=lease.Generation)throw new InvalidOperationException("Stale grant.");
            // Inspect consumed InFlight while storing the isolated suggestion. No request can be
            // sent through Finish. Recheck auto consent before returning even a content-free result.
            if(auto!=null){RequireBox(e,auto);if(e.Inbox!.InFlight!=null)throw new InvalidOperationException("Incomplete read.");}
            return result();
        });
    }    // Test-volume client only. Does not register a scheduler, accept redirects, write remotely,
    // process remote provider settings, or modify the local journal. Missing journal => preview only.
    private sealed class LoopbackTransport(System.Security.Cryptography.X509Certificates.X509Certificate2 testRoot) : IWebDavKeyLayoutTransport
    {
        public Task<Store.Scope?> VerifyAsync(Uri address, string account, string password, string space, string passphrase,
            string expectedFingerprint, Guid generation, WebDavKeyLayoutLoopbackProof.IContext context, CancellationToken ct,
            Func<HttpClient, AuthenticationHeaderValue, VaultHeader, Task>? verifiedOperation = null)
            => WebDavKeyLayoutLoopbackProof.Verify(address, account, password, space, passphrase, expectedFingerprint,
                generation, context, testRoot, ct, verifiedLoopbackRead: verifiedOperation);
    }
    internal Task<bool> PresentManualLoopback(Lease lease,Paint present,
        System.Security.Cryptography.X509Certificates.X509Certificate2 fixtureRoot,CancellationToken ct)
        => PresentManualAsync(lease, present, ct, new LoopbackTransport(fixtureRoot));
    internal async Task<bool> PresentManualAsync(Lease lease, Paint present, CancellationToken ct, IWebDavKeyLayoutTransport? transport = null)
    {
        if(!IsCurrent(lease))return false;using var gate=installation.HoldInboxRead();
        var handle=await FetchAsync(lease,BeginManualObservation(lease),null,transport??WebDavKeyLayoutHttpsTransport.SystemDefault,ct);
        return handle!=null && PresentManual(handle,present);
    }
    private async Task<Handle?> FetchAsync(Lease lease,Guid ticket,InboxGrant? auto,
        IWebDavKeyLayoutTransport transport,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(15));ct=deadline.Token;
        var e=Checked(lease,stored=>stored);
        Guid? inboxCycle=auto==null?null:ticket;
        var address=new Uri(e.Address);var admission=new Admission(this,lease,auto,ticket);Handle? preview=null;
        var scope=await transport.VerifyAsync(address,e.User,e.Password,lease.Space,e.Passphrase,
            e.VaultFingerprint,lease.Generation,admission,ct,verifiedOperation:async (http,auth,vault)=>{
                var path=new Uri(address,$"LLMGateway/{lease.Space}/extensions/{Store.Extension}/download-authority-v1.bin");
                using var req=new HttpRequestMessage(HttpMethod.Get,path);
                req.Headers.Authorization=auth;
                req.Headers.CacheControl=new(){NoCache=true,NoStore=true};
                using var response=await admission.Checked(lease.Generation,()=>http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct));
                if(response.StatusCode!=System.Net.HttpStatusCode.OK||response.Headers.ETag is not {} tag||tag.IsWeak||
                    response.Headers.Age>TimeSpan.Zero||response.Content.Headers.ContentLength>262144)throw new InvalidDataException("Unqualified authority head.");
                await response.Content.LoadIntoBufferAsync(262144,ct);
                preview=Inspect(lease,ticket,vault,await response.Content.ReadAsByteArrayAsync(ct),tag.ToString(),inboxCycle);
            });
        return scope?.Id==lease.Scope ? preview : null;
    }
    // Authenticated transport must supply the current combined head and vault key. No network
    // action, DB mutation or scheduler enrollment here. Preview is NEVER proof for auto-apply.
    internal sealed record Permit(Guid Device,Guid Generation,bool Revoked);
    internal sealed record Receipt(Guid Operation,Guid Device,Guid Generation,string Parent,string Payload,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? BaseTag=null);
    internal sealed record Head(int Version,string Scope,string Space,Guid Revision,string? Parent,Permit[] Permits,Store.Item[] Templates,Receipt[] Receipts,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] WriterIdentity? Owner=null);
    internal Handle InspectManual(Lease lease,Guid ticket,VaultHeader verifiedHeader,byte[] encrypted,string etag)=>Inspect(lease,ticket,verifiedHeader,encrypted,etag,null);
    private Handle Inspect(Lease lease,Guid ticket,VaultHeader verifiedHeader,byte[] encrypted,string etag,Guid? inboxCycle)
    {
        return Access(lease,(e,c)=>{
            var current=ticket!=Guid.Empty && e.Evidence.Ticket==ticket;
            // Consume the network-attempt ticket even when authentication or schema validation
            // fails. Never let an earlier asynchronous response reopen a newer manual request.
            if(current){e.Evidence=e.Evidence with{Ticket=Guid.Empty};Save(e,c);}
            var observed=e.Evidence.LastObserved;
            if(verifiedHeader.SpaceId!=lease.Space||Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(verifiedHeader)))!=e.VaultFingerprint||encrypted.Length is <1 or >262144||
                !EntityTagHeaderValue.TryParse(etag,out var tag)||tag.IsWeak||tag.Tag=="*"||tag.Tag=="\"\"")throw new InvalidDataException("Unproven remote head.");
            var aad=Encoding.UTF8.GetBytes(Cell+"/"+lease.Scope+"/"+lease.Space+"/head");
            var key=SyncVaultCrypto.UnlockDataKey(verifiedHeader,e.Passphrase); byte[] bytes;
            try{bytes=SyncVaultCrypto.DecryptBytes(encrypted,key,aad);}finally{CryptographicOperations.ZeroMemory(key);}
            try{
                Head? h;try{h=JsonSerializer.Deserialize<Head>(bytes,Strict);}catch(JsonException){Quarantine(e,c);throw;}
                var digest=Convert.ToHexStringLower(SHA256.HashData(bytes));
                if(h==null||h.Version is not (1 or 2)||h.Revision==Guid.Empty||h.Scope!=lease.Scope||h.Space!=lease.Space||
                    h.Parent!=null&&!Hash(h.Parent)||observed!=null&&observed!=digest&&observed!=h.Parent||
                    h.Permits is not {Length:>0 and <=256}||h.Permits.Any(p=>p==null||p.Device==Guid.Empty||p.Generation==Guid.Empty)||
                    h.Permits.Select(p=>p.Device).Distinct().Count()!=h.Permits.Length||
                    !ValidInboundReceipt(e,h,digest)||
                    !h.Permits.Contains(new Permit(lease.Device,lease.Generation,false))||h.Templates is not {Length:<=1024}||
                    h.Templates.Any(r=>r==null||!e.Evidence.Pairs.Contains(new(r.Provider,r.Slot))||inboxCycle!=null&&!e.PairedForInbox.Contains(new(r.Provider,r.Slot))||r.SuggestedOrder is <0 or >65535)||
                    !h.Templates.Select(r=>r.Slot).SequenceEqual(h.Templates.Select(r=>r.Slot).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
                {
                    // A once-observed revocation, conflicting branch, unrecognized receipt or
                    // invalid template cannot be undone by replaying a former remote head.
                    Quarantine(e,c);
                    throw new InvalidDataException("Remote head is not authorized for this preview.");
                }
                if(!current)throw new InvalidOperationException("Obsolete positive response.");
                var handle=new Handle(instance,lease,Guid.NewGuid(),h.Revision,digest);
                var rows=h.Templates.Select(r=>new LocalSuggestion(1+Array.IndexOf(e.Evidence.Pairs,new LocalPair(r.Provider,r.Slot)),r.SuggestedOrder)).ToArray();
                if(inboxCycle is {} cycle){
                    if(e.Inbox is not { } box || box.InFlight!=cycle)throw new InvalidOperationException("Read authorization expired.");
                    var candidate=box.ReviewedDigest==digest?null:box.Queued is {} same && same.Digest==digest && same.LocalVersion==box.LocalVersion?
                        same:new Suggestion(Guid.NewGuid(),digest,box.LocalVersion,rows);
                    e.Inbox=box with{InFlight=null,Queued=candidate};pending=null;
                }else pending=(handle,rows);
                e.Evidence=e.Evidence with{LastObserved=digest,Ticket=inboxCycle==null?handle.Ticket:Guid.Empty,PrefixHash=h.Version==2?DigestObject(h.Receipts):null};Save(e,c);
                return handle;
            }finally{CryptographicOperations.ZeroMemory(bytes);}
        });
    }
}
