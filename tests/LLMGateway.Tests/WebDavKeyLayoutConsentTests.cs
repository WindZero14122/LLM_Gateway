using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Store=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Tests;
public sealed class WebDavKeyLayoutConsentTests : IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"layout-gate-"+Guid.NewGuid().ToString("N"));
    private readonly Store.Scope a=Store.Scope.FromVerifiedIdentity("https://synthetic.invalid/dav","Synthetic",new string('b',64));
    private readonly Guid device=Guid.NewGuid();
    private sealed class FakeProtector:IReversibleSecretProtector
    {
        public string Protect(string plain)=>"SYNTHETIC-ONLY:"+Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plain));
        public string Unprotect(string v)=>v.StartsWith("SYNTHETIC-ONLY:",StringComparison.Ordinal)?
            System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(v[15..])):throw new FormatException();
    }
    private sealed class Selection(Store.Scope initial):IKeyLayoutSelection
    {
        private Store.Scope current=initial;private Guid generation=Guid.NewGuid();
        private readonly object sync=new();
        internal void Switch(Store.Scope scope){lock(sync){current=scope;generation=Guid.NewGuid();}}
        public T WithSelection<T>(Func<Store.Scope,Guid,T> f){lock(sync)return f(current,generation);}
    }
    private LocalAppDataDirectoryProvider D=>new("synthetic",Path.Combine(root,"app"));
    private string External=>Path.Combine(root,"external");
    private WebDavKeyLayoutConsent Gate(Selection s,Guid? d=null,string? dir=null)=>new(new(D),
        new(dir??External,D.DirectoryPath,d??device,new FakeProtector()),s);
    private SqliteConnection Db()
    {
        var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=D.GetFilePath("gateway.db")}.ToString());c.Open();return c;
    }
    private Task Init()=>new SqliteGatewayConfigurationRepository(D).InitializeAsync();
    private static void Change(SqliteConnection c,string sql){using var q=c.CreateCommand();q.CommandText=sql;q.ExecuteNonQuery();}

    [Theory][InlineData(false)][InlineData(true)]
    public async Task PassiveStatusDoesNotAccessMissingOrCleanWalDirectory(bool hasWalDatabase)
    {
        Directory.CreateDirectory(root);
        if(hasWalDatabase)
        {
            await Init();Gate(new Selection(a)).ExplicitEnable(a);
            SqliteConnection.ClearAllPools();
            foreach(var p in new[]{Path.Combine(root,"app","gateway.db"),Path.Combine(External,"provider-key-layout-v1.witness.sqlite")})
            {
                using(var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=p,Pooling=false}.ToString()))
                {c.Open();using var q=c.CreateCommand();q.CommandText="PRAGMA journal_mode=WAL;";Assert.Equal("wal",q.ExecuteScalar());}
                Assert.False(File.Exists(p+"-wal"));Assert.False(File.Exists(p+"-shm"));
            }
        }
        string[] Tree()=>Directory.EnumerateFileSystemEntries(root,"*",SearchOption.AllDirectories).Prepend(root)
            .Order(StringComparer.Ordinal).Select(p=>Directory.Exists(p)?$"D|{p}|{Directory.GetLastWriteTimeUtc(p).Ticks}":
            $"F|{p}|{File.GetLastWriteTimeUtc(p).Ticks}|{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))}").ToArray();
        var old=Tree();
        for(int i=0;i<3;i++)
        {
            Assert.Equal(WebDavKeyLayoutConsent.PassiveStatus.NoScopeSelected,WebDavKeyLayoutConsent.StatusForDisplay(null));
            Assert.Equal(WebDavKeyLayoutConsent.PassiveStatus.NotVerified,WebDavKeyLayoutConsent.StatusForDisplay(a));
        }
        Assert.Equal(old,Tree());
    }

    [Fact]public async Task StatusQueryDoesNotRepairStaleOrOffWitness_ButOperationalValidationStillBurnsIt()
    {
        await Init();var s=new Selection(a);var gate=Gate(s);Assert.Equal(WebDavKeyLayoutConsent.PassiveStatus.NotVerified,WebDavKeyLayoutConsent.StatusForDisplay(a));Assert.False(Directory.Exists(External));
        var l=gate.ExplicitEnable(a);Assert.Equal(WebDavKeyLayoutConsent.PassiveStatus.NotVerified,WebDavKeyLayoutConsent.StatusForDisplay(a));
        var p=Path.Combine(External,"provider-key-layout-v1.witness.sqlite");
        var bytes=File.ReadAllBytes(p);var modified=File.GetLastWriteTimeUtc(p);
        using var db=Db();using var copy=new SqliteConnection("Data Source=:memory:");copy.Open();db.BackupDatabase(copy);
        Change(db,"UPDATE dav_key_layout_scope SET enabled=0");
        Assert.Equal(WebDavKeyLayoutConsent.PassiveStatus.NotVerified,WebDavKeyLayoutConsent.StatusForDisplay(a));Assert.Equal(bytes,File.ReadAllBytes(p));Assert.Equal(modified,File.GetLastWriteTimeUtc(p));
        Assert.Null(gate.Current(a));copy.BackupDatabase(db);
        Assert.Equal(WebDavKeyLayoutConsent.PassiveStatus.NotVerified,WebDavKeyLayoutConsent.StatusForDisplay(a));Assert.Throws<InvalidOperationException>(()=>gate.Admit(a,l,()=>true));
    }

    [Fact]public async Task OffByDefaultAndExternalMissingOrDifferentInstallationNeverStartsRequests()
    {
        await Init();var s=new Selection(a);var g=Gate(s);Assert.Null(g.Current(a));
        var lease=g.ExplicitEnable(a);int requests=0;
        Assert.Equal(lease,Gate(s).Current(a));
        foreach(var wrong in new[]{Gate(s,dir:Path.Combine(root,"another-local-profile")), Gate(s,Guid.NewGuid())})
        {
            Assert.Throws<InvalidOperationException>(()=>wrong.Admit(a,lease,()=>++requests));Assert.Null(wrong.Current(a));
        }
        Assert.Equal(0,requests);
        Assert.Throws<ArgumentException>(()=>new KeyLayoutWitness(Path.Combine(D.DirectoryPath,"wrong"),D.DirectoryPath,device,new FakeProtector()));
    }

    [Fact]public async Task RevokeThenDatabaseRestoreCannotReinstateConsent_EvenIfLocalOffWriteFails()
    {
        await Init();var s=new Selection(a);var g=Gate(s);var lease=g.ExplicitEnable(a);
        using var db=Db();using var backup=new SqliteConnection("Data Source=:memory:");backup.Open();db.BackupDatabase(backup);
        Change(db,"CREATE TRIGGER test_fail_off BEFORE UPDATE OF enabled ON dav_key_layout_scope BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        Assert.Throws<SqliteException>(()=>g.Revoke(a));backup.BackupDatabase(db);
        Assert.Null(Gate(s).Current(a));Assert.Throws<InvalidOperationException>(()=>g.Admit(a,lease,()=>false));
        var fresh=g.ExplicitEnable(a);Assert.NotEqual(lease,fresh);backup.BackupDatabase(db);
        Assert.Null(Gate(s).Current(a));Assert.Throws<InvalidOperationException>(()=>g.Admit(a,fresh,()=>false));
    }

    [Fact]public async Task ConfigGenerationRevisionLocalApplyAndScopeAreRecheckedAtEachAdmission()
    {
        await Init();var s=new Selection(a);var g=Gate(s);var lease=g.ExplicitEnable(a);
        int requests=0;
        var first=g.Admit(a,lease,()=>++requests);Assert.Equal(1,first);
        var b=Store.Scope.FromVerifiedIdentity("https://synthetic.invalid/dav","synthetic",new string('b',64));
        s.Switch(b);Assert.Throws<InvalidOperationException>(()=>g.Admit(a,lease,()=>++requests));
        s.Switch(a);Assert.Null(g.Current(a));Assert.Throws<InvalidOperationException>(()=>g.Admit(a,lease,()=>++requests));
        lease=g.ExplicitEnable(a);
        using var db=Db();Change(db,"UPDATE gateway_configuration_revision SET SavedRevision=SavedRevision+1");
        var delta=new Store.Delta(a.Id,null,[new("provider-1","slot-1",0)]);
        Assert.Throws<InvalidOperationException>(()=>g.Apply(a,lease,delta));
        Assert.Null(g.Current(a));Assert.Equal(1,requests);
        var fresh=g.ExplicitEnable(a);var next=g.Apply(a,fresh,delta);Assert.NotEqual(next,fresh);
        Assert.Equal(next,Gate(s).Current(a));Assert.Throws<InvalidOperationException>(()=>g.Admit(a,fresh,()=>++requests));
        Assert.Equal(next,g.Apply(a,next,delta));
        using var q=db.CreateCommand();q.CommandText="SELECT COUNT(*) FROM dav_key_layout_template";
        Assert.Equal(1L,q.ExecuteScalar());
    }

    [Fact]public async Task RestorePriorHeadRequiresExplicitConsent_AndMalformedWitnessIsNotTrusted()
    {
        await Init();var s=new Selection(a);var g=Gate(s);var lease=g.ExplicitEnable(a);
        using var db=Db();using var snap=new SqliteConnection("Data Source=:memory:");snap.Open();db.BackupDatabase(snap);
        var next=g.Apply(a,lease,new(a.Id,null,[new("provider-1","slot-1",0)]));snap.BackupDatabase(db);
        Assert.Null(Gate(s).Current(a));Assert.Throws<InvalidOperationException>(()=>g.Admit(a,next,()=>true));
        var fresh=g.ExplicitEnable(a);
        using var w=new SqliteConnection("Data Source="+Path.Combine(External,"provider-key-layout-v1.witness.sqlite"));w.Open();
        Change(w,"UPDATE witness SET envelope='NOT A VALID ENVELOPE'");
        Assert.Null(Gate(s).Current(a));Assert.Throws<InvalidOperationException>(()=>g.Admit(a,fresh,()=>true));
    }
    [Fact]public async Task UnavailableWitnessDuringRevocation_FailsAndPersistsLocalDenialAcrossRestart()
    {
        await Init();var selection=new Selection(a);var gate=Gate(selection);var lease=gate.ExplicitEnable(a);
        var path=Path.Combine(External,"provider-key-layout-v1.witness.sqlite");
        File.Move(path,path+".offline-test");
        Assert.Throws<IOException>(()=>gate.Revoke(a));
        var attempted=0;Assert.Throws<InvalidOperationException>(()=>gate.Admit(a,lease,()=>++attempted));
        File.Move(path+".offline-test",path);
        var restarted=Gate(selection);
        Assert.Throws<InvalidOperationException>(()=>restarted.Admit(a,lease,()=>++attempted));
        Assert.Null(restarted.Current(a));
        restarted.Revoke(a);
        Assert.Throws<InvalidOperationException>(()=>restarted.Admit(a,lease,()=>++attempted));
        Assert.Equal(0,attempted);
    }

    [Theory][InlineData(true)][InlineData(false)]
    public async Task CrashWindows_BeforeLocalCommitOrBeforeWitnessReplacement_NeverLeaveOldPermit(bool failLocalCommit)
    {
        await Init();var selection=new Selection(a);var gate=Gate(selection);var lease=gate.ExplicitEnable(a);
        using var db=Db();using var old=new SqliteConnection("Data Source=:memory:");old.Open();db.BackupDatabase(old);
        using var w=new SqliteConnection("Data Source="+Path.Combine(External,"provider-key-layout-v1.witness.sqlite"));w.Open();
        if(failLocalCommit)
        {
            Change(db,"CREATE TABLE synthetic_missing_parent(id INTEGER PRIMARY KEY); CREATE TABLE synthetic_deferred(child INTEGER REFERENCES synthetic_missing_parent(id) DEFERRABLE INITIALLY DEFERRED); CREATE TRIGGER synthetic_defer AFTER UPDATE OF head ON dav_key_layout_scope BEGIN INSERT INTO synthetic_deferred VALUES(91); END;");
        }
        else Change(w,"CREATE TRIGGER synthetic_fail_new_witness BEFORE INSERT ON witness BEGIN SELECT RAISE(ABORT,'after local commit'); END;");
        Assert.Throws<SqliteException>(()=>gate.Apply(a,lease,new(a.Id,null,[new("test","slot",0)])));
        using(var check=db.CreateCommand()){check.CommandText="SELECT count(*) FROM dav_key_layout_template";Assert.Equal(failLocalCommit?0L:1L,check.ExecuteScalar());}
        old.BackupDatabase(db);
        var reopened=Gate(selection);var started=0;
        Assert.Null(reopened.Current(a));Assert.Throws<InvalidOperationException>(()=>reopened.Admit(a,lease,()=>++started));Assert.Equal(0,started);
    }
    public void Dispose(){SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);}
}
