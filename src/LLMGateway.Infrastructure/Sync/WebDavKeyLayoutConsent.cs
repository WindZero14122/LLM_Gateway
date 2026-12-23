using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Store = LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Infrastructure.Sync;

// Future host adapter must serialize changes with WithSelection; generation denotes the effective
// transport/configuration incarnation, NOT a hash of field values (which would allow ABA).
internal interface IKeyLayoutSelection
{
    T WithSelection<T>(Func<Store.Scope,Guid,T> action);
}

// Host must supply a private, install-local directory OUTSIDE database backup/roaming/sync scope.
// No default path and no production registration. SQLite FULL protects each external transaction.
// Synthetic tests inject their own directory/protector/installation incarnation, not DPAPI account data.
internal sealed class KeyLayoutWitness
{
    private readonly string directory;
    private readonly IReversibleSecretProtector protector;
    private readonly Action? validateInstallation;
    internal readonly Guid Installation;
    internal KeyLayoutWitness(string directory, string dbDirectory, Guid installation,
        IReversibleSecretProtector protector,Action? validateInstallation=null)
    {
        this.directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var rel=Path.GetRelativePath(Path.GetFullPath(dbDirectory),this.directory);
        if (installation==Guid.Empty || !(Path.IsPathRooted(rel) || rel==".." || rel.StartsWith(".."+Path.DirectorySeparatorChar)))
            throw new ArgumentException("Independent installation witness storage required.");
        Installation=installation;this.protector=protector;this.validateInstallation=validateInstallation;
    }

    // Hold across asynchronous network I/O, independently of the short local revoke/write lock.
    // A competing reader fails closed without sending. OS closes this handle on process death.
    internal IDisposable HoldInboxRead()
    {
        validateInstallation?.Invoke();
        return new FileStream(Path.Combine(directory,"provider-key-layout-v1.inbox-read.lock"),
            FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }    internal IDisposable ObserveInboxInvalidations(Action invalidate){
        validateInstallation?.Invoke();
        var watch=new FileSystemWatcher(directory,"*"){NotifyFilter=NotifyFilters.FileName|NotifyFilters.LastWrite|NotifyFilters.Size};
        static bool Relevant(string? name)=>name=="installation.dat"||name=="provider-key-layout-v1.lock"||
            name?.StartsWith("provider-key-layout-v1.witness.sqlite",StringComparison.Ordinal)==true;
        void Changed(object _, FileSystemEventArgs e){if(Relevant(e.Name))invalidate();}
        watch.Changed+=Changed;watch.Deleted+=Changed;watch.Created+=Changed;
        watch.Renamed+=(_,e)=>{if(Relevant(e.Name)||Relevant(e.OldName))invalidate();};
        watch.Error+=(_,_)=>invalidate();
        try{watch.EnableRaisingEvents=true;return watch;}
        catch{watch.Dispose();throw;}
    }    internal T Locked<T>(bool create, Func<Cell,T> action, T missing)
    {
        validateInstallation?.Invoke();
        if(!create && !Directory.Exists(directory)) return missing;
        if(create) Directory.CreateDirectory(directory);
        var path=Path.Combine(directory,"provider-key-layout-v1.witness.sqlite");
        // Serialize outside the SQLite transaction so revocation can be durable BEFORE a later
        // database operation, and an explicit re-consent cannot interleave between the two writes.
        var lockPath=Path.Combine(directory,"provider-key-layout-v1.lock");
        FileStream mutex;
        try {mutex=new FileStream(lockPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None);}
        catch(FileNotFoundException) when(!create){return missing;}
        catch(FileNotFoundException) when(create && !File.Exists(path))
        {
            // First explicit grant only. Never manufacture a missing lock beside an existing
            // ledger: it can contain still-valid grants for scopes other than this one.
            mutex=new FileStream(lockPath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        }
        using var gate=mutex;
        validateInstallation?.Invoke();
        if(!create && !File.Exists(path)) return missing;
        using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,
            Mode=create?SqliteOpenMode.ReadWriteCreate:SqliteOpenMode.ReadWrite, Pooling=false}.ToString());c.Open();
        using var setup=c.CreateCommand();setup.CommandText="PRAGMA synchronous=FULL;";
        if(create) setup.CommandText+="CREATE TABLE IF NOT EXISTS witness(scope TEXT PRIMARY KEY NOT NULL, envelope TEXT NOT NULL)";
        setup.ExecuteNonQuery();return action(new Cell(c,protector));
    }
    internal sealed class Cell(SqliteConnection c,IReversibleSecretProtector protector)
    {
        internal void AcceptSuggestion(string key,string expectedEnvelope,string nextEnvelope,string scope,long version,string? previousTemplateHash,string accepted)
        {
            using var tx=c.BeginTransaction(deferred:false);
            using var q=c.CreateCommand();q.Transaction=tx;
            q.CommandText="SELECT envelope FROM witness WHERE scope=$key";q.Parameters.AddWithValue("$key",key);
            if(q.ExecuteScalar() is not string stored||protector.Unprotect(stored)!=expectedEnvelope)
                throw new InvalidOperationException("Installation grant or inbox changed.");
            q.CommandText="CREATE TABLE IF NOT EXISTS key_layout_suggestion_approved(scope TEXT PRIMARY KEY,version INTEGER NOT NULL,envelope TEXT NOT NULL)";q.ExecuteNonQuery();
            q.CommandText="SELECT version FROM key_layout_suggestion_approved WHERE scope=$scope";q.Parameters.AddWithValue("$scope",scope);
            var current=q.ExecuteScalar();
            if((current is null?0:Convert.ToInt64(current))!=version)throw new InvalidOperationException("Approved local template changed.");
            if(current!=null){
                q.CommandText="SELECT envelope FROM key_layout_suggestion_approved WHERE scope=$scope";
                var prior=protector.Unprotect((string)q.ExecuteScalar()!);
                var actual=Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(prior)));
                if(actual!=previousTemplateHash)throw new InvalidDataException("Approved local snapshot does not match its protected witness.");
            }else if(previousTemplateHash!=null)throw new InvalidDataException("Missing approved local snapshot.");
            q.CommandText="INSERT INTO key_layout_suggestion_approved VALUES($scope,$v,$approved) ON CONFLICT(scope) DO UPDATE SET version=excluded.version,envelope=excluded.envelope";
            q.Parameters.AddWithValue("$v",checked(version+1));q.Parameters.AddWithValue("$approved",protector.Protect(accepted));q.ExecuteNonQuery();
            q.CommandText="UPDATE witness SET envelope=$next WHERE scope=$key";q.Parameters.AddWithValue("$next",protector.Protect(nextEnvelope));q.ExecuteNonQuery();
            tx.Commit();
        }
        internal string? ReadApprovedSuggestion(string scope,long expectedVersion,string? expectedHash)
        {
            if(expectedVersion<0)throw new InvalidDataException("Invalid approved template version.");
            using var exists=c.CreateCommand();
            exists.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='key_layout_suggestion_approved'";
            if(exists.ExecuteScalar() is null)
            {
                if(expectedVersion!=0||expectedHash!=null)throw new InvalidDataException("Missing approved local snapshot.");
                return null;
            }
            using var q=c.CreateCommand();
            q.CommandText="SELECT version,envelope FROM key_layout_suggestion_approved WHERE scope=$scope";
            q.Parameters.AddWithValue("$scope",scope);
            using var reader=q.ExecuteReader();
            if(!reader.Read())
            {
                if(expectedVersion!=0||expectedHash!=null)throw new InvalidDataException("Missing approved local snapshot.");
                return null;
            }
            var version=reader.GetInt64(0);
            if(version!=expectedVersion||expectedHash is null)
                throw new InvalidDataException("Approved local template version mismatch.");
            var plain=protector.Unprotect(reader.GetString(1));
            var actual=Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plain)));
            if(actual!=expectedHash)
                throw new InvalidDataException("Approved local snapshot does not match its protected witness.");
            return plain;
        }
        internal string? Read(string key)
        {
            using var q=c.CreateCommand();q.CommandText="SELECT envelope FROM witness WHERE scope=$s";
            q.Parameters.AddWithValue("$s",key);
            return q.ExecuteScalar() is string s ? protector.Unprotect(s) : null;
        }
        internal void Write(string key,string? value)
        {
            using var q=c.CreateCommand();q.Parameters.AddWithValue("$s",key);
            if(value is null) q.CommandText="DELETE FROM witness WHERE scope=$s";
            else
            {
                q.CommandText="INSERT INTO witness VALUES($s,$v) ON CONFLICT(scope) DO UPDATE SET envelope=excluded.envelope";
                q.Parameters.AddWithValue("$v",protector.Protect(value));
            }
            q.ExecuteNonQuery();
        }
    }
}

internal sealed class WebDavKeyLayoutConsent(Store local,KeyLayoutWitness external,IKeyLayoutSelection selected)
{
    // A gate minted only for this configuration, consent and observed local state.
    internal sealed record Lease(string Domain,Guid Installation,Guid Configuration,Store.Checkpoint Database);
    private Lease Stamp(Guid cfg,Store.Checkpoint db)=>new(Store.Extension,external.Installation,cfg,db);
    private static Exception Denied()=>new InvalidOperationException("Key-layout authorization is absent, stale or changed.");
    private bool Matches(Lease? stamp,Store.Scope s,Guid cfg,Store.Checkpoint point)=>
        cfg!=Guid.Empty && point.Grant.Space==s.Id && stamp==Stamp(cfg,point);

    internal Lease ExplicitEnable(Store.Scope expected) =>
        selected.WithSelection((s,cfg)=>{
            if(s!=expected || cfg==Guid.Empty) throw Denied();
            return external.Locked<Lease>(true, cell=>{
                cell.Write(s.Id,null); // if any later step fails, old consent is already dead
                local.Consent(s,false);local.Consent(s,true);  // fresh, not inherited from restored DB
                return local.Guarded(s,(point,_)=>{
                    var stamp=Stamp(cfg,point);
                    // Persist the starting baseline BEFORE making this grant usable. Never recreate
                    // a missing ledger during sync; nonempty pre-existing history is parked.
                    if(cell.Read(s.Id+":journal")==null)cell.Write(s.Id+":journal",WebDavKeyLayoutJournal.SeedLedger(stamp));
                    cell.Write(s.Id,JsonSerializer.Serialize(stamp));return stamp;
                });
            },null!);
        });

    internal void Revoke(Store.Scope scope)
    {
        // Never report success while an unavailable witness might still contain an active grant.
        // If the witness comes back, the durable local OFF still rejects the old grant; retrying
        // Revoke removes the external half. Restoring BOTH halves before retry is outside this
        // guarantee and is exactly why a partial revocation is surfaced as unsuccessful.
        bool externalCleared=false;
        try
        {
            var done=external.Locked(false,cell=>{
                cell.Write(scope.Id,null);externalCleared=true;
                local.Consent(scope,false);return true;
            },false);
            if(!done) throw new IOException("Layout authorization witness unavailable; retry revocation.");
        }
        catch(Exception failure) when(!externalCleared && failure is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException or CryptographicException or FormatException or JsonException or System.ComponentModel.Win32Exception or System.Text.DecoderFallbackException)
        {
            try {local.Consent(scope,false);}
            catch(Exception fallback)
            {
                throw new AggregateException("Revocation incomplete: both authorization stores unavailable. Retry before syncing.",failure,fallback);
            }
            throw new IOException("Local layout access denied; external revocation unconfirmed. Retry when witness is available.",failure);
        }
    }

    private Lease? Read(KeyLayoutWitness.Cell cell,Store.Scope s)
    {
        try {return cell.Read(s.Id) is string j ? JsonSerializer.Deserialize<Lease>(j) : null;}
        catch(Exception e) when(e is CryptographicException or FormatException or JsonException or InvalidDataException)
        {
            cell.Write(s.Id,null);return null;
        }
    }

    // Rendering a status is not a consent check. In particular SQLite read-only transactions
    // on a clean WAL database can create -shm/-wal, and even resolving a data path can mkdir.
    // No status renderer may open the stores or infer that an earlier check remains valid.
    internal enum PassiveStatus { NoScopeSelected, NotVerified }
    internal static PassiveStatus StatusForDisplay(Store.Scope? selectedScope) =>
        selectedScope is null ? PassiveStatus.NoScopeSelected : PassiveStatus.NotVerified;

    internal Lease? Current(Store.Scope expected)=>selected.WithSelection((s,cfg)=>{
        if(s!=expected || cfg==Guid.Empty)return null;
        return external.Locked<Lease?>(false,cell=>{
            var saved=Read(cell,s);if(saved==null)return null;
            if(local.Current(s)==null){cell.Write(s.Id,null);return null;}
            return local.Guarded<Lease?>(s,(point,_)=>{
                if(Matches(saved,s,cfg,point))return saved;
                cell.Write(s.Id,null);return null;
            });
        },null);
    });

    // Revalidate immediately before each network operation (including HEAD PUT), not just per cycle.
    // Queue/start it synchronously; await its returned Task only after all locks are released.
    internal T Admit<T>(Store.Scope expected,Lease lease,Func<T> start)=>
        Checked(expected,lease,(_,_,_)=>start(),false).value;

    internal Lease Apply(Store.Scope expected,Lease lease,Store.Delta delta)=>
        Checked(expected,lease,(apply,_,_)=>apply(delta),true).next;

    internal Store.Inventory Snapshot(Store.Scope s,Lease lease)=>
        Admit(s,lease,()=>local.Read(s,lease.Database.Grant,includeTombstones:true));

    internal string? Ledger(Store.Scope s,Lease lease)=>Checked(s,lease,(_,_,cell)=>cell.Read(s.Id+":journal"),false).value;
    internal void CompareLedger(Store.Scope s,Lease lease,string? expected,string next)=>
        Checked(s,lease,(_,_,cell)=>{
            if(cell.Read(s.Id+":journal")!=expected)throw new InvalidOperationException("Layout journal changed.");
            cell.Write(s.Id+":journal",next);return true;
        },false);

    private (T value,Lease next) Checked<T>(Store.Scope expected,Lease lease,
        Func<Func<Store.Delta,string>,Lease,KeyLayoutWitness.Cell,T> run,bool writeLocal)=>
        selected.WithSelection((s,cfg)=>{
            if(expected!=s)throw Denied();
            return external.Locked<(T,Lease)>(false,cell=>{
                var saved=Read(cell,s);
                if(saved==null || lease!=saved)throw Denied();
                // Finish local commit BEFORE advancing external witness; crash between commits leaves
                // mismatched state and requires explicit consent. Do not silently self-heal.
                var (value,next)=local.Guarded(s,(point,apply)=>{
                    if(!Matches(saved,s,cfg,point)){cell.Write(s.Id,null);throw Denied();}
                    string? head=point.Head;
                    var v=run(delta=>head=apply(delta),saved,cell);
                    if(writeLocal && head!=point.Head)
                    {
                        // Burn the old durable permit BEFORE the DB commit. Even if COMMIT or
                        // replacement witness write fails, restoring the old DB cannot revive it.
                        cell.Write(s.Id,null);
                        return (v,Stamp(cfg,point with {Head=head}));
                    }
                    return (v,saved);
                });
                if(next!=saved)cell.Write(s.Id,JsonSerializer.Serialize(next));
                return (value,next);
            },default) is var result && result.Item2!=null ? result : throw Denied();
        });
}
