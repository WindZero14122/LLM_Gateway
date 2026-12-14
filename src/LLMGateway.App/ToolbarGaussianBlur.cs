namespace LLMGateway.App;

internal static class ToolbarGaussianBlur
{
    internal static (int Width, int Height) DownsampleSize(uint width, uint height)
    {
        var scale = Math.Min(1d, Math.Min(256d / Math.Max(1u, width), 512d / Math.Max(1u, height)));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    // Separable, normalized Gaussian. Blur the full source first so the region
    // under the toolbar inherits adjoining pixels rather than smearing crop edges.
    internal static byte[] Apply(byte[] source, int width, int height, int x, int y,
        int cropWidth, int cropHeight, double sigmaX, double sigmaY, bool light)
    {
        if (source.Length != checked(width * height * 4) || x < 0 || y < 0 ||
            cropWidth < 1 || cropHeight < 1 || x + cropWidth > width || y + cropHeight > height)
            throw new ArgumentException("Invalid toolbar frame bounds.");

        var horizontalKernel = Kernel(sigmaX);
        var verticalKernel = Kernel(sigmaY);
        var horizontal = new float[cropWidth * height * 3];
        var result = new byte[cropWidth * cropHeight * 4];
        var xr = horizontalKernel.Length / 2;
        var yr = verticalKernel.Length / 2;
        for (var row = 0; row < height; row++)
        for (var column = 0; column < cropWidth; column++)
        {
            var target = (row * cropWidth + column) * 3;
            for (var k = -xr; k <= xr; k++)
            {
                var index = (row * width + Math.Clamp(x + column + k, 0, width - 1)) * 4;
                var weight = horizontalKernel[k + xr];
                horizontal[target] += source[index] * weight;
                horizontal[target + 1] += source[index + 1] * weight;
                horizontal[target + 2] += source[index + 2] * weight;
            }
        }

        ReadOnlySpan<byte> tint = light ? [255, 251, 248] : [42, 29, 23];
        var strength = light ? 0.68f : 0.63f;
        for (var row = 0; row < cropHeight; row++)
        for (var column = 0; column < cropWidth; column++)
        {
            var offset = (row * cropWidth + column) * 4;
            for (var channel = 0; channel < 3; channel++)
            {
                var value = 0f;
                for (var k = -yr; k <= yr; k++)
                    value += horizontal[(Math.Clamp(y + row + k, 0, height - 1) * cropWidth + column) * 3 + channel] * verticalKernel[k + yr];
                result[offset + channel] = (byte)Math.Clamp((int)MathF.Round(value * (1 - strength) + tint[channel] * strength), 0, 255);
            }
            result[offset + 3] = 255;
        }
        return result;
    }

    private static float[] Kernel(double sigma)
    {
        sigma = Math.Clamp(sigma, 0.5d, 16d);
        var radius = (int)Math.Ceiling(sigma * 3);
        var weights = new float[2 * radius + 1];
        for (var i = -radius; i <= radius; i++) weights[i + radius] = (float)Math.Exp(-i * i / (2 * sigma * sigma));
        var total = weights.Sum();
        for (var i = 0; i < weights.Length; i++) weights[i] /= total;
        return weights;
    }
}
