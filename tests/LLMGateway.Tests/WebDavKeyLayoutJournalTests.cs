using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Store=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Tests;

public sealed class WebDavKeyLayoutJournalTests:IDisposable
{
    private const string Url="https://dav.invalid/Case",User="Synthetic A",Pass="fixture-only";
    private readonly string root=Path.Combine(Path.GetTempPath(),"key-layout-http-"+Guid.NewGuid().ToString("N"));
    private readonly VaultHeader vault=SyncVaultCrypto.CreateVault("syntheticspace",Pass);
    private readonly FakeServer server=new();
    private readonly List<WebDavKeyLayoutJournal> opened=[];
    private sealed class Protector:IReversibleSecretProtector
    {
        public string Protect(string s)=>Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        public string Unprotect(string s)=>Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }
    private sealed class Selected(Store.Scope s):IKeyLayoutSelection
    {
        private Guid g=Guid.NewGuid();private readonly object sync=new();
        internal void Switch(Store.Scope v){lock(sync){s=v;g=Guid.NewGuid();}}
        public T WithSelection<T>(Func<Store.Scope,Guid,T> f){lock(sync)return f(s,g);}
    }
    private sealed record Device(LocalAppDataDirectoryProvider D,WebDavKeyLayoutConsent Gate,
        WebDavKeyLayoutJournal Journal,Selected Selection,string External,Guid Installation);
    private async Task<Device> Open(string n)
    {
        var d=new LocalAppDataDirectoryProvider("synthetic",Path.Combine(root,n,"db"));await new SqliteGatewayConfigurationRepository(d).InitializeAsync();
        var scope=Store.Scope.FromVerifiedIdentity(Url,User,Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(vault))));
        var selection=new Selected(scope);
        var ext=Path.Combine(root,n,"witness");var incarnation=Guid.NewGuid();
        var gate=new WebDavKeyLayoutConsent(new(d),new(ext,d.DirectoryPath,incarnation,new Protector()),selection);
        var j=new WebDavKeyLayoutJournal(gate,Url,User,vault,Pass,server);opened.Add(j);return new(d,gate,j,selection,ext,incarnation);
    }
    private WebDavKeyLayoutJournal ReopenTransport(Device d,string user=User)
    {
        var reopened=new WebDavKeyLayoutConsent(new(d.D),new(d.External,d.D.DirectoryPath,d.Installation,new Protector()),d.Selection);
        var j=new WebDavKeyLayoutJournal(reopened,Url,user,vault,Pass,server);opened.Add(j);return j;
    }
    private static void Enable(Device d)=>d.Gate.ExplicitEnable(d.Journal.Scope);
    private static void Edit(Device d,params Store.Item[] items)
    {
        var s=d.Journal.Scope;var g=d.Gate.Current(s)!;var edited=d.Gate.Apply(s,g,new(s.Id,g.Database.Head,items));
        d.Journal.ConfirmPublication(edited,edited.Database.Head!);
    }

    private sealed class FakeServer:HttpMessageHandler
    {
        internal readonly ConcurrentQueue<(string Method,string Path)> Requests=new();
        internal readonly Dictionary<string,(byte[] Data,int Version)> Files=[];
        internal Func<string,string,Task>? Before,After;
        internal bool LoseHeadResponse,UnknownHeadNoWrite,WeakHeadTag;
        internal string? Collection409,Get409;
        internal int Writes=>Requests.Count(r=>r.Method=="PUT");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)
        {
            await Task.Yield();
            string p=r.RequestUri!.AbsolutePath,m=r.Method.Method;
            Requests.Enqueue((m,p));if(Before!=null)await Before(m,p);
            HttpResponseMessage response;
            if(m=="MKCOL") response=new(p==Collection409?HttpStatusCode.Conflict:HttpStatusCode.MethodNotAllowed);
            else if(m=="GET")
            {
                lock(Files)
                {
                    if(p==Get409)response=new(HttpStatusCode.Conflict);
                    else if(!Files.TryGetValue(p,out var v))response=new(HttpStatusCode.NotFound);
                    else {response=new(HttpStatusCode.OK){Content=new ByteArrayContent(v.Data)};
                        response.Headers.ETag=new($"\"{v.Version}\"",WeakHeadTag&&p.EndsWith("/head.bin"));}
                }
            }
            else
            {
                Assert.Equal("PUT",m);var bytes=await r.Content!.ReadAsByteArrayAsync(ct);
                lock(Files)
                {
                    bool has=Files.TryGetValue(p,out var v);bool create=r.Headers.IfNoneMatch.SingleOrDefault()?.Tag=="*";
                    string? match=r.Headers.IfMatch.SingleOrDefault()?.Tag;
                    Assert.True(create!=(match!=null)); // every PUT is conditional
                    if(p.EndsWith("/head.bin") && UnknownHeadNoWrite) {UnknownHeadNoWrite=false;response=new(HttpStatusCode.ServiceUnavailable);}
                    else if(create?has:!has||match!=$"\"{v.Version}\"")response=new(HttpStatusCode.PreconditionFailed);
                    else
                    {
                        Files[p]=(bytes,v.Version+1);
                        if(p.EndsWith("/head.bin")&&LoseHeadResponse){LoseHeadResponse=false;response=new(HttpStatusCode.ServiceUnavailable);}
                        else response=new(HttpStatusCode.Created);
                    }
                }
            }
            if(After!=null)await After(m,p);
            return response;
        }
    }

    [Fact]public async Task DefaultOff_ExactAccountAndSealedRows_ThenTombstonesAndOldWriter()
    {
        var a=await Open("a");var b=await Open("b");
        Assert.Equal("off",(await a.Journal.Cycle()).Status);Assert.Empty(server.Requests);
        Enable(a);Edit(a,new Store.Item("p","slot-a",42),new Store.Item("p","slot-b",15));
        Assert.Equal("off",(await ReopenTransport(a,"Other").Cycle()).Status);Assert.Empty(server.Requests);
        Assert.Equal("published",(await a.Journal.Cycle()).Status);
        var key=SyncVaultCrypto.UnlockDataKey(vault,Pass);var one=Assert.Single(server.Files,f=>f.Key.Contains("/commits/"));
        Assert.DoesNotContain("slot-a",Encoding.UTF8.GetString(one.Value.Data));
        var trimmed=one.Key["/Case/".Length..];var pt=SyncVaultCrypto.DecryptBytes(one.Value.Data,key,Encoding.UTF8.GetBytes(a.Journal.Scope.Id+"/"+trimmed));
        using(var doc=JsonDocument.Parse(pt))
        {
            var rows=doc.RootElement.GetProperty("Rows");
            Assert.All(rows.EnumerateArray(),row=>Assert.Equal(new[]{"Provider","Slot","SuggestedOrder"},row.EnumerateObject().Select(x=>x.Name)));
        }
        server.Files["/Case/LLMGateway/syntheticspace/head.bin"]=(new byte[]{99},77);
        Enable(b);Assert.Equal("pulled",(await b.Journal.Cycle()).Status);
        Edit(a,new Store.Item("p","slot-a",null));
        Assert.Equal("published",(await a.Journal.Cycle()).Status);
        Assert.Equal("pulled",(await b.Journal.Cycle()).Status);
        var bRows=new Store(b.D).Read(b.Journal.Scope,b.Gate.Current(b.Journal.Scope)!.Database.Grant);
        Assert.Equal("slot-b",Assert.Single(bRows.UnboundTemplates).Slot);
        Assert.Equal(77,server.Files["/Case/LLMGateway/syntheticspace/head.bin"].Version);
        Assert.All(server.Requests,r=>Assert.Contains("/extensions",r.Path));
    }

    [Fact]public async Task AmbiguousAcceptedAndNotAcceptedCasesRecoverReadOnlyWithDurableReceipt()
    {
        var a=await Open("a");Enable(a);Edit(a,new Store.Item("p","s",1));
        server.LoseHeadResponse=true;
        Assert.Equal("pending-unknown",(await a.Journal.Cycle()).Status);
        int at=server.Requests.Count, puts=server.Writes;
        Assert.Equal("recovered",(await ReopenTransport(a).Cycle()).Status);
        Assert.Equal(puts,server.Writes);Assert.All(server.Requests.Skip(at),r=>Assert.Equal("GET",r.Method));
        Edit(a,new Store.Item("p","s",2));server.UnknownHeadNoWrite=true;
        Assert.Equal("pending-unknown",(await a.Journal.Cycle()).Status);
        at=server.Requests.Count;puts=server.Writes;
        Assert.Equal("pending-unknown",(await ReopenTransport(a).Cycle()).Status);
        Assert.Equal(puts,server.Writes);Assert.All(server.Requests.Skip(at),r=>Assert.Equal("GET",r.Method));
    }

    [Fact]public async Task LateCasAgainstSameSlotPreviewsWinnerWithoutReplacingEither()
    {
        var a=await Open("a");var b=await Open("b");Enable(a);Enable(b);
        Edit(a,new Store.Item("p","slot",1));Edit(b,new Store.Item("p","slot",2));
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);int first=0;
        server.Before=async(m,p)=>{
            if(m=="PUT"&&p.EndsWith("/head.bin")&&Interlocked.Increment(ref first)==1)
            {arrived.SetResult();await release.Task.WaitAsync(TimeSpan.FromSeconds(10));}
        };
        var late=a.Journal.Cycle();
        try{await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));Assert.Equal("published",(await b.Journal.Cycle()).Status);}
        finally{release.TrySetResult();}
        var conflict=await late;Assert.Equal("conflict-pending",conflict.Status);
        Assert.Equal(1,Assert.Single(conflict.Local).SuggestedOrder);Assert.Equal(2,Assert.Single(conflict.Remote).SuggestedOrder);
        var n=server.Writes;Assert.Equal("conflict-pending",(await a.Journal.Cycle()).Status);Assert.Equal(n,server.Writes);
    }

    [Theory][InlineData(true)][InlineData(false)]
    public async Task RevocationOrConfigurationChangeAfterObjectPutNeverSendsHeadCas(bool revoke)
    {
        var a=await Open("a");Enable(a);Edit(a,new Store.Item("p","s",1));
        server.After=(m,p)=>{
            if(m=="PUT"&&p.Contains("/commits/"))
            {if(revoke)a.Gate.Revoke(a.Journal.Scope);else a.Selection.Switch(a.Journal.Scope);}
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<InvalidOperationException>(()=>a.Journal.Cycle());
        Assert.DoesNotContain(server.Requests,r=>r.Method=="PUT"&&r.Path.EndsWith("/head.bin"));
        int n=server.Requests.Count;Assert.Equal("off",(await a.Journal.Cycle()).Status);
        Assert.Equal(n,server.Requests.Count);
    }

    [Fact]public async Task CollectionConflictAndHead409OrWeakTagAreNeverTreatedAsMissing()
    {
        var a=await Open("a");Enable(a);Edit(a,new Store.Item("p","s",1));
        string dir="/Case/LLMGateway/syntheticspace/extensions/"+Store.Extension;
        server.Collection409=dir;await Assert.ThrowsAsync<IOException>(()=>a.Journal.Cycle());Assert.Equal(0,server.Writes);
        server.Collection409=null;server.Get409=dir+"/head.bin";await Assert.ThrowsAsync<IOException>(()=>a.Journal.Cycle());Assert.Equal(0,server.Writes);
        server.Get409=null;Assert.Equal("published",(await a.Journal.Cycle()).Status);int n=server.Writes;
        server.WeakHeadTag=true;
        await Assert.ThrowsAsync<IOException>(()=>a.Journal.Cycle());Assert.Equal(n,server.Writes);
    }

    [Fact]public async Task UnknownLocalAndRemoteOrSkippedParentProducesPreviewAndDoesNotApply()
    {
        var a=await Open("a");var b=await Open("b");Enable(a);Enable(b);
        Edit(a,new Store.Item("p","slot",1));await a.Journal.Cycle();await b.Journal.Cycle();
        Edit(a,new Store.Item("p","slot",2));await a.Journal.Cycle();Edit(a,new Store.Item("p","slot",3));await a.Journal.Cycle();
        var n=server.Writes;var conflict=await b.Journal.Cycle();
        Assert.Equal("conflict",conflict.Status);Assert.Equal(1,Assert.Single(conflict.Local).SuggestedOrder);
        Assert.Equal(3,Assert.Single(conflict.Remote).SuggestedOrder);
        Edit(b,new Store.Item("p","slot",4));Assert.Equal("conflict",(await b.Journal.Cycle()).Status);Assert.Equal(n,server.Writes);
    }

    [Fact]public async Task BackupRestoreNeverPublishesStaleData_NotEvenByMerelyReconsenting()
    {
        var a=await Open("a");Enable(a);Edit(a,new Store.Item("p","s",1));await a.Journal.Cycle();
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=a.D.GetFilePath("gateway.db")}.ToString());db.Open();
        using var backup=new SqliteConnection("Data Source=:memory:");backup.Open();db.BackupDatabase(backup);
        Edit(a,new Store.Item("p","s",2));Assert.Equal("published",(await a.Journal.Cycle()).Status);
        backup.BackupDatabase(db);var n=server.Requests.Count;
        Assert.Equal("off",(await ReopenTransport(a).Cycle()).Status);Assert.Equal(n,server.Requests.Count);
        Enable(a);Assert.Equal("review-after-reconsent",(await ReopenTransport(a).Cycle()).Status);Assert.Equal(n,server.Requests.Count);
    }

    [Fact]public async Task SameAddressOtherVerifiedVaultNeverReceivesEvenCollectionRequest()
    {
        var a=await Open("a");Enable(a);
        using var wrong=new WebDavKeyLayoutJournal(a.Gate,Url,User,SyncVaultCrypto.CreateVault("syntheticspace",Pass),Pass,server);
        Assert.Equal("off",(await wrong.Cycle()).Status);Assert.Empty(server.Requests);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task BeforeFirstCycle_RestoreAAfterB_ReconsentDoesNotSendExistingOrLostHistory(bool loseLedger)
    {
        var a=await Open("a");Enable(a);Edit(a,new Store.Item("p","s",1));
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=a.D.GetFilePath("gateway.db")}.ToString());db.Open();
        using var snap=new SqliteConnection("Data Source=:memory:");snap.Open();db.BackupDatabase(snap);
        Edit(a,new Store.Item("p","s",2));snap.BackupDatabase(db);
        if(loseLedger)
        {
            using var w=new SqliteConnection("Data Source="+Path.Combine(a.External,"provider-key-layout-v1.witness.sqlite"));
            w.Open();using var remove=w.CreateCommand();remove.CommandText="DELETE FROM witness WHERE scope LIKE '%:journal'";Assert.Equal(1,remove.ExecuteNonQuery());
        }
        Assert.Equal("off",(await a.Journal.Cycle()).Status);
        Enable(a);var current=a.Gate.Current(a.Journal.Scope)!;
        Assert.Throws<InvalidOperationException>(()=>a.Journal.ConfirmPublication(current,current.Database.Head!));
        var r=await ReopenTransport(a).Cycle();Assert.Equal(loseLedger?"review-unknown-local-history":"review-after-reconsent",r.Status);
        Assert.Equal(1,Assert.Single(r.Local).SuggestedOrder);Assert.Empty(server.Requests);Assert.Equal(0,server.Writes);
    }

    [Fact]public async Task LostReceiptCannotImplicitlyRecreateHistoryAndNewEditsNeedExplicitVersionBoundApproval()
    {
        var a=await Open("a");Enable(a);
        var s=a.Journal.Scope;var g=a.Gate.Current(s)!;
        var preview=a.Gate.Apply(s,g,new(s.Id,null,[new("p","s",1)]));
        Assert.Equal("awaiting-publication-confirmation",(await a.Journal.Cycle()).Status);Assert.Equal(0,server.Writes);
        a.Journal.ConfirmPublication(preview,preview.Database.Head!);
        var edited=a.Gate.Apply(s,preview,new(s.Id,preview.Database.Head,[new("p","s",2)]));
        Assert.Throws<InvalidOperationException>(()=>a.Journal.ConfirmPublication(preview,preview.Database.Head!));
        Assert.Equal("awaiting-publication-confirmation",(await a.Journal.Cycle()).Status);Assert.Equal(0,server.Writes);
        using var w=new SqliteConnection("Data Source="+Path.Combine(a.External,"provider-key-layout-v1.witness.sqlite"));
        w.Open();using var remove=w.CreateCommand();remove.CommandText="DELETE FROM witness WHERE scope LIKE '%:journal'";Assert.Equal(1,remove.ExecuteNonQuery());
        var requests=server.Requests.Count;
        Assert.Equal("journal-missing",(await a.Journal.Cycle()).Status);
        Assert.Throws<InvalidOperationException>(()=>a.Journal.ConfirmPublication(edited,edited.Database.Head!));
        Assert.Equal(requests,server.Requests.Count);Assert.Equal(0,server.Writes);
    }
    public void Dispose(){foreach(var j in opened)j.Dispose();SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);}
}
