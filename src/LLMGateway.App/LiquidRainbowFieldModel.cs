namespace LLMGateway.App;

internal readonly record struct LiquidRgb(byte R, byte G, byte B);

internal readonly record struct LiquidLobeState(
    double CenterXNorm,
    double CenterYNorm,
    double WidthNorm,
    double HeightNorm,
    double RotationDeg,
    double Opacity,
    LiquidRgb From,
    LiquidRgb To,
    double Mix)
{
    // Compensate for source-over overlap so the band does not disappear
    // halfway through a hue transition. Neither weight can exceed one.
    internal double FromWeight => (1 - Mix) / (1 - 0.6 * Mix);

    // Rotate in unit space, then project each axis independently. A long sidebar
    // must not stretch a lobe's *width* to the height of the window (or vice versa).
    internal (double XX, double XY, double YX, double YY, double X, double Y) Project(double width, double height)
    {
        var (sin, cos) = Math.SinCos(RotationDeg * Math.PI / 180);
        return (WidthNorm * cos * width, WidthNorm * sin * height,
               -HeightNorm * sin * width, HeightNorm * cos * height,
                CenterXNorm * width, CenterYNorm * height);
    }
}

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

internal static class LiquidRainbowFieldModel
{
    internal const double StaticCanonicalPhaseSeconds = 2.4;
    internal const int LobeCount = 5;
    internal const int TextureSize = 256;

    // Cached radial sprites also work on surfaces where a composition-only
    // radial brush falls back to transparent. The cosine has zero slope at
    // both ends, with no visible central pin or hard rim.
    internal static byte[] CreateTexture(LiquidRgb color)
    {
        var pixels = new byte[TextureSize * TextureSize * 4];
        const double radius = TextureSize / 2.0;
        for (var y = 0; y < TextureSize; y++)
        for (var x = 0; x < TextureSize; x++)
        {
            var dx = (x + 0.5 - radius) / radius;
            var dy = (y + 0.5 - radius) / radius;
            var r = Math.Sqrt(dx * dx + dy * dy);
            if (r >= 1) continue;
            var alpha = 116 * (1 + Math.Cos(Math.PI * r));
            var i = (y * TextureSize + x) * 4;
            pixels[i] = (byte)Math.Round(color.B * (alpha / 255));
            pixels[i + 1] = (byte)Math.Round(color.G * (alpha / 255));
            pixels[i + 2] = (byte)Math.Round(color.R * (alpha / 255));
            pixels[i + 3] = (byte)Math.Round(alpha);
        }
        return pixels;
    }

    // One balanced pair per two pixels. The fixed seed anchors the same
    // quantization pattern across frames, resizes and mode switches.
    internal static void WriteDither(Stream buffer, int size)
    {
        if (size <= 0 || (size & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(size));
        var row = new byte[size * 4];
        var random = new Random(1403);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < row.Length; x += 8)
            {
                var level = (byte)random.Next(4);
                row[x] = row[x + 1] = row[x + 2] = level;
                row[x + 4] = row[x + 5] = row[x + 6] = (byte)(3 - level);
                row[x + 3] = row[x + 7] = 3;
            }
            buffer.Write(row);
        }
    }

    internal static LiquidRainbowFrame Evaluate(double elapsedSeconds, bool isLightTheme)
    {
        var t = double.IsFinite(elapsedSeconds) && elapsedSeconds >= 0.0
            ? elapsedSeconds
            : StaticCanonicalPhaseSeconds;

        double Wave(double period, double phase = 0) => Math.Sin(t * (Math.Tau / period) + phase);
        double Blend(double period, double phase = 0) => 0.5 + 0.5 * Wave(period, phase);

        var sky = Blend(14);
        var sea = Blend(17, 1.5);
        var baseStart = isLightTheme
            ? LerpColor(new(211, 243, 255), new(222, 229, 255), sky)
            : LerpColor(new(15, 38, 77), new(29, 35, 80), sky);
        var baseMid = isLightTheme
            ? LerpColor(new(221, 243, 253), new(233, 239, 255), sea)
            : LerpColor(new(12, 53, 74), new(20, 44, 77), sea);
        var baseEnd = isLightTheme
            ? LerpColor(new(209, 247, 239), new(200, 236, 255), sky)
            : LerpColor(new(10, 47, 62), new(20, 37, 70), sky);

        // Each band has a leading color and a trailing shoulder. Keep them
        // related as the path bends instead of drifting as five separate spots.
        var blueX = 0.40 + 0.29 * Wave(8.6, -1.1);
        var blueY = 0.33 + 0.18 * Wave(10.2, -1.6);
        var mintX = 0.46 + 0.22 * Wave(10.8, 0.8);
        var mintY = 0.73 + 0.19 * Wave(9.2, 1.7);
        // Ease off where both bright bands meet, keeping terminal text readable.
        var mintOpacity = isLightTheme ? 0.85 : 0.46 + 0.10 * Math.Clamp((mintY - blueY) / 0.4, 0, 1);
        var glow = Blend(12.8, -0.4);
        var blue = Blend(7.2);
        var mint = Blend(9.5, 1.1);
        LiquidLobeState[] lobes =
        [
            new(blueX + 0.32, blueY - 0.09 * Wave(8.6), 1.10, 0.54, -18 + 16 * Wave(11), isLightTheme ? 0.86 : 0.79,
                new(72, 93, 238), new(119, 93, 237), mint),
            new(blueX, blueY, 1.26, 0.46 + 0.07 * Wave(7.8), 20 + 15 * Wave(9.6), isLightTheme ? 0.70 : 0.72,
                new(18, 135, 249), new(7, 161, 230), blue),
            new(mintX - 0.34, mintY + 0.08 * Wave(9.2), 1.08, 0.55, 17 + 13 * Wave(9.6), isLightTheme ? 0.76 : 0.66,
                new(10, 124, 180), new(14, 133, 211), sky),
            new(mintX, mintY, 1.24, 0.48 + 0.06 * Wave(8.4), -23 + 14 * Wave(10.2), mintOpacity,
                new(14, 176, 155), new(42, 184, 133), mint),
            // Apricot only brushes the edge. The floor underneath stays cool.
            new(1.36 - 0.42 * glow, 0.70 + 0.22 * Wave(11.5), 0.55, 0.36, -23, (isLightTheme ? 0.95 : 0.51) * glow,
                new(255, 161, 88), new(255, 191, 99), blue)
        ];

        var sx = 0.18 + 0.22 * Wave(10.6);
        var sy = 0.12 + 0.20 * Wave(12.8, 1.5);
        var veil = new LiquidVeilState(sx, sy, 1 - sx, 1 - sy, 0.10,
            new(87, 175, 248), new(110, 117, 255), new(43, 204, 195));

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
