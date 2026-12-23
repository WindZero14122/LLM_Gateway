using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;

namespace LLMGateway.App.Controls;

public sealed partial class WebDavKeyPublisherView : UserControl, IDisposable
{
    private readonly IWebDavKeyPublisherPort port;
    private readonly Window owner;
    private readonly DispatcherQueue queue;
    private volatile bool closed;
    private bool active, busy;
    private int invalidationPending;
    private long lifetime;
    private Guid? preparedTicketId;
    private CancellationTokenSource? inFlight;

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetActiveWindow();

    internal WebDavKeyPublisherView(Window owner, IWebDavKeyPublisherPort port)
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
        PrepareButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            () => PrepareAsync(revokeRecipient: false),
            "WebDavKeyPublisherView.Prepare",
            _ => SetResult("未能生成发布预览，请核对固定空间与连接。"));
        PrepareRevokeButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            () => PrepareAsync(revokeRecipient: true),
            "WebDavKeyPublisherView.PrepareRevoke",
            _ => SetResult("未能生成撤销预览。"));
        ConfirmButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            ConfirmAsync,
            "WebDavKeyPublisherView.Confirm",
            _ => SetResult("发布结果未确认，请勿重发，先执行只读核对。"));
        CancelProposalButton.Click += (_, _) => { ClearProposal(); RefreshStatus(); };
        ReconcileButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            ReconcileAsync,
            "WebDavKeyPublisherView.Reconcile",
            _ => SetResult("只读核对失败，请稍后重试。"));
        DisableButton.Click += (_, _) =>
        {
            ClearProposal();
            CancelInFlight();
            try { port.Disable(); } catch (Exception) { }
            if (CanShow) { RefreshStatus(); SetResult("已停用发布授权。"); }
        };
        ClearProposal();
    }

    private bool CanShow => !closed && active && IsLoaded;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        active = hwnd != 0 && GetActiveWindow() == hwnd;
        RefreshStatus();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Suspend();
    private void OwnerClosed(object sender, WindowEventArgs e) => Dispose();

    private void Activated(object sender, WindowActivatedEventArgs e)
    {
        if (closed) return;
        if (e.WindowActivationState == WindowActivationState.Deactivated) { Suspend(); return; }
        active = true;
        RefreshStatus();
    }

    private void Suspend()
    {
        active = false;
        ++lifetime;
        ClearProposal();
        CancelInFlight();
    }

    private void CancelInFlight()
    {
        var old = inFlight;
        inFlight = null;
        if (old is null) return;
        try { old.Cancel(); } catch (Exception) { }
    }

    private void ClearProposal()
    {
        preparedTicketId = null;
        ProposalSummary.Text = "";
        ProposalPanel.Visibility = Visibility.Collapsed;
        ConfirmButton.IsEnabled = false;
    }

    private void SetResult(string text)
    {
        if (CanShow) ResultText.Text = text;
    }

    private void Invalidate()
    {
        if (closed) return;
        if (queue.HasThreadAccess) { OnInvalidated(); return; }
        if (Interlocked.Exchange(ref invalidationPending, 1) != 0) return;
        if (!queue.TryEnqueue(OnInvalidated))
            Interlocked.Exchange(ref invalidationPending, 0);
    }

    private void OnInvalidated()
    {
        Interlocked.Exchange(ref invalidationPending, 0);
        if (closed) return;
        ClearProposal();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (!CanShow)
        {
            Target.Text = StatusText.Text = "";
            ReconcileButton.Visibility = Visibility.Collapsed;
            return;
        }
        var displayName = port.LocalDisplayName;
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 128 || displayName.Any(char.IsControl) ||
            port.SelectedTemplateSlot is < 1 or > 1024)
        {
            ClearProposal();
            Target.Text = "";
            StatusText.Text = "固定空间标识无效，已停止发布操作。";
            PreparePanel.Visibility = Visibility.Collapsed;
            ReconcileButton.Visibility = Visibility.Collapsed;
            return;
        }

        Target.Text = $"固定空间：{displayName} · 模板槽位 {port.SelectedTemplateSlot}";
        var status = port.InspectStatus();
        StatusText.Text = status switch
        {
            PublisherUiStatus.None => "状态：尚未发布",
            PublisherUiStatus.AwaitingConfirmation => "状态：已生成预览，等待明确确认",
            PublisherUiStatus.MayHaveBeenSent => "状态：上次发布结果未确认，请勿重发，先只读核对",
            PublisherUiStatus.ReceiptVerified => "状态：最近一次发布回执已核对（历史仍未经第三方验证）",
            _ => "状态：发布授权不可用"
        };
        var uncertain = status == PublisherUiStatus.MayHaveBeenSent;
        var available = status != PublisherUiStatus.Unavailable;
        PreparePanel.Visibility = available && !uncertain && !busy ? Visibility.Visible : Visibility.Collapsed;
        ReconcileButton.Visibility = uncertain && !busy ? Visibility.Visible : Visibility.Collapsed;
        DisableButton.IsEnabled = !busy;
    }

    private async Task PrepareAsync(bool revokeRecipient)
    {
        if (!CanShow || busy) return;
        ClearProposal();
        var order = (int)Math.Round(OrderBox.Value);
        if (!revokeRecipient && (!double.IsFinite(OrderBox.Value) || order is < 0 or > 65535))
        {
            SetResult("排序序号必须在 0 到 65535 之间。");
            return;
        }

        using var run = new CancellationTokenSource();
        var version = lifetime;
        inFlight = run;
        busy = true;
        RefreshStatus();
        try
        {
            var (result, proposal) = revokeRecipient
                ? await port.PrepareRevokeRecipientAsync(run.Token)
                : await port.PrepareAsync(order, run.Token);
            if (!CanShow || lifetime != version || inFlight != run) return;
            if (result != PublisherUiResult.Prepared || proposal is null ||
                proposal.ApprovalTicketId == Guid.Empty || proposal.SlotNumber is < 1 or > 1024)
            {
                SetResult("未能生成发布预览。若存在未确认回执或远端冲突，请先只读核对。");
                return;
            }
            preparedTicketId = proposal.ApprovalTicketId;
            var mode = proposal.IsRevocation ? "撤销接收端授权（墓碑）" : proposal.IsCreate ? "首次创建（If-None-Match: *）" : $"条件更新（If-Match: {proposal.BaseTag}）";
            var change = proposal.IsRevocation ? "清空建议并吊销接收端" : $"槽位 {proposal.SlotNumber} → 建议序号 {proposal.SuggestedOrder}";
            ProposalSummary.Text = $"{mode}{Environment.NewLine}基线：{proposal.BaseDigestPrefix}{Environment.NewLine}载荷摘要：{proposal.PayloadDigestPrefix}{Environment.NewLine}{change}";
            ProposalPanel.Visibility = Visibility.Visible;
            ConfirmButton.IsEnabled = true;
            SetResult("");
        }
        finally
        {
            if (inFlight == run) inFlight = null;
            busy = false;
            RefreshStatus();
        }
    }

    private async Task ConfirmAsync()
    {
        if (!CanShow || busy || preparedTicketId is not { } ticketId) return;
        ClearProposal();
        using var run = new CancellationTokenSource();
        var version = lifetime;
        inFlight = run;
        busy = true;
        RefreshStatus();
        try
        {
            var result = await port.ConfirmAsync(ticketId, run.Token);
            if (!CanShow || lifetime != version || inFlight != run) return;
            SetResult(result switch
            {
                PublisherUiResult.Confirmed => "已发布并完成只读回执核对。",
                PublisherUiResult.Conflict => "远端已变更（412 冲突），未覆盖。请先只读核对。",
                PublisherUiResult.UnknownReceipt => "发布结果未确认。为防止重复覆盖，不会自动重发，请执行只读核对。",
                _ => "发布未完成，请核对授权与连接。"
            });
        }
        finally
        {
            if (inFlight == run) inFlight = null;
            busy = false;
            RefreshStatus();
        }
    }

    private async Task ReconcileAsync()
    {
        if (!CanShow || busy) return;
        using var run = new CancellationTokenSource();
        var version = lifetime;
        inFlight = run;
        busy = true;
        RefreshStatus();
        try
        {
            var result = await port.ReconcileAsync(run.Token);
            if (!CanShow || lifetime != version || inFlight != run) return;
            SetResult(result switch
            {
                PublisherUiResult.Confirmed => "只读核对完成：远端已匹配本次发布回执。",
                PublisherUiResult.UnknownReceipt => "远端尚未匹配本次发布回执，仍保持未确认状态；不会自动重发。",
                _ => "只读核对未能完成，请稍后重试。"
            });
        }
        finally
        {
            if (inFlight == run) inFlight = null;
            busy = false;
            RefreshStatus();
        }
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
