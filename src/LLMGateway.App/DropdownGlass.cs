using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LLMGateway.App;

/// <summary>Opt in through the stock control styles, without retemplating the controls or their items.</summary>
public sealed class DropdownGlass : DependencyObject
{
    private static (WindowMaterialStyle Style, MainWindowBackgroundMode Mode) _preferences;
    private static event Action? PreferencesChanged;

    internal static void SetPreferences(WindowMaterialStyle style, MainWindowBackgroundMode mode)
    {
        if (_preferences == (style, mode)) return;
        _preferences = (style, mode);
        PreferencesChanged?.Invoke();
    }

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(DropdownGlass), new PropertyMetadata(false, EnabledChanged));

    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);

    private static void EnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FrameworkElement element) return;
        RoutedEventHandler handler = element is ComboBox or AutoSuggestBox ? TemplateLoaded : PanelLoaded;
        if ((bool)args.NewValue) element.Loaded += handler;
        else element.Loaded -= handler;
    }

    private static void TemplateLoaded(object sender, RoutedEventArgs args)
    {
        // Framework popup content has its own visual tree. Bind only to the named
        // template part; a changed or custom template retains its native surface.
        var owner = (FrameworkElement)sender;
        if (VisualTreeHelper.GetChildrenCount(owner) == 0 ||
            VisualTreeHelper.GetChild(owner, 0) is not FrameworkElement root ||
            root.FindName(owner is ComboBox ? "PopupBorder" : "SuggestionsContainer") is not Border panel)
            return;
        panel.Loaded -= PanelLoaded;
        panel.Loaded += PanelLoaded;
    }

    private static void PanelLoaded(object sender, RoutedEventArgs args) =>
        UiAsyncEventGuard.RunSafe(() => Attach((FrameworkElement)sender), "DropdownGlass.Loaded");

    private static void Attach(FrameworkElement panel)
    {
        Storyboard? overlay = null;
        bool light = false, allowed = false;
        var watcher = WindowBackdropCoordinator.WatchAppearance(panel, panel.XamlRoot, (isLight, highContrast, transparent) =>
        {
            light = isLight;
            allowed = !highContrast && transparent;
            Apply();
        });
        PreferencesChanged += Refresh;
        panel.Unloaded += Detach;

        void Refresh() => UiAsyncEventGuard.RunSafe(Apply, "DropdownGlass.Preferences");
        void Apply()
        {
            overlay?.Stop();
            overlay = null;
            if (!allowed || _preferences.Style != WindowMaterialStyle.LiquidGlass) return;

            var spec = DialogAppearancePolicy.Resolve(new(_preferences.Style, _preferences.Mode, light, false, true));
            // Unlike a dialog, a dropdown has no backing scrim; retain more tint.
            var fill = new AcrylicBrush
            {
                TintColor = Color.FromArgb(spec.TintA, spec.TintR, spec.TintG, spec.TintB),
                TintOpacity = spec.TintOpacity + 0.12,
                TintLuminosityOpacity = spec.LuminosityOpacity + 0.12,
                FallbackColor = Color.FromArgb(236, spec.FallbackR, spec.FallbackG, spec.FallbackB)
            };

            // A discrete, zero-time override preserves the underlying ThemeResource
            // expressions. Stopping it restores the *current* native theme, not a snapshot.
            overlay = new Storyboard();
            overlay.Children.Add(Override(panel, "Background", fill));
            overlay.Children.Add(Override(panel, "BorderBrush",
                LiquidGlassLighting.CreateXamlBrush(light, LiquidGlassLightLayer.Edge)));
            overlay.Begin();
        }

        void Detach(object sender, RoutedEventArgs args)
        {
            panel.Unloaded -= Detach;
            PreferencesChanged -= Refresh;
            UiAsyncEventGuard.RunSafe(() =>
            {
                try { watcher.Dispose(); }
                finally { overlay?.Stop(); }
            }, "DropdownGlass.Unloaded");
        }
    }

    private static ObjectAnimationUsingKeyFrames Override(FrameworkElement target, string property, Brush brush)
    {
        var animation = new ObjectAnimationUsingKeyFrames { Duration = TimeSpan.Zero };
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame { KeyTime = TimeSpan.Zero, Value = brush });
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }
}
