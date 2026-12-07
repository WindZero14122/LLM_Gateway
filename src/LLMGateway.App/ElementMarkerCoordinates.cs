using System.Text.Json;

namespace LLMGateway.App;

internal static class ElementMarkerCoordinates
{
    internal static string ToClipboardJson(string elementType, double x, double y, double width, double height,
        double scale, int screenOriginX, int screenOriginY)
    {
        int Pixel(double value) => (int)Math.Round(value * scale, MidpointRounding.AwayFromZero);
        var left = Pixel(x);
        var top = Pixel(y);
        var right = Pixel(x + width);
        var bottom = Pixel(y + height);
        var centerX = left + (right - left) / 2;
        var centerY = top + (bottom - top) / 2;
        return JsonSerializer.Serialize(new
        {
            app = "LLM Gateway",
            elementType,
            scale,
            windowDip = new { x, y, width, height },
            screenPx = new
            {
                left = screenOriginX + left,
                top = screenOriginY + top,
                right = screenOriginX + right,
                bottom = screenOriginY + bottom,
                width = right - left,
                height = bottom - top,
                centerX = screenOriginX + centerX,
                centerY = screenOriginY + centerY
            }
        }, new JsonSerializerOptions { WriteIndented = true });
    }
}
