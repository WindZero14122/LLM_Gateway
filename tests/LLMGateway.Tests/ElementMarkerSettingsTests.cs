using System.Xml.Linq;
using LLMGateway.App;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class ElementMarkerSettingsTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("unexpected", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData(" false ", false)]
    public void Missing_or_stored_setting_parses_with_enabled_default(string? stored, bool expected)
    {
        Assert.Equal(expected, ElementMarkerPreferences.ParseEnabled(stored));
    }

    [Fact]
    public void Format_enabled_matches_existing_desktop_boolean_convention()
    {
        Assert.Equal("true", ElementMarkerPreferences.FormatEnabled(true));
        Assert.Equal("false", ElementMarkerPreferences.FormatEnabled(false));
    }

    [Fact]
    public async Task Preference_defaults_enabled_when_missing_persists_locally_and_is_not_synced()
    {
        var tempRoot = Directory.CreateTempSubdirectory("llmgateway-marker-pref-");
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", tempRoot.FullName);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();

            var missing = await repository.GetAppSettingAsync(ElementMarkerPreferences.EnabledSettingKey);
            Assert.Null(missing);
            Assert.True(ElementMarkerPreferences.ParseEnabled(missing));
            Assert.False(SyncScopePolicy.IsAllowedSetting(ElementMarkerPreferences.EnabledSettingKey));

            await repository.SetAppSettingAsync(
                ElementMarkerPreferences.EnabledSettingKey,
                ElementMarkerPreferences.FormatEnabled(false));

            var reopened = new SqliteGatewayConfigurationRepository(directories);
            var disabled = await reopened.GetAppSettingAsync(ElementMarkerPreferences.EnabledSettingKey);
            Assert.Equal("false", disabled);
            Assert.False(ElementMarkerPreferences.ParseEnabled(disabled));

            await reopened.SetAppSettingAsync(
                ElementMarkerPreferences.EnabledSettingKey,
                ElementMarkerPreferences.FormatEnabled(true));

            var reenabled = await repository.GetAppSettingAsync(ElementMarkerPreferences.EnabledSettingKey);
            Assert.Equal("true", reenabled);
            Assert.True(ElementMarkerPreferences.ParseEnabled(reenabled));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void Disabling_while_active_immediately_clears_overlays_and_detaches_all_window_and_dialog_listeners()
    {
        var controller = new ElementMarkerController(initialEnabled: true);
        var mainWindow = new SyntheticMarkerWindow(controller);
        var sidebarWindow = new SyntheticMarkerWindow(controller);
        using var openDialog = sidebarWindow.OpenDialog();

        Assert.True(mainWindow.TryStartMarkerMode());
        Assert.True(sidebarWindow.TryStartMarkerMode(openDialog.Scope));
        Assert.Equal(1, mainWindow.RootListenerCount);
        Assert.Equal(1, sidebarWindow.RootListenerCount);
        Assert.Equal(1, openDialog.ListenerCount);

        controller.SetEnabled(false);

        Assert.False(controller.IsEnabled);
        Assert.False(mainWindow.IsOverlayOpen);
        Assert.False(sidebarWindow.IsOverlayOpen);
        Assert.True(mainWindow.OverlayStopCount > 0);
        Assert.True(sidebarWindow.OverlayStopCount > 0);
        Assert.Equal(0, mainWindow.RootListenerCount);
        Assert.Equal(0, sidebarWindow.RootListenerCount);
        Assert.Equal(0, openDialog.ListenerCount);
        Assert.False(mainWindow.TryStartMarkerMode());
        Assert.False(sidebarWindow.TryCapture());

        sidebarWindow.Dispose();
        mainWindow.Dispose();
    }

    [Fact]
    public void Disabled_state_attaches_no_listeners_or_capture_in_new_windows_and_dialogs_and_restores_on_reenable()
    {
        var controller = new ElementMarkerController(initialEnabled: false);
        using var newWindow = new SyntheticMarkerWindow(controller);
        var newDialog = newWindow.OpenDialog();

        Assert.Equal(0, newWindow.RootListenerCount);
        Assert.Equal(0, newDialog.ListenerCount);
        Assert.False(newWindow.TryStartMarkerMode());
        Assert.False(newWindow.TryStartMarkerMode(newDialog.Scope));
        Assert.False(newWindow.TryCapture());
        Assert.False(newWindow.IsOverlayOpen);

        controller.SetEnabled(true);
        // Re-enabling again must remain idempotent with exactly one listener per live scope.
        controller.SetEnabled(true);

        Assert.Equal(1, newWindow.RootListenerCount);
        Assert.Equal(1, newDialog.ListenerCount);
        Assert.True(newWindow.TryStartMarkerMode(newDialog.Scope));
        Assert.True(newWindow.IsOverlayOpen);
        Assert.True(newWindow.TryCapture());

        newDialog.Dispose();
        Assert.Equal(0, newDialog.ListenerCount);
        Assert.Equal(1, newWindow.RootListenerCount);
        Assert.False(newWindow.IsOverlayOpen);
    }

    [Fact]
    public void Stale_loaded_preference_does_not_overwrite_a_newer_user_toggle()
    {
        var controller = new ElementMarkerController(initialEnabled: true);
        using var window = new SyntheticMarkerWindow(controller);
        var beforeToggleRevision = controller.Revision;

        controller.SetEnabled(false);
        var applied = controller.TryApplyLoadedEnabled(true, beforeToggleRevision);

        Assert.False(applied);
        Assert.False(controller.IsEnabled);
        Assert.Equal(0, window.RootListenerCount);
    }

    [Fact]
    public void Settings_ui_and_element_marker_preserve_guide_tooltip_hotkey_and_clipboard_contract()
    {
        var repoRoot = FindRepositoryRoot();
        var xaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var ui = xaml.Root!.Name.Namespace;
        var settings = Assert.Single(xaml.Descendants(), node =>
            (string?)node.Attribute(Xaml + "Name") == "SettingsSection");

        var toggle = Assert.Single(settings.Descendants(ui + "ToggleSwitch"), node =>
            (string?)node.Attribute(Xaml + "Name") == "ElementMarkerEnabledSwitch");
        Assert.Equal("True", (string?)toggle.Attribute("IsOn"));
        Assert.Equal("ElementMarkerEnabledSwitch_Toggled", (string?)toggle.Attribute("Toggled"));
        var tooltip = (string?)toggle.Attribute("ToolTipService.ToolTip");
        Assert.NotNull(tooltip);
        Assert.Contains("Ctrl+Shift+M", tooltip, StringComparison.Ordinal);
        Assert.Contains("Esc", tooltip, StringComparison.Ordinal);

        var guide = Assert.Single(settings.Descendants(ui + "TextBlock"), node =>
            (string?)node.Attribute(Xaml + "Name") == "ElementMarkerGuideText");
        Assert.NotEqual("Collapsed", (string?)guide.Attribute("Visibility"));
        var guideText = (string?)guide.Attribute("Text");
        Assert.NotNull(guideText);
        Assert.Contains("Ctrl+Shift+M", guideText, StringComparison.Ordinal);
        Assert.Contains("Esc", guideText, StringComparison.Ordinal);

        var markerSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "ElementMarker.cs"));
        Assert.Contains("Controller.RegisterWindow(", markerSource, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.M", markerSource, StringComparison.Ordinal);
        Assert.Contains("VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift", markerSource, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Escape", markerSource, StringComparison.Ordinal);
        Assert.Contains("ElementMarkerCoordinates.ToClipboardJson(", markerSource, StringComparison.Ordinal);
        Assert.Contains("mark.IsEnabled = false;", markerSource, StringComparison.Ordinal);
        Assert.Contains("cancel.IsEnabled = false;", markerSource, StringComparison.Ordinal);
        Assert.Contains("if (!_registration.CanStartOrCapture())", markerSource, StringComparison.Ordinal);

        var mainPageSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        Assert.Contains("ElementMarkerPreferences.EnabledSettingKey", mainPageSource, StringComparison.Ordinal);
        Assert.Contains("ElementMarker.SetEnabled(requested);", mainPageSource, StringComparison.Ordinal);
        Assert.Contains("ElementMarkerEnabledSwitch_Toggled", mainPageSource, StringComparison.Ordinal);
    }

    private sealed class SyntheticMarkerWindow : IDisposable
    {
        private readonly object _rootScope = new();
        private readonly Dictionary<object, int> _listenerCounts = new();
        private readonly ElementMarkerWindowRegistration _registration;
        private object? _activeTargetScope;

        public SyntheticMarkerWindow(ElementMarkerController controller)
        {
            _registration = controller.RegisterWindow(
                _rootScope,
                AttachListeners,
                StopOverlay,
                scope =>
                {
                    if (ReferenceEquals(_activeTargetScope, scope))
                    {
                        StopOverlay();
                    }
                });
        }

        public bool IsOverlayOpen { get; private set; }
        public int OverlayStopCount { get; private set; }
        public int RootListenerCount => GetListenerCount(_rootScope);

        public SyntheticDialog OpenDialog()
        {
            var scope = new object();
            var handle = _registration.AttachDialog(scope);
            return new SyntheticDialog(scope, handle, () => GetListenerCount(scope));
        }

        public bool TryStartMarkerMode(object? scope = null)
        {
            var target = scope ?? _rootScope;
            if (!_registration.CanStartOrCapture() || GetListenerCount(target) == 0)
            {
                StopOverlay();
                return false;
            }

            _activeTargetScope = target;
            IsOverlayOpen = true;
            return true;
        }

        public bool TryCapture()
        {
            if (!_registration.CanStartOrCapture() || !IsOverlayOpen)
            {
                StopOverlay();
                return false;
            }

            StopOverlay();
            return true;
        }

        public void Dispose() => _registration.Dispose();

        private IDisposable AttachListeners(object scope)
        {
            _listenerCounts[scope] = GetListenerCount(scope) + 1;
            return new CallbackDisposable(() =>
            {
                var next = GetListenerCount(scope) - 1;
                if (next <= 0)
                {
                    _listenerCounts.Remove(scope);
                }
                else
                {
                    _listenerCounts[scope] = next;
                }
            });
        }

        private void StopOverlay()
        {
            OverlayStopCount++;
            IsOverlayOpen = false;
            _activeTargetScope = null;
        }

        private int GetListenerCount(object scope)
            => _listenerCounts.TryGetValue(scope, out var count) ? count : 0;
    }

    private sealed class SyntheticDialog(object scope, IDisposable handle, Func<int> listenerCount) : IDisposable
    {
        public object Scope { get; } = scope;
        public int ListenerCount => listenerCount();
        public void Dispose() => handle.Dispose();
    }

    private sealed class CallbackDisposable(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
