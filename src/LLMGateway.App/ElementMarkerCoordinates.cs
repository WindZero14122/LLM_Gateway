using System.Text.Json;

namespace LLMGateway.App;

internal static class ElementMarkerCoordinates
{
    internal static (int Corner, double Left, double Top) PlaceHint(
        int currentCorner, double width, double height, double hintWidth, double hintHeight,
        double pointerX, double pointerY)
    {
        const double margin = 12;
        const double clearance = 24;
        var maxLeft = Math.Max(0, width - hintWidth);
        var maxTop = Math.Max(0, height - hintHeight);
        (int Corner, double Left, double Top) At(int corner) => (corner,
            (corner & 1) == 0 ? Math.Min(margin, maxLeft) : Math.Max(0, maxLeft - margin),
            (corner & 2) == 0 ? Math.Min(48, maxTop) : Math.Max(0, maxTop - margin));

        double Distance((int Corner, double Left, double Top) spot)
        {
            var dx = Math.Max(0, Math.Max(spot.Left - pointerX, pointerX - spot.Left - hintWidth));
            var dy = Math.Max(0, Math.Max(spot.Top - pointerY, pointerY - spot.Top - hintHeight));
            return dx * dx + dy * dy;
        }

        var best = At(currentCorner);
        var distance = Distance(best);
        if (distance >= clearance * clearance) return best;
        for (var corner = 0; corner < 4; corner++)
        {
            var alternative = At(corner);
            var nextDistance = Distance(alternative);
            if (nextDistance <= distance) continue;
            best = alternative;
            distance = nextDistance;
        }
        return best;
    }

    internal static string ToClipboardJson(string elementType, double x, double y, double width, double height,
        double scale, int screenOriginX, int screenOriginY, IReadOnlyDictionary<string, object?>? metadata = null)
    {
        int Pixel(double value) => (int)Math.Round(value * scale, MidpointRounding.AwayFromZero);
        var left = Pixel(x);
        var top = Pixel(y);
        var right = Pixel(x + width);
        var bottom = Pixel(y + height);
        var centerX = left + (right - left) / 2;
        var centerY = top + (bottom - top) / 2;
        var payload = new Dictionary<string, object?>
        {
            ["app"] = "LLM Gateway",
            ["elementType"] = elementType,
            ["scale"] = scale,
            ["windowDip"] = new { x, y, width, height },
            ["screenPx"] = new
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
        };
        if (metadata is not null)
            foreach (var (key, value) in metadata)
                payload[key] = value;
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
    }
}
