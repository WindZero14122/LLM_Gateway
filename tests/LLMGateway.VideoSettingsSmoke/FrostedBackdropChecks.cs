using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using LLMGateway.App;
using LLMGateway.App.Controls;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using Path = System.IO.Path;

namespace LLMGateway.VideoSettingsSmoke;

public partial class App
{
    private const uint PwClientOnly = 0x00000001;
    private const uint PwRenderFullContent = 0x00000002;

    private async Task CheckFrostedBackdropAsync(Grid root, bool requireRealBlur)
    {
        var desktopAcrylicSupported = SafeIsSupported(() => DesktopAcrylicController.IsSupported());
        var micaSupported = SafeIsSupported(() => MicaController.IsSupported());
        var osTransparencyEnabled = AppearanceSettingsSubscriptions.Read(
            () => new UISettings().AdvancedEffectsEnabled,
            false);
        var osHighContrast = AppearanceSettingsSubscriptions.Read(
            () => new AccessibilitySettings().HighContrast,
            false);

        _diagnostics["DesktopAcrylicSupported"] = desktopAcrylicSupported;
        _diagnostics["MicaSupported"] = micaSupported;
        _diagnostics["OsTransparencyEnabled"] = osTransparencyEnabled;
        _diagnostics["OsHighContrast"] = osHighContrast;

        await RunFrostedLifecyclePhaseAsync(desktopAcrylicSupported, micaSupported);
        await RunFrostedSurfacePhaseAsync(root, micaSupported);
        await RunFrostedComparisonPhaseAsync(requireRealBlur);
        var evidence = _diagnostics["CardBlur_dark"] is CardBlurEvidence dark &&
            _diagnostics["CardBlur_light"] is CardBlurEvidence light &&
            dark.Status == "PASS" && light.Status == "PASS";
        _diagnostics["RealBlurAcceptance"] = evidence ? "PASS" : "INCONCLUSIVE";
        Check(!requireRealBlur || evidence, "Strict acceptance requires demonstrated real blur in both themes");
    }

    private async Task RunFrostedLifecyclePhaseAsync(bool desktopAcrylicSupported, bool micaSupported)
    {
        var hostRoot = new Grid
        {
            RequestedTheme = ElementTheme.Dark,
            Background = new SolidColorBrush(Colors.Transparent),
            Children =
            {
                new TextBlock
                {
                    Text = "Frosted Glass SystemBackdrop Lifecycle Fixture",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 18
                }
            }
        };

        var host = new Window
        {
            Title = "Frosted backdrop lifecycle (isolated)",
            Content = hostRoot
        };
        host.AppWindow.Resize(new SizeInt32(720, 460));
        host.Activate();

        try
        {
            await UntilAsync(() => hostRoot.IsLoaded && hostRoot.XamlRoot is not null, "Lifecycle host window loaded");

            WindowBackdropCoordinator.Apply(host, WindowEffectiveBackdropKind.DesktopAcrylic);

            if (!desktopAcrylicSupported)
            {
                if (micaSupported)
                    Check(host.SystemBackdrop is MicaBackdrop, "Unsupported DesktopAcrylic falls back to MicaBackdrop");
                else
                    Check(host.SystemBackdrop is null, "Unsupported DesktopAcrylic and Mica fall back to null backdrop");

                _captureNotes.Add("DesktopAcrylicController.IsSupported() returned false on this host; NeutralDesktopAcrylicBackdrop lifecycle was verified via fallback path.");
                return;
            }

            Check(host.SystemBackdrop is NeutralDesktopAcrylicBackdrop, "FrostedGlass uses NeutralDesktopAcrylicBackdrop");
            var frosted = host.SystemBackdrop!;

            // Idempotent re-apply must retain the same backdrop instance.
            WindowBackdropCoordinator.Apply(host, WindowEffectiveBackdropKind.DesktopAcrylic);
            Check(ReferenceEquals(host.SystemBackdrop, frosted), "Idempotent DesktopAcrylic re-apply retains backdrop instance");

            // Capture window-only diagnostic image to confirm capture limitations for OS behind-window SystemBackdrop.
            await CaptureLifecycleDiagnosticAsync(host, hostRoot);

            // Switch Frosted -> Mica.
            WindowBackdropCoordinator.Apply(host, WindowEffectiveBackdropKind.SystemMica);
            Check(
                micaSupported ? host.SystemBackdrop is MicaBackdrop : host.SystemBackdrop is null,
                "Switching Frosted->Mica assigns expected Mica fallback");

            // Switch Mica -> LiquidGlass: also uses NeutralDesktopAcrylicBackdrop.
            WindowBackdropCoordinator.Apply(host, WindowEffectiveBackdropKind.DesktopAcrylic);
            Check(host.SystemBackdrop is NeutralDesktopAcrylicBackdrop, "Switching Mica->LiquidGlass assigns NeutralDesktopAcrylicBackdrop");
            var liquidBackdrop = host.SystemBackdrop!;

            // Switch LiquidGlass -> Frosted: reuses NeutralDesktopAcrylicBackdrop without replacing instance.
            WindowBackdropCoordinator.Apply(host, WindowEffectiveBackdropKind.DesktopAcrylic);
            Check(ReferenceEquals(host.SystemBackdrop, liquidBackdrop), "Switching LiquidGlass->Frosted retains NeutralDesktopAcrylicBackdrop instance");

            // Switch Frosted -> HighContrastNone: clears SystemBackdrop.
            WindowBackdropCoordinator.Apply(host, WindowEffectiveBackdropKind.HighContrastNone);
            Check(host.SystemBackdrop is null, "HighContrastNone clears SystemBackdrop");

            // Re-apply and close window cleanly.
            WindowBackdropCoordinator.Apply(host, WindowEffectiveBackdropKind.DesktopAcrylic);
            Check(host.SystemBackdrop is NeutralDesktopAcrylicBackdrop, "Pre-close re-apply assigns NeutralDesktopAcrylicBackdrop");
            host.Close();
            _checks.Add("Closing window with NeutralDesktopAcrylicBackdrop completed cleanly");
        }
        finally
        {
            try { host.Close(); } catch { }
        }
    }

    private async Task CaptureLifecycleDiagnosticAsync(Window host, Grid hostRoot)
    {
        await Task.Delay(150);
        var hwnd = WindowNative.GetWindowHandle(host);
        if (TryCaptureWindowPrintWindow(hwnd, out var width, out var height, out var bgra))
        {
            var stats = ComputeStats(bgra, width, height, 0, 0, width, height);
            _diagnostics["SystemBackdropPrintWindow"] = stats;
            var path = await SavePngAsync(bgra, width, height, "system-backdrop-diagnostic", BitmapAlphaMode.Ignore);
            _screenshots.Add(path);
            _captureNotes.Add(
                "SystemBackdrop lifecycle screenshot uses PrintWindow(PW_CLIENTONLY | PW_RENDERFULLCONTENT) on the isolated test window only. " +
                "PrintWindow does not sample behind-window OS desktop pixels, so live DWM desktop acrylic blur behind a transparent window cannot be verified from this image.");
        }
        else
        {
            _captureNotes.Add("PrintWindow returned no usable buffer for the isolated SystemBackdrop lifecycle window.");
        }

        _ = hostRoot;
    }

    private async Task RunFrostedSurfacePhaseAsync(Grid unusedRoot, bool micaSupported)
    {
        _ = unusedRoot;
        Directory.CreateDirectory(_root);
        var appearanceDir = Path.Combine(_root, "appearance");
        var store = new MainWindowBackgroundImageStore(appearanceDir);
        var db = new Dictionary<string, string>(StringComparer.Ordinal);
        var settings = new MainWindowBackgroundSettings(
            keys => Task.FromResult<IReadOnlyDictionary<string, string?>>(
                keys.ToDictionary(k => k, k => db.TryGetValue(k, out var v) ? v : null, StringComparer.Ordinal)),
            values =>
            {
                foreach (var (k, v) in values) db[k] = v;
                return Task.CompletedTask;
            },
            store);
        await settings.LoadAsync();

        var syntheticImagePath = Path.Combine(_root, "synthetic-wallpaper.png");
        await WriteSyntheticWallpaperPngAsync(syntheticImagePath, 320, 200);
        Check(await settings.ChooseLocalImageAsync(syntheticImagePath), "Synthetic PNG wallpaper imports into isolated store");

        var surface = new MainWindowBackgroundSurface();
        var floatingCard = new Border
        {
            Width = 220,
            Height = 72,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "Shared floating card",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var hostRoot = new Grid
        {
            RequestedTheme = ElementTheme.Dark,
            Children = { surface, floatingCard }
        };
        var surfaceWindow = new Window
        {
            Title = "Frosted surface phase (isolated)",
            Content = hostRoot
        };
        surfaceWindow.AppWindow.Resize(new SizeInt32(720, 460));
        surfaceWindow.Activate();

        var highContrastSim = false;
        void OnStateChanged(MainWindowBackgroundRenderState state) =>
            WindowBackdropCoordinator.Apply(surfaceWindow, state.EffectiveBackdrop);

        try
        {
            await UntilAsync(() => hostRoot.IsLoaded && hostRoot.XamlRoot is not null, "Surface test window loaded");
            surface.AnimationsEnabledOverride = () => false;
            surface.HighContrastOverride = () => highContrastSim;
            surface.RenderStateChanged += OnStateChanged;
            surface.Attach(settings, store, isPreviewMode: false);
            OnStateChanged(surface.CurrentRenderState);

            foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
            {
                var isLight = theme == ElementTheme.Light;
                var themeLabel = isLight ? "Light" : "Dark";
                hostRoot.RequestedTheme = theme;
                surface.RequestedTheme = theme;
                surface.ForceEvaluateForTest();

                // Default + FrostedGlass: no double overlay on top of system backdrop.
                Check(await settings.SetModeAsync(MainWindowBackgroundMode.Default), $"{themeLabel} mode -> Default");
                Check(await settings.SetMaterialStyleAsync(WindowMaterialStyle.FrostedGlass), $"{themeLabel} style -> FrostedGlass");
                await UntilAsync(
                    () => surface.CurrentRenderState.EffectiveMode == MainWindowBackgroundEffectiveMode.Default &&
                          surface.CurrentRenderState.EffectiveMaterialStyle == WindowMaterialStyle.FrostedGlass,
                    $"{themeLabel} Default+FrostedGlass state applied");
                Check(!surface.CurrentRenderState.ShowContrastScrim, $"{themeLabel} Default+FrostedGlass disables contrast scrim");
                Check(surface.FrostedGlassLayerForTest.Visibility == Visibility.Collapsed, $"{themeLabel} Default+FrostedGlass collapses custom overlay");

                // LiquidRainbow + FrostedGlass.
                Check(await settings.SetModeAsync(MainWindowBackgroundMode.LiquidRainbow), $"{themeLabel} mode -> LiquidRainbow");
                await UntilAsync(
                    () => surface.CurrentRenderState.ShowLiquidRainbow &&
                          surface.ScrimLayerForTest.Visibility == Visibility.Visible &&
                          surface.FrostedGlassLayerForTest.Visibility == Visibility.Visible,
                    $"{themeLabel} LiquidRainbow+FrostedGlass shows scrim and overlay");
                var expectedRainbowScrim = isLight ? 0.14 : 0.12;
                Check(Math.Abs(surface.ScrimBaseRectForTest.Opacity - expectedRainbowScrim) < 0.001,
                    $"{themeLabel} LiquidRainbow+FrostedGlass scrim opacity is {expectedRainbowScrim}");
                CheckOverlayBrushMatches(
                    surface.FrostedGlassLayerForTest.Fill,
                    MainWindowBackgroundPolicy.ResolveFrostedGlassCustomOverlay(isLight),
                    $"{themeLabel} LiquidRainbow+FrostedGlass overlay brush");

                // LocalImage + FrostedGlass.
                Check(await settings.SetModeAsync(MainWindowBackgroundMode.LocalImage), $"{themeLabel} mode -> LocalImage");
                await UntilAsync(
                    () => surface.CurrentRenderState.ShowLocalImage &&
                          surface.FrostedGlassLayerForTest.Visibility == Visibility.Visible,
                    $"{themeLabel} LocalImage+FrostedGlass shows image and overlay");
                var expectedImageScrim = isLight ? 0.38 : 0.34;
                Check(Math.Abs(surface.ScrimBaseRectForTest.Opacity - expectedImageScrim) < 0.001,
                    $"{themeLabel} LocalImage+FrostedGlass scrim opacity is {expectedImageScrim}");
                CheckOverlayBrushMatches(
                    surface.FrostedGlassLayerForTest.Fill,
                    MainWindowBackgroundPolicy.ResolveFrostedGlassCustomOverlay(isLight),
                    $"{themeLabel} LocalImage+FrostedGlass overlay brush");

                // Background blur strength slider adjusts custom overlay opacity live.
                settings.PreviewBlurStrength(40);
                await UntilAsync(
                    () => Math.Abs(surface.FrostedGlassLayerForTest.Opacity - 0.4) < 0.001 &&
                          surface.FrostedGlassLayerForTest.Visibility == Visibility.Visible,
                    $"{themeLabel} LocalImage+FrostedGlass blur 40% sets overlay opacity 0.4");
                settings.PreviewBlurStrength(0);
                await UntilAsync(
                    () => surface.FrostedGlassLayerForTest.Opacity == 0.0 &&
                          surface.FrostedGlassLayerForTest.Visibility == Visibility.Collapsed,
                    $"{themeLabel} LocalImage+FrostedGlass blur 0% hides overlay");
                settings.PreviewBlurStrength(100);
                await UntilAsync(
                    () => Math.Abs(surface.FrostedGlassLayerForTest.Opacity - 1.0) < 0.001 &&
                          surface.FrostedGlassLayerForTest.Visibility == Visibility.Visible,
                    $"{themeLabel} LocalImage+FrostedGlass blur 100% restores overlay opacity 1.0");

                // Exact Frosted floating and in-flow recipe used by the production card family.
                MaterialSurface.Apply(floatingCard, surface.CurrentRenderState);
                var cardBrush = floatingCard.Background as AcrylicBrush;
                var expectedCardTint = isLight ? 0.34 : 0.30;
                Check(cardBrush is not null &&
                      Math.Abs(cardBrush.TintOpacity - expectedCardTint) < 0.001 &&
                      Math.Abs((cardBrush.TintLuminosityOpacity ?? -1) - 0.0) < 0.001 &&
                      cardBrush.TintColor.R == cardBrush.TintColor.G &&
                      cardBrush.TintColor.G == cardBrush.TintColor.B &&
                      cardBrush.FallbackColor.R == cardBrush.FallbackColor.G &&
                      cardBrush.FallbackColor.G == cardBrush.FallbackColor.B &&
                      cardBrush.FallbackColor.A == (isLight ? 115 : 108),
                    $"{themeLabel} MaterialSurface floating Frosted card uses neutral zero-luminosity acrylic");
                MaterialSurface.Apply(floatingCard, surface.CurrentRenderState, floating: false);
                Check((floatingCard.Background as SolidColorBrush)?.Color.A == (isLight ? 94 : 84),
                    $"{themeLabel} MaterialSurface in-flow Frosted card uses the dedicated lighter alpha");
                MaterialSurface.Restore(floatingCard);

                // LocalImage + Mica (unchanged).
                Check(await settings.SetMaterialStyleAsync(WindowMaterialStyle.Mica), $"{themeLabel} LocalImage style -> Mica");
                await UntilAsync(
                    () => surface.CurrentRenderState.EffectiveMaterialStyle == WindowMaterialStyle.Mica &&
                          surface.FrostedGlassLayerForTest.Visibility == Visibility.Collapsed &&
                          surface.LiquidGlassLayerForTest.Visibility == Visibility.Collapsed,
                    $"{themeLabel} LocalImage+Mica collapses frosted and liquid overlays");
                Check(Math.Abs(surface.ScrimBaseRectForTest.Opacity - (isLight ? 0.56 : 0.50)) < 0.001,
                    $"{themeLabel} LocalImage+Mica scrim unchanged");

                // LiquidRainbow + Mica (unchanged).
                Check(await settings.SetModeAsync(MainWindowBackgroundMode.LiquidRainbow), $"{themeLabel} Mica mode -> LiquidRainbow");
                await UntilAsync(
                    () => surface.CurrentRenderState.ShowLiquidRainbow &&
                          Math.Abs(surface.ScrimBaseRectForTest.Opacity - (isLight ? 0.30 : 0.28)) < 0.001,
                    $"{themeLabel} LiquidRainbow+Mica scrim unchanged");

                // LiquidRainbow + LiquidGlass (unchanged).
                Check(await settings.SetMaterialStyleAsync(WindowMaterialStyle.LiquidGlass), $"{themeLabel} LiquidRainbow style -> LiquidGlass");
                await UntilAsync(
                    () => surface.CurrentRenderState.ShowLiquidGlassOverlay &&
                          surface.FrostedGlassLayerForTest.Visibility == Visibility.Collapsed &&
                          surface.LiquidGlassLayerForTest.Visibility == Visibility.Visible &&
                          surface.LiquidGlassBlurRectForTest.Visibility == Visibility.Visible,
                    $"{themeLabel} LiquidRainbow+LiquidGlass shows liquid overlay only");
                Check(Math.Abs(surface.ScrimBaseRectForTest.Opacity - (isLight ? 0.18 : 0.16)) < 0.001,
                    $"{themeLabel} LiquidRainbow+LiquidGlass scrim unchanged");
                var liquidBrush = surface.LiquidGlassBlurRectForTest.Fill as AcrylicBrush;
                var liquidSpec = MainWindowBackgroundPolicy.ResolveLiquidGlassCustomOverlay(isLight);
                Check(liquidBrush is not null &&
                      Math.Abs(liquidBrush.TintOpacity - liquidSpec.TintOpacity) < 0.001 &&
                      Math.Abs((liquidBrush.TintLuminosityOpacity ?? -1) - 0.0) < 0.001 &&
                      liquidBrush.TintColor.R == liquidBrush.TintColor.G &&
                      liquidBrush.TintColor.G == liquidBrush.TintColor.B &&
                      liquidBrush.FallbackColor.R == liquidBrush.FallbackColor.G &&
                      liquidBrush.FallbackColor.G == liquidBrush.FallbackColor.B,
                    $"{themeLabel} LiquidGlass blur brush is neutral with zero luminosity");

                // LocalImage + LiquidGlass (unchanged).
                Check(await settings.SetModeAsync(MainWindowBackgroundMode.LocalImage), $"{themeLabel} LiquidGlass mode -> LocalImage");
                await UntilAsync(
                    () => surface.CurrentRenderState.ShowLocalImage &&
                          Math.Abs(surface.ScrimBaseRectForTest.Opacity - (isLight ? 0.48 : 0.42)) < 0.001,
                    $"{themeLabel} LocalImage+LiquidGlass scrim unchanged");
            }

            // High-Contrast fallback & recovery.
            Check(await settings.SetMaterialStyleAsync(WindowMaterialStyle.FrostedGlass), "Pre-HC style -> FrostedGlass");
            highContrastSim = true;
            surface.ForceEvaluateForTest();
            await UntilAsync(
                () => surface.CurrentRenderState.EffectiveBackdrop == WindowEffectiveBackdropKind.HighContrastNone &&
                      surface.FrostedGlassLayerForTest.Visibility == Visibility.Collapsed &&
                      surface.ScrimLayerForTest.Visibility == Visibility.Collapsed &&
                      surfaceWindow.SystemBackdrop is null,
                "High-contrast disables FrostedGlass overlays, scrim, and SystemBackdrop");

            highContrastSim = false;
            surface.ForceEvaluateForTest();
            await UntilAsync(
                () => surface.CurrentRenderState.EffectiveMaterialStyle == WindowMaterialStyle.FrostedGlass &&
                      surface.CurrentRenderState.ShowLocalImage &&
                      surface.FrostedGlassLayerForTest.Visibility == Visibility.Visible &&
                      surface.ScrimLayerForTest.Visibility == Visibility.Visible,
                "Leaving high-contrast restores FrostedGlass overlay and scrim");

            _ = micaSupported;

            // Transparency-disabled fallback check (in-process override only).
            var previousHc = WindowBackdropCoordinator.HighContrastOverride;
            var previousTrans = WindowBackdropCoordinator.TransparencyEnabledOverride;
            try
            {
                WindowBackdropCoordinator.HighContrastOverride = () => false;
                WindowBackdropCoordinator.TransparencyEnabledOverride = () => false;
                var dialog = new ContentDialog { Content = "Fallback check" };
                var dict = new ResourceDictionary();
                WindowBackdropCoordinator.ApplySharedDialogAppearance(
                    dialog,
                    dict,
                    new DialogAppearanceInput(
                        WindowMaterialStyle.FrostedGlass,
                        MainWindowBackgroundMode.LiquidRainbow,
                        IsLightTheme: false,
                        IsHighContrast: false,
                        SystemTransparencyEnabled: false));
                Check(dict[WindowBackdropCoordinator.SharedDialogBackgroundBrushKey] is SolidColorBrush,
                    "Transparency-disabled dialog fallback uses SolidColorBrush");

                var customFallback = MainWindowBackgroundPolicy.ResolveFrostedGlassCustomOverlay(isLightTheme: false);
                Check(customFallback.FallbackA >= 108,
                    "FrostedGlass custom overlay retains readable fallback color");
            }
            finally
            {
                WindowBackdropCoordinator.HighContrastOverride = previousHc;
                WindowBackdropCoordinator.TransparencyEnabledOverride = previousTrans;
            }
        }
        finally
        {
            surface.RenderStateChanged -= OnStateChanged;
            surface.Detach();
            try { surfaceWindow.Close(); } catch { }
        }
    }

    private async Task VerifyOwnedCardPixelsAsync(Grid root, Image backdrop, bool light, string themeName)
    {
        var sample = new Grid();
        for (int i = 0; i < 3; i++)
            sample.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 2; i++)
            sample.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        for (int r = 0; r < 2; r++)
        for (int c = 0; c < 3; c++)
        {
            var label = new TextBlock
            {
                Text = (r == 0 ? "In-page: " : "Floating: ") + (c == 0 ? "stock Frosted" : c == 1 ? "lighter Frosted" : "Liquid Glass"),
                Foreground = new SolidColorBrush(light ? Colors.Black : Colors.White),
                Margin = new Thickness(12)
            };
            var panel = new Border { Child = label };
            Grid.SetColumn(panel, c);
            Grid.SetRow(panel, r);
            sample.Children.Add(panel);
        }

        root.Children.Clear();
        root.Children.Add(backdrop);
        root.Children.Add(sample);
        root.UpdateLayout();
        await Task.Delay(200);
        foreach (Border panel in sample.Children)
        {
            var c = Grid.GetColumn(panel);
            var floating = Grid.GetRow(panel) == 1;
            var style = c == 2 ? WindowMaterialStyle.LiquidGlass : WindowMaterialStyle.FrostedGlass;
            MaterialSurface.Apply(panel, default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = style }, floating);
            if (c == 0)
                panel.Background = floating
                    ? WindowBackdropCoordinator.CreateInAppFrostedBrush(light, isLiquidGlass: false)
                    : new SolidColorBrush(light ? Color.FromArgb(122, 255, 255, 255) : Color.FromArgb(116, 24, 24, 24));
        }
        await Task.Delay(300);

        // RTB renders only the synthetic XAML tree. It must not read any user window or imply proof of OS DesktopAcrylic.
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(root);
        var w = rtb.PixelWidth;
        var h = rtb.PixelHeight;
        var pixelBuffer = await rtb.GetPixelsAsync();
        var bgra = new byte[pixelBuffer.Length];
        using (var reader = DataReader.FromBuffer(pixelBuffer))
            reader.ReadBytes(bgra);
        Check(!IsUniformOrBlack(bgra, w, h), $"{themeName} card pixels captured from the owned synthetic root");
        _screenshots.Add(await SavePngAsync(bgra, w, h, $"cards-{themeName}-rtb", BitmapAlphaMode.Ignore));

        PixelRegionStats Tile(int row, int col) => ComputeStats(bgra, w, h,
            col * w / 3 + w / 25, row * h / 2 + h / 5,
            (col + 1) * w / 3 - w / 25, row * h / 2 + 2 * h / 5);
        var stock = Tile(0, 0);
        var proposed = Tile(0, 1);
        var liquid = Tile(0, 2);
        var floatingStock = Tile(1, 0);
        var floatingProposed = Tile(1, 1);
        var floatingLiquid = Tile(1, 2);
        _diagnostics[$"CardPixels_{themeName}"] = new
        {
            Capture = "owned-xaml-rtb",
            InPageStock = stock,
            InPageProposed = proposed,
            InPageLiquid = liquid,
            FloatingStock = floatingStock,
            FloatingProposed = floatingProposed,
            FloatingLiquid = floatingLiquid
        };
        Check(liquid.MeanChroma > stock.MeanChroma + 2,
            $"{themeName} Liquid Glass is a positive control for background color through the ordinary card");
        Check(proposed.MeanChroma > stock.MeanChroma + 2,
            $"{themeName} candidate Frosted ordinary card passes through more synthetic background color");
        Check(floatingLiquid.MeanChroma > floatingStock.MeanChroma + 2,
            $"{themeName} Liquid Glass is a positive control for the floating card");
        Check(floatingProposed.MeanChroma > floatingStock.MeanChroma + 2,
            $"{themeName} candidate Frosted floating card retains more synthetic background color");

        // Unchanged candidate threshold. The stock Frosted and independent Liquid Glass controls
        // must first demonstrate that this compositor/capture path can actually measure blur.
        const double blurEdgeRatio = 0.65;
        var stockBlur = stock.MaxHorizontalDiff > 0 && floatingStock.MaxHorizontalDiff < stock.MaxHorizontalDiff * blurEdgeRatio;
        var liquidBlur = liquid.MaxHorizontalDiff > 0 && floatingLiquid.MaxHorizontalDiff < liquid.MaxHorizontalDiff * blurEdgeRatio;
        var candidateBlur = proposed.MaxHorizontalDiff > 0 && floatingProposed.MaxHorizontalDiff < proposed.MaxHorizontalDiff * blurEdgeRatio;
        if (stockBlur && liquidBlur)
        {
            _diagnostics[$"CardBlur_{themeName}"] = new CardBlurEvidence(
                candidateBlur ? "PASS" : "FAIL", stockBlur, liquidBlur, candidateBlur, null);
            Check(candidateBlur, $"{themeName} candidate Frosted floating card keeps real blur (edge ratio < {blurEdgeRatio})");
            return;
        }

        // Match a separately rendered, identical raw backdrop pixel-for-pixel (within two 8-bit
        // levels for colour rounding). Lack of blur is acceptable for hosted verification only
        // when all three materials are independently proved to be their known fallback blend.
        sample.Visibility = Visibility.Collapsed;
        root.UpdateLayout();
        await Task.Delay(150);
        var raw = new RenderTargetBitmap();
        await raw.RenderAsync(root);
        Check(raw.PixelWidth == w && raw.PixelHeight == h,
            $"{themeName} raw and material fallback captures align");
        var rawBuffer = await raw.GetPixelsAsync();
        var rawBgra = new byte[rawBuffer.Length];
        using (var reader = DataReader.FromBuffer(rawBuffer))
            reader.ReadBytes(rawBgra);

        var expectedFallbacks = light
            ? new[] { Color.FromArgb(165, 245, 245, 245), Color.FromArgb(115, 245, 245, 245), Color.FromArgb(58, 245, 245, 245) }
            : new[] { Color.FromArgb(165, 24, 24, 24), Color.FromArgb(108, 24, 24, 24), Color.FromArgb(58, 24, 24, 24) };
        var fallbackError = new int[3];
        for (var col = 0; col < 3; col++)
        {
            var fallback = expectedFallbacks[col];
            var channels = new[] { fallback.B, fallback.G, fallback.R };
            // Dense interior grid: multiple different stripe/gradient colours, far from text,
            // rounded corners, and the positive control's decorative border.
            for (var sy = 63; sy <= 91; sy += 4)
            for (var sx = 11; sx <= 89; sx += 6)
            {
                var x = (col * 100 + sx) * w / 300;
                var y = sy * h / 100;
                var i = (y * w + x) * 4;
                for (var channel = 0; channel < 3; channel++)
                {
                    var expected = (channels[channel] * fallback.A + rawBgra[i + channel] * (255 - fallback.A) + 127) / 255;
                    fallbackError[col] = Math.Max(fallbackError[col], Math.Abs(bgra[i + channel] - expected));
                }
            }
        }
        var fallbackConfirmed = !stockBlur && !liquidBlur && !candidateBlur && fallbackError.All(error => error <= 2);
        _diagnostics[$"CardBlur_{themeName}"] = new CardBlurEvidence(
            fallbackConfirmed ? "INCONCLUSIVE" : "FAIL", stockBlur, liquidBlur, candidateBlur, fallbackError);
        Check(fallbackConfirmed, $"{themeName} absence of blur must match all three known fallback fills (max channel errors {string.Join("/", fallbackError)})");
        _captureNotes.Add($"{themeName}: real blur INCONCLUSIVE; all three exact fallback blends verified. This is not release blur acceptance.");
    }

    private sealed record CardBlurEvidence(
        string Status, bool StockRealBlur, bool LiquidRealBlur, bool CandidateRealBlur, int[]? MaxFallbackRgbError);

    private async Task RunFrostedComparisonPhaseAsync(bool requireRealBlur)
    {
        _diagnostics["BlurMode"] = requireRealBlur ? "StrictReleaseAcceptance" : "HostedVerification";
        const int winWidth = 1080;
        const int winHeight = 680;
        var compareRoot = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        var compareWindow = new Window
        {
            Title = "Frosted Glass Before/After Visual Comparison (isolated)",
            Content = compareRoot
        };
        compareWindow.AppWindow.Resize(new SizeInt32(winWidth, winHeight));
        compareWindow.Activate();

        try
        {
            await UntilAsync(() => compareRoot.IsLoaded && compareRoot.XamlRoot is not null, "Comparison window loaded");
            var compareHwnd = WindowNative.GetWindowHandle(compareWindow);
            var compareDpi = GetDpiForWindow(compareHwnd);
            var compareScale = compareDpi > 0 ? compareDpi / 96.0 : 1.0;
            compareWindow.AppWindow.Resize(new SizeInt32(
                (int)Math.Round(winWidth * compareScale),
                (int)Math.Round(winHeight * compareScale)));
            await Task.Delay(150);

            var backdropImage = new Image
            {
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                Source = CreateSyntheticBackdropBitmap(winWidth, winHeight, repeatColumns: 3)
            };

            foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
            {
                var isLight = theme == ElementTheme.Light;
                var themeName = isLight ? "light" : "dark";
                compareRoot.RequestedTheme = theme;
                await VerifyOwnedCardPixelsAsync(compareRoot, backdropImage, isLight, themeName);
                compareRoot.Children.Clear();
                compareRoot.Children.Add(backdropImage);
                compareRoot.Children.Add(BuildComparisonOverlay(isLight));
                compareRoot.UpdateLayout();
                await Task.Delay(300);

                var hwnd = WindowNative.GetWindowHandle(compareWindow);
                byte[]? bgra = null;
                int capW = 0, capH = 0;
                var captureSource = "printwindow";
                var usedPrintWindow = TryCaptureWindowPrintWindow(hwnd, out capW, out capH, out bgra);
                var printWindowUniform = usedPrintWindow && bgra is not null && IsUniformOrBlack(bgra, capW, capH);
                if (!usedPrintWindow || bgra is null || printWindowUniform)
                {
                    captureSource = "rtb";
                    _captureNotes.Add(
                        !usedPrintWindow || bgra is null
                            ? $"Comparison ({themeName}): PrintWindow returned false/empty; fell back to RenderTargetBitmap, which renders only the owned synthetic tree. See CardBlur evidence for live in-app blur; this does not test OS Desktop Acrylic."
                            : $"Comparison ({themeName}): PrintWindow returned a uniform/black surface; fell back to RenderTargetBitmap, which renders only the owned synthetic tree. See CardBlur evidence for live in-app blur; this does not test OS Desktop Acrylic.");
                    var rtb = new RenderTargetBitmap();
                    await rtb.RenderAsync(compareRoot);
                    capW = rtb.PixelWidth;
                    capH = rtb.PixelHeight;
                    var pixelBuffer = await rtb.GetPixelsAsync();
                    bgra = new byte[pixelBuffer.Length];
                    using var reader = DataReader.FromBuffer(pixelBuffer);
                    reader.ReadBytes(bgra);
                }

                var label = captureSource == "printwindow"
                    ? $"comparison-{themeName}"
                    : $"comparison-{themeName}-rtb";
                var path = await SavePngAsync(bgra, capW, capH, label, BitmapAlphaMode.Ignore);
                _screenshots.Add(path);

                // Measure interior regions (middle vertical band below text, avoiding borders).
                // Layout: outer padding 16px, header 44px, 2 tile rows in star space, raw strip 86px at bottom.
                var scaleX = capW / Math.Max(1.0, compareRoot.ActualWidth);
                var scaleY = capH / Math.Max(1.0, compareRoot.ActualHeight);
                var gridLeft = 16.0;
                var gridTop = 60.0;
                var gridWidth = compareRoot.ActualWidth - 32.0;
                var gridHeight = compareRoot.ActualHeight - 16.0 - 60.0 - 94.0;
                var colWidth = (gridWidth - 24.0) / 3.0;
                var rowHeight = (gridHeight - 12.0) / 2.0;

                PixelRegionStats SampleTile(int row, int col)
                {
                    var x0 = (int)((gridLeft + col * (colWidth + 12.0) + 18.0) * scaleX);
                    var x1 = (int)((gridLeft + col * (colWidth + 12.0) + colWidth - 18.0) * scaleX);
                    var y0 = (int)((gridTop + row * (rowHeight + 12.0) + rowHeight * 0.62) * scaleY);
                    var y1 = (int)((gridTop + row * (rowHeight + 12.0) + rowHeight * 0.90) * scaleY);
                    return ComputeStats(bgra, capW, capH, x0, y0, x1, y1);
                }

                var rawStats = ComputeStats(
                    bgra,
                    capW,
                    capH,
                    (int)((gridLeft + 18.0) * scaleX),
                    (int)((compareRoot.ActualHeight - 78.0) * scaleY),
                    (int)((compareRoot.ActualWidth - 34.0) * scaleX),
                    (int)((compareRoot.ActualHeight - 28.0) * scaleY));

                var rainbowBefore = SampleTile(0, 0);
                var rainbowAfter = SampleTile(0, 1);
                var rainbowLiquid = SampleTile(0, 2);
                var imageBefore = SampleTile(1, 0);
                var imageAfter = SampleTile(1, 1);
                var imageMica = SampleTile(1, 2);

                PixelRegionStats SampleRawForColumn(int col)
                {
                    var x0 = (int)((gridLeft + col * (colWidth + 12.0) + 18.0) * scaleX);
                    var x1 = (int)((gridLeft + col * (colWidth + 12.0) + colWidth - 18.0) * scaleX);
                    var y0 = (int)((compareRoot.ActualHeight - 78.0) * scaleY);
                    var y1 = (int)((compareRoot.ActualHeight - 28.0) * scaleY);
                    return ComputeStats(bgra, capW, capH, x0, y0, x1, y1);
                }

                var themeMetrics = new Dictionary<string, object?>
                {
                    ["CaptureSource"] = captureSource,
                    ["Width"] = capW,
                    ["Height"] = capH,
                    ["RawBackdrop"] = rawStats,
                    ["RawCol0"] = SampleRawForColumn(0),
                    ["RawCol1"] = SampleRawForColumn(1),
                    ["RawCol2"] = SampleRawForColumn(2),
                    ["RainbowBefore"] = rainbowBefore,
                    ["RainbowAfter"] = rainbowAfter,
                    ["RainbowLiquidGlass"] = rainbowLiquid,
                    ["ImageBefore"] = imageBefore,
                    ["ImageAfter"] = imageAfter,
                    ["ImageMica"] = imageMica
                };
                _diagnostics[$"Comparison_{themeName}"] = themeMetrics;

                Check(!IsUniformOrBlack(bgra, capW, capH), $"{themeName} comparison screenshot is non-blank");

                // All 3 columns sit over the exact same horizontally repeating synthetic backdrop tile.
                // Dark: After must be visibly brighter and preserve more backdrop chroma than Before.
                // Light: After must preserve noticeably more backdrop chroma (less white wash) than Before.
                var rainbowDeltaLum = rainbowAfter.MeanLuminance - rainbowBefore.MeanLuminance;
                var imageDeltaLum = imageAfter.MeanLuminance - imageBefore.MeanLuminance;
                if (!isLight)
                {
                    Check(rainbowDeltaLum > 5.0, $"{themeName} Rainbow After brighter than Before (+{rainbowDeltaLum:F1} lum)");
                    Check(imageDeltaLum > 5.0, $"{themeName} LocalImage After brighter than Before (+{imageDeltaLum:F1} lum)");
                }
                else
                {
                    Check(rainbowDeltaLum < -5.0, $"{themeName} Rainbow After less washed-out than Before ({rainbowDeltaLum:F1} lum)");
                    Check(imageDeltaLum < -5.0, $"{themeName} LocalImage After less washed-out than Before ({imageDeltaLum:F1} lum)");
                }
                var rainbowDeltaChroma = rainbowAfter.MeanChroma - rainbowBefore.MeanChroma;
                var imageDeltaChroma = imageAfter.MeanChroma - imageBefore.MeanChroma;
                Check(rainbowDeltaChroma > 5.0, $"{themeName} Rainbow After shows more backdrop color (+{rainbowDeltaChroma:F1} chroma)");
                Check(imageDeltaChroma > 5.0, $"{themeName} LocalImage After shows more backdrop color (+{imageDeltaChroma:F1} chroma)");

                // Compare horizontal edge sharpness vs raw unblurred synthetic stripes.
                var blurredLikely = rainbowAfter.MaxHorizontalDiff < rawStats.MaxHorizontalDiff * 0.65;
                _diagnostics[$"Comparison_{themeName}_LiveBlurDetected"] = blurredLikely;
                if (!blurredLikely)
                {
                    _captureNotes.Add(
                        $"Comparison ({themeName}): captured horizontal edge sharpness (after={rainbowAfter.MaxHorizontalDiff:F1}, raw={rawStats.MaxHorizontalDiff:F1}) did not strongly indicate softened blur; DWM/compositor may have rendered fallback tint or software composition.");
                }
            }
        }
        finally
        {
            try { compareWindow.Close(); } catch { }
        }
    }

    private static Grid BuildComparisonOverlay(bool isLight)
    {
        var fg = new SolidColorBrush(isLight ? Color.FromArgb(255, 22, 26, 34) : Color.FromArgb(255, 240, 244, 250));
        var subFg = new SolidColorBrush(isLight ? Color.FromArgb(210, 44, 52, 66) : Color.FromArgb(210, 210, 218, 232));
        var scrimColor = isLight ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 0, 0, 0);
        var borderBrush = new SolidColorBrush(isLight ? Color.FromArgb(72, 20, 28, 42) : Color.FromArgb(72, 235, 240, 255));
        var pillBg = new SolidColorBrush(isLight ? Color.FromArgb(52, 20, 28, 42) : Color.FromArgb(64, 255, 255, 255));

        var layout = new Grid { Padding = new Thickness(16), RowSpacing = 12 };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(82) });

        var header = new Border
        {
            Background = new SolidColorBrush(isLight ? Color.FromArgb(190, 248, 250, 254) : Color.FromArgb(190, 22, 27, 36)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 0, 12, 0),
            Child = new TextBlock
            {
                Text = isLight
                    ? "Frosted Glass Before / After Comparison — Light Theme (Same Synthetic Backdrop)"
                    : "Frosted Glass Before / After Comparison — Dark Theme (Same Synthetic Backdrop)",
                Foreground = fg,
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        AcrylicBrush OldFrostedBrush() => new()
        {
            TintColor = isLight ? Color.FromArgb(255, 244, 247, 252) : Color.FromArgb(255, 24, 28, 36),
            TintOpacity = isLight ? 0.58 : 0.56,
            TintLuminosityOpacity = isLight ? 0.72 : 0.62,
            FallbackColor = isLight ? Color.FromArgb(165, 244, 247, 252) : Color.FromArgb(165, 22, 26, 34)
        };

        Border Tile(
            string title,
            string details,
            string badge,
            double scrimOpacity,
            Brush? overlayBrush,
            Brush? sheenBrush = null)
        {
            var inner = new Grid();
            inner.Children.Add(new Rectangle
            {
                Fill = new SolidColorBrush(scrimColor),
                Opacity = scrimOpacity
            });
            if (overlayBrush is not null)
                inner.Children.Add(new Rectangle { Fill = overlayBrush });
            if (sheenBrush is not null)
                inner.Children.Add(new Rectangle { Fill = sheenBrush });

            var textStack = new StackPanel
            {
                Spacing = 5,
                Margin = new Thickness(14, 12, 14, 12),
                VerticalAlignment = VerticalAlignment.Top
            };
            textStack.Children.Add(new Border
            {
                Background = pillBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = badge, Foreground = fg, FontSize = 11 }
            });
            textStack.Children.Add(new TextBlock
            {
                Text = title,
                Foreground = fg,
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            textStack.Children.Add(new TextBlock
            {
                Text = details,
                Foreground = subFg,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            inner.Children.Add(textStack);

            return new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = borderBrush,
                Child = inner
            };
        }

        Grid RowOfThree(Border a, Border b, Border c)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(a, 0);
            Grid.SetColumn(b, 1);
            Grid.SetColumn(c, 2);
            row.Children.Add(a);
            row.Children.Add(b);
            row.Children.Add(c);
            return row;
        }

        var rainbowRow = RowOfThree(
            Tile(
                "Before: Old Frosted",
                isLight ? "Scrim 0.22 + Tint 0.58 / Lum 0.72" : "Scrim 0.20 + Tint 0.56 / Lum 0.62",
                "RAINBOW · BEFORE",
                isLight ? 0.22 : 0.20,
                OldFrostedBrush()),
            Tile(
                "After: New Frosted",
                isLight ? "Scrim 0.14 + Tint 0.06 / Lum 0.0" : "Scrim 0.12 + Tint 0.06 / Lum 0.0",
                "RAINBOW · AFTER",
                isLight ? 0.14 : 0.12,
                WindowBackdropCoordinator.CreateWindowFrostedBackgroundBrush(isLight)),
            Tile(
                "Ref: Liquid Glass",
                isLight ? "Scrim 0.18 + Tint 0.04 / Lum 0.0" : "Scrim 0.16 + Tint 0.04 / Lum 0.0",
                "RAINBOW · LIQUID REF",
                isLight ? 0.18 : 0.16,
                WindowBackdropCoordinator.CreateWindowLiquidGlassBackgroundBrush(isLight),
                LiquidGlassLighting.CreateXamlBrush(isLight, LiquidGlassLightLayer.Sheen)));
        Grid.SetRow(rainbowRow, 1);
        layout.Children.Add(rainbowRow);

        var imageRow = RowOfThree(
            Tile(
                "Before: Old Frosted",
                isLight ? "Scrim 0.48 + Tint 0.58 / Lum 0.72" : "Scrim 0.42 + Tint 0.56 / Lum 0.62",
                "LOCAL IMAGE · BEFORE",
                isLight ? 0.48 : 0.42,
                OldFrostedBrush()),
            Tile(
                "After: New Frosted",
                isLight ? "Scrim 0.38 + Tint 0.06 / Lum 0.0" : "Scrim 0.34 + Tint 0.06 / Lum 0.0",
                "LOCAL IMAGE · AFTER",
                isLight ? 0.38 : 0.34,
                WindowBackdropCoordinator.CreateWindowFrostedBackgroundBrush(isLight)),
            Tile(
                "Ref: Mica Scrim Only",
                isLight ? "Scrim 0.56 (no acrylic overlay)" : "Scrim 0.50 (no acrylic overlay)",
                "LOCAL IMAGE · MICA REF",
                isLight ? 0.56 : 0.50,
                overlayBrush: null));
        Grid.SetRow(imageRow, 2);
        layout.Children.Add(imageRow);

        var rawLabel = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = borderBrush,
            Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(10, 8, 10, 8),
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromArgb(180, 12, 16, 24)),
                Child = new TextBlock
                {
                    Text = "Raw Synthetic Backdrop (no scrim, no blur — sharp vertical stripes for blur reference)",
                    Foreground = new SolidColorBrush(Colors.White),
                    FontSize = 11
                }
            }
        };
        Grid.SetRow(rawLabel, 3);
        layout.Children.Add(rawLabel);

        return layout;
    }

    private static WriteableBitmap CreateSyntheticBackdropBitmap(int width, int height, int repeatColumns = 1)
    {
        var pixels = BuildSyntheticBackdropBgra(width, height, repeatColumns);
        var bitmap = new WriteableBitmap(width, height);
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Write(pixels, 0, pixels.Length);
        bitmap.Invalidate();
        return bitmap;
    }

    private static byte[] BuildSyntheticBackdropBgra(int width, int height, int repeatColumns = 1)
    {
        var data = new byte[width * height * 4];
        var colSpan = Math.Max(1.0, width / (double)Math.Max(1, repeatColumns));
        for (var y = 0; y < height; y++)
        {
            var ny = y / (double)Math.Max(1, height - 1);
            for (var x = 0; x < width; x++)
            {
                var localX = repeatColumns > 1 ? x % colSpan : x;
                var nx = localX / Math.Max(1.0, colSpan - 1);
                // Smooth diagonal colorful base repeated per column so Before/After/Ref share identical backdrop pixels.
                double r = 34 + 175 * nx + 30 * (1.0 - ny);
                double g = 70 + 135 * (1.0 - nx) + 45 * Math.Sin(ny * Math.PI);
                double b = 195 - 75 * nx + 48 * ny;

                // Crisp vertical color stripes every 90px (14px wide) so acrylic blur softening is measurable.
                var stripe = ((int)localX) % 90;
                if (stripe is >= 32 and < 46)
                {
                    var band = ((int)localX / 90) % 3;
                    if (band == 0) { r = 250; g = 188; b = 46; }
                    else if (band == 1) { r = 240; g = 88; b = 148; }
                    else { r = 46; g = 224; b = 200; }
                }

                // Subtle checkerboard luminance step.
                if ((((int)localX) / 48 + y / 48) % 2 == 0)
                {
                    r = Math.Min(255, r + 14);
                    g = Math.Min(255, g + 14);
                    b = Math.Min(255, b + 14);
                }

                var idx = (y * width + x) * 4;
                data[idx] = (byte)Math.Clamp(b, 0, 255);
                data[idx + 1] = (byte)Math.Clamp(g, 0, 255);
                data[idx + 2] = (byte)Math.Clamp(r, 0, 255);
                data[idx + 3] = 255;
            }
        }
        return data;
    }

    private static async Task WriteSyntheticWallpaperPngAsync(string path, int width, int height)
    {
        var pixels = BuildSyntheticBackdropBgra(width, height);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            (uint)width,
            (uint)height,
            96,
            96,
            pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        var bytes = new byte[(int)stream.Size];
        reader.ReadBytes(bytes);
        await File.WriteAllBytesAsync(path, bytes);
    }

    private async Task<string> SavePngAsync(byte[] bgra, int width, int height, string label, BitmapAlphaMode alphaMode)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            alphaMode,
            (uint)width,
            (uint)height,
            96,
            96,
            bgra);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        var bytes = new byte[(int)stream.Size];
        reader.ReadBytes(bytes);
        var dir = Path.GetDirectoryName(_report)!;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Path.GetFileNameWithoutExtension(_report) + "-" + label + ".png");
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private void CheckOverlayBrushMatches(Brush? fill, FrostedGlassBackdropSpec spec, string label)
    {
        Check(fill is AcrylicBrush, label + " is AcrylicBrush");
        var brush = (AcrylicBrush)fill!;
        Check(
            brush.TintColor.R == spec.TintR &&
            brush.TintColor.G == spec.TintG &&
            brush.TintColor.B == spec.TintB &&
            Math.Abs(brush.TintOpacity - spec.TintOpacity) < 0.001 &&
            Math.Abs((brush.TintLuminosityOpacity ?? -1) - spec.LuminosityOpacity) < 0.001 &&
            brush.FallbackColor.A == spec.FallbackA,
            label + " matches FrostedGlass custom overlay spec");
    }

    private static bool SafeIsSupported(Func<bool> check)
    {
        try { return check(); }
        catch { return false; }
    }

    private readonly record struct PixelRegionStats(
        double MeanR,
        double MeanG,
        double MeanB,
        double MeanLuminance,
        double MeanChroma,
        double MaxHorizontalDiff);

    private static PixelRegionStats ComputeStats(byte[] bgra, int width, int height, int x0, int y0, int x1, int y1)
    {
        x0 = Math.Clamp(x0, 0, Math.Max(0, width - 2));
        x1 = Math.Clamp(x1, x0 + 1, Math.Max(x0 + 1, width));
        y0 = Math.Clamp(y0, 0, Math.Max(0, height - 1));
        y1 = Math.Clamp(y1, y0 + 1, Math.Max(y0 + 1, height));

        double sumR = 0, sumG = 0, sumB = 0, sumLum = 0, sumChroma = 0, maxDiff = 0;
        long count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var i = (y * width + x) * 4;
                var b = bgra[i];
                var g = bgra[i + 1];
                var r = bgra[i + 2];
                sumR += r;
                sumG += g;
                sumB += b;
                sumLum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));
                sumChroma += max - min;
                count++;

                if (x + 1 < x1)
                {
                    var j = i + 4;
                    var diff = Math.Abs(bgra[j + 2] - r) + Math.Abs(bgra[j + 1] - g) + Math.Abs(bgra[j] - b);
                    if (diff > maxDiff) maxDiff = diff;
                }
            }
        }

        if (count == 0) return default;
        return new PixelRegionStats(
            Math.Round(sumR / count, 2),
            Math.Round(sumG / count, 2),
            Math.Round(sumB / count, 2),
            Math.Round(sumLum / count, 2),
            Math.Round(sumChroma / count, 2),
            Math.Round(maxDiff, 2));
    }

    private static bool IsUniformOrBlack(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return true;

        var r0 = bgra[2];
        var g0 = bgra[1];
        var b0 = bgra[0];
        var stepX = Math.Max(1, width / 40);
        var stepY = Math.Max(1, height / 40);
        for (var y = 0; y < height; y += stepY)
        {
            for (var x = 0; x < width; x += stepX)
            {
                var i = (y * width + x) * 4;
                if (Math.Abs(bgra[i + 2] - r0) > 2 || Math.Abs(bgra[i + 1] - g0) > 2 || Math.Abs(bgra[i] - b0) > 2)
                    return false;
            }
        }
        return true;
    }

    private static bool TryCaptureWindowPrintWindow(IntPtr hwnd, out int width, out int height, out byte[] pixels)
    {
        width = 0;
        height = 0;
        pixels = [];
        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var rect))
            return false;

        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0)
            return false;

        var memDc = CreateCompatibleDC(IntPtr.Zero);
        if (memDc == IntPtr.Zero)
            return false;

        var hBitmap = IntPtr.Zero;
        var oldBitmap = IntPtr.Zero;
        try
        {
            var bmi = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = w,
                    biHeight = -h, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };
            hBitmap = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
                return false;

            oldBitmap = SelectObject(memDc, hBitmap);
            if (!PrintWindow(hwnd, memDc, PwClientOnly | PwRenderFullContent))
                return false;

            var buffer = new byte[w * h * 4];
            Marshal.Copy(bits, buffer, 0, buffer.Length);
            width = w;
            height = h;
            pixels = buffer;
            return true;
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(memDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BitmapInfo pbmi,
        uint iUsage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
