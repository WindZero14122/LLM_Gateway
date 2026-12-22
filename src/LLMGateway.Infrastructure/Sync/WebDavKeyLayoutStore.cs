using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Infrastructure.Sync;

// Local storage only. Nothing in the network client, configuration loader or scheduler references it.
internal sealed class WebDavKeyLayoutStore(IDataDirectoryProvider directories)
{
    internal const string Extension = "provider-key-layout-v1";
    internal sealed record Scope
    {
        internal string Id { get; }
        private Scope(string id) => Id = id;

        // The future transport must supply the ACTUAL authenticated account and identity of the
        // verified vault (not its folder name). Neither a password nor a data key is accepted.
        internal static Scope FromVerifiedIdentity(string address, string actualAccount, string verifiedVaultFingerprint)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                string.IsNullOrWhiteSpace(actualAccount) || actualAccount.Length > 256 || actualAccount.Any(char.IsControl) ||
                !IsHash(verifiedVaultFingerprint)) throw new ArgumentException("Invalid scope identity.");
            return new(Hash(new[] { Extension, uri.AbsoluteUri.TrimEnd('/'), actualAccount, verifiedVaultFingerprint }));
        }
    }

    internal sealed record Grant(string Space, string Generation);
    // Order=null is an explicit tombstone. No editable alias in v1 local store, hence no accidental
    // publication of existing free-form credential text. Never carry any endpoint or binding proof.
    internal sealed record Item(string Provider, string Slot, int? SuggestedOrder);
    internal sealed record Delta(string Space, string? Parent, IReadOnlyList<Item> Changes);
    internal sealed record Inventory(string? Head, IReadOnlyList<Item> UnboundTemplates);

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = directories.GetFilePath("gateway.db"), Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true
        }.ToString());
        c.Open();
        return c;
    }

    private static string Hash<T>(T v) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(v)));
    private static bool IsHash(string? h) => h is {Length:64} && h.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Id(string? s, int limit) => s is {Length: > 0} && s.Length <= limit &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    private static SqliteCommand Cmd(SqliteTransaction t,string sql, params (string,object?)[] args)
    {
        var c = t.Connection!.CreateCommand();
        c.Transaction = t; c.CommandText = sql;
        foreach (var (key,value) in args) c.Parameters.AddWithValue(key,value ?? DBNull.Value);
        return c;
    }

    internal Grant? Consent(Scope scope, bool enabled)
    {
        using var c = Open(); using var t = c.BeginTransaction(deferred:false);
        using var save = Cmd(t,"""
            INSERT INTO dav_key_layout_scope(scope,enabled,generation) VALUES($s,$e,$g)
            ON CONFLICT(scope) DO UPDATE SET enabled=excluded.enabled,generation=excluded.generation
            WHERE enabled<>excluded.enabled
            """,("$s",scope.Id),("$e",enabled),("$g",Guid.NewGuid().ToString("N")));
        save.ExecuteNonQuery();
        var result = Get(t,scope); t.Commit(); return result;
    }

    internal Grant? Current(Scope scope)
    {
        using var c = Open(); using var t = c.BeginTransaction(deferred:true);
        return Get(t,scope);
    }
    private static Grant? Get(SqliteTransaction t, Scope s)
    {
        using var q=Cmd(t,"SELECT generation FROM dav_key_layout_scope WHERE scope=$s AND enabled=1",("$s",s.Id));
        return q.ExecuteScalar() is string g ? new(s.Id,g) : null;
    }

    private static void Require(SqliteTransaction t, Scope s, Grant grant)
    {
        if (Get(t,s) is not {} current || current != grant) throw new InvalidOperationException("Layout consent absent or changed.");
    }

    private static string? Head(SqliteTransaction t, Scope s)
    {
        using var q=Cmd(t,"SELECT head FROM dav_key_layout_scope WHERE scope=$s",("$s",s.Id));
        return q.ExecuteScalar() as string;
    }

    internal Inventory Read(Scope scope,Grant grant,bool includeTombstones=false)
    {
        using var c=Open(); using var t=c.BeginTransaction(deferred:true);
        Require(t,scope,grant); var head=Head(t,scope);
        using var q=Cmd(t,"SELECT provider,slot,suggested_order FROM dav_key_layout_template WHERE scope=$s AND ($all=1 OR suggested_order IS NOT NULL) ORDER BY CASE WHEN $all=0 THEN suggested_order ELSE 0 END,slot",("$s",scope.Id),("$all",includeTombstones));
        using var r=q.ExecuteReader(); var items=new List<Item>();
        while(r.Read()) items.Add(new(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetInt32(2)));
        return new(head,items);
    }

    // Explicit, local, single-slot action. Caller supplies the suggested order; no existing alias,
    // key, enable flag, sort order or test result is fetched. A template is NEVER a live binding.
    internal string CreateEmptyAliasTemplate(Scope scope,Grant grant,string provider,string slot,int suggestedOrder,string? expectedHead)
    {
        using var c=Open(); using var t=c.BeginTransaction(deferred:false);
        Require(t,scope,grant);
        using var eligible=Cmd(t,"""
            SELECT 1 FROM providers p JOIN provider_credentials k ON k.ProviderId=p.Id
            WHERE p.Id=$p AND k.Id=$k AND p.Kind='OpenAiCompatibleApiKey'
              AND p.BaseUrl<>'' AND p.BaseUrl=k.BaseUrlBinding AND p.Protocol=k.ProtocolBinding
            """,("$p",provider),("$k",slot));
        if (eligible.ExecuteScalar() is null) throw new InvalidOperationException("No eligible explicit local slot.");
        var head=Apply(t,scope,new(scope.Id,expectedHead,[new(provider,slot,suggestedOrder)]));
        t.Commit(); return head;
    }

    internal string ApplyUnbound(Scope scope, Grant grant, Delta changes)
    {
        using var c=Open(); using var t=c.BeginTransaction(deferred:false);
        Require(t,scope,grant);
        var id=Apply(t,scope,changes); t.Commit(); return id;
    }

    // Externally witnessed admission holds a SQLite writer reservation until the action starts.
    // It may start a request, but must NOT wait for its network result under this lock.
    internal sealed record Checkpoint(Grant Grant, long Revision, string? Head);
    internal Checkpoint? PeekCheckpoint(Scope scope)
    {
        using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=directories.GetFilePath("gateway.db"),
            Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
        c.Open();using var t=c.BeginTransaction(deferred:true);
        if(Get(t,scope) is not {} grant)return null;
        using var rev=Cmd(t,"SELECT SavedRevision FROM gateway_configuration_revision WHERE Id=1");
        return rev.ExecuteScalar() is long n && n>=0 ? new(grant,n,Head(t,scope)) : null;
    }
    internal T Guarded<T>(Scope scope, Func<Checkpoint,Func<Delta,string>,T> action)
    {
        using var c=Open(); using var t=c.BeginTransaction(deferred:false);
        var grant=Get(t,scope) ?? throw new InvalidOperationException("No local layout authorization.");
        using var rev=Cmd(t,"SELECT SavedRevision FROM gateway_configuration_revision WHERE Id=1");
        var revision=rev.ExecuteScalar() is long n && n>=0 ? n : throw new InvalidDataException("Missing configuration revision.");
        var value=action(new(grant,revision,Head(t,scope)),d=>Apply(t,scope,d));
        t.Commit(); return value;
    }

    private static string Apply(SqliteTransaction t,Scope scope,Delta delta)
    {
        if(delta.Space!=scope.Id || delta.Parent!=null && !IsHash(delta.Parent) ||
            delta.Changes is not {Count: >0 and <=256}) throw new InvalidDataException("Invalid layout envelope.");
        var ops=delta.Changes.ToArray(); var ids=new HashSet<string>(StringComparer.Ordinal);
        if(ops.Any(i=>i is null || !Id(i.Provider,128) || !Id(i.Slot,64) || i.SuggestedOrder is <0 or >65535 || !ids.Add(i.Slot)))
            throw new InvalidDataException("Invalid layout slots.");
        var id=Hash(new { Extension, Version=1, delta.Space, delta.Parent, Changes=ops });
        var old=Head(t,scope);
        if(old==id) return id;
        if(old!=delta.Parent) throw new InvalidOperationException("Layout changed; explicitly reconsider the edit.");
        using var put=Cmd(t,"""
            INSERT INTO dav_key_layout_template(scope,slot,provider,suggested_order) VALUES($s,$k,$p,$n)
            ON CONFLICT(scope,slot) DO UPDATE SET suggested_order=excluded.suggested_order
            WHERE provider=excluded.provider
            """,("$s",scope.Id),("$k",""),("$p",""),("$n",null));
        foreach(var i in ops)
        {
            put.Parameters["$k"].Value=i.Slot; put.Parameters["$p"].Value=i.Provider;
            put.Parameters["$n"].Value=(object?)i.SuggestedOrder ?? DBNull.Value;
            if(put.ExecuteNonQuery()!=1) throw new InvalidOperationException("Slot ownership differs; layout not applied.");
        }
        using var ack=Cmd(t,"UPDATE dav_key_layout_scope SET head=$h WHERE scope=$s",("$h",id),("$s",scope.Id));
        ack.ExecuteNonQuery(); return id;
    }
}
