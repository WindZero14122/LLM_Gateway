using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private void InitializeCodexConnectionControls()
    {
        CodexUnifiedContextSwitch.IsEnabled = false;
        CodexNativeContextComboBox.IsEnabled = false;
        CodexNativeContextApplyButton.IsEnabled = false;
        CodexNativeContextRemoveButton.IsEnabled = false;
        CodexNativeSubagentModelComboBox.IsEnabled = false;
        CodexNativeSubagentReasoningEffortComboBox.IsEnabled = false;
        CodexSubagentModeComboBox.IsEnabled = false;
        CodexSubagentModelComboBox.IsEnabled = false;
        CodexSubagentReasoningEffortComboBox.IsEnabled = false;
        CodexSubagentApplyButton.IsEnabled = false;
        CodexSubagentApplyButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        // Subscribe only after both XAML namescopes are fully constructed.
        CodexIntegrationApplyButton.Click += CodexPrimaryAction_Click;
        CodexConnectionView.CodexRepairConfigurationButton.Click += CodexRepairConfigurationButton_Click;
        CodexCatalogSyncButton.Click += CodexIntegrationApplyButton_Click;
        CodexConnectionView.ModeChanged += CodexConnectionView_ModeChanged;
        CodexQuotaProtectionSmartSwitch.Toggled += CodexQuotaProtectionSmartSwitch_Toggled;
        CodexQuotaProtectionSwitch.Toggled += CodexQuotaProtectionSwitch_Toggled;
        CodexQuotaProtectionFiveHourThresholdBox.ValueChanged += CodexQuotaProtectionThreshold_ValueChanged;
        CodexQuotaProtectionWeeklyThresholdBox.ValueChanged += CodexQuotaProtectionThreshold_ValueChanged;
        CodexNativeContextComboBox.SelectionChanged += CodexNativeContextComboBox_SelectionChanged;
        CodexNativeContextApplyButton.Click += CodexNativeContextApplyButton_Click;
        CodexNativeContextRemoveButton.Click += CodexNativeContextRemoveButton_Click;
        CodexNativeSubagentModelComboBox.SelectionChanged += CodexNativeSubagentModelComboBox_SelectionChanged;
        CodexNativeSubagentReasoningEffortComboBox.SelectionChanged += CodexNativeSubagentReasoningEffortComboBox_SelectionChanged;
        CodexSubagentModeComboBox.SelectionChanged += CodexSubagentModeComboBox_SelectionChanged;
        CodexSubagentModelComboBox.SelectionChanged += CodexSubagentModelComboBox_SelectionChanged;
        CodexSubagentReasoningEffortComboBox.SelectionChanged += CodexSubagentReasoningEffortComboBox_SelectionChanged;
        _subagentAutoSaveTimer.Tick += SubagentAutoSaveTimer_Tick;
        CodexSubagentApplyButton.Click += CodexSubagentApplyButton_Click;
        CodexUnifiedContextSwitch.Toggled += CodexUnifiedContextSwitch_Toggled;
        CodexUnifiedContextComboBox.SelectionChanged += CodexUnifiedContextComboBox_SelectionChanged;
        CodexModelOrderRefreshButton.Click += CodexModelOrderRefreshButton_Click;
        CodexModelOrderMoveUpButton.Click += CodexModelOrderMoveUpButton_Click;
        CodexModelOrderMoveDownButton.Click += CodexModelOrderMoveDownButton_Click;
        CodexModelOrderResetButton.Click += CodexModelOrderResetButton_Click;
        CodexModelOrderSaveButton.Click += CodexModelOrderSaveButton_Click;
        CodexModelOrderList.SelectionChanged += CodexModelOrderList_SelectionChanged;
        CodexConnectionView.ModelOrderChanged += CodexConnectionView_ModelOrderChanged;
    }

    private void CodexPrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        // Dispatch the displayed intent; each command rechecks the file before applying it.
        if (_showingCodexRestore)
            CodexIntegrationRestoreButton_Click(sender, e);
        else
            CodexIntegrationApplyButton_Click(sender, e);
    }

    private Button CodexIntegrationApplyButton => CodexConnectionView.CodexIntegrationApplyButton;
    private Button CodexCatalogSyncButton => CodexConnectionView.CodexCatalogSyncButton;
    private TextBlock CodexIntegrationStatusText => CodexConnectionView.CodexIntegrationStatusText;
    private InfoBar CodexApprovalDiagnosticBar => CodexConnectionView.CodexApprovalDiagnosticBar;
    private ToggleSwitch CodexUnifiedContextSwitch => CodexConnectionView.CodexUnifiedContextSwitch;
    private ComboBox CodexUnifiedContextComboBox => CodexConnectionView.CodexUnifiedContextComboBox;
    private TextBlock CodexUnifiedContextStatusText => CodexConnectionView.CodexUnifiedContextStatusText;
    private Button CodexModelOrderRefreshButton => CodexConnectionView.CodexModelOrderRefreshButton;
    private ListView CodexModelOrderList => CodexConnectionView.CodexModelOrderList;
    private Button CodexModelOrderMoveUpButton => CodexConnectionView.CodexModelOrderMoveUpButton;
    private Button CodexModelOrderMoveDownButton => CodexConnectionView.CodexModelOrderMoveDownButton;
    private Button CodexModelOrderResetButton => CodexConnectionView.CodexModelOrderResetButton;
    private Button CodexModelOrderSaveButton => CodexConnectionView.CodexModelOrderSaveButton;
    private TextBlock CodexModelOrderStatusText => CodexConnectionView.CodexModelOrderStatusText;
    private ComboBox CodexNativeContextComboBox => CodexConnectionView.CodexNativeContextComboBox;
    private StackPanel CodexNativeContextActions => CodexConnectionView.CodexNativeContextActions;
    private Button CodexNativeContextApplyButton => CodexConnectionView.CodexNativeContextApplyButton;
    private Button CodexNativeContextRemoveButton => CodexConnectionView.CodexNativeContextRemoveButton;
    private TextBlock CodexNativeContextStatusText => CodexConnectionView.CodexNativeContextStatusText;
    private StackPanel CodexSubagentControlsPanel => CodexConnectionView.CodexSubagentControlsPanel;
    private ComboBox CodexNativeSubagentModelComboBox => CodexConnectionView.CodexNativeSubagentModelComboBox;
    private ComboBox CodexNativeSubagentReasoningEffortComboBox => CodexConnectionView.CodexNativeSubagentReasoningEffortComboBox;
    private ComboBox CodexSubagentModeComboBox => CodexConnectionView.CodexSubagentModeComboBox;
    private ComboBox CodexSubagentModelComboBox => CodexConnectionView.CodexSubagentModelComboBox;
    private ComboBox CodexSubagentReasoningEffortComboBox => CodexConnectionView.CodexSubagentReasoningEffortComboBox;
    private TextBlock CodexSubagentStatusText => CodexConnectionView.CodexSubagentStatusText;
    private Button CodexSubagentApplyButton => CodexConnectionView.CodexSubagentApplyButton;
    private ToggleSwitch CodexQuotaProtectionSmartSwitch => CodexConnectionView.CodexQuotaProtectionSmartSwitch;
    private ToggleSwitch CodexQuotaProtectionSwitch => CodexConnectionView.CodexQuotaProtectionSwitch;
    private TextBlock CodexQuotaProtectionModeText => CodexConnectionView.CodexQuotaProtectionModeText;
    private NumberBox CodexQuotaProtectionFiveHourThresholdBox => CodexConnectionView.CodexQuotaProtectionFiveHourThresholdBox;
    private NumberBox CodexQuotaProtectionWeeklyThresholdBox => CodexConnectionView.CodexQuotaProtectionWeeklyThresholdBox;
}
