using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
        RoutedEventHandler handler = element switch
        {
            ComboBox or AutoSuggestBox => TemplateLoaded,
            Expander => ExpanderLoaded,
            _ => PanelLoaded
        };
        if ((bool)args.NewValue)
        {
            element.Loaded -= handler;
            element.Loaded += handler;
        }
        else
        {
            element.Loaded -= handler;
        }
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

    private static void ExpanderLoaded(object sender, RoutedEventArgs args) =>
        UiAsyncEventGuard.RunSafe(() => AttachExpander((Expander)sender), "DropdownGlass.ExpanderLoaded");

    private static void AttachExpander(Expander expander)
    {
        if (!GetEnabled(expander) || expander.Resources.ContainsKey("ExpanderHeaderBackground"))
            return;
        if (VisualTreeHelper.GetChildrenCount(expander) == 0)
            expander.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(expander) == 0 ||
            VisualTreeHelper.GetChild(expander, 0) is not Grid root ||
            root.FindName("ExpanderHeader") is not ToggleButton header)
            return;

        // WinUI 3's stock ExpanderHeader template binds ToggleButtonGrid.BorderBrush to
        // ExpanderHeaderBorderBrush (and overwrites it on every CommonStates transition),
        // ignoring ToggleButton.BorderBrush. Overlay a non-hit-testable rim across both
        // rows like ModelTestPresentation.ResultGlassEdge so the upper-left highlight stays
        // continuous across header and expanded content in every interaction state.
        var rim = root.Children.OfType<Border>().FirstOrDefault(b => b.Name == "DropdownGlassEdge");
        if (rim is null)
        {
            rim = new Border
            {
                Name = "DropdownGlassEdge",
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                CornerRadius = expander.CornerRadius,
                BorderThickness = new Thickness(1)
            };
            AutomationProperties.SetAccessibilityView(rim, AccessibilityView.Raw);
            Grid.SetRowSpan(rim, 2);
            root.Children.Add(rim);
        }

        var manageContentBackground = expander.ReadLocalValue(Control.BackgroundProperty) == DependencyProperty.UnsetValue;
        Storyboard? overlay = null;
        bool light = false, allowed = false;
        var cornerRadiusToken = expander.RegisterPropertyChangedCallback(Control.CornerRadiusProperty,
            (_, _) => rim.CornerRadius = expander.CornerRadius);
        var watcher = WindowBackdropCoordinator.WatchAppearance(expander, expander.XamlRoot, (isLight, highContrast, transparent) =>
        {
            light = isLight;
            allowed = !highContrast && transparent;
            Apply();
        });
        PreferencesChanged += Refresh;
        expander.Unloaded += Detach;

        void Clear()
        {
            overlay?.Stop();
            overlay = null;
            rim.Visibility = Visibility.Collapsed;
            rim.BorderBrush = null;
        }

        void Refresh() => UiAsyncEventGuard.RunSafe(Apply, "DropdownGlass.ExpanderPreferences");
        void Apply()
        {
            Clear();
            if (!GetEnabled(expander) || !allowed || _preferences.Style != WindowMaterialStyle.LiquidGlass)
                return;
            if (expander.Resources.ContainsKey("ExpanderHeaderBackground"))
                return;

            // Expander is an in-page flow control, not a floating popup: reuse
            // MaterialSurface's translucent in-page glass tint instead of heavy popup acrylic.
            var fillColor = light
                ? Color.FromArgb(64, 255, 255, 255)
                : Color.FromArgb(60, 24, 24, 24);
            var fill = new SolidColorBrush(fillColor);

            // Discrete zero-duration overrides preserve ThemeResource expressions
            // so stopping restores the current native theme, Mica, or high-contrast brushes.
            overlay = new Storyboard();
            overlay.Children.Add(Override(header, "Background", fill));
            if (manageContentBackground)
            {
                overlay.Children.Add(Override(expander, "Background", new SolidColorBrush(fillColor)));
                // Hide the separate content border while the unified rim draws the full perimeter.
                overlay.Children.Add(Override(expander, "BorderBrush", new SolidColorBrush(Colors.Transparent)));
            }
            overlay.Begin();

            rim.CornerRadius = expander.CornerRadius;
            rim.BorderBrush = LiquidGlassLighting.CreateXamlBrush(light, LiquidGlassLightLayer.Edge);
            rim.Visibility = Visibility.Visible;
        }

        void Detach(object sender, RoutedEventArgs args)
        {
            expander.Unloaded -= Detach;
            PreferencesChanged -= Refresh;
            expander.UnregisterPropertyChangedCallback(Control.CornerRadiusProperty, cornerRadiusToken);
            UiAsyncEventGuard.RunSafe(() =>
            {
                try { watcher.Dispose(); }
                finally
                {
                    Clear();
                    root.Children.Remove(rim);
                }
            }, "DropdownGlass.ExpanderUnloaded");
        }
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
            if (!allowed) return;

            var glass = _preferences.Style == WindowMaterialStyle.LiquidGlass;
            var spec = DialogAppearancePolicy.Resolve(new(WindowMaterialStyle.LiquidGlass, _preferences.Mode, light, false, true));
            // Acrylic blurs the backdrop without fading the menu's controls.
            var fill = new AcrylicBrush
            {
                TintColor = Color.FromArgb(spec.TintA, spec.TintR, spec.TintG, spec.TintB),
                TintOpacity = spec.TintOpacity + (glass ? 0.05 : 0.10),
                TintLuminosityOpacity = spec.LuminosityOpacity <= 0.0 ? 0.0 : Math.Min(1.0, spec.LuminosityOpacity + 0.06),
                FallbackColor = Color.FromArgb(255, spec.FallbackR, spec.FallbackG, spec.FallbackB)
            };

            // A discrete, zero-time override preserves the underlying ThemeResource
            // expressions. Stopping it restores the *current* native theme, not a snapshot.
            overlay = new Storyboard();
            overlay.Children.Add(Override(panel, "Background", fill));
            if (glass)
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
