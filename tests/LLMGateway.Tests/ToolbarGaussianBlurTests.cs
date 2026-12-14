using LLMGateway.App;

namespace LLMGateway.Tests;

public class ToolbarGaussianBlurTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Red_cyan_boundary_becomes_soft_while_both_colors_remain_visible(bool light)
    {
        const int size = 64;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var i = (y * size + x) * 4;
            pixels[i] = pixels[i + 1] = x < size / 2 ? (byte)0 : (byte)255;
            pixels[i + 2] = x < size / 2 ? (byte)255 : (byte)0;
            pixels[i + 3] = 255;
        }
        var crop = ToolbarGaussianBlur.Apply(pixels, size, size, 8, 9, 48, 32, 4, 4, light);
        Assert.Equal(48 * 32 * 4, crop.Length);
        Assert.True(crop[2] > crop[0] + 30);
        Assert.True(crop[47 * 4] > crop[47 * 4 + 2] + 30);
        Assert.InRange(crop[24 * 4] - crop[23 * 4], 4, 20);
        Assert.All(Enumerable.Range(0, crop.Length / 4), i => Assert.Equal(255, crop[i * 4 + 3]));
    }

    [Fact]
    public void Crop_samples_past_its_edge_and_keeps_buffer_small()
    {
        var pixels = new byte[32 * 4];
        for (var x = 16; x < 32; x++) pixels[x * 4 + 2] = 255;
        var crop = ToolbarGaussianBlur.Apply(pixels, 32, 1, 16, 0, 16, 1, 3, 3, false);
        Assert.True(crop[2] < crop[^2] - 20);
        Assert.Equal((256, 144), ToolbarGaussianBlur.DownsampleSize(3840, 2160));
        Assert.Equal((64, 512), ToolbarGaussianBlur.DownsampleSize(512, 4096));
    }
    [Fact]
    public void Repeated_frames_reuse_workspace_without_leaking_previous_colors()
    {
        const int width = 256, height = 512, cropHeight = 160;
        var pixels = new byte[width * height * 4];
        for (var i = 2; i < pixels.Length; i += 4) pixels[i] = 255;
        _ = ToolbarGaussianBlur.Apply(pixels, width, height, 0, 0, width, cropHeight, 3, 3, false);
        Array.Clear(pixels);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var frame = ToolbarGaussianBlur.Apply(pixels, width, height, 0, height - cropHeight,
            width, cropHeight, 3, 3, false);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, frame.Length, frame.Length + 8192);
        Assert.Equal(new byte[] { 26, 18, 14, 255 }, frame.Take(4).ToArray());
        Assert.Equal(frame.Take(4), frame.TakeLast(4));
    }

}
