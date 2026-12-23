using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Store=LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Infrastructure.Sync;

// Single-writer, explicitly approved changes only. Raw URLs, credentials, route configs,
// user strings and provider keys are not accepted as template payload inputs.
internal sealed partial class WebDavKeyLayoutFixedGrant
{
    internal sealed record WriterIdentity(Guid Device,Guid LeaseGeneration,Guid WriterGrant);
    internal sealed record PublicationGrant(Lease Lease,WriterIdentity Writer);
    private sealed record PeerTrust(WriterIdentity Writer,LocalPair[] Slots);
    private sealed record PublisherState(WriterIdentity Writer,Permit? Reader,LocalPair[] Slots);
    private sealed record Offer(int Version,WriterIdentity Writer,LocalPair[] Slots);
    private sealed record Acknowledgement(int Version,Offer Offer,Permit Reader);
    internal sealed record ApprovalTicket(Guid Instance,Guid Nonce,Proposal Exact);
    internal sealed record Proposal(PublicationGrant Grant,Guid Operation,string? Base,string? BaseTag,string Payload,Guid Reader,bool RevokeAudience=false);
    private sealed record Plan(Proposal Proposal,Head Target,string TargetDigest,string SlotMap);
    private sealed record Ledger(int Version,Guid Device,string Scope,string? Confirmed,string? ConfirmedTag,Plan? Prepared,Plan? Uncertain,Guid DisplayNonce=default);
    private sealed record RemoteHead(Head? Head,string? Digest,string? Tag);
    internal enum PublishStatus { Confirmed, UnknownReceipt, Conflict }
    private const string RootReceipt="0000000000000000000000000000000000000000000000000000000000000000";
    private static string Digest(byte[] b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private static string DigestObject<T>(T v)=>Digest(JsonSerializer.SerializeToUtf8Bytes(v));
    private static bool ValidWriter(WriterIdentity? w)=>w!=null&&w.Device!=Guid.Empty&&w.LeaseGeneration!=Guid.Empty&&w.WriterGrant!=Guid.Empty;
    private static string Payload(Head h)=>DigestObject(new{h.Version,h.Scope,h.Space,h.Owner,h.Revision,h.Parent,h.Permits,h.Templates});
    private static bool Receipts(Head h)
    {
        if(!ValidWriter(h.Owner)||h.Receipts is not {Length:>0 and <=256}||
            h.Receipts.Any(r=>r==null||r.Operation==Guid.Empty||r.Device!=h.Owner!.Device||r.Generation!=h.Owner.WriterGrant||!Hash(r.Parent)||!Hash(r.Payload)||(r.Parent==RootReceipt?r.BaseTag!=null:!StrongTag(r.BaseTag)))||
            h.Receipts.Skip(1).Any(r=>r.Parent==RootReceipt)||
            h.Receipts.Select(r=>r.Operation).Distinct().Count()!=h.Receipts.Length)return false;
        var last=h.Receipts[^1];
        return last.Operation==h.Revision && last.Parent==(h.Parent??RootReceipt) && last.Payload==Payload(h)
            && h.Receipts[0].Parent==RootReceipt && (h.Receipts.Length==1)==(h.Parent==null);
    }
    private static bool ValidInboundReceipt(Entry e,Head h,string digest)
    {
        if(h.Version==1)return e.TrustedPublisher==null&&h.Owner==null&&h.Receipts is {Length:0};
        if(e.TrustedPublisher is not {} trust||trust.Writer!=h.Owner||!Receipts(h)||h.Templates==null||
            h.Permits is not {Length:2}||!h.Permits.Contains(new(e.Lease.Device,e.Lease.Generation,false))||
            !h.Permits.Contains(new(trust.Writer.Device,trust.Writer.LeaseGeneration,false))||
            (h.Templates.Length==0&&!h.Permits.Any(p=>p.Revoked))||
            h.Templates.Any(row=>row==null||!trust.Slots.Contains(new(row.Provider,row.Slot))))return false;
        // Only trust an intelligible receipt chain: genesis, an exact repeat, or a direct child
        // retaining the exact acknowledged receipt prefix. Missing history is not adopted.
        if(e.Evidence.LastObserved==digest)return true;
        if(e.Evidence.LastObserved==null)return h.Parent==null&&h.Receipts.Length==1;
        return h.Parent==e.Evidence.LastObserved && e.Evidence.PrefixHash!=null &&
            DigestObject(h.Receipts[..^1])==e.Evidence.PrefixHash;
    }
    private static byte[] PeerPacket<T>(Entry e,VaultHeader vault,string kind,T value)
    {
        var key=PairKey(e,vault);
        try{return SyncVaultCrypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(value),key,Encoding.UTF8.GetBytes($"key-layout-publisher/v2/{e.Lease.Scope}/{e.Lease.Space}/{kind}"));}
        finally{CryptographicOperations.ZeroMemory(key);}
    }
    private static T OpenPeer<T>(Entry e,VaultHeader vault,string kind,byte[] data) where T:class
    {
        if(data.Length is <1 or >65536)throw new InvalidDataException("Invalid pairing packet.");
        var key=PairKey(e,vault);
        try{var bytes=SyncVaultCrypto.DecryptBytes(data,key,Encoding.UTF8.GetBytes($"key-layout-publisher/v2/{e.Lease.Scope}/{e.Lease.Space}/{kind}"));
            try{return JsonSerializer.Deserialize<T>(bytes,Strict)??throw new InvalidDataException();}
            finally{CryptographicOperations.ZeroMemory(bytes);}}
        finally{CryptographicOperations.ZeroMemory(key);}
    }
    private static void GuardWriter(Entry e,PublicationGrant g){
        if(e.Lease!=g.Lease||!ValidWriter(g.Writer)||e.Publishing?.Writer!=g.Writer||
            g.Writer.Device!=g.Lease.Device||g.Writer.LeaseGeneration!=g.Lease.Generation)
            throw new InvalidOperationException("Publication authorization is not current.");
    }
    internal (PublicationGrant Grant,byte[] Offer) EnablePublisherExplicitly(Lease l,VaultHeader vault)=>Access(l,(e,c)=>{
        if(ReadLedger(c,l).Uncertain!=null)throw new InvalidOperationException("Outstanding receipt requires recovery; cannot replace publication grant.");
        if(e.PairedForInbox.Length==0||e.PairedForInbox.Length>256)throw new InvalidOperationException("Explicitly pair template slots first.");
        var w=new WriterIdentity(l.Device,l.Generation,Guid.NewGuid());var slots=e.PairedForInbox.ToArray();
        var packet=PeerPacket(e,vault,"offer",new Offer(2,w,slots));e.Publishing=new(w,null,slots);Save(e,c);
        return(new PublicationGrant(l,w),packet);
    });
    internal void DisablePublisher(Lease l)=>Access(l,(e,c)=>{e.Publishing=null;Save(e,c);return true;});
    internal byte[] TrustPublisherExplicitly(InboxGrant g,VaultHeader vault,byte[] offer)=>Access(g.Lease,(e,c)=>{
        RequireBox(e,g);var o=OpenPeer<Offer>(e,vault,"offer",offer);
        if(o.Version!=2||!ValidWriter(o.Writer)||o.Writer.Device==g.Lease.Device||o.Slots is not {Length:>0 and <=256}||
            o.Slots.Distinct().Count()!=o.Slots.Length||o.Slots.Any(s=>!e.PairedForInbox.Contains(s)))throw new InvalidDataException("Unpaired publisher slots.");
        if(e.TrustedPublisher!=null&&e.TrustedPublisher.Writer!=o.Writer)throw new InvalidOperationException("Re-enroll before changing publisher.");
        var ack=PeerPacket(e,vault,"ack",new Acknowledgement(2,o,new(g.Lease.Device,g.Lease.Generation,false)));
        e.TrustedPublisher=new(o.Writer,o.Slots);Save(e,c);return ack;
    });
    internal void ConfirmPendingAudienceExplicitly(Lease l,VaultHeader vault,byte[] acknowledgement)=>Access(l,(e,c)=>{
        if(e.Publishing is not {} pub||!ValidWriter(pub.Writer)||pub.Writer.Device!=l.Device||pub.Writer.LeaseGeneration!=l.Generation)
            throw new InvalidOperationException("No pending publication offer.");
        var a=OpenPeer<Acknowledgement>(e,vault,"ack",acknowledgement);
        if(a.Version!=2||a.Offer.Version!=2||a.Offer.Writer!=pub.Writer||a.Reader.Device==Guid.Empty||a.Reader.Device==l.Device||
            a.Reader.Generation==Guid.Empty||a.Reader.Revoked||!a.Offer.Slots.SequenceEqual(pub.Slots)||
            pub.Reader!=null&&pub.Reader!=a.Reader)throw new InvalidDataException("Invalid receiver acknowledgement.");
        e.Publishing=pub with{Reader=a.Reader};Save(e,c);return true;
    });
    internal void ConfirmAudienceExplicitly(PublicationGrant g,VaultHeader vault,byte[] acknowledgement)=>Access(g.Lease,(e,c)=>{
        GuardWriter(e,g);var a=OpenPeer<Acknowledgement>(e,vault,"ack",acknowledgement);
        if(a.Version!=2||a.Offer.Version!=2||a.Offer.Writer!=g.Writer||a.Reader.Device==Guid.Empty||a.Reader.Device==g.Lease.Device||
            a.Reader.Generation==Guid.Empty||a.Reader.Revoked||!a.Offer.Slots.SequenceEqual(e.Publishing!.Slots)||
            e.Publishing.Reader!=null&&e.Publishing.Reader!=a.Reader)throw new InvalidDataException("Invalid receiver acknowledgement.");
        e.Publishing=e.Publishing with{Reader=a.Reader};Save(e,c);return true;
    });
    private static string LedgerCell(Lease l)=>"layout-writer-ledger/v2/"+l.Device.ToString("N")+"/"+l.Scope;
    private static Ledger ReadLedger(KeyLayoutWitness.Cell c,Lease l){
        var text=c.Read(LedgerCell(l));if(text==null)return new(2,l.Device,l.Scope,null,null,null,null);
        var j=JsonSerializer.Deserialize<Ledger>(text,Strict);
        if(j==null||j.Version!=2||j.Scope!=l.Scope||j.Device!=l.Device||(j.Confirmed==null)!=(j.ConfirmedTag==null)||
            j.Confirmed!=null&&(!Hash(j.Confirmed)||!StrongTag(j.ConfirmedTag)))throw new InvalidDataException("Invalid protected publisher journal.");
        return j;
    }
    private static void WriteLedger(KeyLayoutWitness.Cell c,Lease l,Ledger j)=>c.Write(LedgerCell(l),JsonSerializer.Serialize(j));
    private static bool StrongTag(string? t)=>EntityTagHeaderValue.TryParse(t,out var v)&&!v.IsWeak&&v.Tag!="*"&&v.Tag!="\"\"";
    private sealed class WriterAdmission(WebDavKeyLayoutFixedGrant owner,PublicationGrant g):WebDavKeyLayoutLoopbackProof.IContext{
        public T Checked<T>(Guid generation,Func<T> issue)=>owner.Access(g.Lease,(e,c)=>{
            GuardWriter(e,g);if(generation!=g.Writer.WriterGrant)throw new InvalidOperationException();return issue();});
    }
    private sealed record Channel(HttpClient Http,AuthenticationHeaderValue Auth,VaultHeader Vault,Uri Path);
    private async Task<T> WithWriter<T>(PublicationGrant g,IWebDavKeyLayoutTransport transport,CancellationToken ct,Func<Channel,CancellationToken,Task<T>> work)
    {
        var e=Access(g.Lease,(v,c)=>{GuardWriter(v,g);if(v.Publishing!.Reader==null)throw new InvalidOperationException("Receiver not paired.");return v;});
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);limit.CancelAfter(TimeSpan.FromSeconds(15));
        var uri=new Uri(e.Address);T result=default!;var ctx=new WriterAdmission(this,g);
        var verified=await transport.VerifyAsync(uri,e.User,e.Password,e.Lease.Space,e.Passphrase,e.VaultFingerprint,g.Writer.WriterGrant,ctx,limit.Token,
            verifiedOperation:async (http,auth,vault)=>result=await work(new(http,auth,vault,new Uri(uri,$"LLMGateway/{g.Lease.Space}/extensions/{Store.Extension}/download-authority-v1.bin")),limit.Token));
        if(verified?.Id!=g.Lease.Scope)throw new InvalidOperationException("Fixed publisher vault is not authenticated.");
        return result;
    }
    private static byte[] HeadAad(Lease l)=>Encoding.UTF8.GetBytes(Cell+"/"+l.Scope+"/"+l.Space+"/head");
    private async Task<RemoteHead> ReadAuthoritative(PublicationGrant g,Channel ch,CancellationToken ct){
        using var req=new HttpRequestMessage(HttpMethod.Get,ch.Path);req.Headers.Authorization=ch.Auth;req.Headers.CacheControl=new(){NoCache=true,NoStore=true};
        using var resp=await new WriterAdmission(this,g).Checked(g.Writer.WriterGrant,()=>ch.Http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct));
        if(resp.Headers.Age>TimeSpan.Zero)throw new InvalidDataException("Cached authority is not sufficient.");
        if(resp.StatusCode==HttpStatusCode.NotFound)return new(null,null,null);
        if(resp.StatusCode!=HttpStatusCode.OK||!StrongTag(resp.Headers.ETag?.ToString()))throw new InvalidDataException("Strong authority head unavailable.");
        if(resp.Content.Headers.ContentLength>262144)throw new InvalidDataException("Authority head exceeds size limit.");
        await resp.Content.LoadIntoBufferAsync(262144,ct);var content=await resp.Content.ReadAsByteArrayAsync(ct);
        return Access(g.Lease,(e,c)=>{GuardWriter(e,g);var key=PairKey(e,ch.Vault);byte[] raw;
            try{raw=SyncVaultCrypto.DecryptBytes(content,key,HeadAad(g.Lease));}finally{CryptographicOperations.ZeroMemory(key);}
            try{var h=JsonSerializer.Deserialize<Head>(raw,Strict);
                if(h==null||h.Version!=2||h.Scope!=g.Lease.Scope||h.Space!=g.Lease.Space||h.Owner!=g.Writer||!Receipts(h)||
                    h.Permits is not {Length:2}||!h.Permits.Contains(new(g.Writer.Device,g.Writer.LeaseGeneration,false))||
                    (!h.Permits.Contains(e.Publishing!.Reader!)&&!h.Permits.Contains(e.Publishing.Reader! with{Revoked=true}))||
                    h.Templates is not {Length:<=256}||h.Templates.Length==0&&!h.Permits.Any(p=>p.Revoked)||
                    h.Templates.Any(r=>r==null||!e.Publishing.Slots.Contains(new(r.Provider,r.Slot))||r.SuggestedOrder is <0 or >65535)||
                    !h.Templates.Select(r=>r.Slot).SequenceEqual(h.Templates.Select(r=>r.Slot).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
                    throw new InvalidDataException("Unrecognized or revoked authority; not overwriting.");
                return new RemoteHead(h,Digest(raw),resp.Headers.ETag!.ToString());
            }finally{CryptographicOperations.ZeroMemory(raw);}
        });
    }
    private static string Catalog(Entry e)=>DigestObject(new{e.Evidence.Pairs,e.PairedForInbox,e.Publishing!.Slots,e.Publishing.Reader});
    private static Store.Item[] ProjectRows(Entry e,LocalSuggestion[] proposed){
        if(proposed is not {Length:>0 and <=256}||proposed.Any(r=>r==null||r.LocalSlotNumber<1||r.LocalSlotNumber>e.Evidence.Pairs.Length||
            r.SuggestedOrder is <0 or >65535)||proposed.Select(r=>r.LocalSlotNumber).Distinct().Count()!=proposed.Length)
            throw new InvalidDataException("Choose distinct paired local template slots.");
        return proposed.Select(r=>{var pair=e.Evidence.Pairs[r.LocalSlotNumber-1];
            if(!e.Publishing!.Slots.Contains(pair)||!e.PairedForInbox.Contains(pair))throw new InvalidDataException("Slot is not paired.");
            return new Store.Item(pair.Provider,pair.Slot,r.SuggestedOrder);}).OrderBy(r=>r.Slot,StringComparer.Ordinal).ToArray();
    }
    // Status remains available after disabling only the publisher; this never issues a request
    // and does not mean an outstanding write can safely be resubmitted or the permit restored.
    internal enum LocalWriterStatus { None, AwaitingConfirmation, MayHaveBeenSent, ReceiptVerified }
    internal LocalWriterStatus InspectLocalWriterStatus(Lease l)=>Access(l,(e,c)=>{
        var j=ReadLedger(c,l);
        return j.Uncertain!=null?LocalWriterStatus.MayHaveBeenSent:
            e.Publishing!=null&&j.Prepared?.Proposal.Grant.Writer==e.Publishing.Writer?LocalWriterStatus.AwaitingConfirmation:
            j.Confirmed!=null?LocalWriterStatus.ReceiptVerified:LocalWriterStatus.None;
    });
    internal PublicationGrant? RecoverExistingPublicationGrant()
    {
        try
        {
            return installation.Locked<PublicationGrant?>(false,c=>{
                var e=ReadValidated(c);return e?.Publishing is {Reader:not null} p&&ValidWriter(p.Writer)&&p.Writer.Device==e.Lease.Device&&
                    p.Writer.LeaseGeneration==e.Lease.Generation?new(e.Lease,p.Writer):null;},null);
        }
        catch(Exception ex) when(ex is InvalidDataException or JsonException or CryptographicException or FormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
    internal Task<Proposal> PreparePublicationLoopback(PublicationGrant g,LocalSuggestion[] chosen,X509Certificate2 ca,CancellationToken ct)=>PrepareWriter(g,chosen,false,new LoopbackTransport(ca),ct);
    internal Task<Proposal> PrepareRecipientRevocationLoopback(PublicationGrant g,X509Certificate2 ca,CancellationToken ct)=>PrepareWriter(g,[],true,new LoopbackTransport(ca),ct);
    internal Task<Proposal> PreparePublicationAsync(PublicationGrant g,LocalSuggestion[] chosen,CancellationToken ct,IWebDavKeyLayoutTransport? transport=null)=>PrepareWriter(g,chosen,false,transport??WebDavKeyLayoutHttpsTransport.SystemDefault,ct);
    internal Task<Proposal> PrepareRecipientRevocationAsync(PublicationGrant g,CancellationToken ct,IWebDavKeyLayoutTransport? transport=null)=>PrepareWriter(g,[],true,transport??WebDavKeyLayoutHttpsTransport.SystemDefault,ct);
    private async Task<Proposal> PrepareWriter(PublicationGrant g,LocalSuggestion[] chosen,bool revoke,IWebDavKeyLayoutTransport transport,CancellationToken ct)
    {
        // Copy plain local slot numbers and desired sort orders before awaiting. No upload occurs.
        var proposed=chosen.ToArray();
        var catalog=Access(g.Lease,(e,c)=>{GuardWriter(e,g);if(ReadLedger(c,g.Lease).Uncertain!=null)throw new InvalidOperationException("Resolve outstanding publication; never replay.");if(!revoke)ProjectRows(e,proposed);return Catalog(e);});
        return await WithWriter(g,transport,ct,async (ch,stop)=>{
            var remote=await ReadAuthoritative(g,ch,stop);
            return Access(g.Lease,(e,c)=>{
                GuardWriter(e,g);var j=ReadLedger(c,g.Lease);
                if(j.Uncertain!=null||j.Confirmed!=remote.Digest||j.ConfirmedTag!=remote.Tag||Catalog(e)!=catalog||
                    remote.Head?.Receipts.Length>=256||remote.Head?.Permits.Any(p=>p.Revoked)==true||revoke&&remote.Head==null)throw new InvalidOperationException("Unknown, diverged or full authority; no overwrite.");
                var op=Guid.NewGuid();var h=new Head(2,g.Lease.Scope,g.Lease.Space,op,remote.Digest,
                    [new(g.Writer.Device,g.Writer.LeaseGeneration,false),e.Publishing!.Reader! with{Revoked=revoke}],revoke?[]:ProjectRows(e,proposed),[],g.Writer);
                var payload=Payload(h);h=h with{Receipts=[..(remote.Head?.Receipts??[]),new(op,g.Writer.Device,g.Writer.WriterGrant,remote.Digest??RootReceipt,payload,remote.Tag)]};
                var p=new Proposal(g,op,remote.Digest,remote.Tag,payload,e.Publishing.Reader!.Device,revoke);
                WriteLedger(c,g.Lease,j with{Prepared=new(p,h,DigestObject(h),catalog),DisplayNonce=Guid.Empty});return p;
            });
        });
    }
    internal readonly ref struct PublicationSummary(string target,string user,Proposal exact,LocalSuggestion[] rows){
        internal string Target=>target;internal string Account=>user;internal Proposal Exact=>exact;internal ReadOnlySpan<LocalSuggestion> Rows=>rows;
    }
    internal delegate void ShowPublication(PublicationSummary view);
    private static Plan RequirePlan(Entry e,Ledger j,Proposal approval){
        if(j.Uncertain!=null||j.Prepared is not {} plan||plan.Proposal!=approval||plan.TargetDigest!=DigestObject(plan.Target)||
            plan.Target.Revision!=approval.Operation||plan.Target.Owner!=approval.Grant.Writer||plan.Target.Scope!=approval.Grant.Lease.Scope||
            approval.Reader!=e.Publishing!.Reader?.Device||plan.Target.Parent!=j.Confirmed||approval.Base!=j.Confirmed||
            approval.BaseTag!=j.ConfirmedTag||approval.Payload!=Payload(plan.Target)||plan.SlotMap!=Catalog(e)||!Receipts(plan.Target))
            throw new InvalidOperationException("The reviewed publication no longer matches.");
        return plan;
    }
    internal bool IsApprovalTicketCurrent(ApprovalTicket ticket)
    {
        try
        {
            if(ticket.Instance!=instance||ticket.Nonce==Guid.Empty)return false;
            var g=ticket.Exact.Grant;
            return Access(g.Lease,(e,c)=>{
                GuardWriter(e,g);
                var j=ReadLedger(c,g.Lease);
                if(j.DisplayNonce!=ticket.Nonce)return false;
                _=RequirePlan(e,j,ticket.Exact);
                return true;
            });
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or InvalidDataException or CryptographicException or JsonException or FormatException)
        {
            return false;
        }
    }
    // UI presents exact target/account, peer, create vs update, CAS base and rows. This method
    // does not approve. Only an explicit user action may call ConfirmPublicationLoopback.
    internal ApprovalTicket ShowExactProposal(Proposal p,ShowPublication show)=>Access(p.Grant.Lease,(e,c)=>{
        GuardWriter(e,p.Grant);var j=ReadLedger(c,p.Grant.Lease);var plan=RequirePlan(e,j,p);
        var rows=plan.Target.Templates.Select(r=>new LocalSuggestion(1+Array.IndexOf(e.Evidence.Pairs,new LocalPair(r.Provider,r.Slot)),r.SuggestedOrder)).ToArray();
        show(new(e.Address,e.User,p,rows));var token=Guid.NewGuid();WriteLedger(c,p.Grant.Lease,j with{DisplayNonce=token});return new ApprovalTicket(instance,token,p);
    });
    internal Task<PublishStatus> ConfirmPublicationLoopback(ApprovalTicket ticket,X509Certificate2 ca,CancellationToken ct)
        => ConfirmPublicationAsync(ticket, ct, new LoopbackTransport(ca));
    internal Task<PublishStatus> ConfirmPublicationAsync(ApprovalTicket ticket,CancellationToken ct,IWebDavKeyLayoutTransport? transport=null)
    {
        var approval=ticket.Exact;var g=approval.Grant;
        Plan Reviewed(Entry e,Ledger j){if(ticket.Instance!=instance||ticket.Nonce==Guid.Empty||ticket.Nonce!=j.DisplayNonce)throw new InvalidOperationException("Review the exact proposal before confirming.");return RequirePlan(e,j,approval);}
        Access(g.Lease,(e,c)=>{GuardWriter(e,g);return Reviewed(e,ReadLedger(c,g.Lease)).TargetDigest;});
        return WithWriter(g,transport??WebDavKeyLayoutHttpsTransport.SystemDefault,ct,async (ch,stop)=>{
            using var request=new HttpRequestMessage(HttpMethod.Put,ch.Path);request.Headers.Authorization=ch.Auth;
            // Exact state, authorization and durable uncertainty before starting the one and only
            // write. A crash in between can strand uncertainty but cannot trigger a retry.
            Task<HttpResponseMessage> send=Access(g.Lease,(e,c)=>{
                GuardWriter(e,g);var j=ReadLedger(c,g.Lease);var plan=Reviewed(e,j);
                if(approval.Base==null){if(approval.BaseTag!=null)throw new InvalidDataException();request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);}
                else {if(!StrongTag(approval.BaseTag))throw new InvalidDataException();request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(approval.BaseTag!));}
                var key=PairKey(e,ch.Vault);try{request.Content=new ByteArrayContent(SyncVaultCrypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(plan.Target),key,HeadAad(g.Lease)));}
                finally{CryptographicOperations.ZeroMemory(key);}
                request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
                WriteLedger(c,g.Lease,j with{Uncertain=plan,Prepared=null,DisplayNonce=Guid.Empty});
                return ch.Http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,stop);
            });
            HttpResponseMessage response;
            try{response=await send;}
            catch(Exception ex) when(ex is HttpRequestException or IOException or OperationCanceledException){return PublishStatus.UnknownReceipt;}
            using(response){
                if(response.StatusCode==HttpStatusCode.PreconditionFailed)return PublishStatus.Conflict;
                if(response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent))return PublishStatus.UnknownReceipt;
            }
            try
            {
                return await ReconcileOnChannel(g,ch,stop);
            }
            catch(Exception ex) when(ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException or CryptographicException or JsonException)
            {
                return PublishStatus.UnknownReceipt;
            }
        });
    }
    private async Task<PublishStatus> ReconcileOnChannel(PublicationGrant g,Channel ch,CancellationToken ct){
        var remote=await ReadAuthoritative(g,ch,ct);
        return Access(g.Lease,(e,c)=>{
            GuardWriter(e,g);var j=ReadLedger(c,g.Lease);
            if(j.Uncertain is not {} op||op.Proposal.Grant!=g||op.TargetDigest!=remote.Digest||remote.Head==null||
                remote.Tag==op.Proposal.BaseTag||remote.Head.Receipts[^1]!=op.Target.Receipts[^1]||!StrongTag(remote.Tag))
                return PublishStatus.UnknownReceipt;
            WriteLedger(c,g.Lease,j with{Uncertain=null,Confirmed=remote.Digest,ConfirmedTag=remote.Tag});return PublishStatus.Confirmed;
        });
    }
    internal Task<PublishStatus> ReconcilePublicationLoopback(PublicationGrant g,X509Certificate2 ca,CancellationToken ct)
        => ReconcilePublicationAsync(g, ct, new LoopbackTransport(ca));
    internal Task<PublishStatus> ReconcilePublicationAsync(PublicationGrant g,CancellationToken ct,IWebDavKeyLayoutTransport? transport=null){
        Access(g.Lease,(e,c)=>{GuardWriter(e,g);if(ReadLedger(c,g.Lease).Uncertain?.Proposal.Grant!=g)throw new InvalidOperationException("No matching uncertain publication.");return true;});
        return WithWriter(g,transport??WebDavKeyLayoutHttpsTransport.SystemDefault,ct,(ch,stop)=>ReconcileOnChannel(g,ch,stop));
    }
}
