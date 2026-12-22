using System.Text;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Store=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Tests;

public sealed class WebDavKeyLayoutInstallationTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"layout-production-fixture-"+Guid.NewGuid().ToString("N"));
    private sealed class Fake(string label):IReversibleSecretProtector
    {
        public string Protect(string plain)=>label+":"+Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));
        public string Unprotect(string encrypted)=>encrypted.StartsWith(label+":",StringComparison.Ordinal)?
            Encoding.UTF8.GetString(Convert.FromBase64String(encrypted[(label.Length+1)..])):throw new FormatException("Wrong synthetic boundary");
    }
    private sealed class Selection(Store.Scope scope):IKeyLayoutSelection
    {
        private readonly Guid generation=Guid.NewGuid();
        public T WithSelection<T>(Func<Store.Scope,Guid,T> f)=>f(scope,generation);
    }
    private LocalAppDataDirectoryProvider Db()=>new("synthetic",Path.Combine(root,"app-data"));
    private WebDavKeyLayoutInstallation Factory(string install="install-A",string user="u-A",string machine="m-A")
        =>new(Path.Combine(root,"synthetic-localappdata"),Path.Combine(root,install),Db().DirectoryPath,new Fake(user),new Fake(machine));

    [Fact]public void PassiveLookupCreatesNothing_RandomIncarnationPersistsOnlyForThisInstallUserAndMachine()
    {
        var factory=Factory();Assert.Null(factory.OpenExisting());Assert.False(Directory.Exists(factory.DirectoryPath));
        var first=factory.ProvisionForExplicitConsent();Assert.NotEqual(Guid.Empty,first.Installation);
        Assert.Equal(first.Installation,Factory().OpenExisting()!.Installation);
        Assert.Throws<FormatException>(()=>Factory(user:"u-B").OpenExisting());
        Assert.Throws<FormatException>(()=>Factory(machine:"m-B").OpenExisting());
        var next=Factory(install:"install-B");Assert.Null(next.OpenExisting());
        Assert.NotEqual(first.Installation,next.ProvisionForExplicitConsent().Installation);
        Assert.DoesNotContain(first.Installation.ToString(),File.ReadAllText(Path.Combine(factory.DirectoryPath,"installation.dat")));
    }

    [Fact]public async Task LostOrSwappedMarkerPreventsOldGrantUseAndNeverProvisionsOverSurvivingEvidence()
    {
        var d=Db();await new SqliteGatewayConfigurationRepository(d).InitializeAsync();
        var scope=Store.Scope.FromVerifiedIdentity("https://fixture.invalid/dav","owner",new string('a',64));
        var f=Factory();var marker=Path.Combine(f.DirectoryPath,"installation.dat");
        var gate=new WebDavKeyLayoutConsent(new(d),f.ProvisionForExplicitConsent(),new Selection(scope));
        var l=gate.ExplicitEnable(scope);var n=0;
        File.Move(marker,marker+".fixture");
        Assert.Throws<FileNotFoundException>(()=>gate.Admit(scope,l,()=>++n));
        Assert.Throws<InvalidOperationException>(()=>f.ProvisionForExplicitConsent());
        Assert.Throws<IOException>(()=>gate.Revoke(scope));
        File.Move(marker+".fixture",marker);Assert.Null(gate.Current(scope));
        gate.Revoke(scope);Assert.Equal(0,n);
        var other=Factory("install-B");other.ProvisionForExplicitConsent();
        File.Copy(Path.Combine(other.DirectoryPath,"installation.dat"),marker,true);
        Assert.Throws<InvalidDataException>(()=>gate.Current(scope));
        Assert.Throws<InvalidDataException>(()=>f.ProvisionForExplicitConsent());
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task PassiveMissingLockNeverChangesMarkerOrLedger(bool existingLedger)
    {
        var db=Db();await new SqliteGatewayConfigurationRepository(db).InitializeAsync();
        var scope=Store.Scope.FromVerifiedIdentity("https://fixture.invalid/dav","owner",new string('a',64));
        var f=Factory();var gate=new WebDavKeyLayoutConsent(new(db),f.ProvisionForExplicitConsent(),new Selection(scope));
        var dir=f.DirectoryPath;
        if(existingLedger){gate.ExplicitEnable(scope);File.Delete(Path.Combine(dir,"provider-key-layout-v1.lock"));}
        string[] Snapshot()=>Directory.GetFiles(dir).Order(StringComparer.Ordinal)
            .Select(p=>$"{Path.GetFileName(p)}|{File.GetLastWriteTimeUtc(p).Ticks}|{Convert.ToBase64String(File.ReadAllBytes(p))}").ToArray();
        var before=Snapshot();var timestamp=Directory.GetLastWriteTimeUtc(dir);
        Assert.Null(gate.Current(scope));Assert.Null(gate.Current(scope));
        if(existingLedger)Assert.Throws<FileNotFoundException>(()=>gate.ExplicitEnable(scope));
        Assert.Equal(before,Snapshot());Assert.Equal(timestamp,Directory.GetLastWriteTimeUtc(dir));
        if(!existingLedger)Assert.NotNull(gate.ExplicitEnable(scope));
    }

    [Fact]public void RejectsDbOrInstallBackupOverlapWithoutCreatingWitness()
    {
        var f=Factory();var local=Path.Combine(root,"synthetic-localappdata");var user=new Fake("u");var machine=new Fake("m");
        Assert.Throws<ArgumentException>(()=>new WebDavKeyLayoutInstallation(local,Path.Combine(root,"install-A"),local,user,machine));
        Assert.Throws<ArgumentException>(()=>new WebDavKeyLayoutInstallation(local,root,Db().DirectoryPath,user,machine));
        Assert.Throws<ArgumentException>(()=>new WebDavKeyLayoutInstallation(local,Path.Combine(root,"install-A"),Path.Combine(f.DirectoryPath,"db"),user,machine));
        Assert.False(Directory.Exists(f.DirectoryPath));
    }

    private sealed class NoNetwork:HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage _,CancellationToken __)
        {Requests++;throw new InvalidOperationException("No network permitted in identity preflight");}
    }

    [Fact]public void ValidVaultAndConfiguredUsernameAreNotAuthenticatedPrincipalProof()
    {
        const string url="https://dav.invalid/Dav", a="CaseSensitive USER ",pass="fixture";
        var server=new NoNetwork();using var t=new WebDavSyncTransport(url,a,"fixture",server);
        var h=SyncVaultCrypto.CreateVault("vault",pass);
        WebDavKeyLayoutPreflight.Blocker Check(string address,string account,string selected,string password)
            =>WebDavKeyLayoutPreflight.Inspect(t,address,account,selected,h,password);
        Assert.Equal(WebDavKeyLayoutPreflight.Blocker.SelectionMismatch,Check(url,a.Trim(),"vault",pass));
        Assert.Equal(WebDavKeyLayoutPreflight.Blocker.SelectionMismatch,Check(url.ToLowerInvariant(),a,"vault",pass));
        Assert.Equal(WebDavKeyLayoutPreflight.Blocker.VaultMismatch,Check(url,a,"other",pass));
        Assert.Equal(WebDavKeyLayoutPreflight.Blocker.VaultUnlockFailed,Check(url,a,"vault","wrong"));
        Assert.Equal(WebDavKeyLayoutPreflight.Blocker.CredentialContextNotProven,Check(url+"/",a,"vault",pass));
        Assert.Equal(0,server.Requests);
    }
    public void Dispose(){SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);}
}
