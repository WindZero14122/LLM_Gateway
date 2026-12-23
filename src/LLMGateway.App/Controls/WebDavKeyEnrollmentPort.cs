using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.App.Controls;

internal enum EnrollmentUiResult { Ok, InvalidInput, NotEnrolled, NotPaired, Unavailable, Conflict }
internal readonly record struct EnrollmentUiStatus(bool Enrolled, bool HasPairedSlots, bool AutoReceiveEnabled, bool PublisherReady);

internal interface IWebDavKeyEnrollmentPort
{
    EnrollmentUiStatus InspectStatus();
    EnrollmentUiResult EnrollExplicitly(string httpsAddress, string account, string password, string space, string vaultFingerprint, string passphrase);
    Task<(EnrollmentUiResult Result, string? Base64Packet)> ExportSlotPairingOfferAsync(CancellationToken stop);
    Task<EnrollmentUiResult> ImportSlotPairingOfferAsync(string base64Packet, CancellationToken stop);
    Task<(EnrollmentUiResult Result, string? Base64Offer)> EnablePublisherOfferAsync(CancellationToken stop);
    Task<(EnrollmentUiResult Result, string? Base64Ack)> TrustPublisherOfferAsync(string base64Offer, CancellationToken stop);
    Task<EnrollmentUiResult> ConfirmAudienceAckAsync(string base64Ack, CancellationToken stop);
    void RevokeAll();
}

internal sealed class WebDavKeyEnrollmentHostPort(WebDavKeyLayoutHostService host) : IWebDavKeyEnrollmentPort
{
    private readonly WebDavKeyLayoutHostService host = host ?? throw new ArgumentNullException(nameof(host));

    public EnrollmentUiStatus InspectStatus()
    {
        var s = host.InspectStatus();
        return new EnrollmentUiStatus(s.Enrolled, s.HasPairedSlots, s.AutoReceiveEnabled, s.PublisherReady);
    }

    public EnrollmentUiResult EnrollExplicitly(string httpsAddress, string account, string password, string space, string vaultFingerprint, string passphrase)
        => Map(host.EnrollExplicitly(httpsAddress, account, password, space, vaultFingerprint, passphrase));

    public async Task<(EnrollmentUiResult Result, string? Base64Packet)> ExportSlotPairingOfferAsync(CancellationToken stop)
    {
        var (r, p) = await host.ExportSlotPairingOfferAsync(stop);
        return (Map(r), p);
    }

    public async Task<EnrollmentUiResult> ImportSlotPairingOfferAsync(string base64Packet, CancellationToken stop)
        => Map(await host.ImportSlotPairingOfferAsync(base64Packet, stop));

    public async Task<(EnrollmentUiResult Result, string? Base64Offer)> EnablePublisherOfferAsync(CancellationToken stop)
    {
        var (r, o) = await host.EnablePublisherOfferAsync(stop);
        return (Map(r), o);
    }

    public async Task<(EnrollmentUiResult Result, string? Base64Ack)> TrustPublisherOfferAsync(string base64Offer, CancellationToken stop)
    {
        var (r, a) = await host.TrustPublisherOfferAsync(base64Offer, stop);
        return (Map(r), a);
    }

    public async Task<EnrollmentUiResult> ConfirmAudienceAckAsync(string base64Ack, CancellationToken stop)
        => Map(await host.ConfirmAudienceAckAsync(base64Ack, stop));

    public void RevokeAll() => host.RevokeAll();

    private static EnrollmentUiResult Map(KeyLayoutHostResult r) => r switch
    {
        KeyLayoutHostResult.Ok => EnrollmentUiResult.Ok,
        KeyLayoutHostResult.InvalidInput => EnrollmentUiResult.InvalidInput,
        KeyLayoutHostResult.NotEnrolled => EnrollmentUiResult.NotEnrolled,
        KeyLayoutHostResult.NotPaired => EnrollmentUiResult.NotPaired,
        KeyLayoutHostResult.Conflict => EnrollmentUiResult.Conflict,
        _ => EnrollmentUiResult.Unavailable
    };
}
