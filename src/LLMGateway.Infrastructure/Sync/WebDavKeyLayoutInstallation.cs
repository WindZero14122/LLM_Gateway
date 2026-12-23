using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Infrastructure.Sync;

// Independent install-local witness factory; not registered with the app. Passive lookup never
// provisions a new installation. This marker is not part of gateway.db or any WebDAV snapshot.
internal sealed class WebDavKeyLayoutInstallation
{
    private const string Domain="LLMGateway/provider-key-layout-v1/local-installation/1";
    private readonly string databaseDirectory;
    private readonly string dir;
    private readonly string installLabel;
    private readonly string installPath;
    private readonly IReversibleSecretProtector protector;
    internal string DirectoryPath=>dir;
    private string MarkerPath=>Path.Combine(dir,"installation.dat");

    // Reuse the shipped DPAPI implementation in both scopes: the current user alone is not a
    // non-roaming installation identity; Machine alone would not restrict decryption to this user.
    private sealed class BoundProtector(IReversibleSecretProtector user,IReversibleSecretProtector machine):IReversibleSecretProtector
    {
        public string Protect(string value)=>user.Protect(machine.Protect(value));
        public string Unprotect(string value)=>machine.Unprotect(user.Unprotect(value));
    }

    internal static WebDavKeyLayoutInstallation ForWindows(IDataDirectoryProvider directories)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolderOption.DoNotVerify);
        return new(local,AppContext.BaseDirectory,directories.DirectoryPath,new WindowsDpapiSecretProtector(),new WindowsDpapiSecretProtector(useLocalMachineScope:true));
    }

    internal WebDavKeyLayoutInstallation(string localAppData,string installDirectory,string dbDirectory,
        IReversibleSecretProtector user,IReversibleSecretProtector machine)
    {
        static string Full(string path)
        {
            if(!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\",StringComparison.Ordinal))throw new ArgumentException("Expected a local absolute path.");
            var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if(OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(full)!).DriveType!=DriveType.Fixed)
                throw new ArgumentException("A fixed local volume is required.");
            return full;
        }
        databaseDirectory=Full(dbDirectory);
        var install=Full(installDirectory);installPath=install;
        var local=Full(localAppData);
        installLabel=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Domain+"\n"+install.ToUpperInvariant())));
        dir=Path.Combine(local,"LLMGateway-LocalAuthority","provider-key-layout-v1",installLabel);
        static bool Nested(string parent,string child)
        {
            var rel=Path.GetRelativePath(parent,child);
            return !Path.IsPathRooted(rel) && rel!=".." && !rel.StartsWith(".."+Path.DirectorySeparatorChar);
        }
        if(Nested(databaseDirectory,dir)||Nested(dir,databaseDirectory)||Nested(install,dir))
            throw new ArgumentException("Witness may not overlap application backup roots.");
        protector=new BoundProtector(user,machine);
    }

    private sealed record Marker(string Domain,string Install,Guid Epoch);
    private static void RejectReparse(string path)
    {
        // Static topology guard against redirected profiles, migrations, and junctions; this does
        // not claim to defend against an adversarial process with the same user's filesystem rights.
        for(string? p=path;p!=null;p=Path.GetDirectoryName(p))
        {
            try {if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Redirected witness location is not supported.");}
            catch(FileNotFoundException){}catch(DirectoryNotFoundException){}
        }
    }
    private void CheckPaths()
    {
        RejectReparse(databaseDirectory);RejectReparse(installPath);
        foreach(var f in new[]{"installation.dat","provider-key-layout-v1.lock","provider-key-layout-v1.inbox-read.lock","provider-key-layout-v1.witness.sqlite",
            "provider-key-layout-v1.witness.sqlite-journal","provider-key-layout-v1.witness.sqlite-shm","provider-key-layout-v1.witness.sqlite-wal"})
            RejectReparse(Path.Combine(dir,f));
    }

    private Marker ReadMarker()
    {
        using var file=new FileStream(MarkerPath,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length is <1 or >32768)throw new InvalidDataException("Invalid installation marker size.");
        var bytes=new byte[checked((int)file.Length)];file.ReadExactly(bytes);
        var value=protector.Unprotect(new UTF8Encoding(false,true).GetString(bytes));
        var m=JsonSerializer.Deserialize<Marker>(value)??throw new InvalidDataException("Invalid installation identity.");
        if(m.Domain!=Domain||m.Install!=installLabel||m.Epoch==Guid.Empty)
            throw new InvalidDataException("Installation identity mismatch.");
        return m;
    }

    internal KeyLayoutWitness? OpenExisting()=>Open(false);
    internal KeyLayoutWitness ProvisionForExplicitConsent()=>Open(true)!;
    private KeyLayoutWitness? Open(bool provision)
    {
        CheckPaths();
        if(!File.Exists(MarkerPath))
        {
            if(!provision)return null;
            Directory.CreateDirectory(dir);CheckPaths();
            // Do not manufacture a new authority over an existing ledger with a lost marker.
            if(Directory.EnumerateFileSystemEntries(dir).Any())
                throw new InvalidOperationException("Existing installation records need explicit recovery; no new identity was created.");
            var m=new Marker(Domain,installLabel,Guid.NewGuid());
            var bytes=Encoding.UTF8.GetBytes(protector.Protect(JsonSerializer.Serialize(m)));
            using(var f=new FileStream(MarkerPath,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
            {f.Write(bytes);f.Flush(flushToDisk:true);}
        }
        var current=ReadMarker();
        return new KeyLayoutWitness(dir,databaseDirectory,current.Epoch,protector,()=>{
            CheckPaths();
            if(ReadMarker()!=current)throw new InvalidDataException("Installation identity changed; authorization unavailable.");
        });
    }
}
