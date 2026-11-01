using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App.Controls;

/// <summary>The shared native connection surface; persistence and integration stay with MainPage.</summary>
public sealed partial class CodexConnectionPanel : UserControl
{
    public CodexConnectionPanel()
    {
        InitializeComponent();

        // Populate Native context tiers
        CodexNativeContextComboBox.Items.Add(new ComboBoxItem
        {
            Content = "未设置（使用 Codex 默认）",
            Tag = 0
        });
        foreach (var tier in CodexContextWindowSettings.Options)
        {
            CodexNativeContextComboBox.Items.Add(new ComboBoxItem
            {
                Content = $"{tier.Label} ({tier.TokenCount:N0} tokens)",
                Tag = tier.TokenCount
            });
        }
        CodexNativeContextComboBox.SelectedIndex = 0;

        // Populate Gateway unified context tiers
        foreach (var tier in CodexContextWindowSettings.Options)
        {
            var item = new ComboBoxItem { Content = tier.Label, Tag = tier.TokenCount };
            CodexUnifiedContextComboBox.Items.Add(item);
            if (tier.TokenCount == CodexContextWindowSettings.DefaultTokenCount)
                CodexUnifiedContextComboBox.SelectedItem = item;
        }
        CodexUnifiedContextSwitch.Toggled += (_, _) =>
            CodexUnifiedContextComboBox.IsEnabled = CodexUnifiedContextSwitch.IsEnabled && CodexUnifiedContextSwitch.IsOn;
        SizeChanged += (_, _) => UpdateLayoutForWidth();
    }

    private void UpdateLayoutForWidth()
    {
        var narrow = ActualWidth < 560;
        ConnectionActions.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;
        CodexNativeContextActions.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;

        Grid.SetColumn(CodexNativeSubagentReasoningEffortComboBox, narrow ? 0 : 1);
        Grid.SetRow(CodexNativeSubagentReasoningEffortComboBox, narrow ? 1 : 0);
        NativeSubagentFields.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

        Grid.SetColumn(CodexSubagentReasoningEffortComboBox, narrow ? 0 : 1);
        Grid.SetRow(CodexSubagentReasoningEffortComboBox, narrow ? 1 : 0);
        SubagentFields.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
    }
}
