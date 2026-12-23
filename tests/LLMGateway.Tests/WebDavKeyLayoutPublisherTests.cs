using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using LLMGateway.Infrastructure.Sync;
using G=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutFixedGrant;

namespace LLMGateway.Tests;
public sealed partial class WebDavKeyLayoutLoopbackProofTests
{
    private static async Task ExercisePublisher(string scenario,string dir,Uri uri,X509Certificate2 ca,byte[] body,string fp)
    {
        var vault=JsonSerializer.Deserialize<VaultHeader>(body)!;
        var senderId=Guid.NewGuid();var readerId=Guid.NewGuid();var stop=CancellationToken.None;
        G Open(Guid id)=>new(new KeyLayoutWitness(Path.Combine(dir,id.ToString("N")),Path.Combine(dir,"never-business"),id,new Fake()));
        G.Lease Pair(G g)=>g.Enroll(uri.AbsoluteUri,"owner","fixed","fixture",fp,"fixture passphrase");
        var sender=Open(senderId);var receiver=Open(readerId);var src=Pair(sender);var dest=Pair(receiver);
        var local=sender.CreateExplicitPairingOffer(src,vault);Assert.Equal(local.Pair,receiver.AcceptExplicitPairingOffer(dest,vault,local.Packet));
        Assert.Null(receiver.RecoverExistingPublicationGrant());var inbox=receiver.EnableInboxForExplicitConsent(dest);
        var (writer,offer)=sender.EnablePublisherExplicitly(src,vault);
        var ack=receiver.TrustPublisherExplicitly(inbox,vault,offer);sender.ConfirmAudienceExplicitly(writer,vault,ack);
        // Same vault key but a different fixed authenticated account must not accept the handoff.
        var elsewhere=Open(Guid.NewGuid());var otherIdentity=elsewhere.Enroll(uri.AbsoluteUri,"another-user","other","fixture",fp,"fixture passphrase");
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(()=>elsewhere.AcceptExplicitPairingOffer(otherIdentity,vault,local.Packet));
        await Assert.ThrowsAsync<InvalidDataException>(()=>sender.PreparePublicationLoopback(writer,[new(250,7)],ca,stop));
        Assert.Equal(G.LocalWriterStatus.None,sender.InspectLocalWriterStatus(src));
        var prepared=await sender.PreparePublicationLoopback(writer,[new(1,7)],ca,stop);var shown=false;
        var firstTicket=sender.ShowExactProposal(prepared,s=>{Assert.Null(s.Exact.Base);Assert.Null(s.Exact.BaseTag);Assert.Equal(uri.AbsoluteUri,s.Target);
            Assert.Equal("owner",s.Account);Assert.Equal(readerId,s.Exact.Reader);Assert.Equal(new G.LocalSuggestion(1,7),Assert.Single(s.Rows.ToArray()));shown=true;});
        Assert.True(shown);Assert.Equal(G.LocalWriterStatus.AwaitingConfirmation,sender.InspectLocalWriterStatus(src));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>sender.ConfirmPublicationLoopback(firstTicket with{Nonce=Guid.Empty},ca,stop));
        Assert.False(File.Exists(Path.Combine(dir,"published.bin")));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>sender.ConfirmPublicationLoopback(firstTicket with{Exact=prepared with{Payload=new string('a',64)}},ca,stop));
        void Drop()=>File.WriteAllText(Path.Combine(dir,"drop-ack"),"yes");
        string[] Writes()=>File.Exists(Path.Combine(dir,"pub-writes"))?File.ReadAllLines(Path.Combine(dir,"pub-writes")):[];
        var remoteFile=Path.Combine(dir,"published.bin");var seq=Path.Combine(dir,"seq");
        if(scenario is "pubCancel" or "pubCancelAtVault"){
            File.WriteAllText(Path.Combine(dir,"arm-pause"),"yes");var running=sender.ConfirmPublicationLoopback(firstTicket,ca,stop);
            for(int i=0;i<200&&!File.Exists(Path.Combine(dir,"at-writer-challenge"));i++)await Task.Delay(20);
            Assert.True(File.Exists(Path.Combine(dir,"at-writer-challenge")));var other=Open(senderId);if(scenario=="pubCancelAtVault")Pair(other);else other.DisablePublisher(src);
            if(scenario=="pubCancel")other.EnablePublisherExplicitly(src,vault);File.WriteAllText(Path.Combine(dir,"resume-writer"),"1");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>running);Assert.Empty(Writes());return;
        }
        if(scenario=="pubReconcileFail"){
            var failedReconcile=await sender.ConfirmPublicationLoopback(firstTicket,ca,stop);
            Assert.Equal(G.PublishStatus.UnknownReceipt,failedReconcile);
            Assert.Equal(G.LocalWriterStatus.MayHaveBeenSent,sender.InspectLocalWriterStatus(src));
            Assert.Equal(new[]{"- *"},Writes());
            File.Delete(Path.Combine(dir,"fail-reconcile"));
            Assert.Equal(G.PublishStatus.Confirmed,await sender.ReconcilePublicationLoopback(writer,ca,stop));
            Assert.Single(Writes());
            // Corrupt/quarantine recovery lookup must return null without throwing.
            var senderDb=Path.Combine(dir,senderId.ToString("N"),"provider-key-layout-v1.witness.sqlite");
            using var sconn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=senderDb,Pooling=false}.ToString());sconn.Open();
            using var corrupt=sconn.CreateCommand();corrupt.CommandText="UPDATE witness SET envelope='not-json' WHERE scope='key-layout-fixed-download/v1'";corrupt.ExecuteNonQuery();
            Assert.Null(Open(senderId).RecoverExistingPublicationGrant());
            return;
        }
        if(scenario=="pubLost")Drop();
        var first=await sender.ConfirmPublicationLoopback(firstTicket,ca,stop);Assert.Equal(new[]{"- *"},Writes());
        if(scenario=="pubLost"){
            Assert.Equal(G.PublishStatus.UnknownReceipt,first);Assert.Equal(G.LocalWriterStatus.MayHaveBeenSent,sender.InspectLocalWriterStatus(src));sender=Open(senderId);
            Assert.Equal(writer,sender.RecoverExistingPublicationGrant());Assert.Throws<InvalidOperationException>(()=>sender.EnablePublisherExplicitly(src,vault));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>sender.ConfirmPublicationLoopback(firstTicket,ca,stop));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>sender.PreparePublicationLoopback(writer,[new(1,9)],ca,stop));
            Assert.Equal(G.PublishStatus.Confirmed,await sender.ReconcilePublicationLoopback(writer,ca,stop));Assert.Single(Writes());
        }else Assert.Equal(G.PublishStatus.Confirmed,first);
        async Task ReceiveAndApprove(int order){
            var t=Assert.IsType<G.InboxTicket>(await receiver.ReceiveInboxLoopback(inbox,ca,stop));
            var prev=SynchronizationContext.Current;SynchronizationContext.SetSynchronizationContext(new UiQueue());try{
                var ok=false;using var ui=receiver.AttachUi(v=>{if(v.Suggestions.Length!=0){Assert.True(v.UnverifiedHistory);Assert.Equal(new G.LocalSuggestion(1,order),v.Suggestions[0]);ok=true;}});
                ui.Bind(t);Assert.True(ok);
            }finally{SynchronizationContext.SetSynchronizationContext(prev);}
            receiver.ApproveTemplateExplicitly(t);Assert.Null(receiver.CurrentInboxTicket(inbox));
        }
        await ReceiveAndApprove(7);Assert.Equal(G.LocalWriterStatus.ReceiptVerified,sender.InspectLocalWriterStatus(src));Assert.False(Directory.Exists(Path.Combine(dir,"never-business")));
        if(scenario=="pubLost")return;
        if(scenario=="pubForeign"){
            var other=Open(Guid.NewGuid());var otherLease=Pair(other);var slot=other.CreateExplicitPairingOffer(otherLease,vault);
            var separate=Open(Guid.NewGuid());var sl=Pair(separate);separate.AcceptExplicitPairingOffer(sl,vault,slot.Packet);
            var r=separate.EnableInboxForExplicitConsent(sl);var foreign=other.EnablePublisherExplicitly(otherLease,vault);
            other.ConfirmAudienceExplicitly(foreign.Grant,vault,separate.TrustPublisherExplicitly(r,vault,foreign.Offer));
            await Assert.ThrowsAsync<InvalidDataException>(()=>other.PreparePublicationLoopback(foreign.Grant,[new(1,2)],ca,stop));
            Assert.Single(Writes());return;
        }
        var p=scenario=="pubTombstone"?await sender.PrepareRecipientRevocationLoopback(writer,ca,stop):
            await sender.PreparePublicationLoopback(writer,[new(1,12)],ca,stop);
        Assert.NotNull(p.Base);Assert.Equal("\"rev-1\"",p.BaseTag);
        var prior=File.ReadAllBytes(remoteFile);
        if(scenario=="pubCAS")File.WriteAllText(seq,"2"); // same genuine bytes, independently changed strong validator
        if(scenario=="pubRollback")Drop();
        var approved=sender.ShowExactProposal(p,view=>Assert.Equal(p,view.Exact));
        var second=await sender.ConfirmPublicationLoopback(approved,ca,stop);
        Assert.Equal(new[]{"- *","\"rev-1\" -"},Writes());
        if(scenario is "pubCAS" or "pubRollback"){
            Assert.Equal(scenario=="pubCAS"?G.PublishStatus.Conflict:G.PublishStatus.UnknownReceipt,second);
            if(scenario=="pubRollback"){File.WriteAllBytes(remoteFile,prior);File.WriteAllText(seq,"1");}
            var restarted=Open(senderId);
            Assert.Equal(G.PublishStatus.UnknownReceipt,await restarted.ReconcilePublicationLoopback(writer,ca,stop));
            Assert.Equal(2,Writes().Length);return;
        }
        Assert.Equal(G.PublishStatus.Confirmed,second);
        if(scenario=="pubTombstone"){
            await Assert.ThrowsAsync<InvalidDataException>(()=>receiver.ReceiveInboxLoopback(inbox,ca,stop));
            Assert.Null(receiver.RecoverExistingInboxGrant());await Assert.ThrowsAsync<InvalidOperationException>(()=>sender.PreparePublicationLoopback(writer,[new(1,3)],ca,stop));
            Assert.Equal(2,Writes().Length);return;
        }
        await ReceiveAndApprove(12);
        var db=Path.Combine(dir,readerId.ToString("N"),"provider-key-layout-v1.witness.sqlite");
        using var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db,Pooling=false}.ToString());conn.Open();
        using var q=conn.CreateCommand();q.CommandText="SELECT version FROM key_layout_suggestion_approved";Assert.Equal(2L,q.ExecuteScalar());
    }
}
