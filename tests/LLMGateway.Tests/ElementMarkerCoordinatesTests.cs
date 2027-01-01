using System.Text.Json;
using LLMGateway.App;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ElementMarkerCoordinatesTests
{
    [Fact]
    public void Hint_moves_on_approach_and_stays_in_the_new_corner_until_approached_again()
    {
        var initial = ElementMarkerCoordinates.PlaceHint(0, 620, 480, 200, 60, 300, 220);
        Assert.Equal((0, 12d, 48d), initial);

        var moved = ElementMarkerCoordinates.PlaceHint(initial.Corner, 620, 480, 200, 60, 220, 80);
        Assert.NotEqual(initial.Corner, moved.Corner);
        Assert.Equal(moved, ElementMarkerCoordinates.PlaceHint(moved.Corner, 620, 480, 200, 60, 300, 220));
        Assert.NotEqual(moved.Corner, ElementMarkerCoordinates.PlaceHint(moved.Corner, 620, 480, 200, 60,
            moved.Left + 100, moved.Top + 30).Corner);
    }

    [Fact]
    public void Hint_stays_within_a_narrow_window_when_avoiding_the_pointer()
    {
        var moved = ElementMarkerCoordinates.PlaceHint(0, 200, 180, 176, 70, 100, 65);
        Assert.InRange(moved.Left, 0, 24);
        Assert.InRange(moved.Top, 0, 110);
        Assert.True(moved.Top > 65 + 24);
    }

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

    [Fact]
    public void Clipboard_adds_runtime_metadata_without_changing_coordinate_fields()
    {
        var metadata = new Dictionary<string, object?>
        {
            ["name"] = "HomeFloatingActionBar",
            ["automationId"] = "HomeFloatingActionBar",
            ["elementPath"] = "MainPage > Border#HomeFloatingActionBar",
            ["theme"] = "Dark",
            ["hostKind"] = "WindowContent"
        };
        using var doc = JsonDocument.Parse(ElementMarkerCoordinates.ToClipboardJson(
            "Border", 8, 84, 334, 222, 2, 100, 200, metadata));
        var root = doc.RootElement;
        Assert.Equal("HomeFloatingActionBar", root.GetProperty("name").GetString());
        Assert.Equal("MainPage > Border#HomeFloatingActionBar", root.GetProperty("elementPath").GetString());
        Assert.Equal("WindowContent", root.GetProperty("hostKind").GetString());
        Assert.Equal(334d, root.GetProperty("windowDip").GetProperty("width").GetDouble());
        Assert.Equal(116, root.GetProperty("screenPx").GetProperty("left").GetInt32());
    }
}
