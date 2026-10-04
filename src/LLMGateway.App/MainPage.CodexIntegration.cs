using System.Security.Cryptography;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Server;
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

    private async Task LoadCodexPortableContextSettingAsync()
    {
        _updatingCodexPortableContext = true;
        try
        {
            var value = await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey).ConfigureAwait(true);
            CodexPortableContextSwitch.IsOn = string.Equals(value, "true", StringComparison.Ordinal);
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

    private void RefreshCodexIntegrationStatus()
    {
        var status = _codexIntegrationManager.GetStatus();
        CodexIntegrationRestoreButton.IsEnabled = status.IsApplied && !_codexIntegrationBusy;
        CodexIntegrationRefreshButton.IsEnabled = status.IsApplied && status.SupportFilesPresent && !_codexIntegrationBusy;
        CodexIntegrationApplyButton.IsEnabled = status.ConfigStatus != CodexUserConfigStatus.Invalid && !_codexIntegrationBusy;

        CodexIntegrationStatusText.Text = status.ConfigStatus switch
        {
            CodexUserConfigStatus.Invalid => "检测到网关管理区外的配置修改或冲突。为保护现有内容，连接/恢复操作已禁用；请先人工校准 config.toml。",
            CodexUserConfigStatus.Applied when status.SupportFilesPresent => "已连接 Codex。编辑模型并保存后会自动同步上下文、思考挡位和图片声明；运行中的 Codex 需重启以读取新目录。Local API Key 变更后请手动刷新模型目录。",
            CodexUserConfigStatus.Applied => "config.toml 中仍存在网关集成，但目录、脚本或加密密钥文件缺失/已改变。为避免覆盖人工修改，当前不会刷新配置。",
            _ => "尚未连接 Codex。连接会在 Codex 配置中新增受校验的管理区，并先备份原配置。"
        };
    }

    private async void CodexIntegrationApplyButton_Click(object sender, RoutedEventArgs e)
    {
        await SynchronizeCodexIntegrationAsync(applyConfiguration: true);
    }

    private async void CodexIntegrationRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await SynchronizeCodexIntegrationAsync(applyConfiguration: false);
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
        var status = _codexIntegrationManager.GetStatus();
        CodexIntegrationRestoreButton.IsEnabled = !busy && status.IsApplied;
        CodexIntegrationRefreshButton.IsEnabled = !busy && status.IsApplied && status.SupportFilesPresent;
        CodexIntegrationApplyButton.IsEnabled = !busy && status.ConfigStatus != CodexUserConfigStatus.Invalid;
    }
}
