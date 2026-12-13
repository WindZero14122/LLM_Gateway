namespace LLMGateway.App;

internal readonly record struct SidebarTerminalSurfaceSpec(
    bool UseHighContrastSystemColors,
    byte ScrimA,
    byte ScrimR,
    byte ScrimG,
    byte ScrimB);

internal static class SidebarTerminalAppearancePolicy
{
    internal static SidebarTerminalSurfaceSpec Resolve(
        MainWindowBackgroundRenderState state,
        bool isLightTheme,
        bool systemTransparencyEnabled)
    {
        if (state.FallbackReason == MainWindowBackgroundFallbackReason.HighContrast ||
            state.EffectiveBackdrop == WindowEffectiveBackdropKind.HighContrastNone)
        {
            return new SidebarTerminalSurfaceSpec(
                UseHighContrastSystemColors: true,
                ScrimA: 255,
                ScrimR: 0,
                ScrimG: 0,
                ScrimB: 0);
        }

        if (!systemTransparencyEnabled)
        {
            return new SidebarTerminalSurfaceSpec(
                UseHighContrastSystemColors: false,
                ScrimA: 255,
                ScrimR: 12,
                ScrimG: 14,
                ScrimB: 18);
        }

        // Translucent dark terminal veil tailored to style and underlying background
        // while keeping >= 7:1 readability against #FFCCCCCC output text even over light themes.
        var hasCustomArt = state.EffectiveMode != MainWindowBackgroundEffectiveMode.Default;

        return (state.EffectiveMaterialStyle, isLightTheme, hasCustomArt) switch
        {
            // Liquid Glass: crispest sapphire-tinted dark glass veil
            (WindowMaterialStyle.LiquidGlass, true, _) => new(false, 214, 12, 16, 26),
            (WindowMaterialStyle.LiquidGlass, false, true) => new(false, 152, 10, 14, 24),
            (WindowMaterialStyle.LiquidGlass, false, false) => new(false, 166, 10, 14, 24),

            // Frosted Glass: soft neutral slate frost veil
            (WindowMaterialStyle.FrostedGlass, true, _) => new(false, 222, 14, 17, 23),
            (WindowMaterialStyle.FrostedGlass, false, true) => new(false, 174, 13, 16, 22),
            (WindowMaterialStyle.FrostedGlass, false, false) => new(false, 186, 13, 16, 22),

            // System Mica: balanced warm charcoal veil
            (_, true, _) => new(false, 228, 16, 18, 22),
            (_, false, true) => new(false, 182, 14, 16, 20),
            _ => new(false, 198, 14, 16, 20)
        };
    }

    internal static double ComputeContrastRatioAgainstDefaultForeground(
        SidebarTerminalSurfaceSpec spec,
        bool isLightTheme)
    {
        var bgBase = isLightTheme ? 255.0 : 18.0;
        var alpha = spec.ScrimA / 255.0;
        var r = bgBase * (1.0 - alpha) + spec.ScrimR * alpha;
        var g = bgBase * (1.0 - alpha) + spec.ScrimG * alpha;
        var b = bgBase * (1.0 - alpha) + spec.ScrimB * alpha;

        var bgLum = RelativeLuminance(r, g, b);
        var fgLum = RelativeLuminance(204.0, 204.0, 204.0); // #FFCCCCCC
        var lighter = Math.Max(fgLum, bgLum);
        var darker = Math.Min(fgLum, bgLum);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(double r255, double g255, double b255)
        => 0.2126 * Linearize(r255 / 255.0) +
           0.7152 * Linearize(g255 / 255.0) +
           0.0722 * Linearize(b255 / 255.0);

    private static double Linearize(double channel)
        => channel <= 0.03928
            ? channel / 12.92
            : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
