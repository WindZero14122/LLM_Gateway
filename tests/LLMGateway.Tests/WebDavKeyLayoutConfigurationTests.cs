using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using C=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutConfiguration;

namespace LLMGateway.Tests;
public sealed class WebDavKeyLayoutConfigurationTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"layout-cfg-"+Guid.NewGuid().ToString("N"));
    private readonly Guid device=Guid.NewGuid();
    private LocalAppDataDirectoryProvider D=>new("synthetic",Path.Combine(root,"db"));
    private string Dir=>Path.Combine(root,"outside");
    private sealed class Fake:IReversibleSecretProtector{public string Protect(string s)=>"fixture:"+s;public string Unprotect(string s)=>s[8..];}
    private C Adapter()=>new(D,new(Dir,D.DirectoryPath,device,new Fake()));
    private Task Init()=>new SqliteGatewayConfigurationRepository(D).InitializeAsync();
    private static SqliteConnection Connect(string path)
    {var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());c.Open();return c;}
    private static void Run(SqliteConnection c,string sql){using var q=c.CreateCommand();q.CommandText=sql;q.ExecuteNonQuery();}
    [Fact]public async Task EmptyOrSameValueReentry_AccountSwitchAndRestore_OldStampNeverRegainsAdmission()
    {
        await Init();var a=Adapter();Assert.Null(a.CaptureStamp());Assert.False(Directory.Exists(Dir));
        var original=a.ResetForExplicitConsent();
        var edits=new Dictionary<string,string>{{C.Url,"https://test.invalid/dav"},{C.Account,"A"},{C.Password,"opaque-test-envelope-a"}};
        var withA=a.SaveDirty(original,edits)!;Assert.NotEqual(original,withA);Assert.Equal(withA,Adapter().SaveDirty(withA,new Dictionary<string,string>()));
        using var db=Connect(D.GetFilePath("gateway.db"));using var backup=Connect(":memory:");db.BackupDatabase(backup);
        var enteredAgain=a.SaveDirty(withA,new Dictionary<string,string>{{C.Password,"opaque-test-envelope-a"}})!;Assert.NotEqual(withA,enteredAgain);
        var b=a.SaveDirty(enteredAgain,new Dictionary<string,string>{{C.Account,"B"},{C.Password,""}})!;
        Assert.Equal("",a.WithSnapshot(b,s=>s.Values[C.Password]));
        var again=a.SaveDirty(b,edits)!;Assert.NotEqual(withA,again);Assert.Equal("A",a.WithSnapshot(again,s=>s.Values[C.Account]));
        backup.BackupDatabase(db);var restart=Adapter();Assert.Null(restart.CaptureStamp());
        foreach(var stale in new[]{original,withA,enteredAgain,b,again})Assert.Throws<InvalidOperationException>(()=>restart.WithSnapshot(stale,_=>true));
        var newGrant=restart.ResetForExplicitConsent();Assert.NotEqual(withA,newGrant);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task InterruptedWriteOrFinalWitnessAck_FailsClosedAfterDbRollback(bool failAck)
    {
        await Init();var a=Adapter();var initial=a.ResetForExplicitConsent();
        using var db=Connect(D.GetFilePath("gateway.db"));using var copy=Connect(":memory:");db.BackupDatabase(copy);
        using var w=Connect(Path.Combine(Dir,"provider-key-layout-v1.witness.sqlite"));
        if(!failAck)Run(db,"CREATE TRIGGER failwrite BEFORE INSERT ON app_settings WHEN NEW.Key='Sync.WebDav.ServerUrl' BEGIN SELECT RAISE(ABORT,'fixture'); END");
        else Run(w,"CREATE TRIGGER failack BEFORE UPDATE ON witness WHEN OLD.envelope LIKE 'fixture:pending:%' BEGIN SELECT RAISE(ABORT,'fixture'); END");
        Assert.Throws<SqliteException>(()=>a.SaveDirty(initial,new Dictionary<string,string>{{C.Url,"https://test.invalid/b"}}));
        var repo=new SqliteGatewayConfigurationRepository(D);
        Assert.Equal(failAck?"https://test.invalid/b":null,await repo.GetAppSettingAsync(C.Url));
        Assert.Null(Adapter().CaptureStamp());copy.BackupDatabase(db);Assert.Null(Adapter().CaptureStamp());
    }
    [Fact]public async Task TwoAdaptersRejectStaleEditAndDoNotCrossAnInFlightAdmission()
    {
        await Init();var first=Adapter();var other=Adapter();var stamp=first.ResetForExplicitConsent();
        var competingEdit=Task.Run(()=>first.WithSnapshot(stamp,_=>{
            Assert.Throws<IOException>(()=>other.SaveDirty(stamp,new Dictionary<string,string>{{C.Account,"race"}}));return true;}));
        Assert.True(await competingEdit.WaitAsync(TimeSpan.FromSeconds(5)));
        var fresh=other.SaveDirty(stamp,new Dictionary<string,string>{{C.Account,"picked"}})!;
        Assert.Throws<InvalidOperationException>(()=>first.SaveDirty(stamp,new Dictionary<string,string>{{C.Account,"stale"}}));
        Assert.Equal("picked",first.WithSnapshot(fresh,s=>s.Values[C.Account]));
    }
    [Fact]public async Task FreshDbAndReceiptRemovalNeverReissueOldEpoch()
    {
        await Init();var old=Adapter().ResetForExplicitConsent();var path=D.GetFilePath("gateway.db");
        SqliteConnection.ClearAllPools();File.Move(path,path+".fixture-backup");
        await Init();Assert.Null(Adapter().CaptureStamp());var fresh=Adapter().ResetForExplicitConsent();
        SqliteConnection.ClearAllPools();File.Move(path,path+".fixture-new");File.Move(path+".fixture-backup",path);
        Assert.Null(Adapter().CaptureStamp());Assert.Throws<InvalidOperationException>(()=>Adapter().WithSnapshot(old,_=>true));
        File.Move(Path.Combine(Dir,"provider-key-layout-v1.witness.sqlite"),Path.Combine(Dir,"parked.fixture"));
        Assert.Throws<InvalidOperationException>(()=>Adapter().SaveDirty(fresh,new Dictionary<string,string>{{C.Space,"new-space"}}));
    }
    public void Dispose(){SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);}
}
