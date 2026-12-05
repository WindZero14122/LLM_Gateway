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
    private bool _updatingCodexPortableContext;
    private bool _savingCodexPortableContext;
    private bool _updatingCodexQuotaProtection;
    private bool _savingCodexQuotaProtection;
    private bool _codexQuotaProtectionSavePending;
    private readonly DispatcherTimer _codexQuotaProtectionSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _updatingCodexModelOrder;
    private bool _savingCodexModelOrder;
    private string? _savedCodexModelOrder;

    private async Task LoadCodexPortableContextSettingAsync()
    {
        _updatingCodexPortableContext = true;
        try
        {
            var value = await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey).ConfigureAwait(true);
            CodexPortableContextSwitch.IsOn = string.Equals(value, "true", StringComparison.Ordinal);
            await LoadCodexUnifiedContextSettingAsync().ConfigureAwait(true);
            await LoadCodexModelOrderAsync().ConfigureAwait(true);
        }
        finally
        {
            _updatingCodexPortableContext = false;
        }
    }

    private void CodexPortableContextSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingCodexPortableContext || _savingCodexPortableContext || sender is not ToggleSwitch toggle)
        {
            return;
        }

        var requested = toggle.IsOn;
        var previous = !requested;
        _savingCodexPortableContext = true;
        toggle.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, requested ? "true" : "false")
                .ConfigureAwait(true);
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            _updatingCodexPortableContext = true;
            try
            {
                toggle.IsOn = previous;
            }
            finally
            {
                _updatingCodexPortableContext = false;
            }

            await ShowMessageAsync("未能保存设置", "无法保存跨模型上下文兼容设置，请重试。", exception);
        }
        finally
        {
            _savingCodexPortableContext = false;
            toggle.IsEnabled = true;
        }
    }, nameof(CodexPortableContextSwitch_Toggled), ShowAsyncEventFailure);


    private async Task LoadCodexQuotaProtectionSettingAsync()
    {
        if (_savingCodexQuotaProtection || _codexQuotaProtectionSavePending)
        {
            return;
        }

        _updatingCodexQuotaProtection = true;
        try
        {
            CodexQuotaProtectionSwitch.IsOn = await ((App)Application.Current)
                .LoadCodexQuotaProtectionAsync().ConfigureAwait(true);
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

    private void CodexQuotaProtectionSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingCodexQuotaProtection || sender is not ToggleSwitch toggle)
        {
            return;
        }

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
            CodexUserConfigStatus.Invalid => "config.toml 被手动改过，与网关写入的内容冲突。请先手动检查该文件，再连接或恢复。",
            CodexUserConfigStatus.Applied when status.SupportFilesPresent => "模型设置保存后会自动同步。重启 Codex 后生效；更换 Local API Key 后请手动同步。",
            CodexUserConfigStatus.Applied => "config.toml 中仍有网关配置，但部分支持文件缺失或被修改。请检查或恢复原配置后再同步。",
            _ => "尚未连接 Codex。连接前会先备份原配置，再将网关设置写入 config.toml。"
        };
        ApplyApprovalDiagnostic(status.ApprovalConfiguration);
        SetCodexIntegrationBusy(_codexIntegrationBusy);
        ((App)Application.Current).PublishCodexConnectionState(this);
    }

    internal void ApplyCodexQuotaProtectionState(bool enabled)
    {
        if (CodexQuotaProtectionSwitch is null) return;
        _updatingCodexQuotaProtection = true;
        try { CodexQuotaProtectionSwitch.IsOn = enabled; }
        finally { _updatingCodexQuotaProtection = false; }
    }

    internal SidebarCodexConnectionQuickState GetCodexConnectionQuickState()
    {
        var status = _codexIntegrationManager.GetStatus();
        var isBusy = _codexIntegrationBusy || _savingCodexUnifiedContext || _savingCodexNativeContext;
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
        if (_codexIntegrationBusy || _savingCodexUnifiedContext || _savingCodexNativeContext)
            return new(false, _codexIntegrationManager.GetStatus().IsApplied, "Codex 配置正在保存或同步，请稍后重试。");

        if (connect)
        {
            var outcome = await SynchronizeCodexIntegrationAsync(
                applyConfiguration: true,
                useCurrentSubagentSelection: true,
                interactiveDialogs: interactiveDialogs);
            var connected = _codexIntegrationManager.GetStatus().IsApplied;
            return outcome == CodexCatalogSyncOutcome.SynchronizedAwaitingRestart && connected
                ? new(true, true, "已连接，重启 Codex 生效。")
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
                        Text = "将还原连接前的模型、上下文容量和子代理设置，并恢复 Codex 默认的自动压缩规则。网关中保存的子代理偏好和配置备份会保留。",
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
        var status = _codexIntegrationManager.GetStatus();
        await SynchronizeCodexIntegrationAsync(applyConfiguration: !status.IsApplied, useCurrentSubagentSelection: !status.IsApplied);
    }, nameof(CodexIntegrationApplyButton_Click), ShowAsyncEventFailure);

    private async Task<CodexCatalogSyncOutcome> RefreshCodexCatalogAfterModelSaveAsync()
    {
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
            CodexIntegrationStatusText.Text = "模型设置已保存。请先启动网关，再同步模型目录。";
            return CodexCatalogSyncOutcome.GatewayUnavailable;
        }

        if (!await WaitForGatewayReloadAsync(app))
        {
            CodexIntegrationStatusText.Text = "模型设置已保存，但网关尚未自动生效。请稍后手动同步模型目录。";
            return CodexCatalogSyncOutcome.ReloadPending;
        }

        if (_snapshot?.LocalApiKeys.Any(static key =>
                key.Enabled && WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey)) != true)
        {
            CodexIntegrationStatusText.Text = "模型设置已保存，但没有可用的 Local API Key。请先启用密钥，再同步模型目录。";
            return CodexCatalogSyncOutcome.CredentialsUnavailable;
        }

        return await SynchronizeCodexIntegrationAsync(applyConfiguration: false);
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
        bool interactiveDialogs = true)
    {
        if (_codexIntegrationBusy || _savingCodexUnifiedContext || _savingCodexNativeContext)
        {
            return CodexCatalogSyncOutcome.Busy;
        }

        var status = _codexIntegrationManager.GetStatus();
        if (status.ConfigStatus == CodexUserConfigStatus.Invalid)
        {
            RefreshCodexIntegrationStatus();
            return CodexCatalogSyncOutcome.ConfigurationInvalid;
        }

        if (!applyConfiguration && (!status.IsApplied || !status.SupportFilesPresent))
        {
            RefreshCodexIntegrationStatus();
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

        CodexSubagentOptions? requested = null;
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
            return CodexCatalogSyncOutcome.ConfigurationInvalid;
        }

        if (_codexIntegrationBusy || _savingCodexUnifiedContext || _savingCodexNativeContext)
            return CodexCatalogSyncOutcome.Busy;

        SetCodexIntegrationBusy(true);
        CodexIntegrationStatusText.Text = "正在同步 Codex 模型目录…";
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
                CodexIntegrationStatusText.Text = "网关尚未确认应用设置。请稍后重试同步模型目录。";
                return CodexCatalogSyncOutcome.ReloadPending;
            }

            var modelSelectorOrder = await _repository
                .GetAppSettingAsync(CodexModelSelectorOrder.SettingKey)
                .ConfigureAwait(true);
            var syncService = new CodexModelCatalogSyncService(_dataDirectories, SharedHttpClient);
            var result = await syncService.SynchronizeAsync(app.GatewayPort, localApiKey, modelSelectorOrder: modelSelectorOrder);
            var catalogJson = await File.ReadAllTextAsync(result.CatalogPath);

            await SubagentConfiguration.ApplyIntegrationAsync(
                protectedEnvelope, catalogJson, app.GatewayPort, applyConfiguration, requested);
            await LoadCodexNativeContextAsync();
            await RefreshCodexSubagentStatusAsync();
            await RefreshCodexModelOrderListAsync().ConfigureAwait(true);
            if (applyConfiguration)
            {
                CodexIntegrationStatusText.Text = $"已连接 Codex，并同步 {result.ModelCount} 个模型和子代理设置（Codex CLI {result.CliVersion}）。重启 Codex 后生效。";
            }
            else
            {
                CodexIntegrationStatusText.Text = $"已同步 {result.ModelCount} 个模型和子代理设置（Codex CLI {result.CliVersion}）。请重启 Codex 更新模型选择器；当前会话中切换模型不会改变供应商。";
            }

            return CodexCatalogSyncOutcome.SynchronizedAwaitingRestart;
        }
        catch (CodexSubagentPreferenceSaveException exception)
        {
            CodexIntegrationStatusText.Text = "已更新 Codex 和子代理配置，但网关偏好未能保存。请重试保存子代理设置。";
            await RefreshCodexSubagentStatusAsync();
            if (interactiveDialogs)
                await ShowMessageAsync("已更新配置，但偏好未保存", CodexIntegrationStatusText.Text, exception);
            return CodexCatalogSyncOutcome.Failed;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CodexIntegrationStatusText.Text = "同步未完成，原配置和备份未改动。请检查后重试。";
            if (interactiveDialogs)
                await ShowMessageAsync(
                    applyConfiguration ? "未能连接 Codex" : "未能刷新模型目录",
                    "无法更新 Codex 配置（原配置和备份未受影响）。请确认网关正在运行、Local API Key 有效，且未同时手动修改 config.toml。",
                    exception);
            return CodexCatalogSyncOutcome.Failed;
        }
        finally
        {
            SetCodexIntegrationBusy(false);
        }
    }


}
