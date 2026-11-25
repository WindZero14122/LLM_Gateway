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

    private async void CodexPortableContextSwitch_Toggled(object sender, RoutedEventArgs e)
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

            await ShowMessageAsync("未能保存设置", "跨模型上下文兼容设置未保存，请重试。", exception);
        }
        finally
        {
            _savingCodexPortableContext = false;
            toggle.IsEnabled = true;
        }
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
            var value = await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.QuotaProtectionSettingKey).ConfigureAwait(true);
            CodexQuotaProtectionSwitch.IsOn = !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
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

    private async void CodexQuotaProtectionSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingCodexQuotaProtection || sender is not ToggleSwitch)
        {
            return;
        }

        if (_savingCodexQuotaProtection)
        {
            _codexQuotaProtectionSavePending = true;
            return;
        }

        await SaveCodexQuotaProtectionAsync();
    }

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

    private async void CodexQuotaProtectionSaveTimer_Tick(object? sender, object e)
    {
        _codexQuotaProtectionSaveTimer.Stop();
        await SaveCodexQuotaProtectionAsync();
    }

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
                await _repository.SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [GatewayRuntimeConfiguration.QuotaProtectionSettingKey] = CodexQuotaProtectionSwitch.IsOn ? "true" : "false",
                    [GatewayRuntimeConfiguration.QuotaProtectionFiveHourThresholdSettingKey] = CodexQuotaProtectionSettings.FormatThreshold(fiveHourThreshold),
                    [GatewayRuntimeConfiguration.QuotaProtectionWeeklyThresholdSettingKey] = CodexQuotaProtectionSettings.FormatThreshold(weeklyThreshold)
                }).ConfigureAwait(true);
                await AfterSaveAsync();
            }
            while (_codexQuotaProtectionSavePending);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存设置", "OpenAI 额度保护设置未保存，请重试。", exception);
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

    private void RefreshCodexIntegrationStatus()
    {
        var status = _codexIntegrationManager.GetStatus();
        RefreshCodexConnectionBadge();

        CodexIntegrationStatusText.Text = status.ConfigStatus switch
        {
            CodexUserConfigStatus.Invalid => "检测到网关管理区外的配置修改或冲突。为保护现有内容，连接/恢复操作已禁用；请先人工校准 config.toml。",
            CodexUserConfigStatus.Applied when status.SupportFilesPresent => "模型声明保存后会自动同步。重启 Codex 读取新目录；更换 Local API Key 后请手动同步。",
            CodexUserConfigStatus.Applied => "config.toml 中仍存在网关集成，但目录、脚本或加密密钥文件缺失/已改变。为避免覆盖人工修改，当前不会刷新配置。",
            _ => "尚未连接 Codex。连接会在 Codex 配置中新增受校验的管理区，并先备份原配置。"
        };
        ApplyApprovalDiagnostic(status.ApprovalConfiguration);
        SetCodexIntegrationBusy(_codexIntegrationBusy);
    }

    private void ApplyApprovalDiagnostic(CodexApprovalConfigurationDiagnostic diagnostic)
    {
        if (!diagnostic.InspectionSucceeded)
        {
            CodexApprovalDiagnosticBar.Severity = InfoBarSeverity.Error;
            CodexApprovalDiagnosticBar.Message = "无法解析当前本机 config.toml，不能据此判断审批设置。";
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
            values.Add("Guardian 已显式禁用");
        if (diagnostic.HasProfileOverrides)
            values.Add("存在 profile 覆盖，本检查不解析项目最终生效值");

        CodexApprovalDiagnosticBar.Severity = InfoBarSeverity.Informational;
        CodexApprovalDiagnosticBar.Message = values.Count == 0
            ? "本机根配置未声明审批相关项；不推断 Codex 运行时或账户 rollout。"
            : string.Join("；", values) + "。仅反映本机根配置，不证明运行时或账户 rollout。";
        CodexApprovalDiagnosticBar.IsOpen = true;
    }

    private async void CodexIntegrationApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var status = _codexIntegrationManager.GetStatus();
        await SynchronizeCodexIntegrationAsync(applyConfiguration: !status.IsApplied, useCurrentSubagentSelection: !status.IsApplied);
    }

    private async Task<CodexCatalogSyncOutcome> RefreshCodexCatalogAfterModelSaveAsync(string? gatewayReloadToken)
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
            CodexIntegrationStatusText.Text = "模型设置已保存；Gateway 当前未运行，启动后请刷新 Codex 模型目录。";
            return CodexCatalogSyncOutcome.GatewayUnavailable;
        }

        if (gatewayReloadToken is null || !await WaitForGatewayReloadAsync())
        {
            CodexIntegrationStatusText.Text = "模型设置已保存，但 Gateway 尚未完成热重载；请稍后手动刷新 Codex 模型目录。";
            return CodexCatalogSyncOutcome.ReloadPending;
        }

        if (_snapshot?.LocalApiKeys.Any(static key =>
                key.Enabled && WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey)) != true)
        {
            CodexIntegrationStatusText.Text = "模型设置已保存；没有可用于目录同步的已启用 Local API Key，请检查密钥后刷新 Codex 模型目录。";
            return CodexCatalogSyncOutcome.CredentialsUnavailable;
        }

        return await SynchronizeCodexIntegrationAsync(applyConfiguration: false);
    }

    private async Task<bool> WaitForGatewayReloadAsync()
    {
        var signalPath = _dataDirectories.GetFilePath("reload.requested");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!timeout.IsCancellationRequested)
        {
            if (!File.Exists(signalPath))
            {
                return true;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return !File.Exists(signalPath);
    }

    private async void CodexIntegrationRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_codexIntegrationBusy || _savingCodexUnifiedContext) return;
        SetCodexIntegrationBusy(true);
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "恢复 Codex 原配置？",
                Content = new TextBlock
                {
                    Text = "将还原接管前的提供方、模型目录、模型上下文容量及子代理模型和思考强度。自动压缩阈值继续由 Codex 按模型默认规则管理。网关中的子代理选择会保留，供下次连接使用。其他配置、辅助文件和备份会保留。",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "恢复配置",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            await SubagentConfiguration.RestoreAsync();
            RefreshCodexIntegrationStatus();
            await LoadCodexNativeContextAsync();
            await RefreshCodexSubagentStatusAsync();
            CodexIntegrationStatusText.Text = "Codex 原配置、模型上下文与子代理原配置已恢复。重启 Codex 生效。";
        }
        catch (CodexSubagentPreferenceSaveException exception)
        {
            RefreshCodexIntegrationStatus();
            await RefreshCodexSubagentStatusAsync();
            CodexIntegrationStatusText.Text = "Codex 原配置与子代理原配置已恢复；网关偏好状态未能保存。";
            await ShowMessageAsync("配置已恢复，偏好状态未保存", CodexIntegrationStatusText.Text, exception);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能恢复 Codex 配置", "为保护 config.toml，恢复已停止；请检查配置冲突后重试。", exception);
            RefreshCodexIntegrationStatus();
            await RefreshCodexSubagentStatusAsync();
        }
        finally { SetCodexIntegrationBusy(false); }
    }

    private async Task<CodexCatalogSyncOutcome> SynchronizeCodexIntegrationAsync(bool applyConfiguration, bool useCurrentSubagentSelection = false)
    {
        if (_codexIntegrationBusy)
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
            await ShowMessageAsync("Gateway 未运行", "请先启动网关，再同步 Codex 模型目录。", null);
            return CodexCatalogSyncOutcome.GatewayUnavailable;
        }

        var localKey = _snapshot?.LocalApiKeys.FirstOrDefault(static key =>
            key.Enabled && WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey));
        if (localKey?.ProtectedRawKey is not { } protectedEnvelope)
        {
            await ShowMessageAsync("没有可用的 Local API Key", "请先创建并启用一个可由当前 Windows 用户恢复的 Local API Key。", null);
            return CodexCatalogSyncOutcome.CredentialsUnavailable;
        }

        string localApiKey;
        try
        {
            localApiKey = _secretProtector.Unprotect(protectedEnvelope);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            await ShowMessageAsync("Local API Key 无法解密", "请在 API Key 页面重新生成并启用一个可恢复的密钥。", null);
            return CodexCatalogSyncOutcome.CredentialsUnavailable;
        }

        CodexSubagentOptions? requested = null;
        try
        {
            if (!SubagentConfiguration.IsLoaded)
                throw new InvalidOperationException("无法读取子代理偏好；请修复已保存的配置后重试。");
            if (useCurrentSubagentSelection) requested = ReadCodexSubagentSelection(forGatewayConnection: true);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("无法同步子代理配置", "请选择有效的子代理模型和思考强度。", exception);
            return CodexCatalogSyncOutcome.ConfigurationInvalid;
        }

        SetCodexIntegrationBusy(true);
        CodexIntegrationStatusText.Text = "正在读取本机 Codex 目录并向本地 Gateway 获取已启用模型……";
        try
        {
            // Codex keeps its own ChatGPT login and sends that token instead of
            // a Local API Key, so the gateway has to accept it before the new
            // configuration is written.
            await _repository
                .SetAppSettingAsync(CodexClientTokenSettingKey, "true")
                .ConfigureAwait(true);
            RequestGatewayReload();

            var syncService = new CodexModelCatalogSyncService(_dataDirectories, SharedHttpClient);
            var modelSelectorOrder = await _repository
                .GetAppSettingAsync(CodexModelSelectorOrder.SettingKey)
                .ConfigureAwait(true);
            var result = await syncService.SynchronizeAsync(app.GatewayPort, localApiKey, modelSelectorOrder: modelSelectorOrder);
            var catalogJson = await File.ReadAllTextAsync(result.CatalogPath);

            await SubagentConfiguration.ApplyIntegrationAsync(
                protectedEnvelope, catalogJson, app.GatewayPort, applyConfiguration, requested);
            await LoadCodexNativeContextAsync();
            await RefreshCodexSubagentStatusAsync();
            await RefreshCodexModelOrderListAsync().ConfigureAwait(true);
            if (applyConfiguration)
            {
                CodexIntegrationStatusText.Text = $"已连接、应用子代理配置并同步 {result.ModelCount} 个模型（Codex CLI {result.CliVersion}）。重启 Codex 后可在同一会话中切换 Gateway 上游模型。";
            }
            else
            {
                CodexIntegrationStatusText.Text = $"已同步子代理配置并刷新 {result.ModelCount} 个模型（Codex CLI {result.CliVersion}）。请重启 Codex 更新模型选择器；在进行中的会话中切换模型不会更改 provider。";
            }

            return CodexCatalogSyncOutcome.SynchronizedAwaitingRestart;
        }
        catch (CodexSubagentPreferenceSaveException exception)
        {
            CodexIntegrationStatusText.Text = "连接、模型目录和子代理配置已更新；网关偏好未保存，请点击保存子代理配置重试。";
            await RefreshCodexSubagentStatusAsync();
            await ShowMessageAsync("Codex 配置已更新，偏好未保存", CodexIntegrationStatusText.Text, exception);
            return CodexCatalogSyncOutcome.Failed;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CodexIntegrationStatusText.Text = "本次同步未完成。原配置和备份保持不变；修复网关或配置问题后可以重试。";
            await ShowMessageAsync(
                applyConfiguration ? "未能连接 Codex" : "未能刷新模型目录",
                "Codex 配置未能完成更新；原配置和备份不会因失败被清除。请确认 Gateway 正在运行、Local API Key 有效且没有并发手动编辑 config.toml。",
                exception);
            return CodexCatalogSyncOutcome.Failed;
        }
        finally
        {
            SetCodexIntegrationBusy(false);
        }
    }


}
