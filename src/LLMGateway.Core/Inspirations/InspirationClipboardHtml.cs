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

        foreach (var image in images)
        {
            html.Append("<p><img alt=\"")
                .Append(WebUtility.HtmlEncode(image.FileName))
                .Append("\" src=\"data:")
                .Append(WebUtility.HtmlEncode(image.MediaType))
                .Append(";base64,")
                .Append(Convert.ToBase64String(image.Bytes.Span))
                .Append("\"></p>");
        }

        return html.Append("</body></html>").ToString();
    }
}
