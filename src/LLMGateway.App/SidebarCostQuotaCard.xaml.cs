using LLMGateway.Core;
using LLMGateway.Server.OAuth;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class SidebarCostQuotaCard : UserControl
{
    private SidebarQuotaSnapshot? _snapshot;
    private OAuthQuotaReferencePresentation? _presentation;
    private SidebarQuotaProvider? _provider;
    private SidebarCodexConnectionQuickState _connectionState = new(false, false, false);
    private bool _quotaProtectionEnabled = true;
    private bool _quotaProtectionSmartEnabled = true;
    private DateTimeOffset _lastNow = DateTimeOffset.UtcNow;
    private bool _updatingCodexConnection;
    private bool _updatingQuotaProtection;
    private bool _codexConnectionBusy;
    private bool _quotaProtectionBusy;
    private string? _actionStatusMessage;

    internal bool HasSnapshot => _snapshot is not null;

    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        QuotaReference.ApplyAppearanceState(state);
        MaterialSurface.Apply(CodexConnectionCard, state, floating: false);
        MaterialSurface.Apply(CodexQuotaProtectionCard, state, floating: false);
    }

    internal event Func<bool, Task<CodexConnectionOperationResult>>? CodexConnectionRequested;
    internal event Func<bool, Task<CodexQuotaProtectionOperationResult>>? QuotaProtectionRequested;

    public SidebarCostQuotaCard()
    {
        InitializeComponent();
        QuotaReference.ShowGroupDescription = false;
    }

    internal void SetProvider(SidebarQuotaProvider provider)
    {
        if (_provider?.Key != provider.Key)
        {
            _snapshot = null;
            _presentation = null;
            _actionStatusMessage = null;
            QuotaReference.ResetTracking();
        }

        _provider = provider;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            this,
            "额度卡片 " + provider.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
            this,
            "SidebarQuotaCard-" + provider.Kind);
        CodexQuickControlsPanel.Visibility = SidebarCodexQuickControlRules.IsVisible(provider.Kind)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyQuickControlState();

        if (_presentation is null)
            QuotaReference.Apply(OAuthQuotaReferencePresentation.Empty(provider.Name, "尚未获取额度"), DateTimeOffset.UtcNow, showGroupDescription: false);
    }

    internal void SetCodexQuickControlState(
        SidebarCodexConnectionQuickState connectionState,
        bool quotaProtectionEnabled,
        bool quotaProtectionSmartEnabled)
    {
        var switchedToSmart = !_quotaProtectionSmartEnabled && quotaProtectionSmartEnabled;
        _connectionState = connectionState;
        _quotaProtectionEnabled = quotaProtectionEnabled;
        _quotaProtectionSmartEnabled = quotaProtectionSmartEnabled;
        if (switchedToSmart) _actionStatusMessage = null;
        ApplyQuickControlState();
        SetInlineStatus(ResolveInlineStatusMessage());
    }

    internal void SetCodexConnectionQuickState(SidebarCodexConnectionQuickState connectionState)
    {
        _connectionState = connectionState;
        ApplyQuickControlState();
        SetInlineStatus(ResolveInlineStatusMessage());
    }

    internal void SetCodexQuotaProtectionState(bool enabled, bool smartEnabled, bool busy)
    {
        var switchedToSmart = !_quotaProtectionSmartEnabled && smartEnabled;
        _quotaProtectionEnabled = enabled;
        _quotaProtectionSmartEnabled = smartEnabled;
        _quotaProtectionBusy = busy;
        if (switchedToSmart) _actionStatusMessage = null;
        ApplyQuickControlState();
        SetInlineStatus(ResolveInlineStatusMessage());
    }

    internal void ApplySnapshot(SidebarQuotaSnapshot snapshot, DateTimeOffset now, bool isCached = false)
    {
        if (_snapshot?.FetchedAtUtc >= snapshot.FetchedAtUtc) return;
        _snapshot = snapshot;
        _lastNow = now;
        _presentation = snapshot switch
        {
            { Codex: { } codex } => OAuthQuotaReferencePresentation.FromCodex(_provider?.Name ?? "OpenAI", codex),
            { Antigravity: { } antigravity } => OAuthQuotaReferencePresentation.FromAntigravity(_provider?.Name ?? "Google OAuth", antigravity),
            _ => OAuthQuotaReferencePresentation.Empty(_provider?.Name ?? "额度", "尚未获取额度")
        };
        QuotaReference.Apply(_presentation, now, showGroupDescription: false, isCached: isCached);
        if (_quotaProtectionSmartEnabled && !_quotaProtectionBusy && SidebarCodexQuickControlRules.IsVisible(_provider?.Kind))
        {
            ApplyQuickControlState();
            SetInlineStatus(ResolveInlineStatusMessage());
        }
    }

    internal void UpdateCountdowns(DateTimeOffset now)
    {
        _lastNow = now;
        QuotaReference.UpdateCountdowns(now);
        if (_quotaProtectionSmartEnabled && !_quotaProtectionBusy && SidebarCodexQuickControlRules.IsVisible(_provider?.Kind))
        {
            ApplyQuickControlState();
            SetInlineStatus(ResolveInlineStatusMessage());
        }
    }

    internal void NotifyPageEntered(DateTimeOffset now)
        => QuotaReference.NotifyPageEntered(now);

    internal void NotifyPageLeft(DateTimeOffset now)
        => QuotaReference.NotifyPageLeft(now);

    internal void ShowRefreshFailure(DateTimeOffset attemptedAt)
    {
        var title = _provider?.Name ?? "OpenAI";
        var status = "刷新失败（" + attemptedAt.ToLocalTime().ToString("HH:mm:ss") + "）";
        if (_presentation is { } presentation)
        {
            _presentation = presentation with { Status = status };
            QuotaReference.UpdateStatusOnly(status);
        }
        else
        {
            _presentation = OAuthQuotaReferencePresentation.Empty(title, status);
            QuotaReference.Apply(_presentation, attemptedAt, showGroupDescription: false, isCached: true);
        }
        QuotaReference.ShowRefreshWarning(attemptedAt);
    }

    private void CodexConnectionSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingCodexConnection || sender is not ToggleSwitch toggle ||
            !SidebarCodexQuickControlRules.IsVisible(_provider?.Kind))
            return;

        var requested = toggle.IsOn;
        var previous = !requested;
        _actionStatusMessage = null;
        SetInlineStatus(null);
        _codexConnectionBusy = true;
        ApplyQuickControlState();
        try
        {
            var result = CodexConnectionRequested is { } requestedHandler
                ? await requestedHandler(requested)
                : new CodexConnectionOperationResult(false, previous, "主窗口尚未就绪，请稍后重试。");
            var value = SidebarCodexQuickControlRules.ResolveToggleValue(
                result.Succeeded,
                previous,
                result.IsConnected);
            _connectionState = _connectionState with { IsConnected = value };
            SetConnectionSwitch(value);
            _actionStatusMessage = SidebarCodexQuickControlRules.ResolveActionStatus(
                result.Succeeded,
                result.StatusMessage);
            SetInlineStatus(FormatStatusMessage(_actionStatusMessage));
        }
        catch
        {
            _connectionState = _connectionState with { IsConnected = previous };
            SetConnectionSwitch(previous);
            _actionStatusMessage = SidebarCodexQuickControlRules.ResolveActionStatus(
                succeeded: false,
                "连接 Codex 失败，请检查主窗口状态后重试。");
            SetInlineStatus(FormatStatusMessage(_actionStatusMessage));
        }
        finally
        {
            _codexConnectionBusy = false;
            ApplyQuickControlState();
        }
    }, nameof(CodexConnectionSwitch_Toggled), _ => SetInlineStatus("连接 Codex 操作未能完成，请重试。"));

    private void CodexQuotaProtectionSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingQuotaProtection || sender is not ToggleSwitch toggle ||
            !SidebarCodexQuickControlRules.IsVisible(_provider?.Kind))
            return;

        var requested = toggle.IsOn;
        var previousManual = _quotaProtectionEnabled;
        var previousSmart = _quotaProtectionSmartEnabled;
        var previousDisplayed = !requested;
        _actionStatusMessage = null;
        SetInlineStatus(null);
        _quotaProtectionBusy = true;
        ApplyQuickControlState();
        try
        {
            var result = QuotaProtectionRequested is { } requestedHandler
                ? await requestedHandler(requested)
                : new CodexQuotaProtectionOperationResult(false, previousDisplayed, "无法保存额度保护设置，请重试。", previousSmart);
            _quotaProtectionEnabled = result.Enabled;
            _quotaProtectionSmartEnabled = result.SmartEnabled;
            SetQuotaProtectionSwitch(ResolveDisplayedQuotaProtectionValue());
            _actionStatusMessage = SidebarCodexQuickControlRules.ResolveActionStatus(
                result.Succeeded,
                result.StatusMessage);
            SetInlineStatus(ResolveInlineStatusMessage());
        }
        catch
        {
            _quotaProtectionEnabled = previousManual;
            _quotaProtectionSmartEnabled = previousSmart;
            SetQuotaProtectionSwitch(ResolveDisplayedQuotaProtectionValue());
            _actionStatusMessage = SidebarCodexQuickControlRules.ResolveActionStatus(
                succeeded: false,
                "保存额度保护设置失败，请重试。");
            SetInlineStatus(ResolveInlineStatusMessage());
        }
        finally
        {
            _quotaProtectionBusy = false;
            ApplyQuickControlState();
        }
    }, nameof(CodexQuotaProtectionSwitch_Toggled), _ => SetInlineStatus("额度保护设置未能保存，请重试。"));

    private void ApplyQuickControlState()
    {
        if (CodexConnectionSwitch is null || CodexQuotaProtectionSwitch is null) return;
        if (!_codexConnectionBusy) SetConnectionSwitch(_connectionState.IsConnected);
        if (!_quotaProtectionBusy) SetQuotaProtectionSwitch(ResolveDisplayedQuotaProtectionValue());
        CodexConnectionSwitch.IsEnabled = SidebarCodexQuickControlRules.CanToggleConnection(_connectionState) && !_codexConnectionBusy;
        CodexQuotaProtectionSwitch.IsEnabled = SidebarCodexQuickControlRules.CanToggleQuotaProtection(
            SidebarCodexQuickControlRules.IsVisible(_provider?.Kind),
            _quotaProtectionBusy);
    }

    private bool IsSmartResetBypassed()
        => _quotaProtectionEnabled &&
           _quotaProtectionSmartEnabled &&
           CodexQuotaProtectionRules.IsSmartResetBypassActive(_snapshot?.Codex, _lastNow);

    private bool ResolveDisplayedQuotaProtectionValue()
        => _quotaProtectionEnabled;

    private string? ResolveInlineStatusMessage()
        => FormatStatusMessage(
            _connectionState.StatusMessage ??
            _actionStatusMessage ??
            (SidebarCodexQuickControlRules.IsVisible(_provider?.Kind)
                ? SidebarCodexQuickControlRules.ResolveSmartQuotaHint(
                    _quotaProtectionEnabled && _quotaProtectionSmartEnabled,
                    IsSmartResetBypassed())
                : null));

    private void SetConnectionSwitch(bool value)
    {
        _updatingCodexConnection = true;
        try { CodexConnectionSwitch.IsOn = value; }
        finally { _updatingCodexConnection = false; }
    }

    private void SetQuotaProtectionSwitch(bool value)
    {
        _updatingQuotaProtection = true;
        try { CodexQuotaProtectionSwitch.IsOn = value; }
        finally { _updatingQuotaProtection = false; }
    }

    private void SetInlineStatus(string? message)
    {
        CodexQuickControlsStatusText.Text = string.IsNullOrWhiteSpace(message) ? string.Empty : message.Trim();
        CodexQuickControlsStatusText.Visibility = string.IsNullOrWhiteSpace(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private static string? FormatStatusMessage(string? message) => message switch
    {
        "config_conflict" => "config.toml 存在冲突，请在主窗口检查后再连接或恢复。",
        "main_not_ready" => "主窗口尚未就绪，请稍后重试。",
        "main_unavailable" => "主窗口暂时不可用，请稍后重试。",
        "operation_failed" => "操作失败，请重试。",
        _ => message
    };
}
