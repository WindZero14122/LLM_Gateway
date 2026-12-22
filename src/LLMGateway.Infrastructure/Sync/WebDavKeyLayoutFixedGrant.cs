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
    internal sealed class Entry
    {
        public required string Domain{get;init;}
        public required Lease Lease{get;init;}
        public required string Address{get;init;}
        public required string User{get;init;}
        public required string Password{get;init;}
        public required string Passphrase{get;init;}
        public required string VaultFingerprint{get;init;}
    }
    private static bool Id(string? s,int max)=>s is {Length:>0} && s.Length<=max && s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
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
        var entry=new Entry{Domain=Cell,Lease=lease,Address=address,User=user,Password=newlyEnteredPassword,
            Passphrase=newlyEnteredPassphrase,VaultFingerprint=vaultFingerprint};
        return installation.Locked(true,c=>{c.Write(Cell,JsonSerializer.Serialize(entry));return lease;},lease);
    }
    internal void Revoke()=>installation.Locked(false,c=>{c.Write(Cell,null);return true;},false);
    internal T Checked<T>(Lease expected,Func<Entry,T> admitted)
    {
        return installation.Locked<Func<T>?>(false,c=>{
            if(c.Read(Cell) is not {} text)return null;
            var e=JsonSerializer.Deserialize<Entry>(text,Strict);
            if(e==null||e.Domain!=Cell||e.Lease!=expected||expected.Device!=installation.Installation||expected.Generation==Guid.Empty||
                !Secret(e.Password)||!Secret(e.Passphrase)||Scope(e.Address,e.User,expected.Space,e.VaultFingerprint)!=expected.Scope)return null;
            var result=admitted(e);return ()=>result;
        },null) is {} get ? get() : throw new InvalidOperationException("No current fixed download grant.");
    }
    private sealed class Admission(WebDavKeyLayoutFixedGrant owner,Lease lease):WebDavKeyLayoutLoopbackProof.IContext
    {
        public T Checked<T>(Guid generation,Func<T> action)=>generation==lease.Generation?
            owner.Checked(lease,_=>action()):throw new InvalidOperationException("Stale grant.");
    }
    // Test-volume client only. Does not register a scheduler, accept redirects, write remotely,
    // process remote provider settings, or modify the local journal. Missing journal => preview only.
    internal async Task<Preview?> ReadLoopback(Lease lease,string? knownHead,bool unknownReceipt,
        System.Security.Cryptography.X509Certificates.X509Certificate2 fixtureRoot,CancellationToken ct)
    {
        if(unknownReceipt)return null;
        var e=Checked(lease,stored=>stored);
        var address=new Uri(e.Address);var admission=new Admission(this,lease);Preview? preview=null;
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
                preview=Inspect(lease,vault,await response.Content.ReadAsByteArrayAsync(ct),tag.ToString(),knownHead,false);
            });
        return scope?.Id==lease.Scope?preview:null;
    }
    // Authenticated transport must supply the current combined head and vault key. No network
    // action, DB mutation or scheduler enrollment here. Preview is NEVER proof for auto-apply.
    internal sealed record Permit(Guid Device,Guid Generation,bool Revoked);
    internal sealed record Receipt(Guid Operation,Guid Device,Guid Generation,string Parent,string Payload);
    internal sealed record Head(int Version,string Scope,string Space,Guid Revision,string? Parent,Permit[] Permits,Store.Item[] Templates,Receipt[] Receipts);
    internal sealed record Preview(Guid Revision,string Digest,IReadOnlyList<Store.Item> UnboundTemplates);
    internal Preview Inspect(Lease lease,VaultHeader verifiedHeader,byte[] encrypted,string etag,string? knownHead,bool unknownReceipt)
    {
        return Checked(lease,e=>{
            if(unknownReceipt||verifiedHeader.SpaceId!=lease.Space||Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(verifiedHeader)))!=e.VaultFingerprint||encrypted.Length is <1 or >262144||
                !EntityTagHeaderValue.TryParse(etag,out var tag)||tag.IsWeak||tag.Tag=="*"||tag.Tag=="\"\"")throw new InvalidDataException("Unproven remote head.");
            var aad=Encoding.UTF8.GetBytes(Cell+"/"+lease.Scope+"/"+lease.Space+"/head");
            var key=SyncVaultCrypto.UnlockDataKey(verifiedHeader,e.Passphrase); byte[] bytes;
            try{bytes=SyncVaultCrypto.DecryptBytes(encrypted,key,aad);}finally{CryptographicOperations.ZeroMemory(key);}
            try{
                var h=JsonSerializer.Deserialize<Head>(bytes,Strict);
                var digest=Convert.ToHexStringLower(SHA256.HashData(bytes));
                if(h==null||h.Version!=1||h.Revision==Guid.Empty||h.Scope!=lease.Scope||h.Space!=lease.Space||
                    h.Parent!=null&&!Hash(h.Parent)||knownHead!=null&&(!Hash(knownHead)||knownHead!=digest&&knownHead!=h.Parent)||
                    h.Permits is not {Length:>0 and <=256}||h.Permits.Any(p=>p==null||p.Device==Guid.Empty||p.Generation==Guid.Empty)||
                    h.Permits.Select(p=>p.Device).Distinct().Count()!=h.Permits.Length||
                    h.Receipts is not {Length:<=1024}||h.Receipts.Any(r=>r==null||r.Operation==Guid.Empty||r.Device==Guid.Empty||r.Generation==Guid.Empty||!Hash(r.Parent)||!Hash(r.Payload))||
                    h.Receipts.Select(r=>r.Operation).Distinct().Count()!=h.Receipts.Length||
                    !h.Permits.Contains(new Permit(lease.Device,lease.Generation,false))||h.Templates is not {Length:<=1024}||
                    h.Templates.Any(r=>r==null||!Id(r.Provider,128)||!Id(r.Slot,64)||r.SuggestedOrder is <0 or >65535)||
                    !h.Templates.Select(r=>r.Slot).SequenceEqual(h.Templates.Select(r=>r.Slot).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
                    throw new InvalidDataException("Remote head is not authorized for this preview.");
                return new Preview(h.Revision,digest,Array.AsReadOnly(h.Templates));
            }finally{CryptographicOperations.ZeroMemory(bytes);}
        });
    }
}
