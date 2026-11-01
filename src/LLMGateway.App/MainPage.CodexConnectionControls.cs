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
        CodexIntegrationApplyButton.Click += CodexIntegrationApplyButton_Click;
        CodexIntegrationRestoreButton.Click += CodexIntegrationRestoreButton_Click;
        CodexPortableContextSwitch.Toggled += CodexPortableContextSwitch_Toggled;
        CodexSessionTitlePrefixSwitch.Toggled += CodexSessionTitlePrefixSwitch_Toggled;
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
    }

    private Button CodexIntegrationApplyButton => CodexConnectionView.CodexIntegrationApplyButton;
    private Button CodexIntegrationRestoreButton => CodexConnectionView.CodexIntegrationRestoreButton;
    private TextBlock CodexIntegrationStatusText => CodexConnectionView.CodexIntegrationStatusText;
    private ToggleSwitch CodexPortableContextSwitch => CodexConnectionView.CodexPortableContextSwitch;
    private TextBlock CodexSessionTitlePrefixDescriptionText => CodexConnectionView.CodexSessionTitlePrefixDescriptionText;
    private ToggleSwitch CodexSessionTitlePrefixSwitch => CodexConnectionView.CodexSessionTitlePrefixSwitch;
    private ToggleSwitch CodexUnifiedContextSwitch => CodexConnectionView.CodexUnifiedContextSwitch;
    private ComboBox CodexUnifiedContextComboBox => CodexConnectionView.CodexUnifiedContextComboBox;
    private TextBlock CodexUnifiedContextStatusText => CodexConnectionView.CodexUnifiedContextStatusText;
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
    private ToggleSwitch CodexQuotaProtectionSwitch => CodexConnectionView.CodexQuotaProtectionSwitch;
    private NumberBox CodexQuotaProtectionFiveHourThresholdBox => CodexConnectionView.CodexQuotaProtectionFiveHourThresholdBox;
    private NumberBox CodexQuotaProtectionWeeklyThresholdBox => CodexConnectionView.CodexQuotaProtectionWeeklyThresholdBox;
}
