using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private void InitializeCodexConnectionControls()
    {
        CodexUnifiedContextSwitch.IsEnabled = false;
        CodexSubagentModelComboBox.IsEnabled = false;
        CodexSubagentReasoningEffortComboBox.IsEnabled = false;
        CodexSubagentApplyButton.IsEnabled = false;
        // Subscribe only after both XAML namescopes are fully constructed.
        CodexIntegrationApplyButton.Click += CodexIntegrationApplyButton_Click;
        CodexIntegrationRestoreButton.Click += CodexIntegrationRestoreButton_Click;
        CodexPortableContextSwitch.Toggled += CodexPortableContextSwitch_Toggled;
        CodexSessionTitlePrefixSwitch.Toggled += CodexSessionTitlePrefixSwitch_Toggled;
        CodexQuotaProtectionSwitch.Toggled += CodexQuotaProtectionSwitch_Toggled;
        CodexQuotaProtectionFiveHourThresholdBox.ValueChanged += CodexQuotaProtectionThreshold_ValueChanged;
        CodexQuotaProtectionWeeklyThresholdBox.ValueChanged += CodexQuotaProtectionThreshold_ValueChanged;
        CodexSubagentModelComboBox.SelectionChanged += CodexSubagentModelComboBox_SelectionChanged;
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
    private StackPanel CodexSubagentControlsPanel => CodexConnectionView.CodexSubagentControlsPanel;
    private ComboBox CodexSubagentModelComboBox => CodexConnectionView.CodexSubagentModelComboBox;
    private ComboBox CodexSubagentReasoningEffortComboBox => CodexConnectionView.CodexSubagentReasoningEffortComboBox;
    private TextBlock CodexSubagentStatusText => CodexConnectionView.CodexSubagentStatusText;
    private Button CodexSubagentApplyButton => CodexConnectionView.CodexSubagentApplyButton;
    private ToggleSwitch CodexQuotaProtectionSwitch => CodexConnectionView.CodexQuotaProtectionSwitch;
    private NumberBox CodexQuotaProtectionFiveHourThresholdBox => CodexConnectionView.CodexQuotaProtectionFiveHourThresholdBox;
    private NumberBox CodexQuotaProtectionWeeklyThresholdBox => CodexConnectionView.CodexQuotaProtectionWeeklyThresholdBox;
}
