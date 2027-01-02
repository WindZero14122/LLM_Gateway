using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LLMGateway.App;

// Carries the effective per-dialog material to result cards appended after ShowAsync.
internal sealed class DialogCardMaterial : DependencyObject
{
    internal const int Native = 0, Dark = 1, Light = 2;
    internal static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(int), typeof(DialogCardMaterial), new PropertyMetadata(Native));
}

internal sealed class NeutralDesktopAcrylicBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        if (_controller is not null)
            return;

        DesktopAcrylicController? controller = null;
        try
        {
            controller = new DesktopAcrylicController();
            var config = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
            controller.SetSystemBackdropConfiguration(config);
            ApplyNeutralProperties(controller, config, xamlRoot);
            controller.AddSystemBackdropTarget(connectedTarget);
            _controller = controller;
            controller = null;
        }
        finally
        {
            controller?.Dispose();
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        if (_controller is { } controller)
        {
            _controller = null;
            if (!controller.IsClosed)
                controller.RemoveSystemBackdropTarget(disconnectedTarget);
            controller.Dispose();
        }

        base.OnTargetDisconnected(disconnectedTarget);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        if (_controller is { IsClosed: false } controller)
        {
            var config = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
            controller.SetSystemBackdropConfiguration(config);
            ApplyNeutralProperties(controller, config, xamlRoot);
        }
    }

    private static void ApplyNeutralProperties(
        DesktopAcrylicController controller,
        SystemBackdropConfiguration config,
        XamlRoot? xamlRoot)
    {
        var isLight = ResolveIsLightTheme(config, xamlRoot);
        controller.TintColor = isLight
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(255, 0, 0, 0);
        controller.TintOpacity = 0.0f;
        controller.LuminosityOpacity = 0.0f;
        controller.FallbackColor = isLight
            ? Color.FromArgb(255, 245, 245, 245)
            : Color.FromArgb(255, 24, 24, 24);
    }

    private static bool ResolveIsLightTheme(SystemBackdropConfiguration config, XamlRoot? xamlRoot)
    {
        if (config.Theme == SystemBackdropTheme.Light)
            return true;
        if (config.Theme == SystemBackdropTheme.Dark)
            return false;
        if (xamlRoot?.Content is FrameworkElement root && root.ActualTheme != ElementTheme.Default)
            return root.ActualTheme == ElementTheme.Light;
        return Application.Current?.RequestedTheme == ApplicationTheme.Light;
    }
}

internal static class WindowBackdropCoordinator
{
    internal const string SharedDialogStyleKey = "GatewayContentDialogStyle";
    internal const string SharedDialogBackgroundBrushKey = "GatewayDialogBackgroundBrush";
    internal const string SharedDialogBorderBrushKey = "GatewayDialogBorderBrush";
    internal const string SharedDialogSmokeBrushKey = "GatewayDialogSmokeBrush";

    internal static Func<bool>? HighContrastOverride { get; set; }
    internal static Func<bool>? TransparencyEnabledOverride { get; set; }
    internal static void Apply(Window window, WindowEffectiveBackdropKind kind)
    {
        ArgumentNullException.ThrowIfNull(window);

        switch (kind)
        {
            case WindowEffectiveBackdropKind.HighContrastNone:
                if (window.SystemBackdrop is not null)
                    window.SystemBackdrop = null;
                return;

            case WindowEffectiveBackdropKind.DesktopAcrylic:
                if (window.SystemBackdrop is NeutralDesktopAcrylicBackdrop)
                    return;

                try
                {
                    if (DesktopAcrylicController.IsSupported())
                    {
                        window.SystemBackdrop = new NeutralDesktopAcrylicBackdrop();
                        return;
                    }
                }
                catch
                {
                    // Fall through to Mica or solid fallback on unsupported hosts.
                }

                ApplyMicaFallback(window);
                return;

            default:
                ApplyMicaFallback(window);
                return;
        }
    }

    internal static AcrylicBrush CreateWindowFrostedBackgroundBrush(bool isLightTheme)
    {
        var spec = MainWindowBackgroundPolicy.ResolveFrostedGlassCustomOverlay(isLightTheme);
        return new AcrylicBrush
        {
            TintColor = Color.FromArgb(255, spec.TintR, spec.TintG, spec.TintB),
            TintOpacity = spec.TintOpacity,
            TintLuminosityOpacity = spec.LuminosityOpacity,
            FallbackColor = Color.FromArgb(spec.FallbackA, spec.FallbackR, spec.FallbackG, spec.FallbackB)
        };
    }

    internal static AcrylicBrush CreateWindowLiquidGlassBackgroundBrush(bool isLightTheme)
    {
        var spec = MainWindowBackgroundPolicy.ResolveLiquidGlassCustomOverlay(isLightTheme);
        return new AcrylicBrush
        {
            TintColor = Color.FromArgb(255, spec.TintR, spec.TintG, spec.TintB),
            TintOpacity = spec.TintOpacity,
            TintLuminosityOpacity = spec.LuminosityOpacity,
            FallbackColor = Color.FromArgb(spec.FallbackA, spec.FallbackR, spec.FallbackG, spec.FallbackB)
        };
    }

    internal static AcrylicBrush CreateFrostedFloatingCardBrush(bool isLightTheme)
    {
        var spec = MainWindowBackgroundPolicy.ResolveFrostedCardMaterial(isLightTheme);
        return new AcrylicBrush
        {
            TintColor = isLightTheme
                ? Color.FromArgb(255, 255, 255, 255)
                : Color.FromArgb(255, 0, 0, 0),
            TintOpacity = spec.FloatingTintOpacity,
            TintLuminosityOpacity = spec.FloatingLuminosityOpacity,
            FallbackColor = isLightTheme
                ? Color.FromArgb(spec.FloatingFallbackAlpha, 245, 245, 245)
                : Color.FromArgb(spec.FloatingFallbackAlpha, 24, 24, 24)
        };
    }

    internal static AcrylicBrush CreateInAppFrostedBrush(bool isLightTheme, bool isLiquidGlass)
    {
        if (isLiquidGlass)
        {
            return new AcrylicBrush
            {
                TintColor = isLightTheme
                    ? Color.FromArgb(255, 255, 255, 255)
                    : Color.FromArgb(255, 0, 0, 0),
                TintOpacity = isLightTheme ? 0.18 : 0.16,
                TintLuminosityOpacity = 0.0,
                FallbackColor = isLightTheme
                    ? Color.FromArgb(58, 245, 245, 245)
                    : Color.FromArgb(58, 24, 24, 24)
            };
        }

        return new AcrylicBrush
        {
            TintColor = isLightTheme
                ? Color.FromArgb(255, 255, 255, 255)
                : Color.FromArgb(255, 0, 0, 0),
            TintOpacity = isLightTheme ? 0.58 : 0.56,
            TintLuminosityOpacity = 0.0,
            FallbackColor = isLightTheme
                ? Color.FromArgb(165, 245, 245, 245)
                : Color.FromArgb(165, 24, 24, 24)
        };
    }

    internal static void ApplySharedDialogAppearance(
        ContentDialog dialog,
        ResourceDictionary? appResources,
        DialogAppearanceInput input)
    {
        ArgumentNullException.ThrowIfNull(dialog);

        if (appResources is not null &&
            dialog.Style is null &&
            appResources.TryGetValue(SharedDialogStyleKey, out var rawStyle) &&
            rawStyle is Style sharedStyle)
        {
            dialog.Style = sharedStyle;
        }

        var spec = DialogAppearancePolicy.Resolve(input);
        dialog.SetValue(DialogCardMaterial.StateProperty, spec.SurfaceKind == DialogSurfaceKind.LiquidGlass
            ? (input.IsLightTheme ? DialogCardMaterial.Light : DialogCardMaterial.Dark) : DialogCardMaterial.Native);

        if (input.IsHighContrast)
        {
            // Keep WinUI HighContrast theme dictionary brushes intact.
            appResources?.Remove(SharedDialogBackgroundBrushKey);
            appResources?.Remove(SharedDialogBorderBrushKey);
            appResources?.Remove(SharedDialogSmokeBrushKey);
            dialog.Resources.Remove("ContentDialogSmokeFill");
            dialog.ClearValue(FrameworkElement.RequestedThemeProperty);
            return;
        }

        Brush backgroundBrush = spec.UseSolidSystemFallback
            ? new SolidColorBrush(Color.FromArgb(spec.FallbackA, spec.FallbackR, spec.FallbackG, spec.FallbackB))
            : new AcrylicBrush
            {
                TintColor = Color.FromArgb(spec.TintA, spec.TintR, spec.TintG, spec.TintB),
                TintOpacity = spec.TintOpacity,
                TintLuminosityOpacity = spec.LuminosityOpacity,
                FallbackColor = Color.FromArgb(spec.FallbackA, spec.FallbackR, spec.FallbackG, spec.FallbackB)
            };
        Brush borderBrush = spec.SurfaceKind == DialogSurfaceKind.LiquidGlass
            ? LiquidGlassLighting.CreateXamlBrush(input.IsLightTheme, LiquidGlassLightLayer.Edge)
            : new SolidColorBrush(Color.FromArgb(spec.BorderA, spec.BorderR, spec.BorderG, spec.BorderB));
        var smokeBrush = new SolidColorBrush(Color.FromArgb(spec.SmokeA, spec.SmokeR, spec.SmokeG, spec.SmokeB));

        if (appResources is not null)
        {
            appResources[SharedDialogBackgroundBrushKey] = backgroundBrush;
            appResources[SharedDialogBorderBrushKey] = borderBrush;
            appResources[SharedDialogSmokeBrushKey] = smokeBrush;
        }

        // WinUI's ContentDialog template looks up ContentDialogSmokeFill for the modal scrim Layer.
        dialog.Resources["ContentDialogSmokeFill"] = smokeBrush;
    }

    internal static IDisposable AttachSharedDialogAppearance(
        ContentDialog dialog,
        XamlRoot? root,
        Func<(WindowMaterialStyle MaterialStyle, MainWindowBackgroundMode BackgroundMode)> resolvePreferences)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(resolvePreferences);

        return WatchAppearance(dialog, root, (light, highContrast, transparency) =>
        {
            // The modal is hosted in a separate Popup tree. Match the owning
            // window before resolving text and material brushes.
            if (!highContrast && root?.Content is FrameworkElement owner &&
                owner.ActualTheme is ElementTheme.Light or ElementTheme.Dark &&
                dialog.RequestedTheme != owner.ActualTheme)
            {
                dialog.RequestedTheme = owner.ActualTheme;
            }

            var (materialStyle, backgroundMode) = resolvePreferences();
            ApplySharedDialogAppearance(dialog, Application.Current?.Resources,
                new DialogAppearanceInput(materialStyle, backgroundMode, light, highContrast, transparency));
        });
    }

    internal static IDisposable WatchAppearance(
        FrameworkElement surface, XamlRoot? root, Action<bool, bool, bool> apply)
    {
        var accessibilitySettings = AppearanceSettingsSubscriptions.Read<AccessibilitySettings?>(() => new(), null);
        var uiSettings = AppearanceSettingsSubscriptions.Read<UISettings?>(() => new(), null);
        var active = true;
        var host = root?.Content as FrameworkElement;
        if (ReferenceEquals(host, surface))
            host = null;

        void ApplyCurrent()
        {
            if (active)
                apply(ResolveIsLightTheme(surface, root), ReadIsHighContrast(accessibilitySettings),
                    ReadTransparencyEnabled(uiSettings));
        }

        ApplyCurrent();

        TypedEventHandler<FrameworkElement, object> themeChanged = (_, _) =>
            UiAsyncEventGuard.RunSafe(ApplyCurrent, "SurfaceAppearance.ActualThemeChanged");
        var listeners = new AppearanceSettingsSubscriptions(() =>
            surface.DispatcherQueue?.TryEnqueue(() =>
                UiAsyncEventGuard.RunSafe(ApplyCurrent, "SurfaceAppearance.SettingsChanged")));

        surface.ActualThemeChanged += themeChanged;
        if (host is not null) host.ActualThemeChanged += themeChanged;
        try
        {
            if (uiSettings is not null)
            {
                TypedEventHandler<UISettings, object> transparencyChanged = listeners.Changed;
                listeners.Listen(() => uiSettings.AdvancedEffectsEnabledChanged += transparencyChanged,
                    () => uiSettings.AdvancedEffectsEnabledChanged -= transparencyChanged);
            }
            if (accessibilitySettings is not null)
            {
                TypedEventHandler<AccessibilitySettings, object> highContrastChanged = listeners.Changed;
                listeners.Listen(() => accessibilitySettings.HighContrastChanged += highContrastChanged,
                    () => accessibilitySettings.HighContrastChanged -= highContrastChanged);
            }
            return new Subscription(Detach);
        }
        catch
        {
            Detach();
            throw;
        }

        void Detach()
        {
            active = false;
            try { listeners.Dispose(); }
            finally
            {
                surface.ActualThemeChanged -= themeChanged;
                if (host is not null) host.ActualThemeChanged -= themeChanged;
            }
        }
    }

    private static bool ResolveIsLightTheme(FrameworkElement surface, XamlRoot? root)
    {
        var theme = root?.Content is FrameworkElement rootElement && rootElement.ActualTheme != ElementTheme.Default
            ? rootElement.ActualTheme : surface.ActualTheme;
        if (theme == ElementTheme.Default && Application.Current is not null)
            return Application.Current.RequestedTheme == ApplicationTheme.Light;
        return theme == ElementTheme.Light;
    }

    private static bool ReadIsHighContrast(AccessibilitySettings? settings)
    {
        if (HighContrastOverride is { } overrideReader)
        {
            try { return overrideReader(); }
            catch { }
        }

        // If contrast cannot be queried, leave native system theme brushes intact.
        return settings is null || AppearanceSettingsSubscriptions.Read(() => settings.HighContrast, true);
    }

    private static bool ReadTransparencyEnabled(UISettings? settings)
    {
        if (TransparencyEnabledOverride is { } overrideReader)
        {
            try { return overrideReader(); }
            catch { }
        }

        return settings is not null && AppearanceSettingsSubscriptions.Read(() => settings.AdvancedEffectsEnabled, false);
    }

    private sealed class Subscription(Action detach) : IDisposable
    {
        private Action? _detach = detach;
        public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
    }

    private static void ApplyMicaFallback(Window window)
    {
        if (window.SystemBackdrop is MicaBackdrop)
            return;

        try
        {
            window.SystemBackdrop = MicaController.IsSupported()
                ? new MicaBackdrop { Kind = MicaKind.Base }
                : null;
        }
        catch
        {
            window.SystemBackdrop = null;
        }
    }
}
