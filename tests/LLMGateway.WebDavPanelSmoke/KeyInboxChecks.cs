using LLMGateway.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

public sealed partial class App
{
    // No transport, real project data, credential-shaped fields, or provider key table.
    private sealed class FixtureInbox(string label) : IWebDavKeyInboxPort
    {
        public string LocalDisplayName => label;
        public int SelectedTemplateSlot => Slot;
        public event Action? Invalidated;
        internal InboxPairState State;
        internal InboxUiTicket? Current;
        internal int Slot = 7, Accepted, Reads;
        internal bool RejectApproval, RejectAuto, CancelThrows, EmitZeroPaint, EmitDoublePaint, CaptureLatePaint;
        internal InboxUiPaint? CapturedPaint;
        internal InboxUiTicket? ForcedFetchTicket;
        internal InboxUiResult? ForcedFetchResult;
        internal TaskCompletionSource<(InboxUiResult, InboxUiTicket?)>? Delay;

        internal void Deliver()
        {
            if (State != InboxPairState.Automatic) throw new InvalidOperationException();
            Current = new InboxUiTicket(Guid.NewGuid(), InboxTicketKind.PendingSuggestion);
            Invalidated?.Invoke();
        }
        internal void FireInvalidatedOffThread() => Task.Run(() => Invalidated?.Invoke()).GetAwaiter().GetResult();
        public void BindCurrent(InboxUiTicket? expected, InboxUiPaint paint)
        {
            if (CaptureLatePaint) CapturedPaint = paint;
            if (EmitZeroPaint) return;
            if (expected != null && Current != expected) throw new InvalidOperationException();
            var exact = Current;
            if (exact is { Kind: InboxTicketKind.ManualPreview })
            {
                if (expected != exact) { paint(State, null, []); return; }
                Current = null; // One-shot just like PresentManual in the real fixed grant.
            }
            paint(State, exact, exact == null ? [] : [new InboxOrderDiff(Slot, 2, 8)]);
            if (EmitDoublePaint) paint(InboxPairState.ManualOnly, null, []);
        }
        public InboxUiResult Edit(InboxEdit op, InboxUiTicket? expected = null)
        {
            if (op == InboxEdit.PairSelectedOffer && State == InboxPairState.Unpaired) State = InboxPairState.ManualOnly;
            else if (op == InboxEdit.RevokePair) { Current = null; State = InboxPairState.Unpaired; }
            else if (State == InboxPairState.Unpaired) return InboxUiResult.Conflict;
            else if (op == InboxEdit.AllowAutomatic) { if (RejectAuto) return InboxUiResult.Conflict; State = InboxPairState.Automatic; }
            else if (op == InboxEdit.StopAutomatic) { State = InboxPairState.ManualOnly; Current = null; }
            else if (op == InboxEdit.ApproveIndependentTemplate && expected is { Kind: InboxTicketKind.PendingSuggestion } && expected == Current && State == InboxPairState.Automatic)
            {
                Current = null;
                if (RejectApproval) return InboxUiResult.Conflict;
                Accepted++;
            }
            else return InboxUiResult.Conflict;
            Invalidated?.Invoke();
            return InboxUiResult.Success;
        }
        public Task<(InboxUiResult Result, InboxUiTicket? Ticket)> FetchManualAsync(CancellationToken token)
        {
            Reads++;
            if (CancelThrows) token.Register(() => throw new InvalidOperationException("cancel callback boom"));
            if (State == InboxPairState.Unpaired) throw new InvalidOperationException();
            if (ForcedFetchResult is {} forced) return Task.FromResult((forced, ForcedFetchTicket));
            if (Delay != null) return Delay.Task; // Deliberately late result, ignores cancellation.
            Current = new InboxUiTicket(Guid.NewGuid(), InboxTicketKind.ManualPreview);
            return Task.FromResult((InboxUiResult.Success, Current));
        }
    }

    private async Task CheckKeyInbox(WebDavSyncPanel panel, ScrollViewer scroller)
    {
        var host = (ContentControl)panel.FindName("KeyInboxHost");
        Check(host.Visibility == Visibility.Collapsed && host.Content == null, "production default: no inbox port, no visible feature or timer");
        var window = _window!;
        var port = new FixtureInbox("测试空间 A");
        var liquid = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = WindowMaterialStyle.LiquidGlass };
        ContentCard.RegisterHost(panel.XamlRoot, (card, enabled) => {
            if (enabled) MaterialSurface.Apply(card, liquid, floating: false);
            else MaterialSurface.Restore(card);
        });
        try
        {
            panel.SetKeyInboxHost(window, port);
            var inbox = (WebDavKeyInboxView)(host.Content ?? throw new InvalidOperationException("Missing inbox view"));
            T N<T>(string name) where T : FrameworkElement => (T)inbox.FindName(name);
            bool Seen(string name) => N<FrameworkElement>(name).Visibility == Visibility.Visible;
            string Text(string name) => N<TextBlock>(name).Text;
            void Click(string name) => ((IInvokeProvider)new ButtonAutomationPeer(N<Button>(name))).Invoke();
            await Wait(() => inbox.IsLoaded && Seen("Pair"));
            Check(!Seen("PairedActions") && !Seen("Review") && port.Reads == 0, "unpaired space does not imply consent or traffic");
            Click("Pair"); await Wait(() => Seen("PairReview")); Click("PairNo"); await Wait(() => Seen("Pair"));
            Check(port.State == InboxPairState.Unpaired, "cancel pairing does not mutate authority");
            Click("Pair"); await Wait(() => Seen("PairReview")); Click("PairYes"); await Wait(() => Seen("PairedActions"));
            Check(port.State == InboxPairState.ManualOnly && N<CheckBox>("Auto").IsChecked == false, "explicit fixed-space pair leaves automatic inbox off");
            Click("Fetch"); await Wait(() => Seen("Review"));
            Check(port.Accepted == 0 && Text("Diff").Contains("2 → 8") && Text("Diff").Contains("7"), "manual receive shows local numbered difference; does not apply or grant auto");
            Check(!Seen("Approve"), "manual preview never masquerades as pending inbox approval");
            ((IToggleProvider)new CheckBoxAutomationPeer(N<CheckBox>("Auto"))).Toggle();
            await Wait(() => port.State == InboxPairState.Automatic);
            port.Deliver(); await Wait(() => Seen("Approve"));
            foreach (var (width, theme) in new[]{(340,ElementTheme.Light),(900,ElementTheme.Dark)})
            {
                panel.RequestedTheme = theme;
                var scale = panel.XamlRoot.RasterizationScale;
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width*scale), (int)Math.Round(520*scale)));
                await Wait(() => Math.Abs(scroller.ActualWidth-width)<3 && inbox.ActualTheme == theme);
                N<Button>("Approve").StartBringIntoView();
                await Task.Delay(120); panel.UpdateLayout();
                var surface = N<Border>("Surface");
                Check(surface.BorderBrush is RadialGradientBrush brush && brush.GradientOrigin.X==0 && brush.GradientOrigin.Y==0,
                    $"{width} {theme}: real LiquidGlass material registration and upper-left edge");
                var buttons = Tree(inbox).OfType<Button>().Where(b => b.ActualWidth>0 && b.Visibility==Visibility.Visible).ToArray();
                Check(buttons.All(b => b.TransformToVisual(inbox).TransformPoint(new()).X+b.ActualWidth <= inbox.ActualWidth+1)
                    && !N<TextBlock>("Diff").IsTextTrimmed
                    && !N<TextBlock>("ReviewTitle").IsTextTrimmed
                    && !N<TextBlock>("Target").IsTextTrimmed
                    && !N<TextBlock>("Hint").IsTextTrimmed, $"{width} {theme}: commands and wrapped text fit");
                Check(N<Button>("Approve").Focus(FocusState.Keyboard) && N<Button>("Approve").FocusState == FocusState.Keyboard,
                    $"{width} {theme}: confirmation reachable by keyboard focus");
            }
            var second = new Window {Title="Offline activation fixture", Content=new Grid()};
            second.Activate();
            try
            {
                await Wait(() => Text("Diff")=="" && !Seen("Review"));
                port.Edit(InboxEdit.StopAutomatic);
                window.Activate();
                await Wait(() => Seen("PairedActions") && N<CheckBox>("Auto").IsChecked==false);
                Check(!Seen("Review") && Text("Diff")=="", "deactivation clears rows; reactivation checks current authority, not the old picture");
            }
            finally { second.Close(); window.Activate(); }
            ((IToggleProvider)new CheckBoxAutomationPeer(N<CheckBox>("Auto"))).Toggle();
            await Wait(() => port.State == InboxPairState.Automatic);
            port.Deliver(); await Wait(() => Seen("Approve"));
            Click("Approve"); await Wait(() => port.Accepted==1 && !Seen("Review"));
            Check(Text("Diff")=="" && !N<Button>("Approve").IsEnabled, "confirmed ticket consumed and preview cleared");
            port.Deliver(); await Wait(() => Seen("Approve")); port.RejectApproval=true;
            Click("Approve"); await Wait(() => Text("Result").Contains("未应用"));
            Check(port.Accepted==1 && Text("Diff")=="", "conflicting approval never applies the old ticket");
            port.RejectApproval=false;
            port.Deliver(); await Wait(() => Seen("Approve"));
            var previous = port.Current;
            port.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Click("Fetch"); await Wait(() => !N<Button>("Fetch").IsEnabled);
            Click("Revoke"); await Wait(() => port.State==InboxPairState.Unpaired && Seen("Pair"));
            Check(Text("Diff")=="" && !Seen("Review") && !N<Button>("Approve").IsEnabled, "revoke clears retained rows before delayed completion");
            port.Delay.SetResult((InboxUiResult.Success,previous));
            await Task.Delay(120);
            Check(Text("Diff")=="" && !Seen("Review") && port.Accepted==1, "late fetch cannot redraw revoked data or approve it");
            port.Delay = null;
            Click("Pair"); await Wait(() => Seen("PairReview")); Click("PairYes"); await Wait(() => Seen("PairedActions"));
            Click("Fetch"); await Wait(() => Seen("Review"));
            // Verify CancelThrows does not block RevokePair.
            port.CancelThrows = true;
            port.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Click("Fetch"); await Wait(() => !N<Button>("Fetch").IsEnabled);
            Click("Revoke"); await Wait(() => port.State == InboxPairState.Unpaired && Seen("Pair"));
            port.Delay.SetResult((InboxUiResult.Success, previous));
            await Task.Delay(80);
            Check(Text("Diff") == "" && !Seen("Review") && port.State == InboxPairState.Unpaired, "throwing cancel callback does not abort revoke");
            port.CancelThrows = false; port.Delay = null;
            Click("Pair"); await Wait(() => Seen("PairReview")); Click("PairYes"); await Wait(() => Seen("PairedActions"));
            // Verify Auto toggle rejection reverts cleanly without re-entrancy loop.
            port.RejectAuto = true;
            ((IToggleProvider)new CheckBoxAutomationPeer(N<CheckBox>("Auto"))).Toggle();
            await Wait(() => Text("Result").Contains("未应用"));
            Check(N<CheckBox>("Auto").IsChecked == false && port.State == InboxPairState.ManualOnly, "rejected auto opt-in reverts without loop");
            port.RejectAuto = false;
            // Verify BindCurrent contract guards: 0-paint, double-paint, late-captured delegate.
            port.EmitZeroPaint = true;
            port.FireInvalidatedOffThread();
            await Wait(() => Text("Result").Contains("请重新选择并核对固定空间"));
            Check(!Seen("Pair") && !Seen("PairedActions") && !Seen("Approve"), "0-paint BindCurrent fails closed with message, not blank dead-end");
            port.EmitZeroPaint = false;
            port.CaptureLatePaint = true;
            port.FireInvalidatedOffThread();
            await Wait(() => Seen("PairedActions") && port.CapturedPaint != null);
            port.CaptureLatePaint = false;
            var lateThrew = false;
            try { port.CapturedPaint!(InboxPairState.Automatic, new InboxUiTicket(Guid.NewGuid(), InboxTicketKind.PendingSuggestion), [new InboxOrderDiff(7, 1, 9)]); }
            catch (InvalidOperationException) { lateThrew = true; }
            Check(lateThrew && Text("Diff") == "" && !Seen("Approve"), "late captured paint delegate rejected");
            port.EmitDoublePaint = true;
            port.FireInvalidatedOffThread();
            await Wait(() => Text("Result").Contains("请重新选择并核对固定空间"));
            Check(Text("Diff") == "" && !Seen("Approve"), "double-paint BindCurrent fails closed");
            port.EmitDoublePaint = false;
            // Verify wrong ticket kind returned from FetchManualAsync is rejected.
            port.ForcedFetchResult = InboxUiResult.Success;
            port.ForcedFetchTicket = new InboxUiTicket(Guid.NewGuid(), InboxTicketKind.PendingSuggestion);
            Click("Fetch"); await Wait(() => Text("Result").Contains("无法完成"));
            Check(!Seen("Approve") && Text("Diff") == "", "manual fetch returning PendingSuggestion is rejected");
            port.ForcedFetchResult = null; port.ForcedFetchTicket = null;
            // Verify detach on ServerUrlBox, SpaceIdBox, PasswordBox, PassphraseBox, and UserNameBox.
            foreach (var (name, isPw) in new[] { ("ServerUrlBox", false), ("SpaceIdBox", false), ("PasswordBox", true), ("PassphraseBox", true), ("UserNameBox", false) })
            {
                panel.SetKeyInboxHost(window, port);
                var currentInbox = (WebDavKeyInboxView)(host.Content ?? throw new InvalidOperationException("Missing inbox view"));
                await Wait(() => currentInbox.IsLoaded);
                if (isPw) ((PasswordBox)panel.FindName(name)).Password = "changed-" + name;
                else ((TextBox)panel.FindName(name)).Text = "changed-" + name;
                Check(host.Content == null && host.Visibility == Visibility.Collapsed, $"changing {name} detaches the old fixed-space port");
            }
            // Also verify firing Invalidated on detached port does nothing.
            port.FireInvalidatedOffThread();
            await Task.Delay(50);
            Check(host.Content == null && host.Visibility == Visibility.Collapsed, "detached port invalidation does not reattach view");
        }
        finally { panel.SetKeyInboxHost(window, null); ContentCard.RemoveHost(panel.XamlRoot); }
    }
}