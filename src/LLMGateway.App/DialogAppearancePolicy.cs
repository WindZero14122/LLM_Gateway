namespace LLMGateway.App;

internal enum DialogSurfaceKind
{
    SolidSystemFallback = 0,
    MicaTranslucent = 1,
    FrostedGlass = 2,
    LiquidGlass = 3
}

internal readonly record struct DialogAppearanceInput(
    WindowMaterialStyle MaterialStyle,
    MainWindowBackgroundMode BackgroundMode,
    bool IsLightTheme,
    bool IsHighContrast,
    bool SystemTransparencyEnabled);

internal readonly record struct DialogAppearanceSpec(
    DialogSurfaceKind SurfaceKind,
    bool UseSolidSystemFallback,
    byte TintA,
    byte TintR,
    byte TintG,
    byte TintB,
    double TintOpacity,
    double LuminosityOpacity,
    byte FallbackA,
    byte FallbackR,
    byte FallbackG,
    byte FallbackB,
    byte BorderA,
    byte BorderR,
    byte BorderG,
    byte BorderB,
    byte SmokeA,
    byte SmokeR,
    byte SmokeG,
    byte SmokeB);

internal static class DialogAppearancePolicy
{
    internal static DialogAppearanceSpec Resolve(DialogAppearanceInput input)
    {
        if (input.IsHighContrast || !input.SystemTransparencyEnabled)
        {
            return new DialogAppearanceSpec(
                SurfaceKind: DialogSurfaceKind.SolidSystemFallback,
                UseSolidSystemFallback: true,
                TintA: 255,
                TintR: input.IsLightTheme ? (byte)243 : (byte)32,
                TintG: input.IsLightTheme ? (byte)243 : (byte)32,
                TintB: input.IsLightTheme ? (byte)243 : (byte)32,
                TintOpacity: 1.0,
                LuminosityOpacity: 1.0,
                FallbackA: 255,
                FallbackR: input.IsLightTheme ? (byte)243 : (byte)32,
                FallbackG: input.IsLightTheme ? (byte)243 : (byte)32,
                FallbackB: input.IsLightTheme ? (byte)243 : (byte)32,
                BorderA: 255,
                BorderR: input.IsLightTheme ? (byte)216 : (byte)64,
                BorderG: input.IsLightTheme ? (byte)216 : (byte)64,
                BorderB: input.IsLightTheme ? (byte)216 : (byte)64,
                SmokeA: (byte)(input.IsLightTheme ? 72 : 112),
                SmokeR: 0,
                SmokeG: 0,
                SmokeB: 0);
        }

        var hasDynamicBackdrop = input.BackgroundMode != MainWindowBackgroundMode.Default;

        return input.MaterialStyle switch
        {
            WindowMaterialStyle.LiquidGlass => new DialogAppearanceSpec(
                SurfaceKind: DialogSurfaceKind.LiquidGlass,
                UseSolidSystemFallback: false,
                TintA: 255,
                TintR: input.IsLightTheme ? (byte)248 : (byte)26,
                TintG: input.IsLightTheme ? (byte)251 : (byte)32,
                TintB: input.IsLightTheme ? (byte)255 : (byte)46,
                TintOpacity: hasDynamicBackdrop
                    ? (input.IsLightTheme ? 0.56 : 0.52)
                    : (input.IsLightTheme ? 0.44 : 0.40),
                LuminosityOpacity: hasDynamicBackdrop
                    ? (input.IsLightTheme ? 0.72 : 0.62)
                    : (input.IsLightTheme ? 0.60 : 0.50),
                FallbackA: (byte)(input.IsLightTheme ? 228 : 220),
                FallbackR: input.IsLightTheme ? (byte)246 : (byte)24,
                FallbackG: input.IsLightTheme ? (byte)249 : (byte)30,
                FallbackB: input.IsLightTheme ? (byte)255 : (byte)44,
                BorderA: (byte)(input.IsLightTheme ? 180 : 110),
                BorderR: input.IsLightTheme ? (byte)255 : (byte)220,
                BorderG: input.IsLightTheme ? (byte)255 : (byte)234,
                BorderB: (byte)255,
                SmokeA: (byte)(hasDynamicBackdrop
                    ? (input.IsLightTheme ? 96 : 136)
                    : (input.IsLightTheme ? 72 : 112)),
                SmokeR: 0,
                SmokeG: 0,
                SmokeB: 0),

            WindowMaterialStyle.FrostedGlass => new DialogAppearanceSpec(
                SurfaceKind: DialogSurfaceKind.FrostedGlass,
                UseSolidSystemFallback: false,
                TintA: 255,
                TintR: input.IsLightTheme ? (byte)244 : (byte)28,
                TintG: input.IsLightTheme ? (byte)247 : (byte)32,
                TintB: input.IsLightTheme ? (byte)252 : (byte)40,
                TintOpacity: hasDynamicBackdrop
                    ? (input.IsLightTheme ? 0.72 : 0.68)
                    : (input.IsLightTheme ? 0.66 : 0.62),
                LuminosityOpacity: hasDynamicBackdrop
                    ? (input.IsLightTheme ? 0.84 : 0.76)
                    : (input.IsLightTheme ? 0.78 : 0.70),
                FallbackA: (byte)(input.IsLightTheme ? 238 : 232),
                FallbackR: input.IsLightTheme ? (byte)244 : (byte)28,
                FallbackG: input.IsLightTheme ? (byte)247 : (byte)32,
                FallbackB: input.IsLightTheme ? (byte)252 : (byte)40,
                BorderA: (byte)(input.IsLightTheme ? 86 : 78),
                BorderR: input.IsLightTheme ? (byte)28 : (byte)235,
                BorderG: input.IsLightTheme ? (byte)34 : (byte)240,
                BorderB: input.IsLightTheme ? (byte)46 : (byte)250,
                SmokeA: (byte)(hasDynamicBackdrop
                    ? (input.IsLightTheme ? 96 : 136)
                    : (input.IsLightTheme ? 76 : 116)),
                SmokeR: 0,
                SmokeG: 0,
                SmokeB: 0),

            _ => new DialogAppearanceSpec(
                SurfaceKind: DialogSurfaceKind.MicaTranslucent,
                UseSolidSystemFallback: false,
                TintA: 255,
                TintR: input.IsLightTheme ? (byte)246 : (byte)32,
                TintG: input.IsLightTheme ? (byte)248 : (byte)35,
                TintB: input.IsLightTheme ? (byte)252 : (byte)42,
                TintOpacity: hasDynamicBackdrop
                    ? (input.IsLightTheme ? 0.80 : 0.76)
                    : (input.IsLightTheme ? 0.76 : 0.72),
                LuminosityOpacity: hasDynamicBackdrop
                    ? (input.IsLightTheme ? 0.90 : 0.84)
                    : (input.IsLightTheme ? 0.86 : 0.80),
                FallbackA: (byte)(input.IsLightTheme ? 244 : 240),
                FallbackR: input.IsLightTheme ? (byte)246 : (byte)32,
                FallbackG: input.IsLightTheme ? (byte)248 : (byte)35,
                FallbackB: input.IsLightTheme ? (byte)252 : (byte)42,
                BorderA: (byte)(input.IsLightTheme ? 62 : 68),
                BorderR: input.IsLightTheme ? (byte)24 : (byte)228,
                BorderG: input.IsLightTheme ? (byte)28 : (byte)232,
                BorderB: input.IsLightTheme ? (byte)36 : (byte)240,
                SmokeA: (byte)(hasDynamicBackdrop
                    ? (input.IsLightTheme ? 88 : 128)
                    : (input.IsLightTheme ? 70 : 108)),
                SmokeR: 0,
                SmokeG: 0,
                SmokeB: 0)
        };
    }
}
