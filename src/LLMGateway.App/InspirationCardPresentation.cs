namespace LLMGateway.App;

public static class InspirationCardPresentation
{
    // Eleven-pixel corner slices preserve the 8 DIP radius. The transparent middle stretches freely.
    internal const int RimSize = 24;

    internal static byte[] CreateStatusRim(byte red, byte green, byte blue)
    {
        const double radius = 8;
        const double half = RimSize / 2.0;
        var pixels = new byte[RimSize * RimSize * 4];
        for (var y = 0; y < RimSize; y++)
        for (var x = 0; x < RimSize; x++)
        {
            var dx = Math.Abs(x + 0.5 - half) - (half - radius);
            var dy = Math.Abs(y + 0.5 - half) - (half - radius);
            var distance = radius - (dx > 0 && dy > 0 ? Math.Sqrt(dx * dx + dy * dy) : Math.Max(dx, dy));
            if (distance <= 0 || distance >= 7) continue;

            // A soft peak just inside the card, fading to zero before the text or controls.
            var t = (distance - 1.25) / 1.9;
            var alpha = (byte)Math.Round(89 * Math.Exp(-0.5 * t * t) * Math.Min(1, distance + 0.15));
            var i = (y * RimSize + x) * 4;
            pixels[i] = (byte)((blue * alpha + 127) / 255);
            pixels[i + 1] = (byte)((green * alpha + 127) / 255);
            pixels[i + 2] = (byte)((red * alpha + 127) / 255);
            pixels[i + 3] = alpha;
        }

        return pixels;
    }

    public const string AttachmentPreviewTag = "AttachmentPreview";
    public const string AttachmentPreviewElementName = "AttachmentPreviewGrid";

    public static bool ShouldShowActiveReviewingButton(bool isReviewing) => isReviewing;

    public static bool ShouldShowInactiveReviewingButton(bool isReviewing) => !isReviewing;

    public static bool IsAttachmentPreviewTarget(string? elementName, object? tag, bool isAttachedController)
    {
        if (string.Equals(elementName, AttachmentPreviewElementName, StringComparison.Ordinal))
            return true;

        if (tag is string stringTag && string.Equals(stringTag, AttachmentPreviewTag, StringComparison.Ordinal))
            return true;

        return isAttachedController;
    }
}

public static class InspirationSaveStatePolicy
{
    public static bool HasUnsavedCreateDraft(string? text, int pendingImageCount)
        => !string.IsNullOrWhiteSpace(text) || pendingImageCount > 0;
}