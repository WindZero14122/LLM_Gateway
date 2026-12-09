using System.Text.Json;
using LLMGateway.App;
using LLMGateway.App.Controls;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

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

        var targetButtonClicks = 0;
        var targetButton = new Button
        {
            Content = "Marker click target",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(40, 120, 0, 0)
        };
        targetButton.Click += (_, _) => targetButtonClicks++;
        root.Children.Add(targetButton);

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
            await UntilAsync(() => otherRoot.XamlRoot is not null && panel.IsLoaded && targetButton.ActualWidth > 0,
                "Element-marker settings control loaded");
            var toggle = FindMarkerToggle(panel) ?? throw new InvalidOperationException("Settings toggle not found.");
            Check(toggle.IsOn && toggle.IsEnabled, "Element marker enabled by default");

            // Verify settings description and accelerator use Ctrl+Shift+Z only (no Ctrl+Shift+M).
            var settingsTexts = FindAllTextBlocks(panel).Select(t => t.Text).ToArray();
            Check(settingsTexts.Any(text => text.Contains("Ctrl+Shift+Z", StringComparison.Ordinal)) &&
                  settingsTexts.All(text => !text.Contains("Ctrl+Shift+M", StringComparison.OrdinalIgnoreCase)),
                "Element-marker settings UI uses Ctrl+Shift+Z only");
            Check(HasSingleTriggerAccelerator(root, VirtualKey.Z, VirtualKey.M),
                "Window root registers Ctrl+Shift+Z without Ctrl+Shift+M");

            var dialog = new ContentDialog { Title = "Isolated marker fixture", CloseButtonText = "Close", XamlRoot = root.XamlRoot };
            var showing = GatewayDialog.ShowAsync(dialog);
            try
            {
                await UntilAsync(() => dialog.IsLoaded && Find<Button>(dialog, "CloseButton") is not null,
                    "Marker test opens a native modal");
                Check(HasSingleTriggerAccelerator(dialog, VirtualKey.Z, VirtualKey.M),
                    "Native dialog registers Ctrl+Shift+Z without Ctrl+Shift+M");
                Check(mainMarker.InvokeMarkShortcut(dialog) && mainMarker.IsMarking, "Shortcut starts a native dialog overlay");
                Check(secondaryMarker.InvokeMarkShortcut(otherRoot) && secondaryMarker.IsMarking, "Shortcut starts a native second-window overlay");

                // Pressing Ctrl+Shift+Z a second time must NOT copy or exit.
                Check(mainMarker.InvokeMarkShortcut(dialog) && mainMarker.IsMarking,
                    "Second Ctrl+Shift+Z keeps marking mode active without copying");

                // Escape / Cancel exits without copying.
                Check(mainMarker.Cancel() && !mainMarker.IsMarking, "Escape cancels active marking overlay");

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

                // Click-to-copy on a real native button in the window root copies exact JSON and exits without activating the button.
                Check(mainMarker.InvokeMarkShortcut(root) && mainMarker.IsMarking,
                    "Shortcut starts main-window marking overlay");
                Check(!mainMarker.TryPickPoint(new Windows.Foundation.Point(-10, -10), _ => { }) && mainMarker.IsMarking,
                    "Clicking outside valid target keeps marking mode active");

                var buttonCenter = targetButton.TransformToVisual(null).TransformPoint(
                    new Windows.Foundation.Point(targetButton.ActualWidth / 2, targetButton.ActualHeight / 2));
                string? copiedJson = null;
                Check(mainMarker.TryPickPoint(buttonCenter, json => copiedJson = json) && !mainMarker.IsMarking,
                    "Clicking valid native button copies coordinates and exits marking mode");
                Check(targetButtonClicks == 0, "Element marker consumes click without activating underlying button");
                using var doc = JsonDocument.Parse(copiedJson ?? throw new InvalidOperationException("No clipboard JSON captured."));
                Check(doc.RootElement.GetProperty("app").GetString() == "LLM Gateway" &&
                      doc.RootElement.GetProperty("elementType").GetString() == "Button" &&
                      doc.RootElement.TryGetProperty("windowDip", out _) &&
                      doc.RootElement.TryGetProperty("screenPx", out _) &&
                      doc.RootElement.GetProperty("scale").GetDouble() > 0,
                    "Copied JSON preserves existing schema and coordinate units");
            }
            finally
            {
                saveGate.TrySetResult();
                if (!showing.IsCompleted) dialog.Hide();
            }
        }
        finally
        {
            root.Children.Remove(targetButton);
            otherWindow.Close();
        }
    }

    private static bool HasSingleTriggerAccelerator(UIElement scope, VirtualKey expectedKey, VirtualKey forbiddenKey)
    {
        var hasExpected = scope.KeyboardAccelerators.Any(a =>
            a.Key == expectedKey &&
            a.Modifiers == (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift));
        var hasForbidden = scope.KeyboardAccelerators.Any(a => a.Key == forbiddenKey);
        return hasExpected && !hasForbidden;
    }

    private static IEnumerable<TextBlock> FindAllTextBlocks(DependencyObject root)
    {
        if (root is TextBlock textBlock)
            yield return textBlock;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var child in FindAllTextBlocks(VisualTreeHelper.GetChild(root, i)))
                yield return child;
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
