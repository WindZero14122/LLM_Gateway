using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.App.Controls;

// Production adapter bridging one immutable WebDavKeyLayoutInboxSession to IWebDavKeyInboxPort.
// Holds no URLs, credentials, vault material, or cached remote rows.
internal sealed class WebDavKeyInboxSessionPort(WebDavKeyLayoutInboxSession session) : IWebDavKeyInboxPort, IDisposable
{
    private readonly WebDavKeyLayoutInboxSession session = session ?? throw new ArgumentNullException(nameof(session));

    public string LocalDisplayName => session.LocalDisplayName;
    public int SelectedTemplateSlot => session.SelectedTemplateSlot;

    public event Action? Invalidated
    {
        add => session.Invalidated += value;
        remove => session.Invalidated -= value;
    }

    public void BindCurrent(InboxUiTicket? expected, InboxUiPaint paint)
    {
        KeyLayoutInboxTicket? mapped = expected is { } t
            ? new KeyLayoutInboxTicket(t.Id, MapKind(t.Kind))
            : null;
        session.BindCurrent(mapped, (state, ticket, rows) =>
        {
            var uiState = state switch
            {
                KeyLayoutInboxSessionState.ManualOnly => InboxPairState.ManualOnly,
                KeyLayoutInboxSessionState.Automatic => InboxPairState.Automatic,
                _ => InboxPairState.Unpaired
            };
            InboxUiTicket? uiTicket = ticket is { } s
                ? new InboxUiTicket(s.Id, MapKind(s.Kind))
                : null;
            var uiRows = new InboxOrderDiff[rows.Length];
            for (var i = 0; i < rows.Length; i++)
                uiRows[i] = new InboxOrderDiff(rows[i].Slot, rows[i].CurrentOrder, rows[i].SuggestedOrder);
            paint(uiState, uiTicket, uiRows);
        });
    }

    public InboxUiResult Edit(InboxEdit operation, InboxUiTicket? expected = null)
    {
        var mappedOp = operation switch
        {
            InboxEdit.PairSelectedOffer => KeyLayoutInboxSessionEdit.PairSelectedOffer,
            InboxEdit.RevokePair => KeyLayoutInboxSessionEdit.RevokePair,
            InboxEdit.AllowAutomatic => KeyLayoutInboxSessionEdit.AllowAutomatic,
            InboxEdit.StopAutomatic => KeyLayoutInboxSessionEdit.StopAutomatic,
            InboxEdit.ApproveIndependentTemplate => KeyLayoutInboxSessionEdit.ApproveIndependentTemplate,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        KeyLayoutInboxTicket? mappedTicket = expected is { } t
            ? new KeyLayoutInboxTicket(t.Id, MapKind(t.Kind))
            : null;
        return MapResult(session.Edit(mappedOp, mappedTicket));
    }

    public async Task<(InboxUiResult Result, InboxUiTicket? Ticket)> FetchManualAsync(CancellationToken stop)
    {
        var (result, ticket) = await session.FetchManualAsync(stop);
        var uiTicket = ticket is { } t ? new InboxUiTicket(t.Id, MapKind(t.Kind)) : (InboxUiTicket?)null;
        return (MapResult(result), uiTicket);
    }

    private static KeyLayoutInboxTicketKind MapKind(InboxTicketKind kind) => kind switch
    {
        InboxTicketKind.ManualPreview => KeyLayoutInboxTicketKind.ManualPreview,
        InboxTicketKind.PendingSuggestion => KeyLayoutInboxTicketKind.PendingSuggestion,
        _ => throw new InvalidOperationException("Unsupported ticket kind.")
    };

    private static InboxTicketKind MapKind(KeyLayoutInboxTicketKind kind) => kind switch
    {
        KeyLayoutInboxTicketKind.ManualPreview => InboxTicketKind.ManualPreview,
        KeyLayoutInboxTicketKind.PendingSuggestion => InboxTicketKind.PendingSuggestion,
        _ => throw new InvalidOperationException("Unsupported ticket kind.")
    };

    private static InboxUiResult MapResult(KeyLayoutInboxSessionResult result) => result switch
    {
        KeyLayoutInboxSessionResult.Success => InboxUiResult.Success,
        KeyLayoutInboxSessionResult.NoSuggestion => InboxUiResult.NoSuggestion,
        KeyLayoutInboxSessionResult.Conflict => InboxUiResult.Conflict,
        _ => InboxUiResult.Unavailable
    };

    public void Dispose() => session.Dispose();
}
