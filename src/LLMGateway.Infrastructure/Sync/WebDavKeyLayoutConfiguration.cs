using Microsoft.Data.Sqlite;

namespace LLMGateway.Infrastructure.Sync;

// Isolated writer/reader prototype. Not registered as a settings writer or network client.
// No password is decrypted, inspected, hashed or compared to decide whether the context changed.
internal sealed class WebDavKeyLayoutConfiguration(IDataDirectoryProvider directories, KeyLayoutWitness witness)
{
    private const string ExternalKey="provider-key-layout-v1:installation-wide-dav-configuration";
    private const string LocalKey="Sync.WebDav.KeyLayoutConfigurationEpoch";
    internal const string Url="Sync.WebDav.ServerUrl", Account="Sync.WebDav.UserName", Space="Sync.WebDav.SpaceId",
        Password="Sync.WebDav.ProtectedPassword", Passphrase="Sync.WebDav.ProtectedPassphrase";
    private static readonly HashSet<string> Keys=[Url,Account,Space,Password,Passphrase];
    internal sealed record Stamp(Guid Installation,Guid Generation);
    internal sealed class Snapshot(Stamp stamp,IReadOnlyDictionary<string,string> settings)
    {
        internal Stamp Stamp{get;}=stamp;
        internal IReadOnlyDictionary<string,string> Values{get;}=settings;
        public override string ToString()=>"Layout configuration snapshot (values omitted)";
    }
    private SqliteConnection Open()
    {
        var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=directories.GetFilePath("gateway.db"),
            Mode=SqliteOpenMode.ReadWrite,Pooling=false}.ToString());c.Open();return c;
    }
    private static string? Epoch(SqliteTransaction tx)
    {
        using var q=tx.Connection!.CreateCommand();q.Transaction=tx;q.CommandText="SELECT Value FROM app_settings WHERE Key=$k";
        q.Parameters.AddWithValue("$k",LocalKey);return q.ExecuteScalar() as string;
    }
    private static void Store(SqliteTransaction tx,string key,string value)
    {
        using var q=tx.Connection!.CreateCommand();q.Transaction=tx;q.CommandText="""
            INSERT INTO app_settings(Key,Value,UpdatedAtUtc) VALUES($key,$val,$now)
            ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value,UpdatedAtUtc=excluded.UpdatedAtUtc
            """;
        q.Parameters.AddWithValue("$key",key);q.Parameters.AddWithValue("$val",value);q.Parameters.AddWithValue("$now",DateTime.UtcNow);
        q.ExecuteNonQuery();
    }
    private string Envelope(Guid gen)=>witness.Installation.ToString("N")+":"+gen.ToString("N");
    private Stamp? Match(KeyLayoutWitness.Cell cell,SqliteTransaction tx)
    {
        var local=Epoch(tx);
        return Guid.TryParseExact(local,"N",out var g) && g!=Guid.Empty && cell.Read(ExternalKey)==Envelope(g)
            ?new(witness.Installation,g):null;
    }
    // Explicit, never automatic recovery. Changes authorization epoch only, not DAV settings.
    // A fresh generation is not consent or approval to publish.
    internal Stamp ResetForExplicitConsent()=>witness.Locked(true,cell=>Rotate(cell,null,null),null!)!;
    // Dirty edits are supplied by UI events, not determined by comparing credential values.
    // The caller must provide the exact version it displayed before saving any change.
    internal Stamp SaveDirty(Stamp expected,IReadOnlyDictionary<string,string> dirty)
    {
        var changes=dirty.ToDictionary(e=>e.Key,e=>e.Value,StringComparer.Ordinal);
        if(changes.Keys.Any(k=>!Keys.Contains(k)) || changes.Values.Any(v=>v==null))throw new ArgumentException("Invalid layout credential settings.");
        if(changes.Count==0)return CaptureStamp()==expected?expected:throw new InvalidOperationException("Configuration changed; reload before saving."); // No new epoch, no secret inspection/write.
        return witness.Locked<Stamp?>(false,cell=>Rotate(cell,expected,changes),null) ?? throw new InvalidOperationException("Configuration authority is unavailable.");
    }
    private Stamp Rotate(KeyLayoutWitness.Cell cell,Stamp? expected,IReadOnlyDictionary<string,string>? dirty)
    {
        // Hold external file lock from validation through ack; all adapters use external -> DB.
        using var c=Open();using var tx=c.BeginTransaction(deferred:false);
        if(expected!=null && Match(cell,tx)!=expected)throw new InvalidOperationException("Configuration changed; reload before saving.");
        var g=Guid.NewGuid();
        // A pending value never matches. In particular, do not expose the future final generation
        // before both the settings transaction and the independent final acknowledgement succeed.
        cell.Write(ExternalKey,"pending:"+Envelope(g));
        if(dirty!=null)foreach(var p in dirty)Store(tx,p.Key,p.Value);
        Store(tx,LocalKey,g.ToString("N"));tx.Commit();
        cell.Write(ExternalKey,Envelope(g));return new(witness.Installation,g);
    }
    internal Stamp? CaptureStamp()=>witness.Locked<Stamp?>(false,cell=>{
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);return Match(cell,tx);
    },null);
    // Only an actual execution (not a status rendering) may retrieve opaque configuration data.
    // Values and epoch are read in one SQLite snapshot. Under-lock callback may start but must not
    // await network I/O. This lock is NOT reentrant; do not nest a per-scope consent method.
    internal T WithSnapshot<T>(Stamp requested,Func<Snapshot,T> start)
    {
        var result=witness.Locked<(bool ok,T value)>(false,cell=>{
            using var c=Open();using var tx=c.BeginTransaction(deferred:false);
            if(Match(cell,tx)!=requested)throw new InvalidOperationException("Unverified configuration.");
            using var q=c.CreateCommand();q.Transaction=tx;
            q.CommandText="SELECT Key,Value FROM app_settings WHERE Key IN ($u,$a,$s,$p,$v)";
            foreach(var (k,v) in new[]{("$u",Url),("$a",Account),("$s",Space),("$p",Password),("$v",Passphrase)})q.Parameters.AddWithValue(k,v);
            var fields=new Dictionary<string,string>(StringComparer.Ordinal);
            using(var r=q.ExecuteReader())while(r.Read())fields.Add(r.GetString(0),r.GetString(1));
            return(true,start(new(requested,fields)));
        },default);
        return result.ok?result.value:throw new InvalidOperationException("Configuration authority is unavailable.");
    }
}
