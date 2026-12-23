using LLMGateway.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

public sealed partial class App
{
    private sealed class FixtureEnrollment : IWebDavKeyEnrollmentPort
    {
        internal EnrollmentUiStatus Status;
        internal int Revokes;

        public EnrollmentUiStatus InspectStatus() => Status;

        public EnrollmentUiResult EnrollExplicitly(string httpsAddress, string account, string password, string space, string vaultFingerprint, string passphrase)
        {
            if (!httpsAddress.StartsWith("https://", StringComparison.Ordinal) || vaultFingerprint.Length != 64 || string.IsNullOrEmpty(password) || string.IsNullOrEmpty(passphrase))
                return EnrollmentUiResult.InvalidInput;
            Status = new EnrollmentUiStatus(true, false, false, false);
            return EnrollmentUiResult.Ok;
        }

        public Task<(EnrollmentUiResult Result, string? Base64Packet)> ExportSlotPairingOfferAsync(CancellationToken stop)
            => Task.FromResult<(EnrollmentUiResult, string?)>((EnrollmentUiResult.Ok, "b2ZmZXI="));

        public Task<EnrollmentUiResult> ImportSlotPairingOfferAsync(string base64Packet, CancellationToken stop)
        {
            Status = Status with { HasPairedSlots = true };
            return Task.FromResult(EnrollmentUiResult.Ok);
        }

        public Task<(EnrollmentUiResult Result, string? Base64Offer)> EnablePublisherOfferAsync(CancellationToken stop)
            => Task.FromResult<(EnrollmentUiResult, string?)>((EnrollmentUiResult.Ok, "cHViLW9mZmVy"));

        public Task<(EnrollmentUiResult Result, string? Base64Ack)> TrustPublisherOfferAsync(string base64Offer, CancellationToken stop)
            => Task.FromResult<(EnrollmentUiResult, string?)>((EnrollmentUiResult.Ok, "YWNr"));

        public Task<EnrollmentUiResult> ConfirmAudienceAckAsync(string base64Ack, CancellationToken stop)
        {
            Status = Status with { PublisherReady = true };
            return Task.FromResult(EnrollmentUiResult.Ok);
        }

        public void RevokeAll()
        {
            Revokes++;
            Status = default;
        }
    }

    private async Task CheckKeyEnrollment(WebDavSyncPanel panel, ScrollViewer scroller)
    {
        var host = (ContentControl)panel.FindName("KeyEnrollmentHost");
        Check(host.Visibility == Visibility.Collapsed && host.Content == null, "production default: no enrollment port, hidden");
        var window = _window!;
        var port = new FixtureEnrollment();
        var liquid = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = WindowMaterialStyle.LiquidGlass };
        ContentCard.RegisterHost(panel.XamlRoot, (card, enabled) =>
        {
            if (enabled) MaterialSurface.Apply(card, liquid, floating: false);
            else MaterialSurface.Restore(card);
        });
        try
        {
            panel.SetKeyEnrollmentHost(port);
            var view = (WebDavKeyEnrollmentView)(host.Content ?? throw new InvalidOperationException("Missing enrollment view"));
            T N<T>(string name) where T : FrameworkElement => (T)view.FindName(name);
            bool Seen(string name) => N<FrameworkElement>(name).Visibility == Visibility.Visible;
            void Click(string name) => ((IInvokeProvider)new ButtonAutomationPeer(N<Button>(name))).Invoke();

            await Wait(() => view.IsLoaded && Seen("EnrollPanel"));
            Check(N<TextBox>("AddressBox").Text == "" && N<TextBox>("AccountBox").Text == "" && N<PasswordBox>("PasswordInput").Password == "",
                "enrollment never prefills ordinary WebDAV settings");

            foreach (var (width, theme) in new[] { (340, ElementTheme.Light), (900, ElementTheme.Dark) })
            {
                panel.RequestedTheme = theme;
                var scale = panel.XamlRoot.RasterizationScale;
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(600 * scale)));
                await Wait(() => Math.Abs(scroller.ActualWidth - width) < 3 && view.ActualTheme == theme);
                N<Button>("EnrollButton").StartBringIntoView();
                await Task.Delay(80);
                panel.UpdateLayout();
                var surface = N<Border>("Surface");
                Check(surface.BorderBrush is RadialGradientBrush brush && brush.GradientOrigin.X == 0 && brush.GradientOrigin.Y == 0,
                    $"enrollment {width} {theme}: LiquidGlass upper-left highlight");
                Check(N<Button>("EnrollButton").Focus(FocusState.Keyboard),
                    $"enrollment {width} {theme}: enroll reachable by keyboard");
            }

            N<TextBox>("AddressBox").Text = "https://dav.example.com/root/";
            N<TextBox>("AccountBox").Text = "owner";
            N<PasswordBox>("PasswordInput").Password = "fresh-pw";
            N<TextBox>("SpaceBox").Text = "fixture";
            N<TextBox>("FingerprintBox").Text = new string('a', 64);
            N<PasswordBox>("PassphraseInput").Password = "fresh-pass";
            Click("EnrollButton");
            await Wait(() => Seen("PairingPanel"));
            Check(N<PasswordBox>("PasswordInput").Password == "" && N<PasswordBox>("PassphraseInput").Password == "",
                "enrollment clears freshly entered secrets immediately");

            Click("ExportSlotButton");
            await Wait(() => N<TextBox>("PacketBox").Text == "b2ZmZXI=");
            Click("RevokeAllButton");
            await Wait(() => Seen("EnrollPanel") && port.Revokes == 1);
            Check(N<TextBox>("PacketBox").Text == "", "revoke clears offline pairing packet box");
        }
        finally
        {
            panel.SetKeyEnrollmentHost(null);
            ContentCard.RemoveHost(panel.XamlRoot);
        }
    }
}
