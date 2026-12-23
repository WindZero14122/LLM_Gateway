using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App.Controls;

public sealed partial class WebDavKeyEnrollmentView : UserControl, IDisposable
{
    private readonly IWebDavKeyEnrollmentPort port;
    private readonly Action? onStateChanged;
    private volatile bool closed;
    private bool busy;
    private CancellationTokenSource? inFlight;

    internal WebDavKeyEnrollmentView(IWebDavKeyEnrollmentPort port, Action? onStateChanged = null)
    {
        this.port = port ?? throw new ArgumentNullException(nameof(port));
        this.onStateChanged = onStateChanged;
        InitializeComponent();
        Loaded += (_, _) => { if (!closed) RefreshStatus(); };
        Unloaded += (_, _) => { CancelInFlight(); ClearSecrets(); };
        EnrollButton.Click += (_, _) => HandleEnroll();
        ExportSlotButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            () => RunPacketOpAsync(ct => port.ExportSlotPairingOfferAsync(ct), "已生成槽位配对包，请离线复制到另一台设备。"),
            "WebDavKeyEnrollmentView.ExportSlot",
            _ => SetResult("导出配对包失败。"));
        ImportSlotButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            () => RunPacketOpAsync(async ct => (await port.ImportSlotPairingOfferAsync(PacketBox.Text, ct), (string?)null), "已导入槽位配对包。"),
            "WebDavKeyEnrollmentView.ImportSlot",
            _ => SetResult("导入配对包失败。"));
        EnablePublisherButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            () => RunPacketOpAsync(ct => port.EnablePublisherOfferAsync(ct), "已生成发布方邀约，请离线交给接收端确认。"),
            "WebDavKeyEnrollmentView.EnablePublisher",
            _ => SetResult("生成发布方邀约失败。"));
        TrustPublisherButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            () => RunPacketOpAsync(ct => port.TrustPublisherOfferAsync(PacketBox.Text, ct), "已信任发布方并生成回执，请交回发布端确认。"),
            "WebDavKeyEnrollmentView.TrustPublisher",
            _ => SetResult("信任发布方失败。"));
        ConfirmAckButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
            () => RunPacketOpAsync(async ct => (await port.ConfirmAudienceAckAsync(PacketBox.Text, ct), (string?)null), "已完成发布方与接收端双向配对。"),
            "WebDavKeyEnrollmentView.ConfirmAck",
            _ => SetResult("确认接收端回执失败。"));
        RevokeAllButton.Click += (_, _) =>
        {
            CancelInFlight();
            try { port.RevokeAll(); } catch (Exception) { }
            ClearSecrets();
            PacketBox.Text = "";
            RefreshStatus();
            SetResult("已撤销全部独立授权。");
            onStateChanged?.Invoke();
        };
        RefreshStatus();
    }

    private void ClearSecrets()
    {
        PasswordInput.Password = "";
        PassphraseInput.Password = "";
    }

    private void CancelInFlight()
    {
        var old = inFlight;
        inFlight = null;
        if (old is null) return;
        try { old.Cancel(); } catch (Exception) { }
    }

    private void SetResult(string message)
    {
        if (!closed) ResultText.Text = message;
    }

    private void RefreshStatus()
    {
        if (closed) return;
        var s = port.InspectStatus();
        StatusText.Text = !s.Enrolled
            ? "状态：尚未独立登记"
            : $"状态：已登记 · 槽位配对 {(s.HasPairedSlots ? "完成" : "未完成")} · 自动收件 {(s.AutoReceiveEnabled ? "开启" : "关闭")} · 发布端 {(s.PublisherReady ? "就绪" : "未就绪")}";
        EnrollPanel.Visibility = s.Enrolled ? Visibility.Collapsed : Visibility.Visible;
        PairingPanel.Visibility = s.Enrolled ? Visibility.Visible : Visibility.Collapsed;
        ExportSlotButton.IsEnabled = ImportSlotButton.IsEnabled =
            EnablePublisherButton.IsEnabled = TrustPublisherButton.IsEnabled =
            ConfirmAckButton.IsEnabled = !busy;
        RevokeAllButton.IsEnabled = true;
    }

    private void HandleEnroll()
    {
        if (closed || busy) return;
        EnrollmentUiResult result;
        try
        {
            result = port.EnrollExplicitly(
                AddressBox.Text.Trim(),
                AccountBox.Text,
                PasswordInput.Password,
                SpaceBox.Text.Trim(),
                FingerprintBox.Text.Trim(),
                PassphraseInput.Password);
        }
        catch (Exception)
        {
            result = EnrollmentUiResult.Unavailable;
        }
        finally
        {
            ClearSecrets();
        }
        if (result == EnrollmentUiResult.Ok)
        {
            SetResult("已完成独立登记（未开启自动收件）。");
            onStateChanged?.Invoke();
        }
        else
        {
            SetResult(Explain(result));
        }
        RefreshStatus();
    }

    private async Task RunPacketOpAsync(Func<CancellationToken, Task<(EnrollmentUiResult Result, string? Packet)>> action, string okText)
    {
        if (closed || busy) return;
        using var run = new CancellationTokenSource();
        inFlight = run;
        busy = true;
        RefreshStatus();
        try
        {
            var (result, packet) = await action(run.Token);
            if (closed || inFlight != run) return;
            if (result == EnrollmentUiResult.Ok && packet is not null)
                PacketBox.Text = packet;
            SetResult(result == EnrollmentUiResult.Ok ? okText : Explain(result));
            if (result == EnrollmentUiResult.Ok) onStateChanged?.Invoke();
        }
        finally
        {
            if (inFlight == run) inFlight = null;
            busy = false;
            RefreshStatus();
        }
    }

    private static string Explain(EnrollmentUiResult r) => r switch
    {
        EnrollmentUiResult.InvalidInput => "输入不符合安全要求。生产环境必须使用合法 HTTPS 目录地址与 64 位小写指纹。",
        EnrollmentUiResult.NotEnrolled => "请先完成独立登记。",
        EnrollmentUiResult.NotPaired => "请先完成槽位配对并开启收件授权。",
        EnrollmentUiResult.Conflict => "配对包与当前空间不匹配或状态已变化。",
        _ => "未能完成操作，请核对网络与授权状态。"
    };

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        CancelInFlight();
        ClearSecrets();
        PacketBox.Text = "";
    }
}
