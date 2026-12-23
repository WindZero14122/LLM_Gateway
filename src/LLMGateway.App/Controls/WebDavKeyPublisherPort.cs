using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.App.Controls;

internal enum PublisherUiStatus { None, AwaitingConfirmation, MayHaveBeenSent, ReceiptVerified, Unavailable }
internal enum PublisherUiResult { Confirmed, UnknownReceipt, Conflict, Prepared, Unavailable }
internal sealed record PublisherUiProposal(
    Guid ApprovalTicketId,
    bool IsCreate,
    bool IsRevocation,
    string? BaseTag,
    string BaseDigestPrefix,
    string PayloadDigestPrefix,
    int SlotNumber,
    int? SuggestedOrder);

internal interface IWebDavKeyPublisherPort
{
    string LocalDisplayName { get; }
    int SelectedTemplateSlot { get; }
    event Action? Invalidated;
    PublisherUiStatus InspectStatus();
    Task<(PublisherUiResult Result, PublisherUiProposal? Proposal)> PrepareAsync(int suggestedOrder, CancellationToken stop);
    Task<(PublisherUiResult Result, PublisherUiProposal? Proposal)> PrepareRevokeRecipientAsync(CancellationToken stop);
    Task<PublisherUiResult> ConfirmAsync(Guid approvalTicketId, CancellationToken stop);
    Task<PublisherUiResult> ReconcileAsync(CancellationToken stop);
    void Disable();
}

internal sealed class WebDavKeyPublisherSessionPort(WebDavKeyLayoutPublisherSession session) : IWebDavKeyPublisherPort, IDisposable
{
    private readonly WebDavKeyLayoutPublisherSession session = session ?? throw new ArgumentNullException(nameof(session));

    public string LocalDisplayName => session.LocalDisplayName;
    public int SelectedTemplateSlot => session.SelectedTemplateSlot;

    public event Action? Invalidated
    {
        add => session.Invalidated += value;
        remove => session.Invalidated -= value;
    }

    public PublisherUiStatus InspectStatus() => session.InspectStatus() switch
    {
        KeyLayoutPublisherSessionStatus.None => PublisherUiStatus.None,
        KeyLayoutPublisherSessionStatus.AwaitingConfirmation => PublisherUiStatus.AwaitingConfirmation,
        KeyLayoutPublisherSessionStatus.MayHaveBeenSent => PublisherUiStatus.MayHaveBeenSent,
        KeyLayoutPublisherSessionStatus.ReceiptVerified => PublisherUiStatus.ReceiptVerified,
        _ => PublisherUiStatus.Unavailable
    };

    public async Task<(PublisherUiResult Result, PublisherUiProposal? Proposal)> PrepareAsync(int suggestedOrder, CancellationToken stop)
        => MapPrepare(await session.PrepareAsync(suggestedOrder, stop));

    public async Task<(PublisherUiResult Result, PublisherUiProposal? Proposal)> PrepareRevokeRecipientAsync(CancellationToken stop)
        => MapPrepare(await session.PrepareRevokeRecipientAsync(stop));

    public async Task<PublisherUiResult> ConfirmAsync(Guid approvalTicketId, CancellationToken stop)
        => MapResult(await session.ConfirmAsync(approvalTicketId, stop));

    public async Task<PublisherUiResult> ReconcileAsync(CancellationToken stop)
        => MapResult(await session.ReconcileAsync(stop));

    public void Disable() => session.Disable();
    public void Dispose() => session.Dispose();

    private static (PublisherUiResult, PublisherUiProposal?) MapPrepare((KeyLayoutPublisherSessionResult Result, KeyLayoutPublisherProposalView? Proposal) r)
    {
        var view = r.Proposal is { } p
            ? new PublisherUiProposal(p.ApprovalTicketId, p.IsCreate, p.IsRevocation, p.BaseTag, p.BaseDigestPrefix, p.PayloadDigestPrefix, p.SlotNumber, p.SuggestedOrder)
            : null;
        return (MapResult(r.Result), view);
    }

    private static PublisherUiResult MapResult(KeyLayoutPublisherSessionResult r) => r switch
    {
        KeyLayoutPublisherSessionResult.Confirmed => PublisherUiResult.Confirmed,
        KeyLayoutPublisherSessionResult.UnknownReceipt => PublisherUiResult.UnknownReceipt,
        KeyLayoutPublisherSessionResult.Conflict => PublisherUiResult.Conflict,
        KeyLayoutPublisherSessionResult.Prepared => PublisherUiResult.Prepared,
        _ => PublisherUiResult.Unavailable
    };
}
