using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private string _settingsCategory = SettingsCategoryRules.AppearanceCategory;
    private bool _synchronizingSettingsTabs;

    private void SettingsTabs_Loaded(object sender, RoutedEventArgs e)
        => ApplySettingsCategoryVisibility();

    private void SettingsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_synchronizingSettingsTabs ||
            !SettingsSectionState.IsLoaded ||
            sender.SelectedItem?.Tag is not string category)
        {
            return;
        }

        var normalized = SettingsCategoryRules.NormalizeCategory(category);
        if (string.Equals(_settingsCategory, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _settingsCategory = normalized;
        ApplySettingsCategoryVisibility();
        if (_currentSectionTag == "settings")
        {
            MainScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private void ApplySettingsCategoryVisibility()
    {
        if (!SettingsSectionState.IsLoaded)
        {
            return;
        }

        var category = SettingsCategoryRules.NormalizeCategory(_settingsCategory);
        _settingsCategory = category;

        var wasSynchronizing = _synchronizingSettingsTabs;
        _synchronizingSettingsTabs = true;
        try
        {
            if (SettingsTabs is { } tabs)
            {
                var selection = tabs.Items.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, category, StringComparison.Ordinal));
                if (selection is not null && !ReferenceEquals(tabs.SelectedItem, selection))
                {
                    tabs.SelectedItem = selection;
                }
            }

            if (SettingsAppearancePanel is not null)
            {
                SettingsAppearancePanel.Visibility = category == SettingsCategoryRules.AppearanceCategory
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (SettingsWindowPanel is not null)
            {
                SettingsWindowPanel.Visibility = category == SettingsCategoryRules.WindowCategory
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (SettingsMemorySyncPanel is not null)
            {
                SettingsMemorySyncPanel.Visibility = category == SettingsCategoryRules.MemorySyncCategory
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (SettingsSidebarPanel is not null)
            {
                SettingsSidebarPanel.Visibility = category == SettingsCategoryRules.SidebarCategory
                    ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsDiagnosticsPanel is not null)
            {
                SettingsDiagnosticsPanel.Visibility = category == SettingsCategoryRules.DiagnosticsCategory
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
        finally
        {
            _synchronizingSettingsTabs = wasSynchronizing;
        }

        UpdateAppearancePreviewHostVisibility();
    }
}
