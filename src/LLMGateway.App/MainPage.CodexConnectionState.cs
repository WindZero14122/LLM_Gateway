using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _showingCodexRestore;

    private CodexCatalogSyncState CodexSyncState => new(
        _codexIntegrationBusy, _savingCodexConnectionMode, _savingCodexUnifiedContext,
        _savingCodexNativeContext, _savingCodexModelOrder);

    private void SetCodexIntegrationBusy(bool busy)
    {
        _codexIntegrationBusy = busy;
        if (!_codexConnectionControlsInitialized || CodexConnectionView is null) return;
        var blocked = CodexSyncState.IsBlocked();
        CodexUnifiedContextSwitch.IsEnabled = _codexUnifiedContextLoaded && !blocked;
        CodexUnifiedContextComboBox.IsEnabled = _codexUnifiedContextLoaded && !blocked && CodexUnifiedContextSwitch.IsOn;
        var status = _codexIntegrationManager.GetStatus();
        var subagent = _codexIntegrationManager.GetSubagentStatus();
        var nativeContextEditable = !blocked &&
            status.ConfigStatus == CodexUserConfigStatus.NotApplied;
        CodexNativeContextComboBox.IsEnabled = nativeContextEditable;
        CodexNativeContextApplyButton.IsEnabled = nativeContextEditable;
        CodexNativeContextRemoveButton.IsEnabled = nativeContextEditable;
        RefreshCodexConnectionBadge(status);
        CodexConnectionView.SetModeEnabled(CanEditCodexConnectionMode);

        var repair = CodexConnectionView.CodexRepairConfigurationButton;
        repair.Visibility = status.CanRepairConfiguration ? Visibility.Visible : Visibility.Collapsed;
        repair.IsEnabled = !blocked && status.CanRepairConfiguration;

        _showingCodexRestore = status.IsApplied;
        var actionAllowed = !blocked &&
            status.ConfigStatus != CodexUserConfigStatus.Invalid && subagent.ConfigStatus != CodexSubagentConfigStatus.Invalid;
        // Missing support files and unreadable saved preferences block sync, not recovery.
        CodexIntegrationApplyButton.Content = status.IsApplied ? "恢复" : "连接";
        AutomationProperties.SetHelpText(CodexIntegrationApplyButton, status.IsApplied
            ? "恢复连接前的 Codex 配置。" : "连接 Codex 并同步模型目录。");
        CodexIntegrationApplyButton.IsEnabled = actionAllowed &&
            (status.IsApplied || (CanEditCodexConnectionMode && SubagentConfiguration.IsLoaded));
        CodexCatalogSyncButton.Visibility = status.IsApplied ? Visibility.Visible : Visibility.Collapsed;
        CodexCatalogSyncButton.IsEnabled = actionAllowed && status.IsApplied && status.SupportFilesPresent &&
            CanEditCodexConnectionMode && SubagentConfiguration.IsLoaded;
        UpdateCodexModelOrderButtons();
        UpdateCodexSubagentAvailability();
        ((App)Application.Current).PublishCodexConnectionState(this);
    }

    private void RefreshCodexConnectionBadge() => RefreshCodexConnectionBadge(_codexIntegrationManager.GetStatus());

    private void RefreshCodexConnectionBadge(CodexIntegrationStatus status)
    {
        if (CodexConnectionView is not { } view) return;
        view.ConnectionStateText.Text = status.ConfigStatus == CodexUserConfigStatus.Invalid
            ? "配置冲突"
            : status.IsApplied ? (status.SupportFilesPresent ? "已连接" : "需要修复") : "未连接";
    }
}
