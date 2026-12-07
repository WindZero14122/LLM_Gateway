using System.Text.Json;
using LLMGateway.App;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ElementMarkerCoordinatesTests
{
    [Theory]
    [InlineData(1, 100, 200, 110, 220, 140, 260, 125, 240)]
    [InlineData(1.5, -1920, -40, -1905, -10, -1860, 50, -1883, 20)]
    public void Clipboard_reports_screen_pixels_and_window_dip_independently(
        double scale, int originX, int originY, int left, int top, int right, int bottom, int centerX, int centerY)
    {
        using var doc = JsonDocument.Parse(ElementMarkerCoordinates.ToClipboardJson(
            "Button", 10, 20, 30, 40, scale, originX, originY));
        var root = doc.RootElement;
        var screen = root.GetProperty("screenPx");
        Assert.Equal(left, screen.GetProperty("left").GetInt32());
        Assert.Equal(top, screen.GetProperty("top").GetInt32());
        Assert.Equal(right, screen.GetProperty("right").GetInt32());
        Assert.Equal(bottom, screen.GetProperty("bottom").GetInt32());
        Assert.Equal(centerX, screen.GetProperty("centerX").GetInt32());
        Assert.Equal(centerY, screen.GetProperty("centerY").GetInt32());
        Assert.Equal(10d, root.GetProperty("windowDip").GetProperty("x").GetDouble());
        Assert.Equal("Button", root.GetProperty("elementType").GetString());
    }
}
