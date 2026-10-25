using LLMGateway.Core;
using LLMGateway.Server;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _updatingCodexSessionTitlePrefix;
    private bool _savingCodexSessionTitlePrefix;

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
}
