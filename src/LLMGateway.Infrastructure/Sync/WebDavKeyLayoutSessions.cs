using System.Security.Cryptography;

namespace LLMGateway.Infrastructure.Sync;

public enum KeyLayoutInboxSessionState { Unpaired, ManualOnly, Automatic }
public enum KeyLayoutInboxTicketKind { ManualPreview, PendingSuggestion }
public enum KeyLayoutInboxSessionResult { Success, NoSuggestion, Conflict, Unavailable }
public enum KeyLayoutInboxSessionEdit { PairSelectedOffer, RevokePair, AllowAutomatic, StopAutomatic, ApproveIndependentTemplate }
public readonly record struct KeyLayoutInboxDiff(int Slot, int? CurrentOrder, int? SuggestedOrder);
public readonly record struct KeyLayoutInboxTicket(Guid Id, KeyLayoutInboxTicketKind Kind);
public delegate void KeyLayoutInboxSessionPaint(
    KeyLayoutInboxSessionState state,
    KeyLayoutInboxTicket? ticket,
    ReadOnlySpan<KeyLayoutInboxDiff> rows);

// Narrow, content-free session facade for a single fixed, explicitly enrolled inbox scope.
// Holds no URLs, passwords, passphrases, API keys, or cached remote rows in its public API.
// Always defaults to OS system TLS (WebDavKeyLayoutHttpsTransport.SystemDefault).
public sealed class WebDavKeyLayoutInboxSession : IDisposable
{
    private readonly WebDavKeyLayoutFixedGrant grant;
    private readonly WebDavKeyLayoutFixedGrant.Lease lease;
    private readonly IWebDavKeyLayoutTransport transport;
    private readonly Func<bool>? explicitPairOffer;
    private readonly IDisposable? invalidationWatch;
    private readonly object ticketGate = new();
    private readonly Dictionary<Guid, WebDavKeyLayoutFixedGrant.Handle> manualHandles = new();
    private WebDavKeyLayoutFixedGrant.InboxGrant? capturedAutoGrant;
    private string? lastManualBindDigest;
    private volatile bool disposed;

    public string LocalDisplayName { get; }
    public int SelectedTemplateSlot { get; }
    public event Action? Invalidated;

    internal WebDavKeyLayoutInboxSession(
        WebDavKeyLayoutFixedGrant grant,
        WebDavKeyLayoutFixedGrant.Lease lease,
        string localDisplayName,
        int selectedTemplateSlot,
        IWebDavKeyLayoutTransport? transport = null,
        Func<bool>? explicitPairOffer = null)
    {
        if (string.IsNullOrWhiteSpace(localDisplayName) || localDisplayName.Length > 128 || localDisplayName.Any(char.IsControl))
            throw new ArgumentException("Local display name must be non-empty, <= 128 chars, without control chars.", nameof(localDisplayName));
        if (selectedTemplateSlot is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(selectedTemplateSlot));

        this.grant = grant ?? throw new ArgumentNullException(nameof(grant));
        this.lease = lease ?? throw new ArgumentNullException(nameof(lease));
        this.transport = transport ?? WebDavKeyLayoutHttpsTransport.SystemDefault;
        this.explicitPairOffer = explicitPairOffer;
        LocalDisplayName = localDisplayName;
        SelectedTemplateSlot = selectedTemplateSlot;

        // Cold-start recovery only: never renew consent or auto-enable.
        var existing = grant.RecoverExistingInboxGrant();
        if (existing is not null && existing.Lease == lease)
            capturedAutoGrant = existing;

        invalidationWatch = grant.ObserveInvalidations(() =>
        {
            if (disposed) return;
            try
            {
                // Suppress only the OS notification matching the exact digest written when we just
                // consumed a one-shot manual preview; any external or subsequent change still invalidates.
                string? expectedDigest;
                lock (ticketGate) expectedDigest = lastManualBindDigest;
                if (expectedDigest is not null)
                {
                    if (!grant.TryCaptureAuthorityDigest(lease, out var liveDigest))
                        return; // Lock transiently busy; never emit false invalidation or drop expectedDigest.
                    if (liveDigest == expectedDigest)
                        return;
                }
            }
            catch (Exception)
            {
                // Fail closed below without ever crashing the FileSystemWatcher threadpool thread.
            }
            lock (ticketGate)
            {
                lastManualBindDigest = null;
                manualHandles.Clear();
            }
            if (!disposed)
            {
                try { Invalidated?.Invoke(); } catch (Exception) { }
            }
        });
    }

    private void ClearManualHandles()
    {
        lock (ticketGate)
            manualHandles.Clear();
    }

    public void BindCurrent(KeyLayoutInboxTicket? expected, KeyLayoutInboxSessionPaint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        ObjectDisposedException.ThrowIf(disposed, this);

        bool? expectedPending = expected?.Kind switch
        {
            KeyLayoutInboxTicketKind.PendingSuggestion => true,
            KeyLayoutInboxTicketKind.ManualPreview => false,
            null => null,
            _ => throw new InvalidOperationException("Unsupported ticket kind.")
        };

        WebDavKeyLayoutFixedGrant.Handle? manualHandle = null;
        if (expected is { Kind: KeyLayoutInboxTicketKind.ManualPreview } mp)
        {
            lock (ticketGate)
            {
                if (!manualHandles.Remove(mp.Id, out manualHandle))
                    throw new InvalidOperationException("Stale or unknown manual preview ticket.");
            }
        }

        grant.BindInboxSession(lease, expected?.Id, expectedPending, manualHandle, (paired, auto, ticketId, isPending, diffs) =>
        {
            var state = !paired
                ? KeyLayoutInboxSessionState.Unpaired
                : auto ? KeyLayoutInboxSessionState.Automatic : KeyLayoutInboxSessionState.ManualOnly;
            KeyLayoutInboxTicket? outTicket = ticketId is { } id && id != Guid.Empty
                ? new KeyLayoutInboxTicket(id, isPending ? KeyLayoutInboxTicketKind.PendingSuggestion : KeyLayoutInboxTicketKind.ManualPreview)
                : null;
            var mapped = new KeyLayoutInboxDiff[diffs.Length];
            for (var i = 0; i < diffs.Length; i++)
                mapped[i] = new KeyLayoutInboxDiff(diffs[i].Slot, diffs[i].CurrentOrder, diffs[i].SuggestedOrder);
            paint(state, outTicket, mapped);
        }, onConsumedDigest: digest =>
        {
            lock (ticketGate) lastManualBindDigest = digest;
        });
    }

    public KeyLayoutInboxSessionResult Edit(KeyLayoutInboxSessionEdit operation, KeyLayoutInboxTicket? expected = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            switch (operation)
            {
                case KeyLayoutInboxSessionEdit.PairSelectedOffer:
                    if (explicitPairOffer is null || !explicitPairOffer())
                        return KeyLayoutInboxSessionResult.Unavailable;
                    ClearManualHandles();
                    Invalidated?.Invoke();
                    return KeyLayoutInboxSessionResult.Success;

                case KeyLayoutInboxSessionEdit.RevokePair:
                    ClearManualHandles();
                    lock (ticketGate) capturedAutoGrant = null;
                    grant.Revoke();
                    Invalidated?.Invoke();
                    return KeyLayoutInboxSessionResult.Success;

                case KeyLayoutInboxSessionEdit.AllowAutomatic:
                    if (!grant.HasPairedSlots(lease))
                        return KeyLayoutInboxSessionResult.Conflict;
                    var enabled = grant.EnableInboxForExplicitConsent(lease);
                    lock (ticketGate) capturedAutoGrant = enabled;
                    Invalidated?.Invoke();
                    return KeyLayoutInboxSessionResult.Success;

                case KeyLayoutInboxSessionEdit.StopAutomatic:
                    grant.DisableInbox(lease);
                    lock (ticketGate) capturedAutoGrant = null;
                    Invalidated?.Invoke();
                    return KeyLayoutInboxSessionResult.Success;

                case KeyLayoutInboxSessionEdit.ApproveIndependentTemplate:
                    if (expected is not { Kind: KeyLayoutInboxTicketKind.PendingSuggestion } exact)
                        return KeyLayoutInboxSessionResult.Conflict;
                    var autoGrant = grant.RecoverExistingInboxGrant();
                    if (autoGrant is null || autoGrant.Lease != lease)
                        return KeyLayoutInboxSessionResult.Conflict;
                    var current = grant.CurrentInboxTicket(autoGrant);
                    if (current is null || current.Token != exact.Id)
                        return KeyLayoutInboxSessionResult.Conflict;
                    grant.ApproveTemplateExplicitly(current);
                    Invalidated?.Invoke();
                    return KeyLayoutInboxSessionResult.Success;

                default:
                    return KeyLayoutInboxSessionResult.Unavailable;
            }
        }
        catch (InvalidOperationException)
        {
            return KeyLayoutInboxSessionResult.Conflict;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            return KeyLayoutInboxSessionResult.Unavailable;
        }
    }

    public async Task<(KeyLayoutInboxSessionResult Result, KeyLayoutInboxTicket? Ticket)> FetchManualAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            var handle = await grant.FetchManualHandleAsync(lease, ct, transport).ConfigureAwait(false);
            if (handle is null)
                return (KeyLayoutInboxSessionResult.NoSuggestion, null);
            var id = Guid.NewGuid();
            var postFetchDigest = grant.CaptureAuthorityDigest(lease);
            lock (ticketGate)
            {
                if (disposed) return (KeyLayoutInboxSessionResult.Unavailable, null);
                // Bounded staging: keep at most one live manual handle per session.
                manualHandles.Clear();
                manualHandles[id] = handle;
                // Record post-fetch digest so delayed OS notifications from FetchManualAsync itself
                // cannot wipe the ticket before BindCurrent runs; any external change still invalidates.
                lastManualBindDigest = postFetchDigest;
            }
            return (KeyLayoutInboxSessionResult.Success, new KeyLayoutInboxTicket(id, KeyLayoutInboxTicketKind.ManualPreview));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (KeyLayoutInboxSessionResult.Unavailable, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or HttpRequestException or IOException or CryptographicException)
        {
            return (KeyLayoutInboxSessionResult.Unavailable, null);
        }
    }

    internal enum AutoCycleOutcome { Delivered, NoSuggestion, UnauthorizedOrFailed }
    // Executes a single automatic read cycle using ONLY the captured grant identity.
    // Never re-enables, repairs, or substitutes a newer grant if revoked or stopped.
    public async Task<bool> RunAutomaticCycleAsync(CancellationToken ct)
        => await RunAutomaticCycleCoreAsync(ct).ConfigureAwait(false) == AutoCycleOutcome.Delivered;

    internal async Task<AutoCycleOutcome> RunAutomaticCycleCoreAsync(CancellationToken ct)
    {
        if (disposed) return AutoCycleOutcome.UnauthorizedOrFailed;
        WebDavKeyLayoutFixedGrant.InboxGrant? captured;
        lock (ticketGate) captured = capturedAutoGrant;
        if (captured is null) return AutoCycleOutcome.UnauthorizedOrFailed;
        WebDavKeyLayoutFixedGrant.InboxGrant? verified;
        try
        {
            verified = grant.RecoverExistingInboxGrant(captured);
        }
        catch (IOException)
        {
            // Transient lock contention with UI/watcher: skip this tick without falsely revoking.
            return AutoCycleOutcome.NoSuggestion;
        }
        if (verified is null || verified != captured)
        {
            lock (ticketGate)
            {
                if (capturedAutoGrant == captured) capturedAutoGrant = null;
            }
            return AutoCycleOutcome.UnauthorizedOrFailed;
        }
        try
        {
            var ticket = await grant.ReceiveInboxAsync(captured, ct, transport).ConfigureAwait(false);
            if (ticket is not null)
            {
                Invalidated?.Invoke();
                return AutoCycleOutcome.Delivered;
            }
            // Distinguish a healthy 200 OK "already reviewed / no new suggestion" cycle from a revoke.
            try
            {
                var stillAuthorized = grant.RecoverExistingInboxGrant(captured);
                return stillAuthorized == captured
                    ? AutoCycleOutcome.NoSuggestion
                    : AutoCycleOutcome.UnauthorizedOrFailed;
            }
            catch (IOException)
            {
                return AutoCycleOutcome.NoSuggestion;
            }
        }
        catch (IOException)
        {
            Invalidated?.Invoke();
            // Transient lock contention or socket I/O failure must not permanently kill an
            // authorized scheduler; re-check live grant and halt if revoked or quarantined.
            try
            {
                var stillAuthorized = grant.RecoverExistingInboxGrant(captured);
                return stillAuthorized == captured
                    ? AutoCycleOutcome.NoSuggestion
                    : AutoCycleOutcome.UnauthorizedOrFailed;
            }
            catch (IOException)
            {
                return AutoCycleOutcome.NoSuggestion;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or HttpRequestException or OperationCanceledException or CryptographicException)
        {
            Invalidated?.Invoke();
            return AutoCycleOutcome.UnauthorizedOrFailed;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ClearManualHandles();
        invalidationWatch?.Dispose();
    }
}

public enum KeyLayoutPublisherSessionStatus { None, AwaitingConfirmation, MayHaveBeenSent, ReceiptVerified, Unavailable }
public enum KeyLayoutPublisherSessionResult { Confirmed, UnknownReceipt, Conflict, Prepared, Unavailable }
public sealed record KeyLayoutPublisherProposalView(
    Guid ApprovalTicketId,
    bool IsCreate,
    bool IsRevocation,
    string? BaseTag,
    string BaseDigestPrefix,
    string PayloadDigestPrefix,
    int SlotNumber,
    int? SuggestedOrder,
    bool UnverifiedHistory);

// Narrow, single-writer session facade for an explicitly paired publisher grant.
// Never exposes blind retries, raw credentials, URLs, or live key mutation.
public sealed class WebDavKeyLayoutPublisherSession : IDisposable
{
    private readonly WebDavKeyLayoutFixedGrant grant;
    private readonly WebDavKeyLayoutFixedGrant.Lease lease;
    private readonly WebDavKeyLayoutFixedGrant.PublicationGrant writer;
    private readonly IWebDavKeyLayoutTransport transport;
    private readonly IDisposable? invalidationWatch;
    private readonly object gate = new();
    private (Guid Id, WebDavKeyLayoutFixedGrant.ApprovalTicket Ticket)? pendingApproval;
    private volatile bool disposed;

    public string LocalDisplayName { get; }
    public int SelectedTemplateSlot { get; }
    public event Action? Invalidated;

    internal WebDavKeyLayoutPublisherSession(
        WebDavKeyLayoutFixedGrant grant,
        WebDavKeyLayoutFixedGrant.Lease lease,
        WebDavKeyLayoutFixedGrant.PublicationGrant writer,
        string localDisplayName,
        int selectedTemplateSlot,
        IWebDavKeyLayoutTransport? transport = null)
    {
        if (string.IsNullOrWhiteSpace(localDisplayName) || localDisplayName.Length > 128 || localDisplayName.Any(char.IsControl))
            throw new ArgumentException("Local display name must be non-empty, <= 128 chars, without control chars.", nameof(localDisplayName));
        if (selectedTemplateSlot is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(selectedTemplateSlot));

        this.grant = grant ?? throw new ArgumentNullException(nameof(grant));
        this.lease = lease ?? throw new ArgumentNullException(nameof(lease));
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        this.transport = transport ?? WebDavKeyLayoutHttpsTransport.SystemDefault;
        LocalDisplayName = localDisplayName;
        SelectedTemplateSlot = selectedTemplateSlot;
        invalidationWatch = grant.ObserveInvalidations(() =>
        {
            if (disposed) return;
            (Guid Id, WebDavKeyLayoutFixedGrant.ApprovalTicket Ticket)? current;
            lock (gate) current = pendingApproval;
            try
            {
                // Suppress self-emitted notifications while the prepared DisplayNonce/plan is still
                // valid in the witness; clear and notify immediately on any external/revoking change.
                if (current is { } pending && grant.IsApprovalTicketCurrent(pending.Ticket))
                    return;
            }
            catch (Exception)
            {
                // Fail closed below without ever crashing the FileSystemWatcher threadpool thread.
            }
            lock (gate)
            {
                if (current is { } expected && pendingApproval is { } live && live.Id == expected.Id)
                    pendingApproval = null;
            }
            if (!disposed)
            {
                try { Invalidated?.Invoke(); } catch (Exception) { }
            }
        });
    }

    public KeyLayoutPublisherSessionStatus InspectStatus()
    {
        if (disposed) return KeyLayoutPublisherSessionStatus.Unavailable;
        try
        {
            return grant.InspectLocalWriterStatus(lease) switch
            {
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.None => KeyLayoutPublisherSessionStatus.None,
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.AwaitingConfirmation => KeyLayoutPublisherSessionStatus.AwaitingConfirmation,
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.MayHaveBeenSent => KeyLayoutPublisherSessionStatus.MayHaveBeenSent,
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.ReceiptVerified => KeyLayoutPublisherSessionStatus.ReceiptVerified,
                _ => KeyLayoutPublisherSessionStatus.Unavailable
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or CryptographicException)
        {
            return KeyLayoutPublisherSessionStatus.Unavailable;
        }
    }

    public Task<(KeyLayoutPublisherSessionResult Result, KeyLayoutPublisherProposalView? Proposal)> PrepareAsync(
        int suggestedOrder,
        CancellationToken ct)
        => PrepareCoreAsync(suggestedOrder, revokeRecipient: false, ct);

    public Task<(KeyLayoutPublisherSessionResult Result, KeyLayoutPublisherProposalView? Proposal)> PrepareRevokeRecipientAsync(
        CancellationToken ct)
        => PrepareCoreAsync(suggestedOrder: 0, revokeRecipient: true, ct);

    private async Task<(KeyLayoutPublisherSessionResult Result, KeyLayoutPublisherProposalView? Proposal)> PrepareCoreAsync(
        int suggestedOrder,
        bool revokeRecipient,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            var proposal = revokeRecipient
                ? await grant.PrepareRecipientRevocationAsync(writer, ct, transport).ConfigureAwait(false)
                : await grant.PreparePublicationAsync(writer, [new(SelectedTemplateSlot, suggestedOrder)], ct, transport).ConfigureAwait(false);

            var id = Guid.NewGuid();
            KeyLayoutPublisherProposalView? view = null;
            var ticket = grant.ShowExactProposal(proposal, summary =>
            {
                view = new KeyLayoutPublisherProposalView(
                    id,
                    summary.Exact.Base is null,
                    summary.Exact.RevokeAudience,
                    summary.Exact.BaseTag,
                    summary.Exact.Base is { Length: >= 12 } b ? b[..12] : "(genesis)",
                    summary.Exact.Payload.Length >= 12 ? summary.Exact.Payload[..12] : summary.Exact.Payload,
                    SelectedTemplateSlot,
                    revokeRecipient ? null : suggestedOrder,
                    UnverifiedHistory: true);
            });
            lock (gate)
            {
                if (disposed) return (KeyLayoutPublisherSessionResult.Unavailable, null);
                pendingApproval = (id, ticket);
            }
            return (KeyLayoutPublisherSessionResult.Prepared, view);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or HttpRequestException or IOException or OperationCanceledException or CryptographicException)
        {
            return (KeyLayoutPublisherSessionResult.Unavailable, null);
        }
    }

    public async Task<KeyLayoutPublisherSessionResult> ConfirmAsync(Guid approvalTicketId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        WebDavKeyLayoutFixedGrant.ApprovalTicket ticket;
        lock (gate)
        {
            if (pendingApproval is not { } current || current.Id != approvalTicketId)
                return KeyLayoutPublisherSessionResult.Conflict;
            pendingApproval = null;
            ticket = current.Ticket;
        }
        try
        {
            var status = await grant.ConfirmPublicationAsync(ticket, ct, transport).ConfigureAwait(false);
            Invalidated?.Invoke();
            return MapStatus(status);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or HttpRequestException or IOException or OperationCanceledException or CryptographicException)
        {
            Invalidated?.Invoke();
            return KeyLayoutPublisherSessionResult.Unavailable;
        }
    }

    public async Task<KeyLayoutPublisherSessionResult> ReconcileAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            var status = await grant.ReconcilePublicationAsync(writer, ct, transport).ConfigureAwait(false);
            Invalidated?.Invoke();
            return MapStatus(status);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or HttpRequestException or IOException or OperationCanceledException or CryptographicException)
        {
            return KeyLayoutPublisherSessionResult.Unavailable;
        }
    }

    public void Disable()
    {
        lock (gate) pendingApproval = null;
        try { grant.DisablePublisher(lease); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { }
        Invalidated?.Invoke();
    }

    private static KeyLayoutPublisherSessionResult MapStatus(WebDavKeyLayoutFixedGrant.PublishStatus status) => status switch
    {
        WebDavKeyLayoutFixedGrant.PublishStatus.Confirmed => KeyLayoutPublisherSessionResult.Confirmed,
        WebDavKeyLayoutFixedGrant.PublishStatus.Conflict => KeyLayoutPublisherSessionResult.Conflict,
        _ => KeyLayoutPublisherSessionResult.UnknownReceipt
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lock (gate) pendingApproval = null;
        invalidationWatch?.Dispose();
    }
}
