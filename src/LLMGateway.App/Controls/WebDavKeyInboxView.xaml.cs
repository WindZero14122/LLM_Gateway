using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;

namespace LLMGateway.App.Controls;

public sealed partial class WebDavKeyInboxView : UserControl, IDisposable
{
    private readonly IWebDavKeyInboxPort port;
    private readonly Window owner;
    private bool active, closed, confirmingPair, paintingAuto;
    private long lifetime, bindVersion;
    private InboxUiTicket? shown;
    private CancellationTokenSource? reading;

    [DllImport("user32.dll")] private static extern nint GetActiveWindow();

    internal WebDavKeyInboxView(Window owner, IWebDavKeyInboxPort port)
    {
        this.owner = owner;
        this.port = port;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        owner.Activated += Activated;
        owner.Closed += OwnerClosed;
        port.Invalidated += Invalidate;
        Pair.Click += (_, _) => { confirmingPair = true; Refresh(); };
        PairNo.Click += (_, _) => { confirmingPair = false; Refresh(); };
        PairYes.Click += (_, _) => { if (confirmingPair) Edit(InboxEdit.PairSelectedOffer); };
        Auto.Checked += (_, _) => { if (!paintingAuto) Edit(InboxEdit.AllowAutomatic); };
        Auto.Unchecked += (_, _) => { if (!paintingAuto) Edit(InboxEdit.StopAutomatic); };
        Fetch.Click += async (_, _) => await FetchOnce();
        Revoke.Click += (_, _) => { CancelRead(); Edit(InboxEdit.RevokePair); };
        Approve.Click += (_, _) => { if (shown is {} exact) Edit(InboxEdit.ApproveIndependentTemplate, exact); };
        Forget();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        active = GetActiveWindow() == WinRT.Interop.WindowNative.GetWindowHandle(owner);
        Refresh();
    }
    private void OnUnloaded(object sender, RoutedEventArgs e) => Suspend();
    private void OwnerClosed(object sender, WindowEventArgs e) => Dispose();
    private void Activated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated) { Suspend(); return; }
        active = true;
        Refresh();
    }
    private void Suspend()
    {
        active = false;
        ++lifetime;
        CancelRead();
        confirmingPair = false;
        Forget();
    }
    private void CancelRead()
    {
        var old = reading;
        reading = null;
        old?.Cancel();
    }
    private bool CanShow => !closed && active && IsLoaded;
    private void ShowAuto(bool value)
    {
        paintingAuto = true;
        try { Auto.IsChecked = value; } finally { paintingAuto = false; }
    }
    private void Forget()
    {
        shown = null;
        Target.Text = Hint.Text = Diff.Text = Result.Text = "";
        Pair.Visibility = PairReview.Visibility = PairedActions.Visibility = Review.Visibility = Visibility.Collapsed;
        ShowAuto(false);
        Approve.IsEnabled = false;
        Approve.Visibility = Visibility.Collapsed;
    }
    private void Invalidate()
    {
        // Queue no snapshot, rows, text or decision. The final UI turn must resolve again.
        if (DispatcherQueue.HasThreadAccess) { OnInvalidated(); return; }
        DispatcherQueue.TryEnqueue(OnInvalidated);
    }
    private void OnInvalidated()
    {
        if (closed) return;
        confirmingPair = false;
        Forget();
        // The adapter may still hold its witness lock. Never re-enter it on an invalidation callback.
        var invalidatedAt = ++bindVersion;
        DispatcherQueue.TryEnqueue(() => { if (CanShow && bindVersion == invalidatedAt) Refresh(); });
    }
    private void Refresh(InboxUiTicket? expected = null, bool includeSuggestions = true)
    {
        ++bindVersion;
        Forget();
        if (!CanShow) return;
        try
        {
            port.BindCurrent(expected, (state, ticket, rows) =>
            {
                if (!CanShow || expected is {} wanted && ticket != wanted ||
                    ticket is {} typed && (!Enum.IsDefined(typed.Kind) ||
                        typed.Kind == InboxTicketKind.PendingSuggestion && state != InboxPairState.Automatic) ||
                    ticket is { Id: var id } && id == Guid.Empty ||
                    !Enum.IsDefined(state) || rows.Length > 1024 ||
                    (state == InboxPairState.Unpaired || ticket == null) && rows.Length != 0 ||
                    state == InboxPairState.Unpaired && ticket != null)
                    throw new InvalidOperationException();
                if (port.SelectedTemplateSlot is < 1 or > 1024) throw new InvalidOperationException();
                Target.Text = $"固定空间：{port.LocalDisplayName} · 模板槽位 {port.SelectedTemplateSlot}";
                bool paired = state != InboxPairState.Unpaired;
                Hint.Text = !paired ? "尚未配对" : state == InboxPairState.Automatic ? "已配对 · 允许自动收件" : "已配对 · 仅手动收件";
                Pair.Visibility = !paired && !confirmingPair ? Visibility.Visible : Visibility.Collapsed;
                PairReview.Visibility = !paired && confirmingPair ? Visibility.Visible : Visibility.Collapsed;
                PairedActions.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
                ShowAuto(state == InboxPairState.Automatic);
                Fetch.IsEnabled = reading == null;
                if (ticket == null || reading != null || !includeSuggestions ||
                    ticket.Value.Kind == InboxTicketKind.ManualPreview && expected != ticket) return;
                var lines = new List<string>(rows.Length);
                var slots = new HashSet<int>();
                foreach (var row in rows)
                {
                    if (row.Slot is < 1 or > 1024 || !slots.Add(row.Slot) ||
                        row.CurrentOrder is < 0 or > 65535 || row.SuggestedOrder is < 0 or > 65535)
                        throw new InvalidOperationException();
                    if (row.CurrentOrder != row.SuggestedOrder)
                        lines.Add($"槽位 {row.Slot}：{Order(row.CurrentOrder)} → {Order(row.SuggestedOrder)}");
                }
                if (lines.Count == 0) { Result.Text = "没有需要确认的排序差异。"; return; }
                Diff.Text = string.Join(Environment.NewLine, lines);
                bool pending = ticket.Value.Kind == InboxTicketKind.PendingSuggestion;
                shown = pending ? ticket : null;
                ReviewTitle.Text = pending ? "待确认的排序差异" : "手动预览 · 不会更改模板";
                Review.Visibility = Visibility.Visible;
                Approve.IsEnabled = pending;
                Approve.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
            });
        }
        catch (Exception) { Forget(); Result.Text = "建议或授权已变化。请重新选择并核对固定空间。"; }
    }
    private static string Order(int? value) => value?.ToString() ?? "未指定";
    private void Edit(InboxEdit operation, InboxUiTicket? expected = null)
    {
        if (!CanShow) return;
        confirmingPair = false;
        Forget();
        InboxUiResult result;
        try { result = port.Edit(operation, expected); } catch (Exception) { result = InboxUiResult.Unavailable; }
        if (!CanShow) return;
        Refresh(includeSuggestions: result == InboxUiResult.Success);
        if (result != InboxUiResult.Success) Result.Text = Explain(result);
        else if (operation == InboxEdit.ApproveIndependentTemplate) Result.Text = "独立模板已更新；实际 Key 顺序未改动。";
    }
    private static string Explain(InboxUiResult result) => result switch
    {
        InboxUiResult.NoSuggestion => "没有新的排序建议。",
        InboxUiResult.Conflict => "建议已变化，未应用。请重新获取后核对。",
        _ => "无法完成。请核对空间配对与连接后重试。"
    };
    private async Task FetchOnce()
    {
        if (!CanShow || reading != null) return;
        using var run = new CancellationTokenSource();
        var version = lifetime;
        reading = run;
        Fetch.IsEnabled = false;
        Forget();
        Refresh();
        try
        {
            var receipt = await port.FetchManualAsync(run.Token);
            if (!CanShow || lifetime != version || reading != run) return;
            reading = null;
            if (receipt.Result == InboxUiResult.Success && receipt.Ticket is { Kind: InboxTicketKind.ManualPreview } oneShot)
                Refresh(oneShot);
            else
            {
                Refresh(includeSuggestions: false);
                Result.Text = Explain(receipt.Result == InboxUiResult.Success ? InboxUiResult.Unavailable : receipt.Result);
            }
        }
        catch (Exception)
        {
            if (!CanShow || lifetime != version || reading != run) return;
            reading = null;
            Refresh(includeSuggestions: false);
            Result.Text = Explain(InboxUiResult.Unavailable);
        }
        finally { if (reading == run) reading = null; }
    }
    public void Dispose()
    {
        if (closed) return;
        closed = true;
        Suspend();
        port.Invalidated -= Invalidate;
        owner.Activated -= Activated;
        owner.Closed -= OwnerClosed;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
    }
}