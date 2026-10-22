using System.Net;
using System.Text;

namespace LLMGateway.Core.Inspirations;

public sealed record InspirationClipboardImage(string FileName, string MediaType, ReadOnlyMemory<byte> Bytes);

/// <summary>Creates one rich-text payload so paste targets can keep text and images together.</summary>
public static class InspirationClipboardHtml
{
    public static string CreateDocument(string content, IEnumerable<InspirationClipboardImage> images)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(images);

        var normalizedContent = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var html = new StringBuilder("<!doctype html><html><body><div>")
            .Append(WebUtility.HtmlEncode(normalizedContent).Replace("\n", "<br>", StringComparison.Ordinal))
            .Append("</div>");

        // Keep images in the rich payload without text-bearing HTML elements. Some
        // paste targets flatten an empty-alt image into the literal word "image".
        foreach (var image in images)
        {
            html.Append("<span data-image-src=\"data:")
                .Append(WebUtility.HtmlEncode(image.MediaType))
                .Append(";base64,")
                .Append(Convert.ToBase64String(image.Bytes.Span))
                .Append("\"></span>");
        }

        return html.Append("</body></html>").ToString();
    }
}
