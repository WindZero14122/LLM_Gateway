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

        // Let the selected page material show through the terminal. Theme-specific
        // foreground colors preserve readability without covering the whole backdrop.
        return new SidebarTerminalSurfaceSpec(
            UseHighContrastSystemColors: false,
            ScrimA: 0,
            ScrimR: 0,
            ScrimG: 0,
            ScrimB: 0);
    }

    internal static double ComputeContrastRatio(SidebarTerminalSurfaceSpec spec, bool isLightTheme)
    {
        var bgBase = isLightTheme ? 255.0 : 18.0;
        var alpha = spec.ScrimA / 255.0;
        var r = bgBase * (1.0 - alpha) + spec.ScrimR * alpha;
        var g = bgBase * (1.0 - alpha) + spec.ScrimG * alpha;
        var b = bgBase * (1.0 - alpha) + spec.ScrimB * alpha;
        var bgLum = RelativeLuminance(r, g, b);
        var foreground = spec.ScrimA == 255 || !isLightTheme ? 232.0 : 28.0;
        var fgLum = RelativeLuminance(foreground, foreground, foreground);
        return (Math.Max(fgLum, bgLum) + 0.05) / (Math.Min(fgLum, bgLum) + 0.05);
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
