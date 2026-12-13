namespace LLMGateway.App;

internal readonly record struct LiquidRgb(byte R, byte G, byte B);

internal readonly record struct LiquidLobeState(
    double CenterXNorm,
    double CenterYNorm,
    double DiameterScale,
    double ScaleX,
    double ScaleY,
    double RotationDeg,
    double Opacity,
    LiquidRgb CoreColor,
    LiquidRgb MidColor,
    LiquidRgb EdgeColor);

internal readonly record struct LiquidVeilState(
    double StartX,
    double StartY,
    double EndX,
    double EndY,
    double Opacity,
    LiquidRgb ColorA,
    LiquidRgb ColorB,
    LiquidRgb ColorC);

internal readonly record struct LiquidRainbowFrame(
    LiquidRgb BaseStart,
    LiquidRgb BaseMid,
    LiquidRgb BaseEnd,
    LiquidLobeState[] Lobes,
    LiquidVeilState Veil);

/// <summary>
/// Deterministic Neural Expressive gradient field evaluator.
/// Produces large, soft, overlapping luminous gradients with organic motion,
/// breathing scale, and continuous hue morphing across Light and Dark palettes.
/// </summary>
internal static class LiquidRainbowFieldModel
{
    internal const double StaticCanonicalPhaseSeconds = 2.4;

    private readonly record struct LobeSpec(
        double BaseX,
        double BaseY,
        double AmpX,
        double AmpY,
        double PeriodSeconds,
        double PhaseOffset,
        double DiameterScale,
        double BaseScaleX,
        double BaseScaleY,
        double ScaleAmp,
        double BaseRotDeg,
        double RotAmpDeg,
        double BaseOpacity,
        double OpacityAmp,
        double HueCycleSeconds,
        LiquidRgb LightFrom,
        LiquidRgb LightTo,
        LiquidRgb DarkFrom,
        LiquidRgb DarkTo);

    // Tune the sRGB endpoints directly so saturated channels still move throughout
    // the cycle. Jade and amber flank the cooler blue/violet and warmer rose fields.
    private static readonly LobeSpec[] Specs =
    [
        new(
            BaseX: 0.24, BaseY: 0.26, AmpX: 0.26, AmpY: 0.22,
            PeriodSeconds: 7.2, PhaseOffset: 0.2, DiameterScale: 0.94,
            BaseScaleX: 1.06, BaseScaleY: 0.96, ScaleAmp: 0.14,
            BaseRotDeg: 10.0, RotAmpDeg: 22.0,
            BaseOpacity: 0.96, OpacityAmp: 0.02, HueCycleSeconds: 9.4,
            LightFrom: new(12, 135, 255), LightTo: new(80, 86, 252),
            DarkFrom: new(10, 118, 254), DarkTo: new(81, 58, 247)),
        new(
            BaseX: 0.76, BaseY: 0.24, AmpX: 0.24, AmpY: 0.26,
            PeriodSeconds: 8.9, PhaseOffset: 1.6, DiameterScale: 1.02,
            BaseScaleX: 0.96, BaseScaleY: 1.08, ScaleAmp: 0.15,
            BaseRotDeg: -14.0, RotAmpDeg: 24.0,
            BaseOpacity: 0.93, OpacityAmp: 0.03, HueCycleSeconds: 11.1,
            LightFrom: new(144, 73, 251), LightTo: new(250, 57, 166),
            DarkFrom: new(135, 42, 248), DarkTo: new(240, 32, 150)),
        new(
            BaseX: 0.52, BaseY: 0.47, AmpX: 0.28, AmpY: 0.22,
            PeriodSeconds: 10.6, PhaseOffset: 3.1, DiameterScale: 0.93,
            BaseScaleX: 1.08, BaseScaleY: 1.02, ScaleAmp: 0.13,
            BaseRotDeg: 16.0, RotAmpDeg: 26.0,
            BaseOpacity: 0.92, OpacityAmp: 0.03, HueCycleSeconds: 8.7,
            LightFrom: new(8, 222, 139), LightTo: new(10, 178, 249),
            DarkFrom: new(5, 190, 119), DarkTo: new(6, 161, 246)),
        new(
            BaseX: 0.19, BaseY: 0.78, AmpX: 0.26, AmpY: 0.20,
            PeriodSeconds: 12.3, PhaseOffset: 4.5, DiameterScale: 0.92,
            BaseScaleX: 1.02, BaseScaleY: 0.94, ScaleAmp: 0.14,
            BaseRotDeg: -12.0, RotAmpDeg: 20.0,
            BaseOpacity: 0.96, OpacityAmp: 0.02, HueCycleSeconds: 10.5,
            LightFrom: new(255, 84, 69), LightTo: new(250, 49, 154),
            DarkFrom: new(255, 66, 66), DarkTo: new(239, 30, 159)),
        new(
            BaseX: 0.80, BaseY: 0.74, AmpX: 0.24, AmpY: 0.24,
            PeriodSeconds: 9.7, PhaseOffset: 5.4, DiameterScale: 0.91,
            BaseScaleX: 0.96, BaseScaleY: 1.06, ScaleAmp: 0.14,
            BaseRotDeg: 8.0, RotAmpDeg: 22.0,
            BaseOpacity: 0.85, OpacityAmp: 0.03, HueCycleSeconds: 12.0,
            LightFrom: new(255, 204, 30), LightTo: new(255, 104, 49),
            DarkFrom: new(255, 138, 12), DarkTo: new(251, 76, 33))
    ];

    internal static LiquidRainbowFrame Evaluate(double elapsedSeconds, bool isLightTheme)
    {
        var t = double.IsFinite(elapsedSeconds) && elapsedSeconds >= 0.0
            ? elapsedSeconds
            : StaticCanonicalPhaseSeconds;

        var baseShiftA = 0.5 + 0.5 * Math.Sin(t * (2.0 * Math.PI / 14.0));
        var baseShiftB = 0.5 + 0.5 * Math.Cos(t * (2.0 * Math.PI / 17.0));

        var baseStart = isLightTheme
            ? LerpColor(new(203, 245, 255), new(221, 227, 255), baseShiftA)
            : LerpColor(new(2, 6, 48), new(12, 4, 54), baseShiftA);
        var baseMid = isLightTheme
            ? LerpColor(new(225, 248, 245), new(255, 234, 246), baseShiftB)
            : LerpColor(new(7, 36, 30), new(17, 25, 36), baseShiftB);
        var baseEnd = isLightTheme
            ? LerpColor(new(255, 214, 192), new(255, 236, 176), baseShiftA)
            : LerpColor(new(44, 7, 17), new(50, 12, 6), baseShiftB);

        var lobes = new LiquidLobeState[Specs.Length];
        for (var i = 0; i < Specs.Length; i++)
        {
            var spec = Specs[i];
            var omega = 1.6 * 2.0 * Math.PI / spec.PeriodSeconds;
            var angle = t * omega + spec.PhaseOffset;
            var secondary = t * (omega * 0.63) + spec.PhaseOffset * 1.37;

            var cx = spec.BaseX + 1.1 * spec.AmpX * (0.72 * Math.Sin(angle) + 0.28 * Math.Cos(secondary));
            var cy = spec.BaseY + 1.1 * spec.AmpY * (0.72 * Math.Cos(angle * 0.85 + 0.4) + 0.28 * Math.Sin(secondary));

            var scaleX = spec.BaseScaleX + spec.ScaleAmp * Math.Sin(angle * 1.15 + 0.8);
            var scaleY = spec.BaseScaleY + spec.ScaleAmp * Math.Cos(angle * 0.95 + 1.4);
            var rot = spec.BaseRotDeg + spec.RotAmpDeg * Math.Sin(angle * 0.75);
            var opacity = Math.Clamp(spec.BaseOpacity + spec.OpacityAmp * Math.Sin(secondary + 0.5), 0.55, 0.98);

            var hueBlend = 0.5 + 0.5 * Math.Sin(t * (1.3 * 2.0 * Math.PI / spec.HueCycleSeconds) + spec.PhaseOffset);
            var fromColor = isLightTheme ? spec.LightFrom : spec.DarkFrom;
            var toColor = isLightTheme ? spec.LightTo : spec.DarkTo;
            // Let the radial alpha stops soften the edges. Mixing in too much of
            // the base here desaturates the broad overlaps between adjacent hues.
            var core = LerpColor(fromColor, toColor, hueBlend);
            var mid = LerpColor(core, baseMid, 0.02);
            var edge = LerpColor(core, baseMid, 0.08);

            lobes[i] = new LiquidLobeState(
                CenterXNorm: cx,
                CenterYNorm: cy,
                DiameterScale: spec.DiameterScale,
                ScaleX: scaleX,
                ScaleY: scaleY,
                RotationDeg: rot,
                Opacity: opacity,
                CoreColor: core,
                MidColor: mid,
                EdgeColor: edge);
        }

        var veilAngle = t * 1.6 * (2.0 * Math.PI / 13.0);
        var sx = 0.18 + 0.22 * Math.Sin(veilAngle);
        var sy = 0.12 + 0.20 * Math.Cos(veilAngle * 0.8);
        var veilColorMix = 0.5 + 0.5 * Math.Sin(t * (2.0 * Math.PI / 9.5) + 1.1);
        var veil = new LiquidVeilState(
            StartX: sx,
            StartY: sy,
            EndX: 1.0 - sx,
            EndY: 1.0 - sy,
            Opacity: 0.11,
            ColorA: isLightTheme
                ? LerpColor(new(72, 152, 255), new(34, 214, 214), veilColorMix)
                : LerpColor(new(56, 136, 255), new(28, 206, 214), veilColorMix),
            ColorB: isLightTheme
                ? LerpColor(new(156, 102, 252), new(232, 92, 184), veilColorMix)
                : LerpColor(new(152, 92, 255), new(226, 78, 174), veilColorMix),
            ColorC: isLightTheme
                ? LerpColor(new(255, 96, 109), new(255, 199, 52), veilColorMix)
                : LerpColor(new(252, 76, 95), new(252, 168, 32), veilColorMix));

        return new LiquidRainbowFrame(baseStart, baseMid, baseEnd, lobes, veil);
    }

    internal static LiquidRgb LerpColor(LiquidRgb from, LiquidRgb to, double factor)
    {
        var t = Math.Clamp(factor, 0.0, 1.0);
        return new LiquidRgb(
            R: (byte)Math.Round(from.R + (to.R - from.R) * t),
            G: (byte)Math.Round(from.G + (to.G - from.G) * t),
            B: (byte)Math.Round(from.B + (to.B - from.B) * t));
    }
}
