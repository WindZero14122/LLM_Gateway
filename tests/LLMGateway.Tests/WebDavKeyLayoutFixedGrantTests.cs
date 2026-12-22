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
        Assert.Throws<InvalidOperationException>(()=>g.Checked(new(device,Guid.NewGuid(),"wrong",Space),e=>0));
        Assert.False(Directory.Exists(root));
        var a=g.Enroll(Url,User,"sentinel-a",Space,Finger(h),Pass);
        var b=g.Enroll(Url,User,"sentinel-b",Space,Finger(h),Pass);
        var c=g.Enroll(Url,User,"sentinel-a",Space,Finger(h),Pass);
        Assert.Throws<InvalidOperationException>(()=>g.Checked(a,e=>0));
        Assert.Throws<InvalidOperationException>(()=>g.Checked(b,e=>0));
        Assert.True(Grant().Checked(c,e=>e.Password=="sentinel-a"));
        Grant().Revoke();Assert.Throws<InvalidOperationException>(()=>g.Checked(c,e=>0));
    }
    [Theory][InlineData("ok")][InlineData("revoked")][InlineData("stale-generation")][InlineData("weak-tag")][InlineData("unknown-receipt")]
    [InlineData("rollback")][InlineData("Statistics")][InlineData("Usage")][InlineData("History")][InlineData("ApiKey")][InlineData("OtherVault")]
    public void OnlyExplicitMetadataIsPreviewed(string scenario)
    {
        var g=Grant();var vault=SyncVaultCrypto.CreateVault(Space,Pass);
        var l=g.Enroll(Url,User,"sentinel-a",Space,Finger(vault),Pass);
        var h=new G.Head(1,l.Scope,Space,Guid.NewGuid(),null,[new(device,scenario=="stale-generation"?Guid.NewGuid():l.Generation,scenario=="revoked")],[new("provider","slot",1)],[]);
        var json=JsonSerializer.Serialize(h);
        if(scenario is "Statistics" or "Usage" or "History" or "ApiKey")json=json.Insert(1,"\""+scenario+"\":123,");
        var key=SyncVaultCrypto.UnlockDataKey(vault,Pass);
        var payload=SyncVaultCrypto.EncryptBytes(Encoding.UTF8.GetBytes(json),key,Encoding.UTF8.GetBytes("key-layout-fixed-download/v1/"+l.Scope+"/"+Space+"/head"));
        G.Preview Run()=>g.Inspect(l,scenario=="OtherVault"?SyncVaultCrypto.CreateVault(Space,Pass):vault,payload,scenario=="weak-tag"?"W/\"v1\"":"\"v1\"",scenario=="rollback"?new string('c',64):null,scenario=="unknown-receipt");
        if(scenario=="ok"){var preview=Run();Assert.Equal(h.Revision,preview.Revision);Assert.Equal(new S.Item("provider","slot",1),Assert.Single(preview.UnboundTemplates));}
        else Assert.ThrowsAny<Exception>(Run);
        Assert.False(Directory.Exists(Path.Combine(root,"business")));
    }
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
}
