using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using LLMGateway.App;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App.Controls;

public sealed partial class DiagnosticsPanel : UserControl
{
    private IDiagnosticStore? _store;
    private Func<bool, Task>? _save;
    private bool _updating = true;
    private bool _savedEnabled;
    private int _queryVersion;
    private string? _activeQueryTrace;
    private string? _report;
    public event EventHandler? RecordsCleared;

    public DiagnosticsPanel()
    {
        InitializeComponent();
        // Subscribe only after every named element exists.
        EnabledSwitch.Toggled += Enabled_Toggled;
        RefreshButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await RefreshAsync();
        }, "DiagnosticsPanel.RefreshButton", _ => StorageStatus.Text = "操作未能完成，请重试。");
        ClearButton.Click += Clear_Click;
        LookupButton.Click += Lookup_Click;
        CopyButton.Click += Copy_Click;
        TraceInput.TextChanged += (_, _) =>
        {
            // WinUI can deliver TextChanged after a programmatic value change and a subsequent click.
            if (TraceInput.Text.Trim() != _activeQueryTrace) InvalidateReport();
        };
    }

    public async Task InitializeAsync(IDiagnosticStore store, bool showSettings, bool enabled, Func<bool, Task>? save = null)
    {
        _store = store;
        InvalidateReport();
        _save = save;
        _savedEnabled = enabled;
        SettingsArea.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        LookupArea.Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
        _updating = true;
        EnabledSwitch.IsOn = enabled;
        _updating = false;
        if (showSettings) await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_store is null) return;
        try
        {
            var status = await _store.GetStatusAsync();
            StorageStatus.Text = $"已占用 {status.Bytes / 1_000_000d:F2} MB / 1,000 MB · {status.Count} 条记录" +
                (status.LastError is null ? "" : $"\n读取存储异常：{status.LastError}，部分记录可能未保存。");
        }
        catch (Exception) { StorageStatus.Text = "无法读取诊断记录状态，请重试。"; }
    }

    private void Enabled_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updating || _save is null) return;
        var requested = EnabledSwitch.IsOn;
        EnabledSwitch.IsEnabled = false;
        try { await _save(requested); _savedEnabled = requested; await RefreshAsync(); }
        catch (Exception)
        {
            _updating = true;
            EnabledSwitch.IsOn = _savedEnabled;
            _updating = false;
            StorageStatus.Text = "无法保存诊断模式设置，请重试。";
        }
        finally { EnabledSwitch.IsEnabled = true; }
    }, nameof(Enabled_Toggled), _ => StorageStatus.Text = "操作未能完成，请重试。");

    private void Clear_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_store is null || XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "清空诊断记录？",
            Content = "清空后，已有的追溯码将无法再查询，不影响用量统计和网关配置。",
            PrimaryButtonText = "清空", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        try
        {
            if (await GatewayDialog.ShowAsync(dialog) != ContentDialogResult.Primary) return;
            ClearButton.IsEnabled = false;
            _queryVersion++;
            ClearReport();
            await _store.ClearAsync();
            if ((await _store.GetStatusAsync()).LastError is null) RecordsCleared?.Invoke(this, EventArgs.Empty);
            await RefreshAsync();
        }
        catch (Exception) { StorageStatus.Text = "无法清空诊断记录，请重试。"; }
        finally { ClearButton.IsEnabled = true; }
    }, nameof(Clear_Click), _ => StorageStatus.Text = "操作未能完成，请重试。");

    private void ClearReport()
    {
        _report = null;
        ReportText.Text = "";
        ReportText.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        LookupStatus.Text = "";
    }

    public void InvalidateReport()
    {
        _activeQueryTrace = null;
        _queryVersion++;
        ClearReport();
    }

    private void Lookup_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_store is null) return;
        ClearReport();
        var version = ++_queryVersion;
        var traceId = TraceInput.Text.Trim();
        _activeQueryTrace = traceId;
        if (!FileDiagnosticStore.IsValidTraceId(traceId))
        { LookupStatus.Text = "请输入完整追溯码：GW- 后接 32 位小写十六进制字符。"; return; }
        LookupButton.IsEnabled = false;
        try
        {
            var record = await _store.FindAsync(traceId);
            if (version != _queryVersion) return;
            if (record is null)
            {
                var status = await _store.GetStatusAsync();
                if (version != _queryVersion) return;
                LookupStatus.Text = status.LastError is null
                    ? "未找到该追溯码对应的记录（可能未开启诊断，或记录已过期被清理）。"
                    : $"无法读取诊断记录：{status.LastError}";
                return;
            }
            _report = FormatReport(record);
            LookupStatus.Text = $"{record.RecordedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · 状态 {record.StatusCode} · {record.FailureStage}" +
                (record.Truncated ? " · 部分过长内容已省略" : "");
            ReportText.Text = _report;
            ReportText.Visibility = Visibility.Visible;
            CopyButton.IsEnabled = true;
        }
        catch (Exception) { if (version == _queryVersion) LookupStatus.Text = "无法读取诊断记录，请重试。"; }
        finally { LookupButton.IsEnabled = true; }
    }, nameof(Lookup_Click), _ => StorageStatus.Text = "操作未能完成，请重试。");

    public static string FormatReport(DiagnosticRecord record)
    {
        var text = new StringBuilder();
        text.AppendLine($"网关追溯码：{record.TraceId}");
        text.AppendLine($"发生时间：{record.RecordedAtUtc:O}");
        text.AppendLine($"网关版本：{record.GatewayVersion}");
        text.AppendLine($"请求：{record.Method} {record.Path}");
        text.AppendLine($"状态：{record.StatusCode}；阶段：{record.FailureStage}；错误码：{record.ErrorCode ?? "未知"}");
        text.AppendLine("以下为故障当时采集的脱敏配置与执行记录。");
        text.AppendLine(JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return text.ToString();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_report is null) return;
        try { var package = new DataPackage(); package.SetText(_report); Clipboard.SetContent(package); LookupStatus.Text = "诊断报告已复制。"; }
        catch (Exception) { LookupStatus.Text = "无法复制诊断报告，请重试。"; }
    }
}
