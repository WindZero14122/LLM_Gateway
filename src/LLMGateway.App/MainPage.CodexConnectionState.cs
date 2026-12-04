using LLMGateway.Core;
using Microsoft.UI.Xaml;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private void SetCodexIntegrationBusy(bool busy)
    {
        _codexIntegrationBusy = busy;
        var blocked = busy || _savingCodexUnifiedContext;
        CodexUnifiedContextSwitch.IsEnabled = _codexUnifiedContextLoaded && !blocked;
        CodexUnifiedContextComboBox.IsEnabled = _codexUnifiedContextLoaded && !blocked && CodexUnifiedContextSwitch.IsOn;
        var status = _codexIntegrationManager.GetStatus();
        var subagent = _codexIntegrationManager.GetSubagentStatus();
        var nativeContextEditable = !blocked && !_savingCodexNativeContext &&
            status.ConfigStatus == CodexUserConfigStatus.NotApplied;
        CodexNativeContextComboBox.IsEnabled = nativeContextEditable;
        CodexNativeContextApplyButton.IsEnabled = nativeContextEditable;
        CodexNativeContextRemoveButton.IsEnabled = nativeContextEditable;
        RefreshCodexConnectionBadge();
        CodexIntegrationRestoreButton.IsEnabled = !blocked && status.IsApplied &&
            subagent.ConfigStatus != CodexSubagentConfigStatus.Invalid;
        CodexIntegrationApplyButton.Content = status.IsApplied ? "同步模型目录" : "连接 Codex 并同步模型";
        CodexIntegrationApplyButton.IsEnabled = !blocked && SubagentConfiguration.IsLoaded &&
            status.ConfigStatus != CodexUserConfigStatus.Invalid && subagent.ConfigStatus != CodexSubagentConfigStatus.Invalid &&
            (!status.IsApplied || status.SupportFilesPresent);
        UpdateCodexModelOrderButtons();
        UpdateCodexSubagentAvailability();
        ((App)Application.Current).PublishCodexConnectionState(this);
    }

    private void RefreshCodexConnectionBadge()
    {
        var status = _codexIntegrationManager.GetStatus();
        CodexConnectionView.ConnectionStateText.Text = status.ConfigStatus == CodexUserConfigStatus.Invalid
            ? "配置冲突"
            : status.IsApplied ? (status.SupportFilesPresent ? "已连接" : "需要修复") : "未连接";
    }
}
