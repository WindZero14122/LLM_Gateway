using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using LLMGateway.Infrastructure.Sync;
using G=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutFixedGrant;

namespace LLMGateway.Tests;

public sealed partial class WebDavKeyLayoutLoopbackProofTests
{
    private sealed class UiQueue:SynchronizationContext{
        private readonly Queue<(SendOrPostCallback,object?)> work=new();
        public override void Post(SendOrPostCallback fn,object? state){lock(work)work.Enqueue((fn,state));}
        internal void Drain(){while(true){(SendOrPostCallback,object?) job;lock(work){if(!work.TryDequeue(out job))return;}job.Item1(job.Item2);}}
    }
    private static async Task ExerciseInbox(string scenario,string dir,Uri uri,X509Certificate2 ca,byte[] body,string fingerprint){
        var vault=JsonSerializer.Deserialize<VaultHeader>(body)!;
        var remoteKey=SyncVaultCrypto.UnlockDataKey(vault,"fixture passphrase");
        var a=Guid.NewGuid();var b=Guid.NewGuid();
        KeyLayoutWitness Witness(Guid d)=>new(Path.Combine(dir,d.ToString("N")),Path.Combine(dir,"business"),d,new Fake());
        G Reopen(Guid d)=>new(Witness(d));
        var sender=Reopen(a);var receiver=Reopen(b);
        G.Lease Enroll(G g)=>g.Enroll(uri.AbsoluteUri,"owner","fixed","fixture",fingerprint,"fixture passphrase");
        var src=Enroll(sender);var target=Enroll(receiver);
        const string cell="key-layout-fixed-download/v1";
        var db=Path.Combine(dir,b.ToString("N"),"provider-key-layout-v1.witness.sqlite");
        void Sql(string sql){using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db,Pooling=false}.ToString());c.Open();using var q=c.CreateCommand();q.CommandText=sql;q.ExecuteNonQuery();}
        int CountApproved(){
            using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db,Pooling=false}.ToString());c.Open();using var q=c.CreateCommand();q.CommandText="SELECT count(*) FROM sqlite_master WHERE name='key_layout_suggestion_approved'";if((long)q.ExecuteScalar()! ==0)return 0;
            q.CommandText="SELECT count(*) FROM key_layout_suggestion_approved";return (int)(long)q.ExecuteScalar()!;
        }
        sender.AllocateLocalPair(src);Assert.Throws<InvalidOperationException>(()=>sender.EnableInboxForExplicitConsent(src));
        var offer=sender.CreateExplicitPairingOffer(src,vault);
        Assert.Equal(offer.Pair,receiver.AcceptExplicitPairingOffer(target,vault,offer.Packet));
        // Merely pairing is not automatic read permission.
        await Assert.ThrowsAsync<InvalidOperationException>(()=>receiver.ReceiveInboxLoopback(new(target,Guid.NewGuid()),ca,CancellationToken.None));
        var grant=receiver.EnableInboxForExplicitConsent(target);var head=new G.Head(1,target.Scope,"fixture",Guid.NewGuid(),null,
            [new(a,src.Generation,false),new(b,target.Generation,false)],[new(offer.Pair.Provider,offer.Pair.Slot,7)],[]);
        var aad=Encoding.UTF8.GetBytes(cell+"/"+target.Scope+"/fixture/head");
        byte[] Wrap(byte[] json)=>SyncVaultCrypto.EncryptBytes(json,remoteKey,aad);
        var good=Wrap(JsonSerializer.SerializeToUtf8Bytes(head));var path=Path.Combine(dir,"head.bin");
        File.WriteAllBytes(path,good);
        if(scenario=="inboxLocalCrash"){
            // Reconstruct a durable interrupted read at exactly the committed SQLite boundary,
            // not a physical hardware power-loss claim.
            Witness(b).Locked(false,c=>{
                var node=System.Text.Json.Nodes.JsonNode.Parse(c.Read(cell)!)!;
                node["Inbox"]!["InFlight"]=Guid.NewGuid().ToString();c.Write(cell,node.ToJsonString());return true;
            },false);
            var restarted=Reopen(b);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>restarted.ReceiveInboxLoopback(grant,ca,CancellationToken.None));
            Assert.Throws<InvalidDataException>(()=>restarted.CurrentInboxTicket(grant));Assert.Null(restarted.RecoverExistingInboxGrant());return;
        }
        if(scenario=="inboxTlsError"){
            Assert.Null(await receiver.ReceiveInboxLoopback(grant,ca,CancellationToken.None));Assert.Null(receiver.CurrentInboxTicket(grant));Assert.Equal(0,CountApproved());return;
        }
        if(scenario=="inboxManualUnaffected"){
            var shown=false;var manual=receiver.PresentManualLoopback(target,p=>shown=p.UnverifiedHistory,ca,CancellationToken.None);
            for(int i=0;i<200&&!File.Exists(Path.Combine(dir,"paused"));i++)await Task.Delay(20);
            Assert.True(File.Exists(Path.Combine(dir,"paused")));
            Reopen(b).DisableInbox(target);File.WriteAllText(Path.Combine(dir,"released"),"1");
            Assert.True(await manual);Assert.True(shown);Assert.Null(receiver.RecoverExistingInboxGrant());return;
        }
        var read=receiver.ReceiveInboxLoopback(grant,ca,CancellationToken.None);
        if(scenario.StartsWith("inboxChallenge",StringComparison.Ordinal)||scenario.StartsWith("inboxVault",StringComparison.Ordinal)){
            for(int i=0;i<200&&!File.Exists(Path.Combine(dir,"paused"));i++)await Task.Delay(20);
            Assert.True(File.Exists(Path.Combine(dir,"paused")));
            var other=Reopen(b);Assert.Null(other.RecoverExistingInboxGrant()); // a read is outstanding
            if(scenario=="inboxVaultRevoke")other.Revoke();
            else{
                other.DisableInbox(target);Assert.Null(other.RecoverExistingInboxGrant());
                if(scenario=="inboxChallengeRegrant"){
                    var next=other.EnableInboxForExplicitConsent(target);Assert.NotEqual(grant,next);
                    Assert.Null(other.RecoverExistingInboxGrant(grant));Assert.Equal(next,other.RecoverExistingInboxGrant());
                }
            }
            File.WriteAllText(Path.Combine(dir,"released"),"1");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>read);
            var lines=File.ReadAllLines(Path.Combine(dir,"requests"));
            if(scenario.StartsWith("inboxChallenge",StringComparison.Ordinal))
                Assert.Equal(new[]{"/root/LLMGateway/fixture/vault.json 0"},lines);
            else Assert.Equal(new[]{"/root/LLMGateway/fixture/vault.json 0","/root/LLMGateway/fixture/vault.json 1"},lines);
            if(scenario!="inboxVaultRevoke"){
                // Disabling the automatic inbox must not revoke explicit manual inspection.
                var shown=false;Assert.True(await receiver.PresentManualLoopback(target,p=>shown=p.UnverifiedHistory,ca,CancellationToken.None));
                Assert.True(shown);
            }else Assert.Null(other.RecoverExistingInboxGrant());
            return;
        }
        if(scenario=="inboxRace"){
            for(int i=0;i<150&&!File.Exists(Path.Combine(dir,"entered"));i++)await Task.Delay(25);
            Assert.True(File.Exists(Path.Combine(dir,"entered")));
            await Assert.ThrowsAsync<IOException>(()=>Reopen(b).ReceiveInboxLoopback(grant,ca,CancellationToken.None));
            File.WriteAllText(Path.Combine(dir,"release"),"ok");
        }
        var ticket=Assert.IsType<G.InboxTicket>(await read);Assert.Equal(0,CountApproved());
        var restartedReceiver=Reopen(b);Assert.Equal(grant,restartedReceiver.RecoverExistingInboxGrant());Assert.Equal(ticket,restartedReceiver.CurrentInboxTicket(grant));
        if(scenario=="inboxRace"){
            var old=SynchronizationContext.Current;var dispatcher=new UiQueue();SynchronizationContext.SetSynchronizationContext(dispatcher);
            try{
                var count=-1;using var view=receiver.AttachUi(v=>count=v.Suggestions.Length);
                view.Bind(ticket);Assert.Equal(1,count);
                restartedReceiver.Revoke();dispatcher.Drain();Assert.Equal(0,count);
                Assert.Throws<InvalidOperationException>(()=>view.Bind(ticket));Assert.Equal(0,count);
            }finally{SynchronizationContext.SetSynchronizationContext(old);}
            return;
        }
        if(scenario=="inboxQuarantine"){
            // Authenticated incompatible JSON (not network error) must survive restoring the old head.
            var raw=JsonSerializer.Serialize(head).Insert(1,"\"UnexpectedField\":123,");File.WriteAllBytes(path,Wrap(Encoding.UTF8.GetBytes(raw)));
            await Assert.ThrowsAsync<JsonException>(()=>restartedReceiver.ReceiveInboxLoopback(grant,ca,CancellationToken.None));
            File.WriteAllBytes(path,good);
            await Assert.ThrowsAsync<InvalidDataException>(()=>Reopen(b).ReceiveInboxLoopback(grant,ca,CancellationToken.None));
            Assert.Throws<InvalidDataException>(()=>receiver.ApproveTemplateExplicitly(ticket));return;
        }
        if(scenario=="inboxCommitFault"){
            Sql("CREATE TRIGGER fixture_fail BEFORE UPDATE ON witness BEGIN SELECT RAISE(ABORT,'fixture transaction interruption'); END;");
            Assert.Throws<SqliteException>(()=>restartedReceiver.ApproveTemplateExplicitly(ticket));Assert.Equal(0,CountApproved());
            Sql("DROP TRIGGER fixture_fail");Assert.Equal(ticket,Reopen(b).CurrentInboxTicket(grant));return;
        }
        if(scenario=="inboxApprovalChanged"){
            receiver.ApproveTemplateExplicitly(ticket);
            var digest=Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(head)));
            var second=head with{Parent=digest,Revision=Guid.NewGuid(),Templates=[new(offer.Pair.Provider,offer.Pair.Slot,8)]};
            File.WriteAllBytes(path,Wrap(JsonSerializer.SerializeToUtf8Bytes(second)));
            var next=Assert.IsType<G.InboxTicket>(await restartedReceiver.ReceiveInboxLoopback(grant,ca,CancellationToken.None));
            Sql("UPDATE key_layout_suggestion_approved SET envelope='e30='");
            Assert.Throws<InvalidDataException>(()=>receiver.ApproveTemplateExplicitly(next));Assert.Equal(next,receiver.CurrentInboxTicket(grant));return;
        }
        if(scenario=="inboxProcessDeath"){
            // Real separate process dies with an uncommitted SQLite transaction. This proves
            // journal rollback for abrupt process exit, not real disk/controller power loss.
            var py="import sqlite3,os,sys;c=sqlite3.connect(sys.argv[1]);c.execute('PRAGMA synchronous=FULL');c.execute('BEGIN IMMEDIATE');c.execute('UPDATE witness SET envelope=?',('interrupted',));c.execute('CREATE TABLE key_layout_suggestion_approved(scope TEXT PRIMARY KEY,version INTEGER NOT NULL,envelope TEXT NOT NULL)');os._exit(73)";
            using var child=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                OperatingSystem.IsWindows()?"python.exe":"python3"){UseShellExecute=false,CreateNoWindow=true,
                ArgumentList={"-I","-B","-c",py,db}})!;
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));Assert.Equal(73,child.ExitCode);
            Assert.Equal(ticket,Reopen(b).CurrentInboxTicket(grant));Assert.Equal(0,CountApproved());return;
        }
        if(scenario=="inboxRollback"){
            // Both sides restored: forced old bytes are indistinguishable. The honest UX
            // remains 'history unverified' and the independent table remains unchanged.
            var snapshot=File.ReadAllBytes(db);
            receiver.DisableInbox(target);File.WriteAllBytes(db,snapshot);File.WriteAllBytes(path,good);
            var restored=Reopen(b);var item=Assert.IsType<G.InboxTicket>(await restored.ReceiveInboxLoopback(grant,ca,CancellationToken.None));
            var prev=SynchronizationContext.Current;SynchronizationContext.SetSynchronizationContext(new UiQueue());try{
                var marked=false;using var view=restored.AttachUi(v=>{if(v.Suggestions.Length>0)marked=v.UnverifiedHistory;});
                view.Bind(item);Assert.True(marked);Assert.Equal(0,CountApproved());
            }finally{SynchronizationContext.SetSynchronizationContext(prev);}return;
        }
        Assert.Equal(ticket,await receiver.ReceiveInboxLoopback(grant,ca,CancellationToken.None));
        restartedReceiver.ApproveTemplateExplicitly(ticket);Assert.Equal(1,CountApproved());
        Assert.Throws<InvalidOperationException>(()=>receiver.ApproveTemplateExplicitly(ticket));
        Assert.Null(await receiver.ReceiveInboxLoopback(grant,ca,CancellationToken.None));
        Assert.Equal(1,CountApproved());Assert.False(Directory.Exists(Path.Combine(dir,"business")));
    }
}
