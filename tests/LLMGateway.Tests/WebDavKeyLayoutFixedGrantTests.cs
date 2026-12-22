using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Sync;
using G=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutFixedGrant;
using S=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Tests;

public sealed class WebDavKeyLayoutFixedGrantTests:IDisposable
{
    private readonly string root=Path.Combine(AppContext.BaseDirectory,"fixed-dav-fixture-"+Guid.NewGuid().ToString("N"));
    private sealed class SyntheticProtector:IReversibleSecretProtector
    {
        public string Protect(string v)=>Convert.ToBase64String(Encoding.UTF8.GetBytes(v));
        public string Unprotect(string v)=>Encoding.UTF8.GetString(Convert.FromBase64String(v));
    }
    private readonly Guid device=Guid.NewGuid();
    private G Grant()=>new(new KeyLayoutWitness(Path.Combine(root,"authority"),Path.Combine(root,"business"),device,new SyntheticProtector()));
    private const string Url="https://fixture.invalid/root/",User="fixture",Space="synthetic";
    private const string Pass="synthetic fixture passphrase";
    private static string Finger(VaultHeader h)=>Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(h)));
    [Fact]public void NeverImplicitlyEnablesAndAbaDoesNotReviveGrant()
    {
        var g=Grant();var h=SyncVaultCrypto.CreateVault(Space,Pass);
        Assert.Throws<InvalidOperationException>(()=>g.IsCurrent(new(device,Guid.NewGuid(),"wrong",Space)));
        Assert.False(Directory.Exists(root));
        var a=g.Enroll(Url,User,"sentinel-a",Space,Finger(h),Pass);
        var b=g.Enroll(Url,User,"sentinel-b",Space,Finger(h),Pass);
        var c=g.Enroll(Url,User,"sentinel-a",Space,Finger(h),Pass);
        Assert.Throws<InvalidOperationException>(()=>g.IsCurrent(a));
        Assert.Throws<InvalidOperationException>(()=>g.IsCurrent(b));
        Assert.True(Grant().IsCurrent(c));
        Grant().Revoke();Assert.Throws<InvalidOperationException>(()=>g.IsCurrent(c));
    }
    [Theory][InlineData("ok")][InlineData("revoked")][InlineData("stale-generation")][InlineData("weak-tag")][InlineData("unknown-receipt")]
    [InlineData("ApiKeyId")][InlineData("UnmappedUuid")][InlineData("rollback")][InlineData("Statistics")][InlineData("Usage")][InlineData("History")][InlineData("ApiKey")][InlineData("OtherVault")]
    public void OnlyExplicitMetadataIsPreviewed(string scenario)
    {
        var g=Grant();var vault=SyncVaultCrypto.CreateVault(Space,Pass);
        var l=g.Enroll(Url,User,"sentinel-a",Space,Finger(vault),Pass);
        var pair=g.AllocateLocalPair(l);
        var h=new G.Head(1,l.Scope,Space,Guid.NewGuid(),null,[new(device,scenario=="stale-generation"?Guid.NewGuid():l.Generation,scenario=="revoked")],
            [new(scenario=="ApiKeyId"?"sk-synthetic":scenario=="UnmappedUuid"?Guid.NewGuid().ToString("N"):pair.Provider,pair.Slot,1)],
            scenario=="unknown-receipt"?[new(Guid.NewGuid(),device,l.Generation,new string('a',64),new string('b',64))]:[]);
        var json=JsonSerializer.Serialize(h);
        if(scenario is "Statistics" or "Usage" or "History" or "ApiKey")json=json.Insert(1,"\""+scenario+"\":123,");
        var key=SyncVaultCrypto.UnlockDataKey(vault,Pass);
        var aad=Encoding.UTF8.GetBytes("key-layout-fixed-download/v1/"+l.Scope+"/"+Space+"/head");
        byte[] Wrap(string data)=>SyncVaultCrypto.EncryptBytes(Encoding.UTF8.GetBytes(data),key,aad);
        if(scenario=="rollback"){
            var prior=h with{Revision=Guid.NewGuid()};
            var handle=g.InspectManual(l,g.BeginManualObservation(l),vault,Wrap(JsonSerializer.Serialize(prior)),"\"prior\"");
            // Local protected history survives a new process instance. Peer now returned a
            // different root, not a child of the previously observed one.
            Assert.True(g.PresentManual(handle,_=>{}));g=Grant();
        }
        G.Handle Run()=>g.InspectManual(l,g.BeginManualObservation(l),scenario=="OtherVault"?SyncVaultCrypto.CreateVault(Space,Pass):vault,Wrap(json),scenario=="weak-tag"?"W/\"v1\"":"\"v1\"");
        if(scenario=="ok"){var handle=Run(); Assert.True(g.PresentManual(handle,p=>{Assert.True(p.UnverifiedHistory);Assert.Equal(new G.LocalSuggestion(1,1),Assert.Single(p.Suggestions.ToArray()));}));}
        else Assert.ThrowsAny<Exception>(Run);
        Assert.False(Directory.Exists(Path.Combine(root,"business")));
    }
    [Theory][InlineData("restart")][InlineData("revoke")][InlineData("regrant")][InlineData("new-read")][InlineData("replay")][InlineData("missing-ledger")]
    public void DelayedPresentationNeverReturnsOldRows(string change)
    {
        var g=Grant();var vault=SyncVaultCrypto.CreateVault(Space,Pass);
        var l=g.Enroll(Url,User,"sentinel",Space,Finger(vault),Pass);var pair=g.AllocateLocalPair(l);
        var h=new G.Head(1,l.Scope,Space,Guid.NewGuid(),null,[new(device,l.Generation,false)],[new(pair.Provider,pair.Slot,1)],[]);
        var bytes=SyncVaultCrypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(h),SyncVaultCrypto.UnlockDataKey(vault,Pass),
            Encoding.UTF8.GetBytes("key-layout-fixed-download/v1/"+l.Scope+"/"+Space+"/head"));
        var token=g.InspectManual(l,g.BeginManualObservation(l),vault,bytes,"\"v1\"");
        switch(change){
            case "restart": g=Grant();break;
            case "revoke":g.Revoke();break;
            case "regrant":g.Revoke();g.Enroll(Url,User,"sentinel",Space,Finger(vault),Pass);break;
            case "new-read":g.BeginManualObservation(l);break;
            case "replay":Assert.True(g.PresentManual(token,_=>{}));break;
            case "missing-ledger":File.Move(Path.Combine(root,"authority","provider-key-layout-v1.witness.sqlite"),Path.Combine(root,"old-ledger"));break;
        }
        var shown=false;Assert.ThrowsAny<Exception>(()=>g.PresentManual(token,_=>shown=true));Assert.False(shown);
    }
    [Theory][InlineData("revoked")][InlineData("unknown-receipt")][InlineData("unrelated-root")]
    public void AuthenticatedNegativeEvidenceSurvivesRestartAndRemoteRollback(string reason)
    {
        var g=Grant();var vault=SyncVaultCrypto.CreateVault(Space,Pass);var l=g.Enroll(Url,User,"fixture",Space,Finger(vault),Pass);
        var pair=g.AllocateLocalPair(l);
        var h=new G.Head(1,l.Scope,Space,Guid.NewGuid(),null,[new(device,l.Generation,false)],[new(pair.Provider,pair.Slot,1)],[]);
        var key=SyncVaultCrypto.UnlockDataKey(vault,Pass);
        byte[] Encode(G.Head head)=>SyncVaultCrypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(head),key,Encoding.UTF8.GetBytes("key-layout-fixed-download/v1/"+l.Scope+"/"+Space+"/head"));
        var t=g.InspectManual(l,g.BeginManualObservation(l),vault,Encode(h),"\"first\"");
        var next=h with{Revision=Guid.NewGuid(),Parent=t.Digest};
        next=reason switch{"revoked"=>next with{Permits=[new(device,l.Generation,true)]},"unknown-receipt"=>next with{Receipts=[new(Guid.NewGuid(),device,l.Generation,t.Digest,t.Digest)]},_=>next with{Parent=null}};
        Assert.Throws<InvalidDataException>(()=>g.InspectManual(l,g.BeginManualObservation(l),vault,Encode(next),"\"next\""));
        var called=false;Assert.ThrowsAny<Exception>(()=>g.PresentManual(t,_=>called=true));Assert.False(called);
        g=Grant();Assert.ThrowsAny<Exception>(()=>g.BeginManualObservation(l));
    }
    [Fact]public async Task QueuedUiDispatchAfterRevocationCannotPaint()
    {
        var g=Grant();var vault=SyncVaultCrypto.CreateVault(Space,Pass);var l=g.Enroll(Url,User,"fixture",Space,Finger(vault),Pass);
        var h=new G.Head(1,l.Scope,Space,Guid.NewGuid(),null,[new(device,l.Generation,false)],[],[]);
        var bytes=SyncVaultCrypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(h),SyncVaultCrypto.UnlockDataKey(vault,Pass),
            Encoding.UTF8.GetBytes("key-layout-fixed-download/v1/"+l.Scope+"/"+Space+"/head"));
        var handle=g.InspectManual(l,g.BeginManualObservation(l),vault,bytes,"\"first\"");
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown=false;
        async Task Paint(){ready.SetResult();await go.Task;g.PresentManual(handle,_=>shown=true);}
        var dispatch=Task.Run(Paint);await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Grant().Revoke();go.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>dispatch);Assert.False(shown);
    }
    [Theory][InlineData("negative")][InlineData("incompatible")][InlineData("stale-positive")]
    public void OutOfOrderEvidenceCannotResurrectOldTicket(string scenario)
    {
        var g=Grant();var vault=SyncVaultCrypto.CreateVault(Space,Pass);var l=g.Enroll(Url,User,"fixed",Space,Finger(vault),Pass);
        var h=new G.Head(1,l.Scope,Space,Guid.NewGuid(),null,[new(device,l.Generation,scenario=="negative")],[],[]);
        var data=scenario=="incompatible"?Encoding.UTF8.GetBytes("{\"FutureLayout\":1}"):JsonSerializer.SerializeToUtf8Bytes(h);
        var bytes=SyncVaultCrypto.EncryptBytes(data,SyncVaultCrypto.UnlockDataKey(vault,Pass),Encoding.UTF8.GetBytes("key-layout-fixed-download/v1/"+l.Scope+"/"+Space+"/head"));
        var slow=g.BeginManualObservation(l);var fast=g.BeginManualObservation(l);
        Assert.ThrowsAny<Exception>(()=>g.InspectManual(l,slow,vault,bytes,"\"old\""));
        if(scenario=="stale-positive"){
            var preview=g.InspectManual(l,fast,vault,bytes,"\"new\"");Assert.True(g.PresentManual(preview,_=>{}));
        }else Assert.Throws<InvalidDataException>(()=>Grant().BeginManualObservation(l));
    }
    [Fact]public void ColdRecoveryIsReadOnly_AndNeverReplacesScheduledGeneration()
    {
        var g=Grant();Assert.Null(g.RecoverExistingInboxGrant());Assert.False(Directory.Exists(root));
        var vault=SyncVaultCrypto.CreateVault(Space,Pass);var l=g.Enroll(Url,User,"fixed",Space,Finger(vault),Pass);
        g.CreateExplicitPairingOffer(l,vault);Assert.Null(g.RecoverExistingInboxGrant());
        var a=g.EnableInboxForExplicitConsent(l);var db=Path.Combine(root,"authority","provider-key-layout-v1.witness.sqlite");
        var before=File.ReadAllBytes(db);Assert.Equal(a,Grant().RecoverExistingInboxGrant());Assert.Equal(before,File.ReadAllBytes(db));
        g.DisableInbox(l);Assert.Null(Grant().RecoverExistingInboxGrant());Assert.True(g.IsCurrent(l));
        var b=g.EnableInboxForExplicitConsent(l);Assert.NotEqual(a,b);Assert.Null(Grant().RecoverExistingInboxGrant(a));
        Assert.Equal(b,Grant().RecoverExistingInboxGrant(b));g.Revoke();Assert.Null(Grant().RecoverExistingInboxGrant());
    }
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
}
