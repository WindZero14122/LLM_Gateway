namespace LLMGateway.App.Controls;

// Adapter for ONE locally selected and verified fixed scope + pairing offer. Never retarget an
// existing port. Dispose the view/replace the port when the selected scope or witness changes.
// No adapter is registered in production. No dependency on the normal sync scheduler or DB.
// A manual observation is never an approval ticket, even if its order happens to match.
internal enum InboxTicketKind { ManualPreview, PendingSuggestion }
internal readonly record struct InboxUiTicket(Guid Id, InboxTicketKind Kind);
internal enum InboxPairState { Unpaired, ManualOnly, Automatic }
internal enum InboxUiResult { Success, NoSuggestion, Conflict, Unavailable }
internal enum InboxEdit { PairSelectedOffer, RevokePair, AllowAutomatic, StopAutomatic, ApproveIndependentTemplate }
internal readonly record struct InboxOrderDiff(int Slot, int? CurrentOrder, int? SuggestedOrder);
internal delegate void InboxUiPaint(InboxPairState state, InboxUiTicket? ticket, ReadOnlySpan<InboxOrderDiff> rows);
internal interface IWebDavKeyInboxPort
{
    // Local user-facing non-secret name of the selected fixed space/offer only: never a URL,
    // remote supplied text, credential, or live key label.
    string LocalDisplayName { get; }
    // The ordinal selected in the local pairing workflow; never an index into live keys.
    int SelectedTemplateSlot { get; }
    // Clear when data, grant, account or authorization changes (can originate off-thread).
    event Action? Invalidated;
    // On the owning UI thread, revalidate the actual authority and paint synchronously under
    // that guard. A stale expected ticket must fail closed; never substitute a newer ticket.
    // Null expected means resolve the CURRENT independently validated view. At most one paint.
    void BindCurrent(InboxUiTicket? expected, InboxUiPaint paint);
    // Validate fixed binding for every edit. Approve requires the exact ticket and changes
    // only the independent template; no path here may edit providers, live keys, or stats.
    InboxUiResult Edit(InboxEdit operation, InboxUiTicket? expected = null);
    // Explicit manual read only, including when automatic receiving is off. Never enable
    // automatic mode as a side effect. Response carries no rows, credentials, or remote text.
    Task<(InboxUiResult Result, InboxUiTicket? Ticket)> FetchManualAsync(CancellationToken stop);
}