using System.Text.Json;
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
    private bool _updatingCodexSessionTitlePrefix;
    private bool _savingCodexSessionTitlePrefix;
    private bool _updatingCodexQuotaProtection;
    private bool _savingCodexQuotaProtection;
    private bool _codexQuotaProtectionSavePending;
    private readonly DispatcherTimer _codexQuotaProtectionSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    private async Task LoadCodexPortableContextSettingAsync()
    {
        _updatingCodexPortableContext = true;
        try
        {
            var value = await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey).ConfigureAwait(true);
            CodexPortableContextSwitch.IsOn = string.Equals(value, "true", StringComparison.Ordinal);
            await LoadCodexSessionTitlePrefixSettingAsync().ConfigureAwait(true);
            await LoadCodexUnifiedContextSettingAsync().ConfigureAwait(true);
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
            RefreshCodexSessionTitlePrefixAvailability();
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
            RefreshCodexSessionTitlePrefixAvailability();
        }
    }

    private async Task LoadCodexSessionTitlePrefixSettingAsync()
    {
        _updatingCodexSessionTitlePrefix = true;
        try
        {
            var value = await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey).ConfigureAwait(true);
            CodexSessionTitlePrefixSwitch.IsOn = string.Equals(value, "true", StringComparison.Ordinal);
            RefreshCodexSessionTitlePrefixAvailability();
        }
        finally
        {
            _updatingCodexSessionTitlePrefix = false;
        }
    }

    private async void CodexSessionTitlePrefixSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingCodexSessionTitlePrefix || _savingCodexSessionTitlePrefix || sender is not ToggleSwitch toggle)
        {
            return;
        }

        var requested = toggle.IsOn;
        _savingCodexSessionTitlePrefix = true;
        toggle.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync(
                GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey,
                requested ? "true" : "false").ConfigureAwait(true);
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            _updatingCodexSessionTitlePrefix = true;
            try
            {
                toggle.IsOn = !requested;
            }
            finally
            {
                _updatingCodexSessionTitlePrefix = false;
            }

            await ShowMessageAsync("未能保存设置", "会话标题标记设置未保存，请重试。", exception);
        }
        finally
        {
            _savingCodexSessionTitlePrefix = false;
            RefreshCodexSessionTitlePrefixAvailability();
        }
    }

    private void RefreshCodexSessionTitlePrefixAvailability()
    {
        if (CodexSessionTitlePrefixSwitch is null || CodexSessionTitlePrefixDescriptionText is null)
        {
            return;
        }

        var integration = _codexIntegrationManager.GetStatus();
        var portableContextEnabled = CodexPortableContextSwitch.IsOn;
        var canConfigure = integration.IsApplied && integration.SupportFilesPresent &&
                           integration.ConfigStatus != CodexUserConfigStatus.Invalid &&
                           portableContextEnabled && !_savingCodexSessionTitlePrefix;
        CodexSessionTitlePrefixSwitch.IsEnabled = canConfigure;
        CodexSessionTitlePrefixDescriptionText.Text = integration.ConfigStatus == CodexUserConfigStatus.Invalid
            ? "Codex 配置存在冲突，修复配置后才能启用标题标记。"
            : !integration.IsApplied
                ? "连接 Codex 后可用；当前设置会保留。"
                : !integration.SupportFilesPresent
                    ? "Codex 集成文件不完整，重新同步模型目录后才能启用标题标记。"
                    : portableContextEnabled
                        ? "为之后自动生成的兼容会话标题添加 “G:” 前缀；手动重命名和已有会话不会追溯。"
                        : "开启“跨模型上下文兼容”后可用；当前设置会保留。";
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
        CodexIntegrationRestoreButton.IsEnabled = status.IsApplied && !_codexIntegrationBusy && !_savingCodexUnifiedContext;

        if (status.IsApplied)
        {
            CodexIntegrationApplyButton.Content = "同步模型目录";
            CodexIntegrationApplyButton.IsEnabled = status.SupportFilesPresent && !_codexIntegrationBusy && !_savingCodexUnifiedContext;
        }
        else
        {
            CodexIntegrationApplyButton.Content = "连接 Codex 并同步模型";
            CodexIntegrationApplyButton.IsEnabled = status.ConfigStatus != CodexUserConfigStatus.Invalid && !_codexIntegrationBusy && !_savingCodexUnifiedContext;
        }

        CodexIntegrationStatusText.Text = status.ConfigStatus switch
        {
            CodexUserConfigStatus.Invalid => "检测到网关管理区外的配置修改或冲突。为保护现有内容，连接/恢复操作已禁用；请先人工校准 config.toml。",
            CodexUserConfigStatus.Applied when status.SupportFilesPresent => "模型声明保存后会自动同步。重启 Codex 读取新目录；更换 Local API Key 后请手动同步。",
            CodexUserConfigStatus.Applied => "config.toml 中仍存在网关集成，但目录、脚本或加密密钥文件缺失/已改变。为避免覆盖人工修改，当前不会刷新配置。",
            _ => "尚未连接 Codex。连接会在 Codex 配置中新增受校验的管理区，并先备份原配置。"
        };
        RefreshCodexSessionTitlePrefixAvailability();
    }

    private async void CodexIntegrationApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var status = _codexIntegrationManager.GetStatus();
        await SynchronizeCodexIntegrationAsync(applyConfiguration: !status.IsApplied);
    }

    private async Task RefreshCodexCatalogAfterModelSaveAsync(string? gatewayReloadToken)
    {
        var status = _codexIntegrationManager.GetStatus();
        if (!status.IsApplied || !status.SupportFilesPresent)
        {
            return;
        }

        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            CodexIntegrationStatusText.Text = "模型设置已保存；Gateway 当前未运行，启动后请刷新 Codex 模型目录。";
            return;
        }

        if (gatewayReloadToken is null || !await WaitForGatewayReloadAsync())
        {
            CodexIntegrationStatusText.Text = "模型设置已保存，但 Gateway 尚未完成热重载；请稍后手动刷新 Codex 模型目录。";
            return;
        }

        if (_snapshot?.LocalApiKeys.Any(static key =>
                key.Enabled && WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey)) != true)
        {
            CodexIntegrationStatusText.Text = "模型设置已保存；没有可用于目录同步的已启用 Local API Key，请检查密钥后刷新 Codex 模型目录。";
            return;
        }

        await SynchronizeCodexIntegrationAsync(applyConfiguration: false);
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
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "恢复 Codex 原配置？",
            Content = new TextBlock
            {
                Text = "将移除 config.toml 中受管理的 Gateway 设置，并恢复此前的 model_provider / model_catalog_json。加密密钥、目录与脚本会保留在 Codex 集成目录，方便之后重新连接；其他配置和备份不会删除。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "恢复配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            _codexIntegrationManager.Restore();
            RefreshCodexIntegrationStatus();
            CodexIntegrationStatusText.Text += " 配置已恢复；Codex 重启后生效。";
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能恢复 Codex 配置", "为保护 config.toml，恢复已停止；没有尝试删除其他配置或备份。", exception);
            RefreshCodexIntegrationStatus();
        }
    }

    private async Task SynchronizeCodexIntegrationAsync(bool applyConfiguration)
    {
        if (_codexIntegrationBusy)
        {
            return;
        }

        var status = _codexIntegrationManager.GetStatus();
        if (status.ConfigStatus == CodexUserConfigStatus.Invalid)
        {
            RefreshCodexIntegrationStatus();
            return;
        }

        if (!applyConfiguration && (!status.IsApplied || !status.SupportFilesPresent))
        {
            RefreshCodexIntegrationStatus();
            return;
        }

        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            await ShowMessageAsync("Gateway 未运行", "请先启动网关，再同步 Codex 模型目录。", null);
            return;
        }

        var localKey = _snapshot?.LocalApiKeys.FirstOrDefault(static key =>
            key.Enabled && WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey));
        if (localKey?.ProtectedRawKey is not { } protectedEnvelope)
        {
            await ShowMessageAsync("没有可用的 Local API Key", "请先创建并启用一个可由当前 Windows 用户恢复的 Local API Key。", null);
            return;
        }

        string localApiKey;
        try
        {
            localApiKey = _secretProtector.Unprotect(protectedEnvelope);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            await ShowMessageAsync("Local API Key 无法解密", "请在 API Key 页面重新生成并启用一个可恢复的密钥。", null);
            return;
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
            var result = await syncService.SynchronizeAsync(app.GatewayPort, localApiKey);
            var catalogJson = await File.ReadAllTextAsync(result.CatalogPath);

            if (applyConfiguration)
            {
                _codexIntegrationManager.Apply(protectedEnvelope, catalogJson, app.GatewayPort);
                CodexIntegrationStatusText.Text = $"已连接并同步 {result.ModelCount} 个模型（Codex CLI {result.CliVersion}）。重启 Codex 后可在同一会话中切换 Gateway 上游模型。";
            }
            else
            {
                _codexIntegrationManager.Refresh(protectedEnvelope, catalogJson);
                CodexIntegrationStatusText.Text = $"已刷新 {result.ModelCount} 个模型（Codex CLI {result.CliVersion}）。请重启 Codex 更新模型选择器；在进行中的会话中切换模型不会更改 provider。";
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CodexIntegrationStatusText.Text = "本次同步未完成。原配置和备份保持不变；修复网关或配置问题后可以重试。";
            await ShowMessageAsync(
                applyConfiguration ? "未能连接 Codex" : "未能刷新模型目录",
                "Codex 配置未能完成更新；原配置和备份不会因失败被清除。请确认 Gateway 正在运行、Local API Key 有效且没有并发手动编辑 config.toml。",
                exception);
        }
        finally
        {
            SetCodexIntegrationBusy(false);
        }
    }

    private void SetCodexIntegrationBusy(bool busy)
    {
        _codexIntegrationBusy = busy;
        CodexUnifiedContextSwitch.IsEnabled = _codexUnifiedContextLoaded && !busy && !_savingCodexUnifiedContext;
        CodexUnifiedContextComboBox.IsEnabled = _codexUnifiedContextLoaded && !busy && !_savingCodexUnifiedContext && CodexUnifiedContextSwitch.IsOn;
        var status = _codexIntegrationManager.GetStatus();
        RefreshCodexConnectionBadge();
        CodexIntegrationRestoreButton.IsEnabled = !busy && !_savingCodexUnifiedContext && status.IsApplied;
        if (status.IsApplied)
        {
            CodexIntegrationApplyButton.Content = "同步模型目录";
            CodexIntegrationApplyButton.IsEnabled = !busy && !_savingCodexUnifiedContext && status.SupportFilesPresent;
        }
        else
        {
            CodexIntegrationApplyButton.Content = "连接 Codex 并同步模型";
            CodexIntegrationApplyButton.IsEnabled = !busy && !_savingCodexUnifiedContext && status.ConfigStatus != CodexUserConfigStatus.Invalid;
        }
    }

    private void RefreshCodexConnectionBadge()
    {
        var status = _codexIntegrationManager.GetStatus();
        CodexConnectionView.ConnectionStateText.Text = status.ConfigStatus == CodexUserConfigStatus.Invalid
            ? "配置冲突"
            : status.IsApplied ? (status.SupportFilesPresent ? "已连接" : "需要修复") : "未连接";
    }

    private bool _codexSubagentBusy;
    private bool _loadingSubagentSettings;
    private CodexSubagentOptions? _subagentOptions;

    private sealed record SubagentModelItem(
        string DisplayName,
        string? ModelId,
        string? Slug,
        IReadOnlyList<ReasoningEffort>? SupportedEfforts,
        bool IsFollowMain);

    private async Task InitializeCodexSubagentSettingsAsync()
    {
        _loadingSubagentSettings = true;
        try
        {
            var optionsJson = await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(optionsJson))
            {
                try
                {
                    _subagentOptions = JsonSerializer.Deserialize<CodexSubagentOptions>(optionsJson);
                }
                catch
                {
                    _subagentOptions = CodexSubagentOptions.Default;
                }
            }
            else
            {
                _subagentOptions = CodexSubagentOptions.Default;
            }

            var subagentStatus = _codexIntegrationManager.GetSubagentStatus(Directory.GetCurrentDirectory());
            PopulateSubagentModelComboBox(subagentStatus);

            CodexSubagentManagementSwitch.IsOn = subagentStatus.IsApplied || (_subagentOptions?.Enabled == true);
            CodexSubagentControlsPanel.Visibility = CodexSubagentManagementSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;

            await RefreshCodexSubagentStatusAsync().ConfigureAwait(true);
        }
        finally
        {
            _loadingSubagentSettings = false;
        }
    }

    private void PopulateSubagentModelComboBox(CodexSubagentIntegrationStatus status)
    {
        CodexSubagentModelComboBox.Items.Clear();

        var followMainItem = new ComboBoxItem
        {
            Content = "跟随主代理",
            Tag = new SubagentModelItem("跟随主代理", null, null, null, IsFollowMain: true)
        };
        CodexSubagentModelComboBox.Items.Add(followMainItem);

        ComboBoxItem? selectedItem = null;
        var preferredSlug = status.Inspection.ManagedModelSlug;
        var existingUnmanagedModel = status.Inspection.ExistingModel;
        var savedPublicId = _subagentOptions?.TargetPublicModelId;

        if (_snapshot?.ExposedModels is { Count: > 0 } exposedModels)
        {
            var providerModelsById = _snapshot.ProviderModels.ToDictionary(static m => m.Id, static m => m, StringComparer.OrdinalIgnoreCase);

            foreach (var exposed in exposedModels.Where(static m => m.Enabled))
            {
                var slug = CodexModelIdAlias.ToCatalogSlug(exposed.PublicModelId, exposed.Id);
                IReadOnlyList<ReasoningEffort>? supportedEfforts = null;

                if (exposed.Kind == "Direct" && exposed.DirectProviderModelId is { } directId &&
                    providerModelsById.TryGetValue(directId, out var providerModel))
                {
                    supportedEfforts = GatewayConfigurationJson.DeserializeReasoningEfforts(providerModel.ReasoningEffortsJson);
                }
                else if (exposed.Kind == "Race" && exposed.RacePoolId is { } poolId &&
                         _snapshot.RacePools.FirstOrDefault(p => p.Id == poolId) is { } pool)
                {
                    var memberEfforts = pool.Members
                        .Where(static m => m.IsEnabled)
                        .Select(m => providerModelsById.TryGetValue(m.ProviderModelId, out var pm)
                            ? GatewayConfigurationJson.DeserializeReasoningEfforts(pm.ReasoningEffortsJson)
                            : null)
                        .Where(static e => e is not null)
                        .ToList();

                    if (memberEfforts.Count > 0 && memberEfforts.All(static e => e!.Count > 0))
                    {
                        var intersection = memberEfforts[0]!.AsEnumerable();
                        for (var i = 1; i < memberEfforts.Count; i++)
                        {
                            intersection = intersection.Intersect(memberEfforts[i]!);
                        }
                        supportedEfforts = intersection.ToList();
                    }
                }

                var label = $"{exposed.DisplayName} ({exposed.PublicModelId})";
                var item = new ComboBoxItem
                {
                    Content = label,
                    Tag = new SubagentModelItem(exposed.DisplayName, exposed.PublicModelId, slug, supportedEfforts, IsFollowMain: false)
                };
                CodexSubagentModelComboBox.Items.Add(item);

                if (status.IsApplied)
                {
                    if (!status.Inspection.IsFollowingMain &&
                        (string.Equals(slug, preferredSlug, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(CodexModelIdAlias.ToSlug(exposed.PublicModelId), preferredSlug, StringComparison.Ordinal) ||
                         string.Equals(exposed.PublicModelId, savedPublicId, StringComparison.OrdinalIgnoreCase)))
                    {
                        selectedItem ??= item;
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(existingUnmanagedModel) &&
                        (string.Equals(exposed.PublicModelId, existingUnmanagedModel, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(slug, existingUnmanagedModel, StringComparison.OrdinalIgnoreCase)))
                    {
                        selectedItem ??= item;
                    }
                    else if (!string.IsNullOrWhiteSpace(savedPublicId) &&
                             string.Equals(exposed.PublicModelId, savedPublicId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedItem ??= item;
                    }
                }
            }
        }

        if (status.IsApplied && status.Inspection.IsFollowingMain)
        {
            selectedItem = followMainItem;
        }

        CodexSubagentModelComboBox.SelectedItem = selectedItem ?? followMainItem;
        UpdateSubagentReasoningEffortOptions();
    }

    private void UpdateSubagentReasoningEffortOptions()
    {
        CodexSubagentReasoningEffortComboBox.Items.Clear();

        var selectedModelItem = (CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag as SubagentModelItem;
        if (selectedModelItem is null || selectedModelItem.IsFollowMain)
        {
            var autoItem = new ComboBoxItem { Content = "自动（默认）", Tag = "auto" };
            CodexSubagentReasoningEffortComboBox.Items.Add(autoItem);
            CodexSubagentReasoningEffortComboBox.SelectedItem = autoItem;
            CodexSubagentReasoningEffortComboBox.IsEnabled = false;
            return;
        }

        CodexSubagentReasoningEffortComboBox.IsEnabled = true;
        var autoItemExplicit = new ComboBoxItem { Content = "自动", Tag = "auto" };
        CodexSubagentReasoningEffortComboBox.Items.Add(autoItemExplicit);

        ComboBoxItem? effortToSelect = autoItemExplicit;
        var targetEffort = _subagentOptions?.ReasoningEffort;
        var status = _codexIntegrationManager.GetSubagentStatus(Directory.GetCurrentDirectory());
        if (status.IsApplied && status.Inspection.ManagedReasoningEffort is not null)
        {
            targetEffort = status.Inspection.ManagedReasoningEffort;
        }
        else if (!status.IsApplied && status.Inspection.ExistingReasoningEffort is not null)
        {
            targetEffort = status.Inspection.ExistingReasoningEffort;
        }

        if (selectedModelItem.SupportedEfforts is { Count: > 0 } efforts)
        {
            foreach (var effort in efforts)
            {
                if (effort is ReasoningEffort.None or ReasoningEffort.Minimal) continue;
                var effortStr = effort.ToString().ToLowerInvariant();
                var item = new ComboBoxItem { Content = effortStr, Tag = effortStr };
                CodexSubagentReasoningEffortComboBox.Items.Add(item);
                if (string.Equals(targetEffort, effortStr, StringComparison.OrdinalIgnoreCase))
                {
                    effortToSelect = item;
                }
            }
        }
        else
        {
            foreach (var standard in new[] { "low", "medium", "high", "xhigh", "max" })
            {
                var item = new ComboBoxItem { Content = standard, Tag = standard };
                CodexSubagentReasoningEffortComboBox.Items.Add(item);
                if (string.Equals(targetEffort, standard, StringComparison.OrdinalIgnoreCase))
                {
                    effortToSelect = item;
                }
            }
        }

        CodexSubagentReasoningEffortComboBox.SelectedItem = effortToSelect;
    }

    private void RefreshCodexSubagentModelListIfLoaded()
    {
        if (_loadingSubagentSettings || _subagentOptions is null) return;
        var subagentStatus = _codexIntegrationManager.GetSubagentStatus(Directory.GetCurrentDirectory());
        PopulateSubagentModelComboBox(subagentStatus);
    }

    private async Task RefreshCodexSubagentStatusAsync()
    {
        var status = _codexIntegrationManager.GetSubagentStatus(Directory.GetCurrentDirectory());
        CodexSubagentRestoreButton.IsEnabled = status.IsApplied && !_codexSubagentBusy;
        CodexSubagentApplyButton.IsEnabled = status.ConfigStatus != CodexSubagentConfigStatus.Invalid && !_codexSubagentBusy;

        if (status.ConfigStatus == CodexSubagentConfigStatus.Invalid)
        {
            CodexSubagentStatusText.Text = "状态：配置无效（config.toml 中的 [agents] 存在冲突或人工编辑错误，已暂停管理）";
            return;
        }

        if (!status.IsApplied)
        {
            CodexSubagentStatusText.Text = "状态：未接管（当前使用 Codex 原生默认子代理配置）";
            return;
        }

        if (status.HasAnyOverride)
        {
            CodexSubagentStatusText.Text = $"状态：存在覆盖（{(status.WorkspaceOverrideDescription ?? "检测到外部或自定义代理配置覆盖")}，可能优先于默认设置）";
            return;
        }

        var verified = false;
        string? verifiedModel = null;
        if (_subagentOptions?.LastAppliedAt is { } appliedAt)
        {
            try
            {
                var recentRecords = await _usageLedger.GetRecentAsync(50, appliedAt).ConfigureAwait(true);
                var targetPublicId = _subagentOptions.TargetPublicModelId;
                var matched = recentRecords.FirstOrDefault(r =>
                    r.FinalStatusCode == 200 &&
                    (_subagentOptions.FollowMainAgent || string.Equals(r.PublicModelId, targetPublicId, StringComparison.OrdinalIgnoreCase)));

                if (matched is not null)
                {
                    verified = true;
                    verifiedModel = matched.PublicModelId;
                }
            }
            catch { }
        }

        if (verified)
        {
            CodexSubagentStatusText.Text = $"状态：已验证（已观测到匹配模型 {verifiedModel} 的成功调用记录，网关正在接手子代理流量）";
        }
        else
        {
            CodexSubagentStatusText.Text = "状态：已写入待重启（配置已写入 config.toml；Codex 重启后发起子代理即可自动验证）";
        }
    }

    private async void CodexSubagentManagementSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSubagentSettings || _codexSubagentBusy || sender is not ToggleSwitch toggle)
        {
            return;
        }

        CodexSubagentControlsPanel.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        await RefreshCodexSubagentStatusAsync().ConfigureAwait(true);
    }

    private void CodexSubagentModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubagentSettings) return;
        UpdateSubagentReasoningEffortOptions();
    }

    private async void CodexSubagentApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_codexSubagentBusy) return;

        var selectedModelItem = (CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag as SubagentModelItem;
        if (selectedModelItem is null)
        {
            await ShowMessageAsync("未能应用设置", "请选择有效的子代理模型或跟随主代理。", null);
            return;
        }

        var selectedEffort = (CodexSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var effortValue = string.Equals(selectedEffort, "auto", StringComparison.OrdinalIgnoreCase) ? null : selectedEffort;

        CodexSubagentTarget target;
        if (selectedModelItem.IsFollowMain)
        {
            target = new CodexSubagentTarget(FollowMainAgent: true);
        }
        else
        {
            var integration = _codexIntegrationManager.GetStatus();
            if (!integration.IsApplied || !integration.SupportFilesPresent)
            {
                await ShowMessageAsync("请先连接 Codex", "请先使用“连接 Codex / 同步模型目录”，再应用指定的子代理模型。Codex 需要加载网关模型目录才能解析该模型。", null);
                return;
            }
            if (string.IsNullOrWhiteSpace(selectedModelItem.Slug))
            {
                await ShowMessageAsync("未能应用设置", "所选模型没有有效的目录 slug，无法配置。", null);
                return;
            }
            target = new CodexSubagentTarget(FollowMainAgent: false, ModelSlug: selectedModelItem.Slug, ReasoningEffort: effortValue);
        }

        SetCodexSubagentBusy(true);
        try
        {
            _codexIntegrationManager.ApplySubagent(target);

            var updatedOptions = new CodexSubagentOptions(
                Revision: (_subagentOptions?.Revision ?? 0) + 1,
                Enabled: true,
                FollowMainAgent: selectedModelItem.IsFollowMain,
                TargetExposedModelId: selectedModelItem.ModelId,
                TargetPublicModelId: selectedModelItem.ModelId,
                ReasoningEffort: effortValue,
                LastAppliedAt: DateTimeOffset.UtcNow,
                LastVerifiedAt: null);

            _subagentOptions = updatedOptions;
            await _repository.SetAppSettingAsync(
                CodexSubagentSettingKeys.ConfigurationKey,
                JsonSerializer.Serialize(updatedOptions)).ConfigureAwait(true);

            await RefreshCodexSubagentStatusAsync().ConfigureAwait(true);
            await ShowMessageAsync("子代理配置已应用", "已成功将子代理设置写入 Codex config.toml。请重启 Codex 使新设置生效。", null);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能应用子代理配置", "写入 config.toml 失败；原配置已保留。", exception);
            await RefreshCodexSubagentStatusAsync().ConfigureAwait(true);
        }
        finally
        {
            SetCodexSubagentBusy(false);
        }
    }

    private async void CodexSubagentRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_codexSubagentBusy) return;

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "恢复子代理原配置？",
            Content = new TextBlock
            {
                Text = "将移除 config.toml 中受管理的子代理设置，并恢复此前原有的 default_subagent_model / default_subagent_reasoning_effort。主模型与 Gateway 连接不受影响。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "恢复配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        SetCodexSubagentBusy(true);
        try
        {
            _codexIntegrationManager.RestoreSubagent();

            var updatedOptions = (_subagentOptions ?? CodexSubagentOptions.Default) with
            {
                Revision = (_subagentOptions?.Revision ?? 0) + 1,
                Enabled = false,
                LastAppliedAt = null
            };
            _subagentOptions = updatedOptions;
            await _repository.SetAppSettingAsync(
                CodexSubagentSettingKeys.ConfigurationKey,
                JsonSerializer.Serialize(updatedOptions)).ConfigureAwait(true);

            await RefreshCodexSubagentStatusAsync().ConfigureAwait(true);
            CodexSubagentStatusText.Text += " 配置已恢复；Codex 重启后生效。";
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能恢复子代理配置", "为保护 config.toml，恢复已停止。", exception);
            await RefreshCodexSubagentStatusAsync().ConfigureAwait(true);
        }
        finally
        {
            SetCodexSubagentBusy(false);
        }
    }

    private void SetCodexSubagentBusy(bool busy)
    {
        _codexSubagentBusy = busy;
        CodexSubagentApplyButton.IsEnabled = !busy;
        CodexSubagentRestoreButton.IsEnabled = !busy;
        CodexSubagentModelComboBox.IsEnabled = !busy;
        CodexSubagentReasoningEffortComboBox.IsEnabled = !busy;
        CodexSubagentManagementSwitch.IsEnabled = !busy;
    }
}
