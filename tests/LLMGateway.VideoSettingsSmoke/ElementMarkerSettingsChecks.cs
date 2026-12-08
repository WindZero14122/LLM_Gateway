using LLMGateway.App;
using LLMGateway.App.Controls;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.VideoSettingsSmoke;

public partial class App
{
    private async Task CheckElementMarkerSettingsAsync(Grid root, SqliteGatewayConfigurationRepository repository)
    {
        var saveGate = new TaskCompletionSource();
        var settings = new ElementMarkerSettings(key => repository.GetAppSettingAsync(key),
            async (key, value) =>
            {
                if (value == "false") await saveGate.Task;
                await repository.SetAppSettingAsync(key, value);
            });
        var mainMarker = ElementMarker.Attach(_window!, settings)!;
        var panel = new ElementMarkerSettingsControl { Margin = new Thickness(24) };
        var otherRoot = new Grid { Children = { panel } };
        var otherWindow = new Window { Content = otherRoot };
        var secondaryMarker = ElementMarker.Attach(otherWindow, settings)!;
        otherWindow.Activate();
        try
        {
            await settings.LoadAsync();
            panel.Connect(settings);
            await UntilAsync(() => otherRoot.XamlRoot is not null && panel.IsLoaded, "Element-marker settings control loaded");
            var toggle = FindMarkerToggle(panel) ?? throw new InvalidOperationException("Settings toggle not found.");
            Check(toggle.IsOn && toggle.IsEnabled, "Element marker enabled by default");

            var dialog = new ContentDialog { Title = "Isolated marker fixture", CloseButtonText = "Close", XamlRoot = root.XamlRoot };
            var showing = GatewayDialog.ShowAsync(dialog);
            try
            {
                await UntilAsync(() => dialog.IsLoaded && Find<Button>(dialog, "CloseButton") is not null,
                    "Marker test opens a native modal");
                Check(mainMarker.InvokeMarkShortcut(dialog) && mainMarker.IsMarking, "Shortcut starts a native dialog overlay");
                Check(secondaryMarker.InvokeMarkShortcut(otherRoot) && secondaryMarker.IsMarking, "Shortcut starts a native second-window overlay");

                var peer = new ToggleSwitchAutomationPeer(toggle);
                var pattern = (IToggleProvider?)peer.GetPattern(PatternInterface.Toggle)
                    ?? throw new InvalidOperationException("Settings toggle has no automation pattern.");
                pattern.Toggle();
                await UntilAsync(() => settings.IsSaving, "Native switch invokes preference change");
                Check(!mainMarker.IsMarking && !secondaryMarker.IsMarking && !showing.IsCompleted,
                    "Disable clears both overlays immediately without dismissing the native dialog");
                Check(!mainMarker.InvokeMarkShortcut(dialog) && !secondaryMarker.InvokeMarkShortcut(otherRoot),
                    "Disabled shortcut is not handled in either window");

                saveGate.SetResult();
                await UntilAsync(() => !settings.IsSaving && !settings.SaveFailed, "Element-marker setting saved");
                var restarted = new ElementMarkerSettings(key => repository.GetAppSettingAsync(key),
                    (key, value) => repository.SetAppSettingAsync(key, value));
                await restarted.LoadAsync();
                Check(!restarted.IsEnabled && await repository.GetAppSettingAsync(ElementMarkerSettings.SettingKey) == "false",
                    "Disabled state persists across settings recreation with actual SQLite");

                var newRoot = new Grid();
                var newWindow = new Window { Content = newRoot };
                try
                {
                    var newMarker = ElementMarker.Attach(newWindow, settings)!;
                    Check(!newMarker.InvokeMarkShortcut(newRoot), "New window inherits disabled shortcut");
                }
                finally { newWindow.Close(); }

                pattern.Toggle();
                await UntilAsync(() => settings.IsEnabled && !settings.IsSaving, "Native switch re-enables and saves");
                Check(mainMarker.InvokeMarkShortcut(dialog) && mainMarker.IsMarking,
                    "An already-open dialog can mark again without a restart");
                ((IInvokeProvider)new ButtonAutomationPeer(Find<Button>(dialog, "CloseButton")!)
                    .GetPattern(PatternInterface.Invoke)).Invoke();
                await showing;
                Check(!mainMarker.IsMarking, "Closing a marked dialog removes its overlay");
            }
            finally
            {
                saveGate.TrySetResult();
                if (!showing.IsCompleted) dialog.Hide();
            }
        }
        finally
        {
            otherWindow.Close();
        }
    }

    private static ToggleSwitch? FindMarkerToggle(DependencyObject root)
    {
        if (root is ToggleSwitch toggle && AutomationProperties.GetAutomationId(toggle) == "ElementMarkerEnabledSwitch")
            return toggle;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindMarkerToggle(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }
}
