using System.ComponentModel;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Infrastructure.Sync;

internal sealed partial class WebDavKeyLayoutFixedGrant
{
    private sealed record Suggestion(Guid Ticket,string Digest,long LocalVersion,LocalSuggestion[] Rows);
    private sealed record InboxState(Guid AutoGrant,long LocalVersion,string? ReviewedDigest,Guid? InFlight,Suggestion? Queued,string? ApprovedLocalHash=null);
    internal sealed record InboxGrant(Lease Lease,Guid AutoGrant);
    // Content-free ticket. Resolving or approving it always rereads the current witness.
    internal sealed record InboxTicket(InboxGrant Grant,Guid Token);
    private void Quarantine(Entry e,KeyLayoutWitness.Cell c)
    {
        e.Evidence=e.Evidence with{Quarantined=true,Ticket=Guid.Empty};
        e.Inbox=null;pending=null;Save(e,c);InvalidateBindings(installation.Installation);
    }
    private static void RequireBox(Entry e,InboxGrant g)
    {
        if(g.AutoGrant==Guid.Empty||e.Lease!=g.Lease||e.Inbox==null||e.Inbox.AutoGrant!=g.AutoGrant)
            throw new InvalidOperationException("No explicit read-only inbox authorization.");
    }
    // Cold-start lookup only. Never renew consent, provision files, clear interruption evidence,
    // or adopt another grant on behalf of a scheduler job that already has a captured identity.
    internal InboxGrant? RecoverExistingInboxGrant(InboxGrant? previouslyScheduled=null)
    {
        for(var attempt=0;;attempt++)
        {
            try{return installation.Locked<InboxGrant?>(false,c=>{
                var e=ReadValidated(c);
                if(e==null||e.Inbox is not {} b||b.AutoGrant==Guid.Empty||b.InFlight!=null||
                    e.PairedForInbox is not {Length:>0 and <=1024}||
                    e.PairedForInbox.Any(p=>p==null||!e.Evidence.Pairs.Contains(p))||
                    b.LocalVersion<0||(b.LocalVersion==0?(b.ReviewedDigest!=null||b.ApprovedLocalHash!=null):
                        (!Hash(b.ReviewedDigest)||!Hash(b.ApprovedLocalHash))))return null;
                var found=new InboxGrant(e.Lease,b.AutoGrant);
                if(previouslyScheduled!=null && previouslyScheduled!=found)return null;
                if(b.Queued is {} s)_=ValidateTicket(e,new(found,s.Ticket));
                return found;
            },null);}
            catch(IOException) when(attempt<15)
            {
                Thread.Sleep(10);
            }
            catch(Exception e) when(e is InvalidDataException or JsonException or CryptographicException or FormatException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException){
                // Lookup cannot repair, renew or enable absent/corrupt/quarantined authority.
                return null;
            }
        }
    }    internal InboxGrant EnableInboxForExplicitConsent(Lease lease)=>Access(lease,(e,c)=>{
        if(e.PairedForInbox.Length==0)throw new InvalidOperationException("Pair a local template slot first.");
        var token=Guid.NewGuid();
        e.Inbox=new(token,e.Inbox?.LocalVersion??0,e.Inbox?.ReviewedDigest,null,null,e.Inbox?.ApprovedLocalHash);Save(e,c);InvalidateBindings(installation.Installation);
        return new InboxGrant(lease,token);
    });
    internal void DisableInbox(Lease l)=>Access(l,(e,c)=>{
        if(e.Inbox is {} box){
            if(box.InFlight is {} cycle && e.Evidence.Ticket==cycle)e.Evidence=e.Evidence with{Ticket=Guid.Empty};
            e.Inbox=box with{AutoGrant=Guid.Empty,Queued=null,InFlight=null};
        }
        // Auto-only opt-out must not cancel an explicit manual read/paint already in flight.
        Save(e,c);InvalidateBindings(installation.Installation);return true;
    });
    private Guid StartRead(InboxGrant g)=>Access(g.Lease,(e,c)=>{
        RequireBox(e,g);
        if(e.Inbox!.InFlight!=null){
            // A process died before a terminal result. No replay across that uncertainty.
            Quarantine(e,c);throw new InvalidOperationException("Interrupted read; explicitly re-enroll.");
        }
        var token=Guid.NewGuid();e.Inbox=e.Inbox with{InFlight=token};
        e.Evidence=e.Evidence with{Ticket=token};pending=null;Save(e,c);InvalidateBindings(installation.Installation);return token;
    });
    private void AbandonRead(InboxGrant g,Guid cycle)
    {
        for(var attempt=0;;attempt++)
        {
            try
            {
                Access(g.Lease,(e,c)=>{
                    if(e.Inbox is {} box && box.AutoGrant==g.AutoGrant && box.InFlight==cycle){
                        e.Inbox=box with{InFlight=null,Queued=null};e.Evidence=e.Evidence with{Ticket=Guid.Empty};Save(e,c);
                    }
                    return true;
                });
                return;
            }
            catch(IOException) when(attempt<20)
            {
                Thread.Sleep(10);
            }
        }
    }
    internal Task<InboxTicket?> ReceiveInboxLoopback(InboxGrant grant,X509Certificate2 fixtureRoot,CancellationToken ct)
        => ReceiveInboxAsync(grant, ct, new LoopbackTransport(fixtureRoot));
    internal async Task<InboxTicket?> ReceiveInboxAsync(InboxGrant grant, CancellationToken ct, IWebDavKeyLayoutTransport? transport = null)
    {
        Access(grant.Lease,(e,c)=>{RequireBox(e,grant);return true;});
        using var read=installation.HoldInboxRead();var token=StartRead(grant);
        // Do not clear tombstones on errors. A process interruption keeps the in-flight bit;
        // an ordinary connectivity failure creates no candidate and advances no observation.
        try{
            var result=await FetchAsync(grant.Lease,token,grant,transport??WebDavKeyLayoutHttpsTransport.SystemDefault,ct);
            if(result==null)AbandonRead(grant,token);
        }catch{
            try{AbandonRead(grant,token);}catch(InvalidOperationException){}catch(InvalidDataException){}
            throw;
        }
        return CurrentInboxTicket(grant);
    }
    internal InboxTicket? CurrentInboxTicket(InboxGrant g)=>Access(g.Lease,(e,c)=>{
        RequireBox(e,g);return e.Inbox!.InFlight==null && e.Inbox.Queued is {} s?new InboxTicket(g,s.Ticket):null;
    });
    private static Suggestion ValidateTicket(Entry e,InboxTicket t)
    {
        RequireBox(e,t.Grant);var b=e.Inbox!;
        if(b.InFlight!=null||b.Queued is not {} s||s.Ticket!=t.Token||s.LocalVersion!=b.LocalVersion||
            s.Digest!=e.Evidence.LastObserved||!Hash(s.Digest)||s.Rows.Length>1024||
            s.Rows.Any(r=>r==null||r.LocalSlotNumber<1||r.LocalSlotNumber>e.Evidence.Pairs.Length||r.SuggestedOrder is <0 or >65535))
            throw new InvalidOperationException("Suggestion changed; request a new ticket.");
        return s;
    }
    // A UI host queues only a ticket. Actual bind is synchronous, on the creating UI thread.
    // Controls must drop all retained visual state on Clear, on deactivation, and on disposal.
    // Re-resolve on activation/paint; never treat data rendered previously as authorization.
    private static readonly object UiMutex=new();
    private static readonly List<WeakReference<UiBinding>> Bindings=[];
    private static void InvalidateBindings(Guid device){
        UiBinding[] active;
        lock(UiMutex){
            Bindings.RemoveAll(w=>!w.TryGetTarget(out _));
            active=Bindings.Select(w=>w.TryGetTarget(out var b)?b:null).Where(b=>b?.device==device).OfType<UiBinding>().ToArray();
        }
        foreach(var b in active)b.QueueClear();
    }
    internal sealed class UiBinding:IDisposable
    {
        private readonly WebDavKeyLayoutFixedGrant owner;
        private readonly SynchronizationContext context;
        private readonly int thread;
        private readonly Paint draw;
        internal readonly Guid device;
        private volatile bool closed;
        internal IDisposable? watch;
        private int clearPosted;
        internal UiBinding(WebDavKeyLayoutFixedGrant owner,SynchronizationContext ctx,Paint draw,Guid device){
            this.owner=owner;this.device=device;context=ctx;thread=Environment.CurrentManagedThreadId;this.draw=draw;
        }
        private void DemandUi(){if(Environment.CurrentManagedThreadId!=thread||closed)throw new InvalidOperationException("Actual owning UI thread required.");}
        internal void QueueClear(){if(closed||Interlocked.Exchange(ref clearPosted,1)!=0)return;try{context.Post(_=>{Interlocked.Exchange(ref clearPosted,0);if(!closed)Clear();},null);}catch(InvalidAsynchronousStateException){}catch(ObjectDisposedException){}}
        internal void Clear(){DemandUi();draw(new(true,[]));}
        internal void Bind(InboxTicket t){
            DemandUi();var painted=false;
            try{owner.Access(t.Grant.Lease,(e,c)=>{
                var s=ValidateTicket(e,t);painted=true;draw(new(true,s.Rows));return true;
            });}finally{if(!painted)Clear();}
        }
        public void Dispose(){if(closed)return;Clear();closed=true;watch?.Dispose();}
    }
    internal UiBinding AttachUi(Paint paint){
        var ctx=SynchronizationContext.Current??throw new InvalidOperationException("Install the desktop UI dispatcher first.");
        if(ctx.GetType()==typeof(SynchronizationContext))throw new InvalidOperationException("UI dispatcher required.");
        var b=new UiBinding(this,ctx,paint,installation.Installation);
        b.watch=installation.ObserveInboxInvalidations(b.QueueClear);
        lock(UiMutex)Bindings.Add(new(b));return b;
    }
    internal readonly record struct OrderDiff(int Slot,int? CurrentOrder,int? SuggestedOrder);
    private sealed record ApprovedSnapshot(string SourceDigest,bool UnverifiedHistory,LocalSuggestion[] Rows);
    internal delegate void InboxSessionPaint(bool paired,bool autoEnabled,Guid? ticketId,bool isPendingSuggestion,ReadOnlySpan<OrderDiff> rows);
    internal bool TryCaptureAuthorityDigest(Lease lease,out string? digest)
    {
        for(var attempt=0;attempt<5;attempt++)
        {
            try
            {
                digest=installation.Locked<string?>(false,c=>{
                    var e=ReadValidated(c);
                    if(e==null||e.Lease!=lease)return null;
                    var raw=c.Read(Cell);
                    return raw==null?null:Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
                },null);
                return true;
            }
            catch(IOException) when(attempt<4)
            {
                Thread.Sleep(10);
            }
            catch(IOException)
            {
                digest=null;
                return false;
            }
            catch(Exception ex) when(ex is InvalidOperationException or InvalidDataException or CryptographicException or JsonException or FormatException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                digest=null;
                return true;
            }
        }
        digest=null;
        return false;
    }
    internal string? CaptureAuthorityDigest(Lease lease)=>TryCaptureAuthorityDigest(lease,out var digest)?digest:null;
    internal void BindInboxSession(Lease lease,Guid? expectedId,bool? expectedPending,Handle? expectedManual,InboxSessionPaint paint,Action<string?>? onConsumedDigest=null)
    {
        bool entered=false;
        for(var attempt=0;;attempt++)
        {
            try
            {
                entered=installation.Locked<bool>(false,c=>{
            var e=ReadValidated(c);
            if(e==null||e.Lease!=lease)
            {
                if(expectedId.HasValue)throw new InvalidOperationException("Fixed grant is no longer current.");
                paint(false,false,null,false,[]);
                return true;
            }
            var paired=e.PairedForInbox.Length>0;
            var auto=paired&&e.Inbox is {AutoGrant: var ag} && ag!=Guid.Empty && e.Inbox.InFlight==null;
            var currentOrders=new Dictionary<int,int?>();
            if(e.Inbox is {} box && box.LocalVersion>0)
            {
                var ns=e.Lease.Scope+"/"+e.Lease.Device.ToString("N")+"/"+e.Lease.Generation.ToString("N");
                var json=c.ReadApprovedSuggestion(ns,box.LocalVersion,box.ApprovedLocalHash);
                if(json!=null)
                {
                    var approved=JsonSerializer.Deserialize<ApprovedSnapshot>(json,Strict);
                    if(approved?.Rows!=null)
                        foreach(var row in approved.Rows)
                            if(row!=null)currentOrders[row.LocalSlotNumber]=row.SuggestedOrder;
                }
            }
            // Manual one-shot preview strictly requires the exact expected handle and consumes it.
            if(expectedPending==false)
            {
                if(expectedId is not {} want || expectedManual is not {} h ||
                    h.Instance!=instance || h.Lease!=lease || h.Ticket==Guid.Empty ||
                    e.Evidence.Ticket!=h.Ticket || e.Evidence.LastObserved!=h.Digest ||
                    pending is not {} p || p.Handle!=h)
                    throw new InvalidOperationException("Stale manual preview.");
                e.Evidence=e.Evidence with{Ticket=Guid.Empty};
                var expectedAfter=JsonSerializer.Serialize(e);
                onConsumedDigest?.Invoke(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(expectedAfter))));
                c.Write(Cell,expectedAfter);pending=null;
                var diffs=BuildDiffs(currentOrders,p.Rows);
                paint(paired,auto,want,false,diffs);
                return true;
            }
            if(auto && e.Inbox?.Queued is {} queued)
            {
                var grant=new InboxGrant(e.Lease,e.Inbox.AutoGrant);
                _=ValidateTicket(e,new(grant,queued.Ticket));
                if(expectedPending==true && expectedId!=queued.Ticket)
                    throw new InvalidOperationException("Stale suggestion ticket.");
                var diffs=BuildDiffs(currentOrders,queued.Rows);
                paint(paired,true,queued.Ticket,true,diffs);
                return true;
            }
            if(expectedId.HasValue)throw new InvalidOperationException("No matching suggestion ticket.");
            paint(paired,auto,null,false,[]);
            return true;
        },false);
                break;
            }
            catch(IOException) when(attempt<15)
            {
                Thread.Sleep(10);
            }
        }
        if(!entered&&expectedId.HasValue)throw new InvalidOperationException("Fixed grant is no longer current.");
    }
    private static OrderDiff[] BuildDiffs(Dictionary<int,int?> currentOrders,LocalSuggestion[] suggested)
    {
        var diffs=new OrderDiff[suggested.Length];
        for(var i=0;i<suggested.Length;i++)
        {
            var s=suggested[i];
            currentOrders.TryGetValue(s.LocalSlotNumber,out var current);
            diffs[i]=new OrderDiff(s.LocalSlotNumber,current,s.SuggestedOrder);
        }
        return diffs;
    }
    internal async Task<Handle?> FetchManualHandleAsync(Lease lease,CancellationToken ct,IWebDavKeyLayoutTransport? transport=null)
    {
        if(!IsCurrent(lease))return null;
        using var gate=installation.HoldInboxRead();
        return await FetchAsync(lease,BeginManualObservation(lease),null,transport??WebDavKeyLayoutHttpsTransport.SystemDefault,ct);
    }
    internal bool HasPairedSlots(Lease lease)=>Checked(lease,e=>e.PairedForInbox.Length>0);
    internal IDisposable ObserveInvalidations(Action onInvalidated)=>installation.ObserveInboxInvalidations(onInvalidated);
    internal void ApproveTemplateExplicitly(InboxTicket t)=>Access(t.Grant.Lease,(e,c)=>{
        var s=ValidateTicket(e,t);var before=c.Read(Cell)??throw new InvalidOperationException();
        var b=e.Inbox!;var accepted=JsonSerializer.Serialize(new{SourceDigest=s.Digest,UnverifiedHistory=true,Rows=s.Rows});
        e.Inbox=b with{Queued=null,LocalVersion=checked(b.LocalVersion+1),ReviewedDigest=s.Digest,ApprovedLocalHash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accepted)))};
        // No binding or provider table is reachable. Only store local ordinal + desired order;
        // even approved suggestions are not evidence that this is the latest remote state.
        var ns=e.Lease.Scope+"/"+e.Lease.Device.ToString("N")+"/"+e.Lease.Generation.ToString("N");
        c.AcceptSuggestion(Cell,before,JsonSerializer.Serialize(e),ns,b.LocalVersion,b.ApprovedLocalHash,accepted);InvalidateBindings(installation.Installation);return true;
    });

    private static byte[] PairKey(Entry e,VaultHeader vault)
    {
        if(vault.SpaceId!=e.Lease.Space||Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(vault)))!=e.VaultFingerprint)
            throw new InvalidDataException("Pairing vault mismatch.");
        return SyncVaultCrypto.UnlockDataKey(vault,e.Passphrase);
    }
    private static byte[] PairAad(Lease l)=>Encoding.UTF8.GetBytes("key-layout-offline-pair/v1/"+l.Scope+"/"+l.Space);
    private static LocalPair PairFromSeed(byte[] seed){
        if(seed.Length!=32)throw new InvalidDataException("Invalid pairing offer.");
        string IdFor(byte domain){var input=new byte[33];input[0]=domain;seed.CopyTo(input,1);
            try{return new Guid(SHA256.HashData(input).AsSpan(0,16)).ToString("N");}finally{CryptographicOperations.ZeroMemory(input);}}
        return new LocalPair(IdFor(1),IdFor(2));
    }
    private static void RegisterPair(Entry e,KeyLayoutWitness.Cell c,LocalPair pair){
        if(e.PairedForInbox.Contains(pair))return;
        e.PairedForInbox=[..e.PairedForInbox,pair];
        if(e.Evidence.Pairs.Length>=1024)throw new InvalidOperationException("Too many layout slots.");
        e.Evidence=e.Evidence with{Pairs=[..e.Evidence.Pairs,pair],Ticket=Guid.Empty};
        if(e.Inbox!=null)e.Inbox=e.Inbox with{Queued=null,InFlight=null};
        Save(e,c);
    }
    // Offline vault-authenticated pairing packet; explicit export/import only. Contains no
    // password, identity, endpoint, key or configuration, only random material for opaque IDs.
    internal (LocalPair Pair,byte[] Packet) CreateExplicitPairingOffer(Lease l,VaultHeader vault)=>Access(l,(e,c)=>{
        var secret=PairKey(e,vault);var seed=RandomNumberGenerator.GetBytes(32);
        try{var pair=PairFromSeed(seed);var packet=SyncVaultCrypto.EncryptBytes(seed,secret,PairAad(l));
            RegisterPair(e,c,pair);return(pair,packet);}
        finally{CryptographicOperations.ZeroMemory(seed);CryptographicOperations.ZeroMemory(secret);}
    });
    internal LocalPair AcceptExplicitPairingOffer(Lease l,VaultHeader vault,byte[] packet)=>Access(l,(e,c)=>{
        if(packet.Length!=32+SyncVaultCrypto.EncryptedPayloadOverheadBytes)throw new InvalidDataException("Invalid pairing packet.");
        var secret=PairKey(e,vault);
        try{var seed=SyncVaultCrypto.DecryptBytes(packet,secret,PairAad(l));
            try{var pair=PairFromSeed(seed);RegisterPair(e,c,pair);return pair;}finally{CryptographicOperations.ZeroMemory(seed);}}
        finally{CryptographicOperations.ZeroMemory(secret);}
    });
}
