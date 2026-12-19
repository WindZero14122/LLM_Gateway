using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LLMGateway.App;

/// <summary>Applies the saved app theme to one XAML root without changing Windows.</summary>
internal sealed class WindowThemeBinding : IDisposable
{
    private readonly FrameworkElement _root;
    private readonly MainWindowBackgroundSettings _preferences;
    private readonly DispatcherQueue _dispatcher;
    private readonly UISettings? _systemColors;
    private readonly AccessibilitySettings? _accessibility;
    private readonly AppearanceSettingsSubscriptions _subscriptions;
    private bool _disposed;

    internal WindowThemeBinding(FrameworkElement root, MainWindowBackgroundSettings preferences)
    {
        _root = root;
        _preferences = preferences;
        _dispatcher = root.DispatcherQueue;
        _systemColors = AppearanceSettingsSubscriptions.Read<UISettings?>(() => new(), null);
        _accessibility = AppearanceSettingsSubscriptions.Read<AccessibilitySettings?>(() => new(), null);
        _subscriptions = new AppearanceSettingsSubscriptions(QueueRefresh);

        if (_systemColors is { } colors)
        {
            TypedEventHandler<UISettings, object> colorChanged = _subscriptions.Changed;
            _subscriptions.Listen(() => colors.ColorValuesChanged += colorChanged,
                () => colors.ColorValuesChanged -= colorChanged);
        }

        if (_accessibility is { } accessibility)
        {
            TypedEventHandler<AccessibilitySettings, object> contrastChanged = _subscriptions.Changed;
            _subscriptions.Listen(() => accessibility.HighContrastChanged += contrastChanged,
                () => accessibility.HighContrastChanged -= contrastChanged);
        }

        _preferences.Changed += QueueRefresh;
        Refresh();
    }

    private void QueueRefresh()
    {
        if (_dispatcher.HasThreadAccess)
            UiAsyncEventGuard.RunSafe(Refresh, "WindowTheme.Refresh");
        else
            _dispatcher.TryEnqueue(() => UiAsyncEventGuard.RunSafe(Refresh, "WindowTheme.Refresh"));
    }

    private void Refresh()
    {
        if (_disposed)
            return;

        var highContrast = _accessibility is { } accessibility &&
            AppearanceSettingsSubscriptions.Read(() => accessibility.HighContrast, false);
        bool? systemIsDark = null;
        var preference = _preferences.Theme;
        if (!highContrast && preference == WindowThemeMode.System && _systemColors is { } colors)
        {
            var foreground = AppearanceSettingsSubscriptions.Read<Color?>(
                () => colors.GetColorValue(UIColorType.Foreground), null);
            if (foreground is { } value)
                systemIsDark = MainWindowBackgroundPolicy.IsLightWindowsForeground(value.R, value.G, value.B);
        }

        var requested = MainWindowBackgroundPolicy.ResolveTheme(preference, highContrast, systemIsDark) switch
        {
            WindowThemeMode.Light => ElementTheme.Light,
            WindowThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        if (_root.RequestedTheme != requested)
            _root.RequestedTheme = requested;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _preferences.Changed -= QueueRefresh;
        _subscriptions.Dispose();
    }
}
