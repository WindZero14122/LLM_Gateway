using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;

namespace LLMGateway.App.Controls;

public sealed partial class WebDavKeyInboxView : UserControl, IDisposable
{
    private const string StaleMessage = "建议或授权已变化。请重新选择并核对固定空间。";
    private readonly IWebDavKeyInboxPort port;
    private readonly Window owner;
    private readonly DispatcherQueue queue;
    private bool active, confirmingPair, paintingAuto;
    private volatile bool closed;
    private int invalidationPending;
    private long lifetime, bindVersion;
    private InboxUiTicket? shown;
    private CancellationTokenSource? reading;

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetActiveWindow();

    internal WebDavKeyInboxView(Window owner, IWebDavKeyInboxPort port)
    {
        this.owner = owner;
        this.port = port;
        InitializeComponent();
        queue = owner.DispatcherQueue ?? DispatcherQueue
            ?? throw new InvalidOperationException("Owning UI DispatcherQueue required.");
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
        Fetch.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            FetchOnce,
            "WebDavKeyInboxView.Fetch",
            _ => { if (CanShow) { Forget(); Result.Text = Explain(InboxUiResult.Unavailable); } });
        Revoke.Click += (_, _) => { CancelRead(); Edit(InboxEdit.RevokePair); };
        Approve.Click += (_, _) => { if (shown is {} exact) Edit(InboxEdit.ApproveIndependentTemplate, exact); };
        Forget();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        active = hwnd != 0 && GetActiveWindow() == hwnd;
        Refresh();
    }
    private void OnUnloaded(object sender, RoutedEventArgs e) => Suspend();
    private void OwnerClosed(object sender, WindowEventArgs e) => Dispose();
    private void Activated(object sender, WindowActivatedEventArgs e)
    {
        if (closed) return;
        if (e.WindowActivationState == WindowActivationState.Deactivated) { Suspend(); return; }
        active = true;
        Refresh();
    }
    private void Suspend()
    {
        active = false;
        ++lifetime;
        confirmingPair = false;
        Forget();
        CancelRead();
    }
    private void CancelRead()
    {
        var old = reading;
        reading = null;
        if (old is null) return;
        try { old.Cancel(); }
        catch (Exception) { }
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
        if (closed) return;
        // Queue no snapshot, rows, text or decision. The final UI turn must resolve again.
        if (queue.HasThreadAccess) { OnInvalidated(); return; }
        if (Interlocked.Exchange(ref invalidationPending, 1) != 0) return;
        if (!queue.TryEnqueue(OnInvalidated))
            Interlocked.Exchange(ref invalidationPending, 0);
    }
    private void OnInvalidated()
    {
        Interlocked.Exchange(ref invalidationPending, 0);
        if (closed) return;
        confirmingPair = false;
        Forget();
        // The adapter may still hold its witness lock. Never re-enter it on an invalidation callback.
        var invalidatedAt = ++bindVersion;
        queue.TryEnqueue(() => { if (CanShow && bindVersion == invalidatedAt) Refresh(); });
    }
    private bool Refresh(InboxUiTicket? expected = null, bool includeSuggestions = true)
    {
        var myBindVersion = ++bindVersion;
        Forget();
        if (!CanShow) return false;
        var painted = false;
        var paintOk = false;
        var paintFailed = false;
        var insideBind = true;
        try
        {
            port.BindCurrent(expected, (state, ticket, rows) =>
            {
                if (!insideBind || painted || paintFailed || !CanShow || bindVersion != myBindVersion || !queue.HasThreadAccess)
                {
                    paintFailed = true;
                    throw new InvalidOperationException();
                }
                painted = true;
                try
                {
                    if (expected is {} wanted && ticket != wanted ||
                        ticket is {} typed && (!Enum.IsDefined(typed.Kind) ||
                            typed.Kind == InboxTicketKind.PendingSuggestion && state != InboxPairState.Automatic) ||
                        ticket is { Id: var id } && id == Guid.Empty ||
                        !Enum.IsDefined(state) || rows.Length > 1024 ||
                        (state == InboxPairState.Unpaired || ticket == null) && rows.Length != 0 ||
                        state == InboxPairState.Unpaired && ticket != null)
                        throw new InvalidOperationException();
                    var displayName = port.LocalDisplayName;
                    var selectedSlot = port.SelectedTemplateSlot;
                    if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 128 || displayName.Any(char.IsControl) ||
                        selectedSlot is < 1 or > 1024)
                        throw new InvalidOperationException();

                    var computeRows = ticket != null && reading == null && includeSuggestions &&
                        !(ticket.Value.Kind == InboxTicketKind.ManualPreview && expected != ticket);
                    List<string>? lines = null;
                    if (computeRows)
                    {
                        lines = new List<string>(rows.Length);
                        var slots = new HashSet<int>();
                        foreach (var row in rows)
                        {
                            if (row.Slot is < 1 or > 1024 || !slots.Add(row.Slot) ||
                                row.CurrentOrder is < 0 or > 65535 || row.SuggestedOrder is < 0 or > 65535)
                                throw new InvalidOperationException();
                            if (row.CurrentOrder != row.SuggestedOrder)
                                lines.Add($"槽位 {row.Slot}：{Order(row.CurrentOrder)} → {Order(row.SuggestedOrder)}");
                        }
                    }

                    // All validation passed; mutate UI only now.
                    Target.Text = $"固定空间：{displayName} · 模板槽位 {selectedSlot}";
                    bool paired = state != InboxPairState.Unpaired;
                    if (paired) confirmingPair = false;
                    Hint.Text = !paired ? "尚未配对" : state == InboxPairState.Automatic ? "已配对 · 允许自动收件" : "已配对 · 仅手动收件";
                    Pair.Visibility = !paired && !confirmingPair ? Visibility.Visible : Visibility.Collapsed;
                    PairReview.Visibility = !paired && confirmingPair ? Visibility.Visible : Visibility.Collapsed;
                    PairedActions.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
                    ShowAuto(state == InboxPairState.Automatic);
                    Fetch.IsEnabled = reading == null;
                    if (lines != null)
                    {
                        if (lines.Count == 0) { Result.Text = "没有需要确认的排序差异。"; }
                        else
                        {
                            Diff.Text = string.Join(Environment.NewLine, lines);
                            bool pending = ticket!.Value.Kind == InboxTicketKind.PendingSuggestion;
                            shown = pending ? ticket : null;
                            ReviewTitle.Text = pending ? "待确认的排序差异" : "手动预览 · 不会更改模板";
                            Review.Visibility = Visibility.Visible;
                            Approve.IsEnabled = pending;
                            Approve.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
                        }
                    }
                    paintOk = true;
                }
                catch
                {
                    paintFailed = true;
                    throw;
                }
            });
            if (!painted || !paintOk || paintFailed)
            {
                if (CanShow) { Forget(); Fetch.IsEnabled = reading == null; Result.Text = StaleMessage; }
                return false;
            }
            return true;
        }
        catch (Exception)
        {
            if (CanShow) { Forget(); Fetch.IsEnabled = reading == null; Result.Text = StaleMessage; }
            return false;
        }
        finally
        {
            insideBind = false;
        }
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
        var refreshed = Refresh(includeSuggestions: result == InboxUiResult.Success);
        if (!refreshed) return;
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
                var refreshed = Refresh(includeSuggestions: false);
                if (refreshed)
                    Result.Text = Explain(receipt.Result == InboxUiResult.Success ? InboxUiResult.Unavailable : receipt.Result);
            }
        }
        catch (Exception)
        {
            if (!CanShow || lifetime != version || reading != run) return;
            reading = null;
            var refreshed = Refresh(includeSuggestions: false);
            if (refreshed)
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