namespace LLMGateway.App;

internal enum MainWindowBackgroundMode
{
    Default = 0,
    LiquidRainbow = 1,
    LocalImage = 2
}

internal enum MainWindowBackgroundEffectiveMode
{
    Default = 0,
    LiquidRainbow = 1,
    LocalImage = 2
}

internal enum WindowThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

internal enum WindowMaterialStyle
{
    Mica = 0,
    FrostedGlass = 1,
    LiquidGlass = 2
}

internal enum WindowEffectiveBackdropKind
{
    SystemMica = 0,
    DesktopAcrylic = 1,
    HighContrastNone = 2
}

internal enum MainWindowBackgroundFallbackReason
{
    None = 0,
    HighContrast = 1,
    MissingImage = 2,
    ImageLoadFailed = 3
}

internal readonly record struct MainWindowBackgroundRenderInput(
    MainWindowBackgroundMode RequestedMode,
    bool HasUsableLocalImage,
    bool ImageLoadFailed,
    bool IsHighContrast,
    bool IsLightTheme,
    bool SystemAnimationsEnabled,
    bool IsHostVisible,
    bool IsWindowMinimized,
    bool IsWindowOffscreen,
    bool IsSurfaceLoaded,
    bool HasNonZeroBounds,
    WindowMaterialStyle RequestedMaterialStyle = WindowMaterialStyle.Mica,
    int RequestedBlurStrength = MainWindowBackgroundPolicy.DefaultBlurStrength);

internal readonly record struct FrostedGlassBackdropSpec(
    byte TintR,
    byte TintG,
    byte TintB,
    double TintOpacity,
    double LuminosityOpacity,
    byte FallbackA,
    byte FallbackR,
    byte FallbackG,
    byte FallbackB);

internal readonly record struct FrostedCardMaterialSpec(
    byte InPageAlpha,
    double FloatingTintOpacity,
    double FloatingLuminosityOpacity,
    byte FloatingFallbackAlpha);

internal readonly record struct MainWindowBackgroundRenderState(
    MainWindowBackgroundEffectiveMode EffectiveMode,
    MainWindowBackgroundFallbackReason FallbackReason,
    bool ShowCustomSurface,
    bool ShowLiquidRainbow,
    bool ShowLocalImage,
    bool ShowContrastScrim,
    double ContrastScrimOpacity,
    bool ShouldAnimateLiquidRainbow,
    WindowMaterialStyle EffectiveMaterialStyle = WindowMaterialStyle.Mica,
    WindowEffectiveBackdropKind EffectiveBackdrop = WindowEffectiveBackdropKind.SystemMica,
    bool ShowFrostedGlassOverlay = false,
    bool ShowLiquidGlassOverlay = false,
    bool UseTransparentContentBackdrop = false,
    double BlurOverlayOpacity = 1.0);

internal static class MainWindowBackgroundPolicy
{
    internal const string ThemeSettingKey = "Appearance.Theme";
    internal const string ModeSettingKey = "MainWindow.BackgroundMode";
    internal const string MaterialStyleSettingKey = "MainWindow.MaterialStyle";
    internal const string BlurStrengthSettingKey = "MainWindow.BackgroundBlurStrength";
    internal const string ImageFileSettingKey = "MainWindow.BackgroundImageFile";
    internal const string ImageDisplayNameSettingKey = "MainWindow.BackgroundImageDisplayName";

    internal const int MinBlurStrength = 0;
    internal const int MaxBlurStrength = 100;
    internal const int DefaultBlurStrength = 100;

    internal static readonly IReadOnlyList<string> AllSettingKeys =
    [
        ModeSettingKey,
        MaterialStyleSettingKey,
        BlurStrengthSettingKey,
        ImageFileSettingKey,
        ImageDisplayNameSettingKey,
        ThemeSettingKey
    ];

    internal const string DefaultModeToken = "default";
    internal const string LiquidRainbowModeToken = "liquid-rainbow";
    internal const string LocalImageModeToken = "local-image";

    internal const string MicaStyleToken = "mica";
    internal const string FrostedGlassStyleToken = "frosted-glass";
    internal const string LiquidGlassStyleToken = "liquid-glass";

    internal const string SettingsHeader = "外观";
    internal const string SettingsSubtitle = "自定义主窗口与侧边栏的主题、背景和材质。开启 WebDAV 偏好同步后可在设备间共享；本地图片只保存在当前设备。";
    internal const string ThemeSelectorHeader = "主题";
    internal const string LightThemeLabel = "亮色";
    internal const string DarkThemeLabel = "暗色";
    internal const string SystemThemeLabel = "跟随系统";
    internal const string ModeSelectorHeader = "窗口背景";
    internal const string DefaultOptionLabel = "默认";
    internal const string LiquidRainbowOptionLabel = "液态彩虹";
    internal const string LocalImageOptionLabel = "本地图片";

    internal const string MaterialSelectorHeader = "材质风格";
    internal const string MicaStyleLabel = "系统云母";
    internal const string FrostedGlassStyleLabel = "毛玻璃";
    internal const string LiquidGlassStyleLabel = "液态玻璃";

    internal const string BlurStrengthLabel = "背景模糊程度";
    internal const string BlurStrengthResetLabel = "恢复默认";
    internal const string BlurStrengthMicaHint = "仅在毛玻璃或液态玻璃材质下生效。";
    internal const string BlurStrengthDefaultModeHint = "作用于液态彩虹与本地图片背景；默认背景的桌面模糊由 Windows 系统控制。";
    internal const string BlurStrengthCustomModeHint = "拖动滑块可实时调节背景模糊程度（0% 清晰，100% 完整模糊）。";

    internal const string DefaultModeDescription = "使用当前所选材质风格的默认窗口底色，随所选主题调整。";
    internal const string LiquidRainbowDescription = "受 Neural Expressive 启发的多层大面积柔和渐变流光，自动叠加可读性遮罩，并在减少动画或窗口隐藏/最小化时暂停。";
    internal const string LocalImageDescription = "选择本地图片作为窗口背景，自动裁剪铺满并叠加可读性遮罩。";

    internal const string MicaStyleDescription = "使用 Windows 原生云母材质。";
    internal const string FrostedGlassStyleDescription = "使用 Windows 桌面亚克力与应用内磨砂模糊层，保留柔和半透明背景质感。";
    internal const string LiquidGlassStyleDescription = "Windows 视觉近似实现：在亚克力模糊之上叠加更通透的半透玻璃层与克制高光边缘。";

    internal const string BoundedImageHint = "支持 PNG、JPG、WebP、BMP，单张不超过 10 MB，最大 8192×8192 像素。";
    internal const string NoImageSelectedHint = "尚未选择图片，当前暂用默认背景。";
    internal const string LoadFailedNotice = "未能读取外观设置，暂时使用默认背景与系统云母。";
    internal const string SaveFailedNotice = "未能保存外观设置，已恢复原状态。请重试。";
    internal const string HighContrastFallbackNotice = "系统已开启高对比度模式，自定义背景与玻璃材质已暂停并回退为系统默认外观。";
    internal const string ReducedMotionNotice = "系统已开启减弱动画，液态彩虹将以静态柔和背景显示。";
    internal const string MissingImageFallbackNotice = "已保存的背景图片不可用或已被移除，当前已安全回退为默认背景。请重新选择图片。";
    internal const string ImageLoadFailedFallbackNotice = "背景图片加载失败，当前已安全回退为默认背景。请重新选择其他图片。";

    internal static WindowThemeMode ParseTheme(string? stored) => stored?.Trim().ToLowerInvariant() switch
    {
        "light" => WindowThemeMode.Light,
        "dark" => WindowThemeMode.Dark,
        _ => WindowThemeMode.System
    };

    internal static string SerializeTheme(WindowThemeMode theme) => theme switch
    {
        WindowThemeMode.Light => "light",
        WindowThemeMode.Dark => "dark",
        _ => "system"
    };

    internal static WindowThemeMode ResolveTheme(WindowThemeMode theme, bool isHighContrast, bool? systemIsDark)
    {
        if (isHighContrast)
            return WindowThemeMode.System;

        return theme switch
        {
            WindowThemeMode.Light => WindowThemeMode.Light,
            WindowThemeMode.Dark => WindowThemeMode.Dark,
            _ => systemIsDark switch
            {
                true => WindowThemeMode.Dark,
                false => WindowThemeMode.Light,
                null => WindowThemeMode.System
            }
        };
    }

    // Windows reports a light foreground in dark app mode.
    internal static bool IsLightWindowsForeground(byte red, byte green, byte blue)
        => (2 * red + 5 * green + blue) > 8 * 128;

    internal static MainWindowBackgroundMode ParseMode(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return MainWindowBackgroundMode.Default;

        return stored.Trim().ToLowerInvariant() switch
        {
            LiquidRainbowModeToken => MainWindowBackgroundMode.LiquidRainbow,
            LocalImageModeToken => MainWindowBackgroundMode.LocalImage,
            _ => MainWindowBackgroundMode.Default
        };
    }

    internal static string SerializeMode(MainWindowBackgroundMode mode) => mode switch
    {
        MainWindowBackgroundMode.LiquidRainbow => LiquidRainbowModeToken,
        MainWindowBackgroundMode.LocalImage => LocalImageModeToken,
        _ => DefaultModeToken
    };

    internal static WindowMaterialStyle ParseMaterialStyle(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return WindowMaterialStyle.Mica;

        return stored.Trim().ToLowerInvariant() switch
        {
            FrostedGlassStyleToken => WindowMaterialStyle.FrostedGlass,
            LiquidGlassStyleToken => WindowMaterialStyle.LiquidGlass,
            _ => WindowMaterialStyle.Mica
        };
    }

    internal static string SerializeMaterialStyle(WindowMaterialStyle style) => style switch
    {
        WindowMaterialStyle.FrostedGlass => FrostedGlassStyleToken,
        WindowMaterialStyle.LiquidGlass => LiquidGlassStyleToken,
        _ => MicaStyleToken
    };

    internal static int ClampBlurStrength(int value)
        => Math.Clamp(value, MinBlurStrength, MaxBlurStrength);

    internal static int ParseBlurStrength(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return DefaultBlurStrength;

        return int.TryParse(
            stored.Trim(),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var parsed)
            ? ClampBlurStrength(parsed)
            : DefaultBlurStrength;
    }

    internal static string SerializeBlurStrength(int value)
        => ClampBlurStrength(value).ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static MainWindowBackgroundRenderState Resolve(MainWindowBackgroundRenderInput input)
    {
        if (input.IsHighContrast)
        {
            return new MainWindowBackgroundRenderState(
                EffectiveMode: MainWindowBackgroundEffectiveMode.Default,
                FallbackReason: input.RequestedMode == MainWindowBackgroundMode.Default &&
                                input.RequestedMaterialStyle == WindowMaterialStyle.Mica
                    ? MainWindowBackgroundFallbackReason.None
                    : MainWindowBackgroundFallbackReason.HighContrast,
                ShowCustomSurface: false,
                ShowLiquidRainbow: false,
                ShowLocalImage: false,
                ShowContrastScrim: false,
                ContrastScrimOpacity: 0.0,
                ShouldAnimateLiquidRainbow: false,
                EffectiveMaterialStyle: WindowMaterialStyle.Mica,
                EffectiveBackdrop: WindowEffectiveBackdropKind.HighContrastNone,
                ShowFrostedGlassOverlay: false,
                ShowLiquidGlassOverlay: false,
                UseTransparentContentBackdrop: false,
                BlurOverlayOpacity: 0.0);
        }

        var style = input.RequestedMaterialStyle;
        var backdrop = style == WindowMaterialStyle.Mica
            ? WindowEffectiveBackdropKind.SystemMica
            : WindowEffectiveBackdropKind.DesktopAcrylic;
        var showFrosted = style == WindowMaterialStyle.FrostedGlass;
        var showLiquidGlass = style == WindowMaterialStyle.LiquidGlass;
        var blurOpacity = style == WindowMaterialStyle.Mica
            ? 0.0
            : ClampBlurStrength(input.RequestedBlurStrength) / 100.0;

        switch (input.RequestedMode)
        {
            case MainWindowBackgroundMode.LiquidRainbow:
            {
                var shouldAnimate =
                    input.SystemAnimationsEnabled &&
                    input.IsHostVisible &&
                    !input.IsWindowMinimized &&
                    !input.IsWindowOffscreen &&
                    input.IsSurfaceLoaded &&
                    input.HasNonZeroBounds;

                var scrimOpacity = (input.IsLightTheme, style) switch
                {
                    (true, WindowMaterialStyle.Mica) => 0.30,
                    (true, WindowMaterialStyle.FrostedGlass) => 0.14,
                    (true, WindowMaterialStyle.LiquidGlass) => 0.18,
                    (false, WindowMaterialStyle.Mica) => 0.28,
                    (false, WindowMaterialStyle.FrostedGlass) => 0.12,
                    _ => 0.16
                };

                return new MainWindowBackgroundRenderState(
                    EffectiveMode: MainWindowBackgroundEffectiveMode.LiquidRainbow,
                    FallbackReason: MainWindowBackgroundFallbackReason.None,
                    ShowCustomSurface: true,
                    ShowLiquidRainbow: true,
                    ShowLocalImage: false,
                    ShowContrastScrim: true,
                    ContrastScrimOpacity: scrimOpacity,
                    ShouldAnimateLiquidRainbow: shouldAnimate,
                    EffectiveMaterialStyle: style,
                    EffectiveBackdrop: backdrop,
                    ShowFrostedGlassOverlay: showFrosted,
                    ShowLiquidGlassOverlay: showLiquidGlass,
                    UseTransparentContentBackdrop: true,
                    BlurOverlayOpacity: blurOpacity);
            }

            case MainWindowBackgroundMode.LocalImage:
            {
                if (!input.HasUsableLocalImage || input.ImageLoadFailed)
                {
                    return new MainWindowBackgroundRenderState(
                        EffectiveMode: MainWindowBackgroundEffectiveMode.Default,
                        FallbackReason: input.ImageLoadFailed
                            ? MainWindowBackgroundFallbackReason.ImageLoadFailed
                            : MainWindowBackgroundFallbackReason.MissingImage,
                        ShowCustomSurface: showLiquidGlass,
                        ShowLiquidRainbow: false,
                        ShowLocalImage: false,
                        ShowContrastScrim: false,
                        ContrastScrimOpacity: 0.0,
                        ShouldAnimateLiquidRainbow: false,
                        EffectiveMaterialStyle: style,
                        EffectiveBackdrop: backdrop,
                        ShowFrostedGlassOverlay: showFrosted,
                        ShowLiquidGlassOverlay: showLiquidGlass,
                        UseTransparentContentBackdrop: style != WindowMaterialStyle.Mica,
                        BlurOverlayOpacity: blurOpacity);
                }

                var imageScrimOpacity = (input.IsLightTheme, style) switch
                {
                    (true, WindowMaterialStyle.Mica) => 0.56,
                    (true, WindowMaterialStyle.FrostedGlass) => 0.38,
                    (true, _) => 0.48,
                    (false, WindowMaterialStyle.Mica) => 0.50,
                    (false, WindowMaterialStyle.FrostedGlass) => 0.34,
                    _ => 0.42
                };

                return new MainWindowBackgroundRenderState(
                    EffectiveMode: MainWindowBackgroundEffectiveMode.LocalImage,
                    FallbackReason: MainWindowBackgroundFallbackReason.None,
                    ShowCustomSurface: true,
                    ShowLiquidRainbow: false,
                    ShowLocalImage: true,
                    ShowContrastScrim: true,
                    ContrastScrimOpacity: imageScrimOpacity,
                    ShouldAnimateLiquidRainbow: false,
                    EffectiveMaterialStyle: style,
                    EffectiveBackdrop: backdrop,
                    ShowFrostedGlassOverlay: showFrosted,
                    ShowLiquidGlassOverlay: showLiquidGlass,
                    UseTransparentContentBackdrop: true,
                    BlurOverlayOpacity: blurOpacity);
            }

            default:
                return new MainWindowBackgroundRenderState(
                    EffectiveMode: MainWindowBackgroundEffectiveMode.Default,
                    FallbackReason: MainWindowBackgroundFallbackReason.None,
                    ShowCustomSurface: showLiquidGlass,
                    ShowLiquidRainbow: false,
                    ShowLocalImage: false,
                    ShowContrastScrim: false,
                    ContrastScrimOpacity: 0.0,
                    ShouldAnimateLiquidRainbow: false,
                    EffectiveMaterialStyle: style,
                    EffectiveBackdrop: backdrop,
                    ShowFrostedGlassOverlay: showFrosted,
                    ShowLiquidGlassOverlay: showLiquidGlass,
                    UseTransparentContentBackdrop: style != WindowMaterialStyle.Mica,
                    BlurOverlayOpacity: blurOpacity);
        }
    }

    internal static FrostedCardMaterialSpec ResolveFrostedCardMaterial(bool isLightTheme) => isLightTheme
        ? new(94, 0.34, 0.0, 115)
        : new(84, 0.30, 0.0, 108);

    internal static double ResolveFrostedHintOpacity(MainWindowBackgroundRenderState state, bool isLightTheme, double normalOpacity) =>
        isLightTheme && state.EffectiveMaterialStyle == WindowMaterialStyle.FrostedGlass &&
        state.EffectiveBackdrop != WindowEffectiveBackdropKind.HighContrastNone
            ? Math.Max(normalOpacity, 0.90)
            : normalOpacity;

    internal static FrostedGlassBackdropSpec ResolveFrostedGlassCustomOverlay(bool isLightTheme) =>
        isLightTheme
            ? new FrostedGlassBackdropSpec(
                TintR: 255, TintG: 255, TintB: 255,
                TintOpacity: 0.06,
                LuminosityOpacity: 0.0,
                FallbackA: 112, FallbackR: 245, FallbackG: 245, FallbackB: 245)
            : new FrostedGlassBackdropSpec(
                TintR: 0, TintG: 0, TintB: 0,
                TintOpacity: 0.06,
                LuminosityOpacity: 0.0,
                FallbackA: 108, FallbackR: 24, FallbackG: 24, FallbackB: 24);

    internal static FrostedGlassBackdropSpec ResolveLiquidGlassCustomOverlay(bool isLightTheme) =>
        isLightTheme
            ? new FrostedGlassBackdropSpec(
                TintR: 255, TintG: 255, TintB: 255,
                TintOpacity: 0.04,
                LuminosityOpacity: 0.0,
                FallbackA: 58, FallbackR: 245, FallbackG: 245, FallbackB: 245)
            : new FrostedGlassBackdropSpec(
                TintR: 0, TintG: 0, TintB: 0,
                TintOpacity: 0.04,
                LuminosityOpacity: 0.0,
                FallbackA: 58, FallbackR: 24, FallbackG: 24, FallbackB: 24);

    internal static string GetModeDescription(MainWindowBackgroundMode mode) => mode switch
    {
        MainWindowBackgroundMode.LiquidRainbow => LiquidRainbowDescription,
        MainWindowBackgroundMode.LocalImage => LocalImageDescription,
        _ => DefaultModeDescription
    };

    internal static string GetMaterialStyleLabel(WindowMaterialStyle style) => style switch
    {
        WindowMaterialStyle.FrostedGlass => FrostedGlassStyleLabel,
        WindowMaterialStyle.LiquidGlass => LiquidGlassStyleLabel,
        _ => MicaStyleLabel
    };

    internal static string GetMaterialStyleDescription(WindowMaterialStyle style) => style switch
    {
        WindowMaterialStyle.FrostedGlass => FrostedGlassStyleDescription,
        WindowMaterialStyle.LiquidGlass => LiquidGlassStyleDescription,
        _ => MicaStyleDescription
    };

    internal static string GetPreviewBadgeText(MainWindowBackgroundRenderState state)
    {
        if (state.FallbackReason == MainWindowBackgroundFallbackReason.HighContrast)
            return "高对比度回退";

        var styleText = GetMaterialStyleLabel(state.EffectiveMaterialStyle);

        if (state.FallbackReason is MainWindowBackgroundFallbackReason.MissingImage
            or MainWindowBackgroundFallbackReason.ImageLoadFailed)
            return $"默认 · {styleText}";

        return state.EffectiveMode switch
        {
            MainWindowBackgroundEffectiveMode.LiquidRainbow =>
                state.ShouldAnimateLiquidRainbow
                    ? $"液态彩虹 · {styleText}"
                    : $"液态彩虹（静态）· {styleText}",
            MainWindowBackgroundEffectiveMode.LocalImage => $"本地图片 · {styleText}",
            _ => styleText
        };
    }
}
