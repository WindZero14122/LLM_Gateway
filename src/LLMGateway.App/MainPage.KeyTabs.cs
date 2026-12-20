using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private void KeyTabs_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not SelectorBar tabs)
            return;

        tabs.SelectedItem ??= tabs.Items[0];
        ApplyKeyTabVisibility(tabs);
    }

    private void KeyTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!sender.IsLoaded || sender.SelectedItem is null)
            return;

        ApplyKeyTabVisibility(sender);
        if (_currentSectionTag == "keys")
            MainScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void ApplyKeyTabVisibility(SelectorBar tabs)
    {
        var showAccess = tabs.SelectedItem?.Tag is "access";
        KeyManagementPanel.Visibility = showAccess ? Visibility.Collapsed : Visibility.Visible;
        KeyAccessPanel.Visibility = showAccess ? Visibility.Visible : Visibility.Collapsed;
    }
}
