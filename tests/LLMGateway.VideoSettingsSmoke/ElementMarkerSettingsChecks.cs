using System.Runtime.InteropServices;
using System.Text.Json;
using LLMGateway.App;
using LLMGateway.App.Controls;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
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
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetAutomationId(targetButton, "Dynamic_User_Content_123");
        targetButton.Click += (_, _) => targetButtonClicks++;
        var targetSurface = new Border
        {
            Name = "MarkerTargetSurface",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(40, 120, 0, 0),
            Padding = new Thickness(8)
        };
        AutomationProperties.SetAutomationId(targetSurface, "MarkerTargetSurface");
        AutomationProperties.SetName(targetSurface, "首页快捷操作栏");
        targetSurface.Child = targetButton;
        root.Children.Add(targetSurface);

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
                var close = (IInvokeProvider)new ButtonAutomationPeer(Find<Button>(dialog, "CloseButton")!)
                    .GetPattern(PatternInterface.Invoke);
                var closingAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void CaptureClosing(ContentDialog _, ContentDialogClosingEventArgs args)
                    => closingAttempt.TrySetResult(args.Cancel);
                dialog.Closing += CaptureClosing;
                try
                {
                    close.Invoke();
                    Check(await closingAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5)) &&
                          mainMarker.IsMarking && !showing.IsCompleted,
                        "Closing is blocked while selecting a native dialog element");
                }
                finally { dialog.Closing -= CaptureClosing; }

                Check(mainMarker.Cancel() && !mainMarker.IsMarking, "Cancel removes the dialog marker without closing the modal");
                // Allow the Escape cancellation guard to finish before initiating a distinct close gesture.
                await Task.Delay(400);
                ((IInvokeProvider)new ButtonAutomationPeer(Find<Button>(dialog, "CloseButton")!).GetPattern(PatternInterface.Invoke)).Invoke();
                await showing.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!mainMarker.IsMarking, "Native dialog closes normally after leaving marker mode");

                // Click-to-copy on a real native button in the window root copies exact JSON and exits without activating the button.
                Check(mainMarker.InvokeMarkShortcut(root) && mainMarker.IsMarking,
                    "Shortcut starts main-window marking overlay");
                Check(!mainMarker.TryPickPoint(new Windows.Foundation.Point(-10, -10), _ => { }) && mainMarker.IsMarking,
                    "Clicking outside valid target keeps marking mode active");

                var buttonCenter = targetButton.TransformToVisual(null).TransformPoint(
                    new Windows.Foundation.Point(targetButton.ActualWidth / 2, targetButton.ActualHeight / 2));
                string? copiedJson = null;
                Check(ElementMarker.TryHit(buttonCenter, root, out var rawHit) && rawHit.Element == targetButton,
                    "Button template resolves to the containing button");
                Check(mainMarker.PrepareSelectionForTest(buttonCenter) &&
                      mainMarker.CycleSelectionForTest(120) &&
                      mainMarker.CycleSelectionForTest(-120) &&
                      mainMarker.CycleSelectionForTest(120) &&
                      mainMarker.TryPickPoint(buttonCenter, json => copiedJson = json) && !mainMarker.IsMarking,
                    "Scrolling to parent selects and copies the containing surface");
                Check(targetButtonClicks == 0, "Element marker consumes click without activating underlying button");
                using var doc = JsonDocument.Parse(copiedJson ?? throw new InvalidOperationException("No clipboard JSON captured."));
                Check(doc.RootElement.GetProperty("app").GetString() == "LLM Gateway" &&
                      doc.RootElement.GetProperty("elementType").GetString() == "Border" &&
                      doc.RootElement.GetProperty("name").GetString() == "MarkerTargetSurface" &&
                      doc.RootElement.GetProperty("automationId").GetString() == "MarkerTargetSurface" &&
                      doc.RootElement.GetProperty("automationName").GetString() == "首页快捷操作栏" &&
                      doc.RootElement.GetProperty("hitElement").GetProperty("type").GetString() == rawHit.HitElement.GetType().Name &&
                      doc.RootElement.GetProperty("selectedElement").GetProperty("type").GetString() == "Border" &&
                      doc.RootElement.GetProperty("elementPath").GetString()!.Contains("MarkerTargetSurface", StringComparison.Ordinal) &&
                      doc.RootElement.GetProperty("descendantControls").EnumerateArray().Any(node =>
                          node.GetProperty("type").GetString() == "Button" &&
                          node.GetProperty("automationId").ValueKind == JsonValueKind.Null) &&
                      doc.RootElement.GetProperty("hostKind").GetString() == "WindowContent" &&
                      doc.RootElement.TryGetProperty("windowDip", out _) &&
                      doc.RootElement.TryGetProperty("screenPx", out _) &&
                      doc.RootElement.GetProperty("scale").GetDouble() > 0,
                    "Copied JSON includes safe control identity, descendants, host and existing coordinates");
            }
            finally
            {
                saveGate.TrySetResult();
                if (!showing.IsCompleted) dialog.Hide();
            }
        }
        finally
        {
            root.Children.Remove(targetSurface);
            otherWindow.Close();
        }

        await CheckWindowedPopupMarkerAsync(root, mainMarker);
        await CheckNestedMenuMarkerAsync(root, mainMarker);
    }

    private async Task CheckNestedMenuMarkerAsync(Grid root, ElementMarker marker)
    {
        var zoomActions = new[] { "缩小", "100%", "放大" }
            .Select(text => new MenuFlyoutItem { Text = text })
            .ToArray();
        var zoomMenu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
        var invocations = 0;
        foreach (var item in zoomActions)
        {
            item.Click += (_, _) => invocations++;
            zoomMenu.Items.Add(item);
        }
        var trigger = new DropDownButton { Content = "页面缩放", Flyout = zoomMenu, Width = 200 };
        // Place a real control behind all three menu items, as on the browser toolbar.
        var panel = new StackPanel
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Black),
            Children = { new Button { Content = "Toolbar action behind menu", Height = 144, Width = 200 }, trigger }
        };
        var popup = new Popup
        {
            XamlRoot = root.XamlRoot,
            ShouldConstrainToRootBounds = false,
            Child = panel,
            IsOpen = true
        };
        try
        {
            await UntilAsync(() => trigger.ActualWidth > 0, "Secondary menu's windowed parent loads");
            zoomMenu.ShowAt(trigger);
            foreach (var item in zoomActions)
            {
                await UntilAsync(() => item.IsLoaded && item.ActualHeight > 0, $"Zoom menu item {item.Text} is visible");
                Check(marker.InvokeMarkShortcut(root), $"Marker starts while the zoom menu is open for {item.Text}");
                var bounds = item.TransformToVisual(null).TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight));
                var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                string? json = null;
                Check(marker.TryPickPoint(center, result => json = result), $"Picker copies coordinates for zoom item {item.Text}");
                using var copied = JsonDocument.Parse(json!);
                var dip = copied.RootElement.GetProperty("windowDip");
                Check(copied.RootElement.GetProperty("elementType").GetString() == "MenuFlyoutItem" &&
                      copied.RootElement.GetProperty("hostKind").GetString() == "Popup" &&
                      dip.GetProperty("x").GetDouble() == bounds.X && dip.GetProperty("y").GetDouble() == bounds.Y &&
                      invocations == 0 && zoomMenu.IsOpen, $"Picker selects zoom item {item.Text} above the toolbar without invoking it");
            }
        }
        finally
        {
            marker.Cancel();
            zoomMenu.Hide();
            popup.IsOpen = false;
        }
    }

    private async Task CheckWindowedPopupMarkerAsync(Grid root, ElementMarker marker)
    {
        var invoked = false;
        var button = new Button { Content = "Popup marker target", Width = 152, Height = 36 };
        button.Click += (_, _) => invoked = true;
        var popup = new Popup
        {
            XamlRoot = root.XamlRoot,
            ShouldConstrainToRootBounds = false,
            HorizontalOffset = 48,
            VerticalOffset = 76,
            Child = new Border { Child = button },
            IsOpen = true
        };
        try
        {
            await UntilAsync(() => button.ActualWidth > 0 && !popup.IsConstrainedToRootBounds,
                "Native windowed popup loads above the main tree");
            Check(marker.InvokeMarkShortcut(root) && marker.IsMarking, "Marker starts while a native popup is open");
            var overlay = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Single(candidate => candidate.Child is Canvas);
            Check(!overlay.IsConstrainedToRootBounds, "Marker places its input layer above the windowed popup");

            var bounds = button.TransformToVisual(null).TransformBounds(new Rect(0, 0, button.ActualWidth, button.ActualHeight));
            var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            string? json = null;
            Check(marker.TryPickPoint(center, result => json = result) && !marker.IsMarking && !invoked,
                "Marker selects the native popup button without invoking it");
            using var copy = JsonDocument.Parse(json!);
            var dip = copy.RootElement.GetProperty("windowDip");
            var pixels = copy.RootElement.GetProperty("screenPx");
            var origin = new MarkerTestPoint();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            var scale = root.XamlRoot.RasterizationScale;
            Check(ClientToScreen(hwnd, ref origin), "Marker test resolves the owning window's screen origin");
            Check(copy.RootElement.GetProperty("elementType").GetString() == "Button" &&
                  copy.RootElement.GetProperty("hostKind").GetString() == "Popup" &&
                  dip.GetProperty("x").GetDouble() == bounds.X && dip.GetProperty("y").GetDouble() == bounds.Y &&
                  Math.Abs(pixels.GetProperty("left").GetInt32() - (origin.X + bounds.Left * scale)) <= 1 &&
                  Math.Abs(pixels.GetProperty("top").GetInt32() - (origin.Y + bounds.Top * scale)) <= 1,
                "Native popup button exports owning-window DIP and physical screen coordinates");
        }
        finally
        {
            marker.Cancel();
            popup.IsOpen = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MarkerTestPoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref MarkerTestPoint point);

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
