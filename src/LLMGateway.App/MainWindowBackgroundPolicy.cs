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
    bool HasNonZeroBounds);

internal readonly record struct MainWindowBackgroundRenderState(
    MainWindowBackgroundEffectiveMode EffectiveMode,
    MainWindowBackgroundFallbackReason FallbackReason,
    bool ShowCustomSurface,
    bool ShowLiquidRainbow,
    bool ShowLocalImage,
    bool ShowContrastScrim,
    double ContrastScrimOpacity,
    bool ShouldAnimateLiquidRainbow);

internal static class MainWindowBackgroundPolicy
{
    internal const string ModeSettingKey = "MainWindow.BackgroundMode";
    internal const string ImageFileSettingKey = "MainWindow.BackgroundImageFile";
    internal const string ImageDisplayNameSettingKey = "MainWindow.BackgroundImageDisplayName";

    internal static readonly IReadOnlyList<string> AllSettingKeys =
    [
        ModeSettingKey,
        ImageFileSettingKey,
        ImageDisplayNameSettingKey
    ];

    internal const string DefaultModeToken = "default";
    internal const string LiquidRainbowModeToken = "liquid-rainbow";
    internal const string LocalImageModeToken = "local-image";

    internal const string SettingsHeader = "外观";
    internal const string SettingsSubtitle = "自定义主窗口背景。仅保存在当前设备，不参与云同步。";
    internal const string ModeSelectorHeader = "主窗口背景";
    internal const string DefaultOptionLabel = "默认（系统云母）";
    internal const string LiquidRainbowOptionLabel = "液态彩虹";
    internal const string LocalImageOptionLabel = "本地图片";

    internal const string DefaultModeDescription = "使用 Windows 系统云母背景，随系统浅色或深色主题自适应。";
    internal const string LiquidRainbowDescription = "流畅渐变极光动效，自动叠加可读性遮罩，并在减少动画或窗口离开屏幕时暂停。";
    internal const string LocalImageDescription = "选择本地图片作为主窗口背景，自动裁剪铺满并叠加可读性遮罩。";

    internal const string BoundedImageHint = "支持 PNG、JPG、WebP、BMP，单张不超过 10 MB，最大 8192×8192 像素。";
    internal const string NoImageSelectedHint = "尚未选择图片，当前暂用默认背景。";
    internal const string LoadFailedNotice = "未能读取外观设置，暂时使用默认背景。";
    internal const string SaveFailedNotice = "未能保存外观设置，已恢复原状态。请重试。";
    internal const string HighContrastFallbackNotice = "系统已开启高对比度模式，自定义背景已暂停并回退为系统默认外观。";
    internal const string ReducedMotionNotice = "系统已开启减弱动画，液态彩虹将以静态柔和背景显示。";
    internal const string MissingImageFallbackNotice = "已保存的背景图片不可用或已被移除，当前已安全回退为默认背景。请重新选择图片。";
    internal const string ImageLoadFailedFallbackNotice = "背景图片加载失败，当前已安全回退为默认背景。请重新选择其他图片。";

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

    internal static MainWindowBackgroundRenderState Resolve(MainWindowBackgroundRenderInput input)
    {
        if (input.IsHighContrast)
        {
            return new MainWindowBackgroundRenderState(
                EffectiveMode: MainWindowBackgroundEffectiveMode.Default,
                FallbackReason: input.RequestedMode == MainWindowBackgroundMode.Default
                    ? MainWindowBackgroundFallbackReason.None
                    : MainWindowBackgroundFallbackReason.HighContrast,
                ShowCustomSurface: false,
                ShowLiquidRainbow: false,
                ShowLocalImage: false,
                ShowContrastScrim: false,
                ContrastScrimOpacity: 0.0,
                ShouldAnimateLiquidRainbow: false);
        }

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

                return new MainWindowBackgroundRenderState(
                    EffectiveMode: MainWindowBackgroundEffectiveMode.LiquidRainbow,
                    FallbackReason: MainWindowBackgroundFallbackReason.None,
                    ShowCustomSurface: true,
                    ShowLiquidRainbow: true,
                    ShowLocalImage: false,
                    ShowContrastScrim: true,
                    ContrastScrimOpacity: input.IsLightTheme ? 0.56 : 0.50,
                    ShouldAnimateLiquidRainbow: shouldAnimate);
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
                        ShowCustomSurface: false,
                        ShowLiquidRainbow: false,
                        ShowLocalImage: false,
                        ShowContrastScrim: false,
                        ContrastScrimOpacity: 0.0,
                        ShouldAnimateLiquidRainbow: false);
                }

                return new MainWindowBackgroundRenderState(
                    EffectiveMode: MainWindowBackgroundEffectiveMode.LocalImage,
                    FallbackReason: MainWindowBackgroundFallbackReason.None,
                    ShowCustomSurface: true,
                    ShowLiquidRainbow: false,
                    ShowLocalImage: true,
                    ShowContrastScrim: true,
                    ContrastScrimOpacity: input.IsLightTheme ? 0.68 : 0.62,
                    ShouldAnimateLiquidRainbow: false);
            }

            default:
                return new MainWindowBackgroundRenderState(
                    EffectiveMode: MainWindowBackgroundEffectiveMode.Default,
                    FallbackReason: MainWindowBackgroundFallbackReason.None,
                    ShowCustomSurface: false,
                    ShowLiquidRainbow: false,
                    ShowLocalImage: false,
                    ShowContrastScrim: false,
                    ContrastScrimOpacity: 0.0,
                    ShouldAnimateLiquidRainbow: false);
        }
    }

    internal static string GetModeDescription(MainWindowBackgroundMode mode) => mode switch
    {
        MainWindowBackgroundMode.LiquidRainbow => LiquidRainbowDescription,
        MainWindowBackgroundMode.LocalImage => LocalImageDescription,
        _ => DefaultModeDescription
    };

    internal static string GetPreviewBadgeText(MainWindowBackgroundRenderState state)
    {
        if (state.FallbackReason == MainWindowBackgroundFallbackReason.HighContrast)
            return "高对比度回退";

        if (state.FallbackReason is MainWindowBackgroundFallbackReason.MissingImage
            or MainWindowBackgroundFallbackReason.ImageLoadFailed)
            return "已回退为默认";

        return state.EffectiveMode switch
        {
            MainWindowBackgroundEffectiveMode.LiquidRainbow =>
                state.ShouldAnimateLiquidRainbow ? "液态彩虹" : "液态彩虹 · 静态",
            MainWindowBackgroundEffectiveMode.LocalImage => "本地图片",
            _ => "系统云母"
        };
    }
}
