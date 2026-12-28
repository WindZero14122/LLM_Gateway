using LLMGateway.Infrastructure.Persistence;
using System.Security.Cryptography;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    /// <summary>
    /// Lets the local Codex client authenticate with the ChatGPT token it
    /// already holds, so its account menu and login stay intact.
    /// </summary>
    private const string CodexClientTokenSettingKey = "Codex.AcceptClientToken";

    private readonly CodexIntegrationManager _codexIntegrationManager = new();
    private bool _codexIntegrationBusy;
    private bool _codexConnectionModeInitialized;
    private CodexConnectionMode _savedCodexConnectionMode = CodexConnectionMode.External;
    private bool _savingCodexConnectionMode;
    private bool _updatingCodexQuotaProtection;
    private bool _savingCodexQuotaProtection;
    private bool _codexQuotaProtectionSavePending;
    private readonly DispatcherTimer _codexQuotaProtectionSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _updatingCodexModelOrder;
    private bool _savingCodexModelOrder;
    private string? _savedCodexModelOrder;

    private bool CanEditCodexConnectionMode => _codexConnectionModeInitialized && !CodexSyncState.IsBlocked();

    private async Task<IReadOnlyList<CodexSubagentModelCandidate>> GetStatisticsSubagentModelsAsync(
        StoredGatewaySnapshot snapshot)
    {
        var approved = await CodexStatisticsCatalog.GetUsableModelsAsync(snapshot, _oauthRepository);
        return CodexSubagentModelCatalog.FromStatistics(snapshot,
            approved.Select(entry => (entry.ProviderId, entry.ProviderModelId, entry.Slug, entry.DisplayName)));
    }

    private async Task LoadCodexConnectionModeSettingAsync()
    {
        if (!_savingCodexConnectionMode)
        {
            var value = await _repository.GetAppSettingAsync(CodexConnectionModeSettings.SettingKey).ConfigureAwait(true);
            if (!_savingCodexConnectionMode)
            {
                _savedCodexConnectionMode = CodexConnectionModeSettings.Parse(value);
                CodexConnectionView.SelectedMode = _savedCodexConnectionMode;
                _codexConnectionModeInitialized = true;
                CodexConnectionView.SetModeEnabled(CanEditCodexConnectionMode);
            }
        }

        await LoadCodexUnifiedContextSettingAsync().ConfigureAwait(true);
        await LoadCodexModelOrderAsync().ConfigureAwait(true);
    }

    private void CodexConnectionView_ModeChanged(object? sender, EventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var requested = CodexConnectionView.SelectedMode;
        if (!CanEditCodexConnectionMode)
        {
            CodexConnectionView.SelectedMode = _savedCodexConnectionMode;
            return;
        }

        var previous = _savedCodexConnectionMode;
        if (requested == previous) return;
        _savingCodexConnectionMode = true;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        try
        {
            var wasConnected = _codexIntegrationManager.GetStatus().IsApplied;
            CodexSubagentOptions? confirmedSubagentSelection = null;
            try
            {
                if (requested == CodexConnectionMode.Statistics &&
                    !await CodexStatisticsCatalog.HasUsableAccountAsync(_repository, _oauthRepository).ConfigureAwait(true))
                {
                    CodexConnectionView.SelectedMode = previous;
                    await ShowMessageAsync("暂无可用的 GPT OAuth 模型",
                        "请先启用 GPT OAuth 供应商并登录。统计模式会直接读取账号的模型列表。", null);
                    return;
                }

                if (requested == CodexConnectionMode.Statistics && wasConnected && !((App)Application.Current).GatewayRunning)
                {
                    CodexConnectionView.SelectedMode = previous;
                    await ShowMessageAsync("网关未启动", "先启动网关，再切换到统计模式并同步 Codex 的模型列表。", null);
                    return;
                }

                if (requested == CodexConnectionMode.Statistics && wasConnected)
                {
                    try
                    {
                        confirmedSubagentSelection = await SubagentConfiguration.PrepareStatisticsModeSwitchAsync();
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        CodexConnectionView.SelectedMode = previous;
                        await ShowMessageAsync("未能检查子代理设置", "切换前请先检查并保存子代理配置。当前模式和配置未更改。", exception);
                        return;
                    }

                    if (confirmedSubagentSelection is not null && !await ConfirmStatisticsFollowMainAsync())
                    {
                        CodexConnectionView.SelectedMode = previous;
                        return;
                    }
                }

                await _repository.SetAppSettingAsync(
                    CodexConnectionModeSettings.SettingKey,
                    CodexConnectionModeSettings.Serialize(requested)).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                CodexConnectionView.SelectedMode = previous;
                await ShowMessageAsync("未能保存 Codex 模式", "请重试。", exception);
                return;
            }

            _savedCodexConnectionMode = requested;
            try
            {
                await AfterSaveAsync();
                var sync = await RefreshCodexCatalogAfterModelSaveAsync(CodexCatalogSyncOrigin.ModeChange, confirmedSubagentSelection);
                if (requested != CodexConnectionMode.Statistics || !wasConnected ||
                    sync.WasCatalogApplied())
                    return;
            }
            catch (Exception exception)
            {
                if (requested != CodexConnectionMode.Statistics || !wasConnected)
                    throw;
                System.Diagnostics.Debug.WriteLine("Codex connection mode sync: " + exception.GetType().Name);
            }

            // Codex rejects an explicitly empty catalog. Don't leave an old
            // External selector in place while calling the switch successful.
            try
            {
                await _repository.SetAppSettingAsync(
                    CodexConnectionModeSettings.SettingKey,
                    CodexConnectionModeSettings.Serialize(previous)).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                await ShowMessageAsync("Codex 模型列表未更新",
                    "统计模式限制已保存，但目录尚未更新，也未能还原之前的模式。请先同步模型目录。", exception);
                return;
            }

            _savedCodexConnectionMode = previous;
            CodexConnectionView.SelectedMode = previous;
            await AfterSaveAsync();
            CodexIntegrationStatusText.Text = "模型列表未同步，已保留外接模式。请检查 GPT OAuth 连接后重试。";
            await ShowMessageAsync("未能切换到统计模式", CodexIntegrationStatusText.Text, null);
        }
        finally
        {
            _savingCodexConnectionMode = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }, nameof(CodexConnectionView_ModeChanged), ShowAsyncEventFailure);

    private async Task<bool> ConfirmStatisticsFollowMainAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "当前子代理模型无法用于统计模式",
            Content = new TextBlock
            {
                Text = "统计模式只能使用当前 GPT OAuth 账号可用的模型，不能沿用此子代理模型。继续会把子代理的模型和思考强度改为跟随主代理，切回外接模式后也会保留此设置。取消则不改配置。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "跟随主代理并切换",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await GatewayDialog.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task LoadCodexQuotaProtectionSettingAsync()
    {
        if (_savingCodexQuotaProtection || _codexQuotaProtectionSavePending)
        {
            return;
        }

        _updatingCodexQuotaProtection = true;
        try
        {
            var state = await ((App)Application.Current)
                .LoadCodexQuotaProtectionStateAsync().ConfigureAwait(true);
            CodexQuotaProtectionSwitch.IsOn = state.ManualEnabled;
            CodexQuotaProtectionSmartSwitch.IsOn = state.SmartEnabled;
            UpdateCodexQuotaProtectionModeUi(state.ManualEnabled, state.SmartEnabled);
            CodexQuotaProtectionFiveHourThresholdBox.Value = await LoadCodexQuotaProtectionThresholdAsync(
                GatewayRuntimeConfiguration.QuotaProtectionFiveHourThresholdSettingKey).ConfigureAwait(true);
            CodexQuotaProtectionWeeklyThresholdBox.Value = await LoadCodexQuotaProtectionThresholdAsync(
                GatewayRuntimeConfiguration.QuotaProtectionWeeklyThresholdSettingKey).ConfigureAwait(true);
        }
        finally
        {
            _updatingCodexQuotaProtection = false;
        }
    }

    private async Task<double> LoadCodexQuotaProtectionThresholdAsync(string key)
    {
        var value = await _repository.GetAppSettingAsync(key).ConfigureAwait(true);
        return CodexQuotaProtectionSettings.TryParseThreshold(value, out var threshold)
            ? (double)threshold
            : (double)CodexQuotaProtectionSettings.DefaultThresholdPercent;
    }

    private void CodexQuotaProtectionSmartSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingCodexQuotaProtection || sender is not ToggleSwitch toggle)
        {
            return;
        }

        UpdateCodexQuotaProtectionModeUi(CodexQuotaProtectionSwitch.IsOn, toggle.IsOn);
        ((App)Application.Current).SetCodexQuotaProtectionSmartIntent(toggle.IsOn);

        if (_savingCodexQuotaProtection)
        {
            _codexQuotaProtectionSavePending = true;
            return;
        }

        await SaveCodexQuotaProtectionAsync();
    }, nameof(CodexQuotaProtectionSmartSwitch_Toggled), ShowAsyncEventFailure);

    private void CodexQuotaProtectionSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingCodexQuotaProtection || sender is not ToggleSwitch toggle)
        {
            return;
        }

        UpdateCodexQuotaProtectionModeUi(toggle.IsOn, CodexQuotaProtectionSmartSwitch.IsOn);
        ((App)Application.Current).SetCodexQuotaProtectionIntent(toggle.IsOn);

        if (_savingCodexQuotaProtection)
        {
            _codexQuotaProtectionSavePending = true;
            return;
        }

        await SaveCodexQuotaProtectionAsync();
    }, nameof(CodexQuotaProtectionSwitch_Toggled), ShowAsyncEventFailure);

    private void CodexQuotaProtectionThreshold_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updatingCodexQuotaProtection)
        {
            return;
        }

        if (_savingCodexQuotaProtection)
        {
            _codexQuotaProtectionSavePending = true;
            return;
        }

        _codexQuotaProtectionSaveTimer.Stop();
        _codexQuotaProtectionSaveTimer.Start();
    }

    private void CodexQuotaProtectionSaveTimer_Tick(object? sender, object e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _codexQuotaProtectionSaveTimer.Stop();
        await SaveCodexQuotaProtectionAsync();
    }, nameof(CodexQuotaProtectionSaveTimer_Tick), ShowAsyncEventFailure);

    private async Task SaveCodexQuotaProtectionAsync()
    {
        if (_updatingCodexQuotaProtection)
        {
            return;
        }

        if (_savingCodexQuotaProtection)
        {
            _codexQuotaProtectionSavePending = true;
            return;
        }

        _savingCodexQuotaProtection = true;
        try
        {
            do
            {
                _codexQuotaProtectionSavePending = false;
                var fiveHourThreshold = ReadCodexQuotaProtectionThreshold(CodexQuotaProtectionFiveHourThresholdBox);
                var weeklyThreshold = ReadCodexQuotaProtectionThreshold(CodexQuotaProtectionWeeklyThresholdBox);
                await ((App)Application.Current).SaveAllCodexQuotaProtectionAsync(
                    fiveHourThreshold,
                    weeklyThreshold).ConfigureAwait(true);
                await ReloadAsync();
                await ((App)Application.Current).RefreshSidebarCodexQuickControlsAsync().ConfigureAwait(true);
            }
            while (_codexQuotaProtectionSavePending);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存设置", "无法保存 OpenAI 额度保护设置，请重试。", exception);
        }
        finally
        {
            _savingCodexQuotaProtection = false;
        }
    }

    private static decimal ReadCodexQuotaProtectionThreshold(NumberBox box)
    {
        if (box.Value is double.NaN)
        {
            return CodexQuotaProtectionSettings.DefaultThresholdPercent;
        }

        return decimal.Round((decimal)Math.Clamp(box.Value, 0, 100), 2, MidpointRounding.AwayFromZero);
    }

    internal void RefreshCodexIntegrationStatus()
    {
        var status = _codexIntegrationManager.GetStatus();
        RefreshCodexConnectionBadge();

        CodexIntegrationStatusText.Text = status.ConfigStatus switch
        {
            CodexUserConfigStatus.Invalid when status.CanRepairConfiguration => "缺少网关的恢复标记，可一键补回。修复前会备份当前配置。",
            CodexUserConfigStatus.Invalid => "config.toml 与网关写入的标记冲突，请先处理冲突后再连接或恢复。",
            CodexUserConfigStatus.Applied when status.SupportFilesPresent => "已连接：保存模型后自动同步目录，重启 Codex 生效；更换 Local API Key 后需手动同步。",
            CodexUserConfigStatus.Applied => "config.toml 仍保留网关配置，但部分支持文件缺失或被改动，请恢复原配置后重新连接。",
            _ => "未连接：连接时将备份原 config.toml，并写入网关供应商和模型目录配置。"
        };
        ApplyApprovalDiagnostic(status.ApprovalConfiguration);
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        ((App)Application.Current).PublishCodexConnectionState(this);
    }

    private void CodexRepairConfigurationButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (CodexSyncState.IsBlocked()) return;
        string result;
        SetCodexIntegrationBusy(true);
        try
        {
            await Task.Run(_codexIntegrationManager.RepairConfiguration);
            result = "已补回恢复标记并备份原文件。其他设置未更改。";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            result = "无法确认修复完成。请检查配置是否被其他程序修改，再刷新重试。";
        }
        finally
        {
            SetCodexIntegrationBusy(false);
            RefreshCodexIntegrationStatus();
        }

        CodexIntegrationStatusText.Text = result;
    }, nameof(CodexRepairConfigurationButton_Click), ShowAsyncEventFailure);

    internal void ApplyCodexQuotaProtectionState(bool enabled, bool smartEnabled)
    {
        // ConnectionsSection is lazy-loaded. The panel reads the saved value when opened.
        if (CodexConnectionView?.CodexQuotaProtectionSwitch is not { } toggle ||
            CodexConnectionView.CodexQuotaProtectionSmartSwitch is not { } smartToggle) return;
        _updatingCodexQuotaProtection = true;
        try
        {
            toggle.IsOn = enabled;
            smartToggle.IsOn = smartEnabled;
            UpdateCodexQuotaProtectionModeUi(enabled, smartEnabled);
        }
        finally { _updatingCodexQuotaProtection = false; }
    }

    private void UpdateCodexQuotaProtectionModeUi(bool manualEnabled, bool smartEnabled)
    {
        if (CodexConnectionView?.CodexQuotaProtectionSwitch is { } toggle)
            toggle.IsEnabled = true;
        if (CodexConnectionView?.CodexQuotaProtectionSmartSwitch is { } smartToggle)
            smartToggle.IsEnabled = manualEnabled;
        if (CodexConnectionView?.CodexQuotaProtectionModeText is { } text)
            text.Text = !manualEnabled
                ? "额度保护已关闭；开启「启用额度保护」后可启用智能模式。"
                : smartEnabled
                    ? "智能模式已开启：任一周期重置时间小于 10 分钟时自动关闭额度保护，其他时间自动开启。"
                    : "手动模式：额度保护始终按下方阈值拦截请求；开启「智能额度保护」可自动在重置前 10 分钟关闭。";
    }

    internal SidebarCodexConnectionQuickState GetCodexConnectionQuickState()
    {
        var status = _codexIntegrationManager.GetStatus();
        var isBusy = CodexSyncState.IsBlocked();
        var isReady = _isLoaded && _sectionsReady && _codexConnectionControlsInitialized && _codexSubagentSettingsInitialized;
        return SidebarCodexQuickControlRules.CreateConnectionState(status.ConfigStatus, isReady, isBusy);
    }

    internal async Task<SidebarCodexConnectionQuickState> RefreshCodexConnectionQuickStateAsync()
    {
        if (!_isLoaded || !_sectionsReady)
            return GetCodexConnectionQuickState();

        await EnsureCodexConnectionControlsInitializedAsync();
        RefreshCodexIntegrationStatus();
        return GetCodexConnectionQuickState();
    }

    internal async Task<CodexConnectionOperationResult> SetCodexConnectionAsync(bool connect, bool interactiveDialogs)
    {
        if (!_isLoaded || !_sectionsReady)
            return new(false, _codexIntegrationManager.GetStatus().IsApplied, "主窗口尚未就绪，请稍后重试。");

        await EnsureCodexConnectionControlsInitializedAsync();
        if (CodexSyncState.IsBlocked())
            return new(false, _codexIntegrationManager.GetStatus().IsApplied, "Codex 配置正在保存或同步，请稍后重试。");

        if (connect)
        {
            var outcome = await SynchronizeCodexIntegrationAsync(
                applyConfiguration: true,
                useCurrentSubagentSelection: true,
                interactiveDialogs: interactiveDialogs);
            var connected = _codexIntegrationManager.GetStatus().IsApplied;
            return outcome.WasCatalogApplied() && connected
                ? new(true, true, outcome == CodexCatalogSyncOutcome.AppliedWithWarning
                    ? CodexIntegrationStatusText.Text : "已连接，重启 Codex 生效。")
                : new(false, connected, CodexConnectionFailureMessage(outcome));
        }

        var status = _codexIntegrationManager.GetStatus();
        if (status.ConfigStatus == CodexUserConfigStatus.Invalid)
            return new(false, false, "config.toml 存在冲突，请在主窗口检查后再恢复。");
        if (status.ConfigStatus == CodexUserConfigStatus.NotApplied)
            return new(true, false, interactiveDialogs ? "Codex 已断开。" : "已断开，重启 Codex 生效。");

        SetCodexIntegrationBusy(true);
        try
        {
            if (interactiveDialogs)
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "恢复 Codex 原配置？",
                    Content = new TextBlock
                    {
                        Text = "将还原连接前的供应商、上下文容量和子代理设置，并恢复 Codex 默认的自动压缩规则；备份文件与网关内子代理偏好会保留。重启 Codex 后生效。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = "恢复配置",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await GatewayDialog.ShowAsync(confirm) != ContentDialogResult.Primary)
                    return new(false, true, "已取消断开 Codex。");
            }

            await SubagentConfiguration.RestoreAsync();
            RefreshCodexIntegrationStatus();
            await LoadCodexNativeContextAsync();
            await RefreshCodexSubagentStatusAsync();
            CodexIntegrationStatusText.Text = "已恢复 Codex 原配置和子代理设置，重启 Codex 后生效。";
            return new(true, false, "已断开，重启 Codex 生效。");
        }
        catch (CodexSubagentPreferenceSaveException exception)
        {
            RefreshCodexIntegrationStatus();
            await RefreshCodexSubagentStatusAsync();
            CodexIntegrationStatusText.Text = "已恢复 Codex 原配置，但网关中的偏好设置未能保存。";
            if (interactiveDialogs)
                await ShowMessageAsync("已恢复配置，但偏好未保存", CodexIntegrationStatusText.Text, exception);
            return new(false, _codexIntegrationManager.GetStatus().IsApplied, CodexIntegrationStatusText.Text);
        }
        catch (Exception exception)
        {
            if (interactiveDialogs)
                await ShowMessageAsync("未能恢复 Codex 配置", "无法恢复 Codex 配置。请检查 config.toml 是否存在冲突后重试。", exception);
            RefreshCodexIntegrationStatus();
            await RefreshCodexSubagentStatusAsync();
            return new(false, _codexIntegrationManager.GetStatus().IsApplied,
                "无法恢复 Codex 原配置，请检查 config.toml 是否存在冲突。");
        }
        finally
        {
            SetCodexIntegrationBusy(false);
        }
    }

    private static string CodexConnectionFailureMessage(CodexCatalogSyncOutcome outcome)
        => outcome switch
        {
            CodexCatalogSyncOutcome.Busy => "Codex 配置正在保存或同步，请稍后重试。",
            CodexCatalogSyncOutcome.ConfigurationInvalid => "config.toml 存在冲突或子代理设置无效，请在主窗口检查。",
            CodexCatalogSyncOutcome.GatewayUnavailable => "网关未运行，请先启动网关后再连接 Codex。",
            CodexCatalogSyncOutcome.CredentialsUnavailable => "没有有效的 Local API Key，请在主窗口创建并启用密钥。",
            _ => "连接或同步 Codex 模型目录失败，请检查配置后重试。"
        };

    private void ApplyApprovalDiagnostic(CodexApprovalConfigurationDiagnostic diagnostic)
    {
        if (!diagnostic.InspectionSucceeded)
        {
            CodexApprovalDiagnosticBar.Severity = InfoBarSeverity.Error;
            CodexApprovalDiagnosticBar.Message = "无法读取本机 config.toml，无法查看审批设置。请检查文件格式。";
            CodexApprovalDiagnosticBar.IsOpen = true;
            return;
        }

        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(diagnostic.ApprovalPolicy))
            values.Add("审批策略=" + diagnostic.ApprovalPolicy);
        if (!string.IsNullOrWhiteSpace(diagnostic.Reviewer))
            values.Add("审核方=" + diagnostic.Reviewer);
        if (!string.IsNullOrWhiteSpace(diagnostic.SandboxMode))
            values.Add("沙箱=" + diagnostic.SandboxMode);
        if (diagnostic.GuardianExplicitlyDisabled)
            values.Add("已关闭 Guardian");
        if (diagnostic.HasProfileOverrides)
            values.Add("存在 profile 覆盖，项目实际配置可能不同");

        CodexApprovalDiagnosticBar.Severity = InfoBarSeverity.Informational;
        CodexApprovalDiagnosticBar.Message = values.Count == 0
            ? "config.toml 未设置审批相关项。"
            : string.Join("；", values) + "（仅反映 config.toml 中的全局设置）。";
        CodexApprovalDiagnosticBar.IsOpen = true;
    }

    private void CodexIntegrationApplyButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (CodexSyncState.IsBlocked()) return;
        var connect = ReferenceEquals(sender, CodexIntegrationApplyButton);
        var status = _codexIntegrationManager.GetStatus();
        if (status.ConfigStatus == CodexUserConfigStatus.Invalid || status.IsApplied == connect)
        {
            RefreshCodexIntegrationStatus();
            return;
        }
        await SynchronizeCodexIntegrationAsync(applyConfiguration: connect, useCurrentSubagentSelection: connect);
    }, nameof(CodexIntegrationApplyButton_Click), ShowAsyncEventFailure);

    private async Task<CodexCatalogSyncOutcome> RefreshCodexCatalogAfterModelSaveAsync(
        CodexCatalogSyncOrigin origin = CodexCatalogSyncOrigin.Normal,
        CodexSubagentOptions? confirmedSubagentSelection = null)
    {
        if (CodexSyncState.IsBlocked(origin)) return CodexCatalogSyncOutcome.Busy;
        var status = _codexIntegrationManager.GetStatus();
        if (!status.IsApplied)
        {
            return CodexCatalogSyncOutcome.NotConnected;
        }
        if (!status.SupportFilesPresent)
        {
            return CodexCatalogSyncOutcome.ConfigurationInvalid;
        }

        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            SetCodexCatalogSyncStatus("模型设置已保存。请先启动网关，再同步模型目录。");
            return CodexCatalogSyncOutcome.GatewayUnavailable;
        }

        if (!await WaitForGatewayReloadAsync(app))
        {
            SetCodexCatalogSyncStatus("模型设置已保存，但网关尚未自动生效。请稍后手动同步模型目录。");
            return CodexCatalogSyncOutcome.ReloadPending;
        }

        if (_snapshot?.LocalApiKeys.Any(static key =>
                key.Enabled && WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey)) != true)
        {
            SetCodexCatalogSyncStatus("模型设置已保存，但没有可用的 Local API Key。请先启用密钥，再同步模型目录。");
            return CodexCatalogSyncOutcome.CredentialsUnavailable;
        }

        if (origin == CodexCatalogSyncOrigin.Normal && !SubagentConfiguration.IsLoaded)
        {
            await SubagentConfiguration.LoadAsync();
        }

        return await SynchronizeCodexIntegrationAsync(
            applyConfiguration: false,
            interactiveDialogs: origin != CodexCatalogSyncOrigin.Normal,
            origin: origin,
            confirmedSubagentSelection: confirmedSubagentSelection);
    }

    private void SetCodexCatalogSyncStatus(string message)
    {
        if (CodexConnectionView is { } view) view.CodexIntegrationStatusText.Text = message;
    }

    private async Task<bool> WaitForGatewayReloadAsync(App app, CancellationToken cancellationToken = default)
    {
        var watcher = app.GetRunningGatewayReloadWatcher();
        if (watcher is null)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var token = timeout.Token;
            var revisions = new GatewayConfigurationRevisionStore(_dataDirectories);
            // Microsoft.Data.Sqlite may perform I/O synchronously even through its async API.
            var target = await Task.Run(() => revisions.ReadSavedRevisionAsync(token), token).WaitAsync(token);
            while (!timeout.IsCancellationRequested && ReferenceEquals(watcher, app.GetRunningGatewayReloadWatcher()))
            {
                if (watcher.AppliedRevision >= target)
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            // A failed confirmation does not undo a successful save.
            System.Diagnostics.Debug.WriteLine("Gateway configuration revision confirmation failed: " + exception.GetType().Name);
        }

        return false;
    }

    private void CodexIntegrationRestoreButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await SetCodexConnectionAsync(connect: false, interactiveDialogs: true);
    }, nameof(CodexIntegrationRestoreButton_Click), ShowAsyncEventFailure);

    private async Task<CodexCatalogSyncOutcome> SynchronizeCodexIntegrationAsync(
        bool applyConfiguration,
        bool useCurrentSubagentSelection = false,
        bool interactiveDialogs = true,
        CodexCatalogSyncOrigin origin = CodexCatalogSyncOrigin.Normal,
        CodexSubagentOptions? confirmedSubagentSelection = null)
    {
        if (CodexSyncState.IsBlocked(origin))
        {
            return CodexCatalogSyncOutcome.Busy;
        }

        var status = _codexIntegrationManager.GetStatus();
        if (status.ConfigStatus == CodexUserConfigStatus.Invalid)
        {
            if (CodexConnectionView is not null) RefreshCodexIntegrationStatus();
            return CodexCatalogSyncOutcome.ConfigurationInvalid;
        }

        if (!applyConfiguration && (!status.IsApplied || !status.SupportFilesPresent))
        {
            if (CodexConnectionView is not null) RefreshCodexIntegrationStatus();
            return CodexCatalogSyncOutcome.ConfigurationInvalid;
        }

        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            if (interactiveDialogs)
                await ShowMessageAsync("网关未运行", "请先启动网关，再同步模型目录。", null);
            return CodexCatalogSyncOutcome.GatewayUnavailable;
        }

        var localKey = _snapshot?.LocalApiKeys.FirstOrDefault(static key =>
            key.Enabled && WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey));
        if (localKey?.ProtectedRawKey is not { } protectedEnvelope)
        {
            if (interactiveDialogs)
                await ShowMessageAsync("没有可用的 Local API Key", "请先创建并启用一个在本机保存的 Local API Key。", null);
            return CodexCatalogSyncOutcome.CredentialsUnavailable;
        }

        string localApiKey;
        try
        {
            localApiKey = _secretProtector.Unprotect(protectedEnvelope);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            if (interactiveDialogs)
                await ShowMessageAsync("无法读取 Local API Key", "请在 API Key 页面重新生成并启用密钥。", null);
            return CodexCatalogSyncOutcome.CredentialsUnavailable;
        }

        var requested = confirmedSubagentSelection;
        try
        {
            if (!SubagentConfiguration.IsLoaded)
                throw new InvalidOperationException("无法读取子代理设置，请检查已保存的配置后重试。");
            if (useCurrentSubagentSelection) requested = ReadCodexSubagentSelection(forGatewayConnection: true);
        }
        catch (Exception exception)
        {
            if (interactiveDialogs)
                await ShowMessageAsync("无法同步子代理配置", "请选择有效的子代理模型和思考强度。", exception);
            else
                SetCodexCatalogSyncStatus("模型设置已保存，但无法读取子代理设置，未同步模型目录。请在连接页检查后手动同步。");
            return CodexCatalogSyncOutcome.ConfigurationInvalid;
        }

        if (CodexSyncState.IsBlocked(origin))
            return CodexCatalogSyncOutcome.Busy;

        var catalogApplied = false;
        SetCodexIntegrationBusy(true);
        SetCodexCatalogSyncStatus("正在同步 Codex 模型目录…");
        try
        {
            // Codex keeps its own ChatGPT login and sends that token instead of
            // a Local API Key, so the gateway has to accept it before the new
            // configuration is written.
            var acceptsClientToken = await _repository
                .GetAppSettingAsync(CodexClientTokenSettingKey).ConfigureAwait(true);
            if (!bool.TryParse(acceptsClientToken, out var accepts) || !accepts)
            {
                await _repository.SetAppSettingAsync(CodexClientTokenSettingKey, "true").ConfigureAwait(true);
            }
            if (!await WaitForGatewayReloadAsync(app))
            {
                SetCodexCatalogSyncStatus("网关尚未确认应用设置。请稍后重试同步模型目录。");
                return CodexCatalogSyncOutcome.ReloadPending;
            }

            var modelSelectorOrder = await _repository
                .GetAppSettingAsync(CodexModelSelectorOrder.SettingKey)
                .ConfigureAwait(true);
            var syncService = new CodexModelCatalogSyncService(_dataDirectories, SharedHttpClient);
            var result = await syncService.SynchronizeAsync(app.GatewayPort, localApiKey, modelSelectorOrder: modelSelectorOrder);
            var catalogJson = await File.ReadAllTextAsync(result.CatalogPath);

            var sync = await SubagentConfiguration.ApplyIntegrationAndRefreshAsync(
                protectedEnvelope, catalogJson, app.GatewayPort, applyConfiguration, requested, async () =>
                {
                    if (!_codexConnectionControlsInitialized || CodexConnectionView is null)
                    {
                        return;
                    }

                    await LoadCodexNativeContextAsync();
                    await RefreshCodexSubagentStatusAsync();
                    await RefreshCodexModelOrderListAsync().ConfigureAwait(true);
                });
            catalogApplied = sync.Outcome.WasCatalogApplied();
            if (sync.Warning is { } warning)
            {
                var message = warning is CodexSubagentPreferenceSaveException
                    ? "模型目录已同步，重启 Codex 生效。请重试保存子代理偏好。"
                    : "模型目录已同步，重启 Codex 生效。请重新打开连接页刷新显示。";
                SetCodexCatalogSyncStatus(message);
                if (interactiveDialogs)
                    await ShowMessageAsync("模型目录已同步", message, warning);
                return sync.Outcome;
            }
            if (applyConfiguration)
            {
                SetCodexCatalogSyncStatus($"已连接 Codex 并同步 {result.ModelCount} 个模型（Codex CLI {result.CliVersion}），请重启 Codex 生效。");
            }
            else
            {
                SetCodexCatalogSyncStatus($"已同步 {result.ModelCount} 个模型与子代理配置（Codex CLI {result.CliVersion}），请重启 Codex 刷新选择器；切换模型不改变已打开会话的供应商。");
            }

            return sync.Outcome;
        }
        catch (Exception notificationError) when (catalogApplied)
        {
            System.Diagnostics.Debug.WriteLine("Codex sync warning: " + notificationError.GetType().Name);
            return CodexCatalogSyncOutcome.AppliedWithWarning;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetCodexCatalogSyncStatus("同步失败，未写入新配置。请检查网关状态、Local API Key 与 config.toml 后重试。");
            if (interactiveDialogs)
                await ShowMessageAsync(
                    applyConfiguration ? "未能连接 Codex" : "未能刷新模型目录",
                    "同步失败，请确认网关正在运行、Local API Key 有效，且 config.toml 未被外部修改或占用。",
                    exception);
            return CodexCatalogSyncOutcome.Failed;
        }
        finally
        {
            try { SetCodexIntegrationBusy(false); }
            catch (Exception refreshError) when (catalogApplied)
            {
                // Never report a committed sync as a failed write during UI teardown.
                System.Diagnostics.Debug.WriteLine("Codex controls refresh: " + refreshError.GetType().Name);
            }
        }
    }


}
