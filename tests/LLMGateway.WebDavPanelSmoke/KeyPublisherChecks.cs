using LLMGateway.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

public sealed partial class App
{
    private sealed class FixturePublisher(string label) : IWebDavKeyPublisherPort
    {
        public string LocalDisplayName => label;
        public int SelectedTemplateSlot => 7;
        public event Action? Invalidated;
        internal PublisherUiStatus Status = PublisherUiStatus.None;
        internal PublisherUiResult NextConfirm = PublisherUiResult.Confirmed;
        internal PublisherUiResult NextReconcile = PublisherUiResult.Confirmed;
        internal int Confirms, Reconciles;
        internal bool Disabled;
        private Guid lastTicket;

        public PublisherUiStatus InspectStatus() => Status;

        public Task<(PublisherUiResult Result, PublisherUiProposal? Proposal)> PrepareAsync(int suggestedOrder, CancellationToken stop)
        {
            lastTicket = Guid.NewGuid();
            Status = PublisherUiStatus.AwaitingConfirmation;
            return Task.FromResult<(PublisherUiResult, PublisherUiProposal?)>((
                PublisherUiResult.Prepared,
                new PublisherUiProposal(lastTicket, true, false, null, "(genesis)", "abcdef012345", 7, suggestedOrder)));
        }

        public Task<(PublisherUiResult Result, PublisherUiProposal? Proposal)> PrepareRevokeRecipientAsync(CancellationToken stop)
        {
            lastTicket = Guid.NewGuid();
            Status = PublisherUiStatus.AwaitingConfirmation;
            return Task.FromResult<(PublisherUiResult, PublisherUiProposal?)>((
                PublisherUiResult.Prepared,
                new PublisherUiProposal(lastTicket, false, true, "\"etag-1\"", "111122223333", "444455556666", 7, null)));
        }

        public Task<PublisherUiResult> ConfirmAsync(Guid approvalTicketId, CancellationToken stop)
        {
            if (approvalTicketId != lastTicket) return Task.FromResult(PublisherUiResult.Conflict);
            Confirms++;
            Status = NextConfirm switch
            {
                PublisherUiResult.Confirmed => PublisherUiStatus.ReceiptVerified,
                _ => PublisherUiStatus.MayHaveBeenSent
            };
            Invalidated?.Invoke();
            return Task.FromResult(NextConfirm);
        }

        public Task<PublisherUiResult> ReconcileAsync(CancellationToken stop)
        {
            Reconciles++;
            if (NextReconcile == PublisherUiResult.Confirmed)
                Status = PublisherUiStatus.ReceiptVerified;
            Invalidated?.Invoke();
            return Task.FromResult(NextReconcile);
        }

        public void Disable()
        {
            Disabled = true;
            Status = PublisherUiStatus.Unavailable;
            Invalidated?.Invoke();
        }
    }

    private async Task CheckKeyPublisher(WebDavSyncPanel panel, ScrollViewer scroller)
    {
        var host = (ContentControl)panel.FindName("KeyPublisherHost");
        Check(host.Visibility == Visibility.Collapsed && host.Content == null, "production default: no publisher port, hidden");
        var window = _window!;
        var port = new FixturePublisher("测试发布空间 A");
        var liquid = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = WindowMaterialStyle.LiquidGlass };
        ContentCard.RegisterHost(panel.XamlRoot, (card, enabled) =>
        {
            if (enabled) MaterialSurface.Apply(card, liquid, floating: false);
            else MaterialSurface.Restore(card);
        });
        try
        {
            panel.SetKeyPublisherHost(window, port);
            var view = (WebDavKeyPublisherView)(host.Content ?? throw new InvalidOperationException("Missing publisher view"));
            T N<T>(string name) where T : FrameworkElement => (T)view.FindName(name);
            bool Seen(string name) => N<FrameworkElement>(name).Visibility == Visibility.Visible;
            string Text(string name) => N<TextBlock>(name).Text;
            void Click(string name) => ((IInvokeProvider)new ButtonAutomationPeer(N<Button>(name))).Invoke();

            await Wait(() => view.IsLoaded && Seen("PreparePanel"));
            Click("PrepareButton");
            await Wait(() => Seen("ProposalPanel") && N<Button>("ConfirmButton").IsEnabled);
            Check(Text("ProposalSummary").Contains("If-None-Match: *") && Text("ProposalSummary").Contains("槽位 7"),
                "publisher preview displays exact create condition and local slot");

            foreach (var (width, theme) in new[] { (340, ElementTheme.Light), (900, ElementTheme.Dark) })
            {
                panel.RequestedTheme = theme;
                var scale = panel.XamlRoot.RasterizationScale;
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(520 * scale)));
                await Wait(() => Math.Abs(scroller.ActualWidth - width) < 3 && view.ActualTheme == theme);
                N<Button>("ConfirmButton").StartBringIntoView();
                await Task.Delay(100);
                panel.UpdateLayout();
                var surface = N<Border>("Surface");
                Check(surface.BorderBrush is RadialGradientBrush brush && brush.GradientOrigin.X == 0 && brush.GradientOrigin.Y == 0,
                    $"publisher {width} {theme}: LiquidGlass upper-left highlight");
                Check(!N<TextBlock>("ProposalSummary").IsTextTrimmed && !N<TextBlock>("StatusText").IsTextTrimmed,
                    $"publisher {width} {theme}: wrapped text fits");
                Check(N<Button>("ConfirmButton").Focus(FocusState.Keyboard),
                    $"publisher {width} {theme}: confirm reachable by keyboard");
            }

            port.NextConfirm = PublisherUiResult.UnknownReceipt;
            Click("ConfirmButton");
            await Wait(() => port.Confirms == 1 && Seen("ReconcileButton") && !Seen("PreparePanel"));
            Check(Text("ResultText").Contains("不会自动重发"), "unknown receipt blocks blind retry and surfaces reconcile");

            Click("ReconcileButton");
            await Wait(() => port.Reconciles == 1 && !Seen("ReconcileButton") && Seen("PreparePanel"));
            Check(Text("StatusText").Contains("回执已核对"), "read-only reconcile restores verified status");

            ((PasswordBox)panel.FindName("PasswordBox")).Password = "pub-pw-changed";
            Check(host.Content == null && host.Visibility == Visibility.Collapsed, "changing PasswordBox detaches publisher port");
        }
        finally
        {
            panel.SetKeyPublisherHost(window, null);
            ContentCard.RemoveHost(panel.XamlRoot);
        }
    }
}
