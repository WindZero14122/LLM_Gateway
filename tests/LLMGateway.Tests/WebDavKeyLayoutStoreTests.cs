using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Store = LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Tests;

public sealed class WebDavKeyLayoutStoreTests : IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"dav-layout-"+Guid.NewGuid().ToString("N"));
    private const string P="synthetic-provider", K="synthetic-slot";
    private readonly Store.Scope scope=Store.Scope.FromVerifiedIdentity("https://dav.invalid/Test","A",new string('a',64));
    private LocalAppDataDirectoryProvider D(string device)=>new("synthetic",Path.Combine(root,device));
    private async Task<Store> New(string device)
    {
        await new SqliteGatewayConfigurationRepository(D(device)).InitializeAsync();
        return new(D(device));
    }
    private SqliteConnection Open(string device)
    {
        var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=D(device).GetFilePath("gateway.db"),ForeignKeys=true}.ToString());
        c.Open();return c;
    }
    private static void Exec(SqliteConnection c,string sql)
    {
        using var q=c.CreateCommand();q.CommandText=sql;q.ExecuteNonQuery();
    }
    private async Task Seed(string device)
    {
        using var c=Open(device);
        await using var db=new GatewayDbContext(new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(c).Options);
        db.Providers.Add(new ProviderRow{Id=P,Name="private provider",Kind=ProviderKind.OpenAiCompatibleApiKey,
            BaseUrl="https://model.invalid",Protocol=UpstreamProtocol.ChatCompletions,ProtectedApiKey="FAKE PRIVATE",
            PrimaryCredentialId=K,CredentialRevision=17,Enabled=false,SortOrder=9});
        db.ProviderCredentials.Add(new ProviderCredentialRow{Id=K,ProviderId=P,Alias="FAKE private alias",ProtectedApiKey="FAKE PRIVATE SECOND",
            BaseUrlBinding="https://model.invalid",ProtocolBinding=UpstreamProtocol.ChatCompletions,Enabled=false,SortOrder=784,LastTestCode="private result"});
        await db.SaveChangesAsync();
    }
    private static long Revision(SqliteConnection c)
    {
        using var q=c.CreateCommand();q.CommandText="SELECT SavedRevision FROM gateway_configuration_revision WHERE Id=1";
        return (long)q.ExecuteScalar()!;
    }
    private Store.Delta Delta(string? parent,params Store.Item[] changes)=>new(scope.Id,parent,changes);

    [Fact] public async Task ScopeExact_DefaultOffAndRevocationInvalidatesOldDecision()
    {
        var a=await New("a");Assert.Null(a.Current(scope));
        var old=a.Consent(scope,true)!;
        Assert.Equal(old,a.Consent(scope,true));
        Assert.Equal(scope,Store.Scope.FromVerifiedIdentity("HTTPS://DAV.INVALID:443/Test/","A",new string('a',64)));
        foreach(var other in new[]{Store.Scope.FromVerifiedIdentity("https://dav.invalid/test","A",new string('a',64)),
            Store.Scope.FromVerifiedIdentity("https://dav.invalid/Test","a",new string('a',64)),
            Store.Scope.FromVerifiedIdentity("https://dav.invalid/Test","A",new string('b',64))})
        {
            Assert.Null(a.Current(other));Assert.Throws<InvalidOperationException>(()=>a.Read(other,old));
            var g=a.Consent(other,true)!;
            Assert.Throws<InvalidDataException>(()=>a.ApplyUnbound(other,g,Delta(null,new Store.Item(P,K,3))));
        }
        Assert.Null(a.Consent(scope,false));
        Assert.Throws<InvalidOperationException>(()=>a.Read(scope,old));
        Assert.NotEqual(old,a.Consent(scope,true));
        Assert.Throws<InvalidOperationException>(()=>a.ApplyUnbound(scope,old,Delta(null,new Store.Item(P,K,3))));
    }

    [Fact] public async Task ExplicitSourceAndImportNeverReadAliasesOrModifyRouting()
    {
        var a=await New("a"); var b=await New("b");
        var ga=a.Consent(scope,true)!;var gb=b.Consent(scope,true)!;
        await Seed("a");
        using var ca=Open("a");using var cb=Open("b");
        var ra=Revision(ca);var rb=Revision(cb);
        var id=a.CreateEmptyAliasTemplate(scope,ga,P,K,2,null);
        var row=Assert.Single(a.Read(scope,ga).UnboundTemplates);
        Assert.Equal(new Store.Item(P,K,2),row);
        Assert.Equal(2,row.SuggestedOrder);Assert.DoesNotContain("FAKE",System.Text.Json.JsonSerializer.Serialize(row));
        Assert.Equal(id,b.ApplyUnbound(scope,gb,Delta(null,row)));
        Assert.Equal(row,Assert.Single(b.Read(scope,gb).UnboundTemplates));
        Assert.Equal(ra,Revision(ca));Assert.Equal(rb,Revision(cb));
        Assert.Throws<InvalidOperationException>(()=>b.CreateEmptyAliasTemplate(scope,gb,P,K,1,id));
        await Seed("b");var rb2=Revision(cb);
        Assert.Equal(row,Assert.Single(b.Read(scope,gb).UnboundTemplates)); // still no binding
        var drop=b.ApplyUnbound(scope,gb,Delta(id,new Store.Item(P,K,null)));
        Assert.Empty(b.Read(scope,gb).UnboundTemplates);
        Assert.Equal(rb2,Revision(cb)); Assert.Equal(ra,Revision(ca));
        using var q=cb.CreateCommand();q.CommandText="SELECT COUNT(*) FROM provider_credentials WHERE Id='synthetic-slot' AND Enabled=0 AND SortOrder=784 AND LastTestCode='private result' AND ProtectedApiKey='FAKE PRIVATE SECOND'";
        Assert.Equal(1L,q.ExecuteScalar());
        Assert.Throws<InvalidOperationException>(()=>b.ApplyUnbound(scope,gb,Delta(drop,new Store.Item("new-owner",K,1))));
    }

    [Fact] public async Task IneligibleEndpointProtocolKindOrWrongOwnerCannotBeProjected()
    {
        var a=await New("a");await Seed("a");var g=a.Consent(scope,true)!;using var c=Open("a");
        Assert.Throws<InvalidOperationException>(()=>a.CreateEmptyAliasTemplate(scope,g,"unrelated",K,0,null));
        foreach(var (change,undo) in new[]{
            ("UPDATE providers SET Kind='CustomOAuth'","UPDATE providers SET Kind='OpenAiCompatibleApiKey'"),
            ("UPDATE providers SET Protocol=NULL","UPDATE providers SET Protocol='ChatCompletions'"),
            ("UPDATE provider_credentials SET BaseUrlBinding='https://different.invalid'","UPDATE provider_credentials SET BaseUrlBinding='https://model.invalid'")})
        {
            Exec(c,change);Assert.Throws<InvalidOperationException>(()=>a.CreateEmptyAliasTemplate(scope,g,P,K,0,null));
            Assert.Null(a.Read(scope,g).Head);Exec(c,undo);
        }
    }

    [Fact] public async Task LocalCredentialAbaDbRestoreAndRestartCannotMakeATemplateACredential()
    {
        var a=await New("a");await Seed("a");var g=a.Consent(scope,true)!;
        var delta=Delta(null,new Store.Item(P,K,1));var h=a.ApplyUnbound(scope,g,delta);
        using var c=Open("a");
        using var snapshot=new SqliteConnection("Data Source=:memory:");snapshot.Open();c.BackupDatabase(snapshot);
        Exec(c,"CREATE TEMP TABLE fixture_saved AS SELECT * FROM provider_credentials;DELETE FROM provider_credentials;INSERT INTO provider_credentials SELECT * FROM fixture_saved;UPDATE providers SET CredentialRevision=CredentialRevision+1;");
        Assert.Equal(new Store.Item(P,K,1),Assert.Single(a.Read(scope,g).UnboundTemplates));
        snapshot.BackupDatabase(c);
        var restarted=new Store(D("a"));Assert.Equal(h,restarted.ApplyUnbound(scope,g,delta));
        Assert.Equal(new Store.Item(P,K,1),Assert.Single(restarted.Read(scope,g).UnboundTemplates));
    }

    [Fact] public async Task AtomicHeadRecoveryAndMalformedOrStaleBatch()
    {
        var a=await New("a");var g=a.Consent(scope,true)!;
        var delta=Delta(null,new Store.Item(P,K,1));using var c=Open("a");
        Exec(c,"CREATE TRIGGER failhead BEFORE UPDATE OF head ON dav_key_layout_scope BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;");
        Assert.Throws<SqliteException>(()=>a.ApplyUnbound(scope,g,delta));Assert.Empty(a.Read(scope,g).UnboundTemplates);Assert.Null(a.Read(scope,g).Head);
        Exec(c,"DROP TRIGGER failhead");
        var id=a.ApplyUnbound(scope,g,delta); Assert.Equal(id,new Store(D("a")).ApplyUnbound(scope,g,delta));
        Assert.Throws<InvalidOperationException>(()=>a.ApplyUnbound(scope,g,Delta(null,new Store.Item(P,K,42))));
        Assert.Throws<InvalidDataException>(()=>a.ApplyUnbound(scope,g,Delta(id,new Store.Item(P,K,-1))));
        Assert.Throws<InvalidDataException>(()=>a.ApplyUnbound(scope,g,Delta(id,new Store.Item(P,K,0),new Store.Item(P,K,1))));
        Assert.Throws<InvalidOperationException>(()=>a.ApplyUnbound(scope,g,Delta(id,new Store.Item(P,"must-rollback",1),new Store.Item("other",K,1))));
        Assert.Single(a.Read(scope,g).UnboundTemplates);Assert.Equal(id,a.Read(scope,g).Head);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if(Directory.Exists(root)) Directory.Delete(root,true);
    }
}
