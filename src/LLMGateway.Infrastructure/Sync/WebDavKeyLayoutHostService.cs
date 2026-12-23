using System.Security.Cryptography;

namespace LLMGateway.Infrastructure.Sync;

public enum KeyLayoutHostResult { Ok, InvalidInput, NotEnrolled, NotPaired, Unavailable, Conflict }

public readonly record struct KeyLayoutHostStatus(
    bool Enrolled,
    bool HasPairedSlots,
    bool AutoReceiveEnabled,
    bool PublisherReady,
    KeyLayoutPublisherSessionStatus WriterStatus);

// High-level, explicit-only host facade for multi-key template layout sync.
// Always uses an independent install-local witness outside gateway.db and defaults to OS system TLS.
// Never reads ordinary WebDAV sync settings, live provider API keys, or usage statistics.
public sealed class WebDavKeyLayoutHostService
{
    private const int MaximumPacketBytes = 65536;
    private const int MaximumBase64Length = ((MaximumPacketBytes + 2) / 3) * 4;

    private readonly Func<KeyLayoutWitness?> openExisting;
    private readonly Func<KeyLayoutWitness> provisionForConsent;
    private readonly IWebDavKeyLayoutTransport transport;
    private readonly object gate = new();
    private WebDavKeyLayoutFixedGrant? activeGrant;
    private Guid activeInstallation;

    public static WebDavKeyLayoutHostService ForWindows(IDataDirectoryProvider directories)
    {
        var installation = WebDavKeyLayoutInstallation.ForWindows(directories);
        return new WebDavKeyLayoutHostService(
            installation.OpenExisting,
            installation.ProvisionForExplicitConsent,
            WebDavKeyLayoutHttpsTransport.SystemDefault);
    }

    internal WebDavKeyLayoutHostService(
        Func<KeyLayoutWitness?> openExisting,
        Func<KeyLayoutWitness> provisionForConsent,
        IWebDavKeyLayoutTransport? transport = null)
    {
        this.openExisting = openExisting ?? throw new ArgumentNullException(nameof(openExisting));
        this.provisionForConsent = provisionForConsent ?? throw new ArgumentNullException(nameof(provisionForConsent));
        this.transport = transport ?? WebDavKeyLayoutHttpsTransport.SystemDefault;
    }

    private WebDavKeyLayoutFixedGrant? TryGetExistingGrant()
    {
        var witness = openExisting();
        if (witness is null)
        {
            lock (gate)
            {
                activeGrant = null;
                activeInstallation = Guid.Empty;
            }
            return null;
        }
        lock (gate)
        {
            if (activeGrant is not null && activeInstallation == witness.Installation)
                return activeGrant;
            activeInstallation = witness.Installation;
            activeGrant = new WebDavKeyLayoutFixedGrant(witness);
            return activeGrant;
        }
    }

    private WebDavKeyLayoutFixedGrant GetOrProvisionGrant()
    {
        var witness = provisionForConsent();
        lock (gate)
        {
            if (activeGrant is not null && activeInstallation == witness.Installation)
                return activeGrant;
            activeInstallation = witness.Installation;
            activeGrant = new WebDavKeyLayoutFixedGrant(witness);
            return activeGrant;
        }
    }

    // Passive cold-start lookup only. Never creates witness files or renews consent.
    public KeyLayoutHostStatus InspectStatus()
    {
        try
        {
            var grant = TryGetExistingGrant();
            var lease = grant?.RecoverExistingLease();
            if (grant is null || lease is null)
                return new KeyLayoutHostStatus(false, false, false, false, KeyLayoutPublisherSessionStatus.None);

            var paired = grant.HasPairedSlots(lease);
            var auto = grant.IsInboxAutoEnabled(lease);
            var pubReady = grant.HasActivePublisher(lease);
            var writerStatus = grant.InspectLocalWriterStatus(lease) switch
            {
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.None => KeyLayoutPublisherSessionStatus.None,
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.AwaitingConfirmation => KeyLayoutPublisherSessionStatus.AwaitingConfirmation,
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.MayHaveBeenSent => KeyLayoutPublisherSessionStatus.MayHaveBeenSent,
                WebDavKeyLayoutFixedGrant.LocalWriterStatus.ReceiptVerified => KeyLayoutPublisherSessionStatus.ReceiptVerified,
                _ => KeyLayoutPublisherSessionStatus.Unavailable
            };
            return new KeyLayoutHostStatus(true, paired, auto, pubReady, writerStatus);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or CryptographicException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException or FormatException or Microsoft.Data.Sqlite.SqliteException)
        {
            return new KeyLayoutHostStatus(false, false, false, false, KeyLayoutPublisherSessionStatus.Unavailable);
        }
    }

    // Explicit enrollment with freshly typed credentials only. Production transport rejects loopback/HTTP.
    public KeyLayoutHostResult EnrollExplicitly(
        string httpsAddress,
        string account,
        string newlyEnteredPassword,
        string space,
        string verifiedVaultFingerprint,
        string newlyEnteredPassphrase)
    {
        if (!Uri.TryCreate(httpsAddress, UriKind.Absolute, out var uri))
            return KeyLayoutHostResult.InvalidInput;
        if (ReferenceEquals(transport, WebDavKeyLayoutHttpsTransport.SystemDefault) &&
            !WebDavKeyLayoutHttpsTransport.IsValidProductionAddress(uri, out _))
            return KeyLayoutHostResult.InvalidInput;

        try
        {
            WebDavKeyLayoutFixedGrant.ValidateEnrollmentInputs(httpsAddress, account, newlyEnteredPassword, space, verifiedVaultFingerprint, newlyEnteredPassphrase);
            var grant = GetOrProvisionGrant();
            _ = grant.Enroll(httpsAddress, account, newlyEnteredPassword, space, verifiedVaultFingerprint, newlyEnteredPassphrase);
            return KeyLayoutHostResult.Ok;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            return KeyLayoutHostResult.InvalidInput;
        }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or IOException)
        {
            return KeyLayoutHostResult.Unavailable;
        }
    }

    public async Task<(KeyLayoutHostResult Result, string? Base64Packet)> ExportSlotPairingOfferAsync(CancellationToken ct)
    {
        var grant = TryGetExistingGrant();
        var lease = grant?.RecoverExistingLease();
        if (grant is null || lease is null) return (KeyLayoutHostResult.NotEnrolled, null);
        try
        {
            var packet = await grant.WithVerifiedVaultAsync(lease, transport,
                vault => grant.CreateExplicitPairingOffer(lease, vault).Packet, ct).ConfigureAwait(false);
            return (KeyLayoutHostResult.Ok, Convert.ToBase64String(packet));
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or HttpRequestException or IOException or OperationCanceledException or CryptographicException)
        {
            return (KeyLayoutHostResult.Unavailable, null);
        }
    }

    public async Task<KeyLayoutHostResult> ImportSlotPairingOfferAsync(string base64Packet, CancellationToken ct)
    {
        if (!TryDecodePacket(base64Packet, out var bytes))
            return KeyLayoutHostResult.InvalidInput;
        var grant = TryGetExistingGrant();
        var lease = grant?.RecoverExistingLease();
        if (grant is null || lease is null) return (KeyLayoutHostResult.NotEnrolled);
        try
        {
            await grant.WithVerifiedVaultAsync(lease, transport,
                vault => grant.AcceptExplicitPairingOffer(lease, vault, bytes), ct).ConfigureAwait(false);
            return KeyLayoutHostResult.Ok;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            return KeyLayoutHostResult.Conflict;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or OperationCanceledException)
        {
            return KeyLayoutHostResult.Unavailable;
        }
    }

    public async Task<(KeyLayoutHostResult Result, string? Base64Offer)> EnablePublisherOfferAsync(CancellationToken ct)
    {
        var grant = TryGetExistingGrant();
        var lease = grant?.RecoverExistingLease();
        if (grant is null || lease is null) return (KeyLayoutHostResult.NotEnrolled, null);
        if (!grant.HasPairedSlots(lease)) return (KeyLayoutHostResult.NotPaired, null);
        try
        {
            var offer = await grant.WithVerifiedVaultAsync(lease, transport,
                vault => grant.EnablePublisherExplicitly(lease, vault).Offer, ct).ConfigureAwait(false);
            return (KeyLayoutHostResult.Ok, Convert.ToBase64String(offer));
        }
        catch (InvalidOperationException)
        {
            return (KeyLayoutHostResult.Conflict, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or IOException or OperationCanceledException or CryptographicException)
        {
            return (KeyLayoutHostResult.Unavailable, null);
        }
    }

    public async Task<(KeyLayoutHostResult Result, string? Base64Ack)> TrustPublisherOfferAsync(string base64Offer, CancellationToken ct)
    {
        if (!TryDecodePacket(base64Offer, out var offerBytes))
            return (KeyLayoutHostResult.InvalidInput, null);
        var grant = TryGetExistingGrant();
        var lease = grant?.RecoverExistingLease();
        if (grant is null || lease is null) return (KeyLayoutHostResult.NotEnrolled, null);
        var inboxGrant = grant.RecoverExistingInboxGrant();
        if (inboxGrant is null || inboxGrant.Lease != lease)
            return (KeyLayoutHostResult.NotPaired, null);
        try
        {
            var ack = await grant.WithVerifiedVaultAsync(lease, transport,
                vault => grant.TrustPublisherExplicitly(inboxGrant, vault, offerBytes), ct).ConfigureAwait(false);
            return (KeyLayoutHostResult.Ok, Convert.ToBase64String(ack));
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or CryptographicException)
        {
            return (KeyLayoutHostResult.Conflict, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return (KeyLayoutHostResult.Unavailable, null);
        }
    }

    public async Task<KeyLayoutHostResult> ConfirmAudienceAckAsync(string base64Ack, CancellationToken ct)
    {
        if (!TryDecodePacket(base64Ack, out var ackBytes))
            return KeyLayoutHostResult.InvalidInput;
        var grant = TryGetExistingGrant();
        var lease = grant?.RecoverExistingLease();
        if (grant is null || lease is null) return KeyLayoutHostResult.NotEnrolled;
        try
        {
            var writer = grant.RecoverExistingPublicationGrant();
            if (writer is null)
            {
                // Pending offer exists before the receiver ack is confirmed; match by active lease.
                return await grant.WithVerifiedVaultAsync(lease, transport, vault =>
                {
                    grant.ConfirmPendingAudienceExplicitly(lease, vault, ackBytes);
                    return KeyLayoutHostResult.Ok;
                }, ct).ConfigureAwait(false);
            }
            await grant.WithVerifiedVaultAsync(lease, transport, vault =>
            {
                grant.ConfirmAudienceExplicitly(writer, vault, ackBytes);
                return true;
            }, ct).ConfigureAwait(false);
            return KeyLayoutHostResult.Ok;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or CryptographicException)
        {
            return KeyLayoutHostResult.Conflict;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return KeyLayoutHostResult.Unavailable;
        }
    }

    public WebDavKeyLayoutInboxSession? OpenInboxSession(string localDisplayName, int selectedTemplateSlot = 1)
    {
        try
        {
            var grant = TryGetExistingGrant();
            var lease = grant?.RecoverExistingLease();
            if (grant is null || lease is null) return null;
            return new WebDavKeyLayoutInboxSession(grant, lease, localDisplayName, selectedTemplateSlot, transport);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or CryptographicException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    public WebDavKeyLayoutPublisherSession? OpenPublisherSession(string localDisplayName, int selectedTemplateSlot = 1)
    {
        try
        {
            var grant = TryGetExistingGrant();
            var lease = grant?.RecoverExistingLease();
            var writer = grant?.RecoverExistingPublicationGrant();
            if (grant is null || lease is null || writer is null || writer.Lease != lease) return null;
            return new WebDavKeyLayoutPublisherSession(grant, lease, writer, localDisplayName, selectedTemplateSlot, transport);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or CryptographicException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    public void RevokeAll()
    {
        var grant = TryGetExistingGrant();
        if (grant is not null)
        {
            for (var attempt = 0; ; attempt++)
            {
                try { grant.Revoke(); break; }
                catch (IOException) when (attempt < 20) { Thread.Sleep(10); }
            }
        }
        lock (gate)
        {
            activeGrant = null;
            activeInstallation = Guid.Empty;
        }
    }

    private static bool TryDecodePacket(string? base64, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(base64)) return false;
        var trimmed = base64.Trim();
        if (trimmed.Length is 0 or > MaximumBase64Length) return false;
        var buffer = new byte[MaximumPacketBytes];
        if (!Convert.TryFromBase64String(trimmed, buffer, out var written) || written <= 0)
            return false;
        bytes = buffer[..written];
        return true;
    }
}

// Controlled opt-in periodic runner bound to one captured WebDavKeyLayoutInboxSession.
// Starts NO timer unless explicitly started. Single-flight; immediately halts itself if
// authorization is revoked, stopped, or quarantined.
public sealed class WebDavKeyLayoutAutoScheduler : IAsyncDisposable
{
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromDays(45);
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);

    private readonly WebDavKeyLayoutInboxSession session;
    private readonly TimeSpan interval;
    private readonly CancellationTokenSource stopCts = new();
    private readonly object gate = new();
    private Task? loop;
    private bool disposed;
    private int running;

    public bool IsRunning => Volatile.Read(ref running) == 1;

    public WebDavKeyLayoutAutoScheduler(WebDavKeyLayoutInboxSession session, TimeSpan? interval = null)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        var chosen = interval ?? DefaultInterval;
        if (chosen < MinimumInterval || chosen > MaximumInterval)
            throw new ArgumentOutOfRangeException(nameof(interval), "Auto-receive interval must be between 1 minute and 45 days.");
        this.interval = chosen;
    }

    internal WebDavKeyLayoutAutoScheduler(WebDavKeyLayoutInboxSession session, TimeSpan testInterval, bool allowShortTestInterval)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        if (!allowShortTestInterval && testInterval < MinimumInterval)
            throw new ArgumentOutOfRangeException(nameof(testInterval));
        if (testInterval <= TimeSpan.Zero || testInterval > MaximumInterval)
            throw new ArgumentOutOfRangeException(nameof(testInterval));
        this.interval = testInterval;
    }

    public bool Start()
    {
        lock (gate)
        {
            if (disposed || loop is not null)
                return false;
            Volatile.Write(ref running, 1);
            loop = Task.Run(RunLoopAsync);
            return true;
        }
    }

    private async Task RunLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(stopCts.Token).ConfigureAwait(false))
            {
                var outcome = await session.RunAutomaticCycleCoreAsync(stopCts.Token).ConfigureAwait(false);
                if (outcome == WebDavKeyLayoutInboxSession.AutoCycleOutcome.UnauthorizedOrFailed && !stopCts.IsCancellationRequested)
                {
                    // Stop permanently when authorization fails or is revoked; never zombie-poll.
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref running, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pending = loop;
            loop = null;
            try { stopCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (pending is not null)
        {
            try { await pending.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        stopCts.Dispose();
    }
}
