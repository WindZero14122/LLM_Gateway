using System.Globalization;
using System.Text;

namespace LLMGateway.Core.Inspirations;

/// <summary>Builds an RTF clipboard format with selectable text and embedded PNG images.</summary>
public static class InspirationClipboardRtf
{
    public static string CreateDocument(string content, IEnumerable<InspirationClipboardImage> images)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(images);

        var normalizedContent = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var document = new StringBuilder(@"{\rtf1\ansi\deff0\uc1{\fonttbl{\f0\fnil Segoe UI;}}\viewkind4\f0\fs22 ");
        AppendEscapedText(document, normalizedContent);

        foreach (var image in images)
        {
            var pictureType = image.MediaType.ToLowerInvariant() switch
            {
                "image/png" => "\\pngblip",
                "image/jpeg" or "image/jpg" => "\\jpegblip",
                _ => throw new ArgumentException($"RTF clipboard does not support image type '{image.MediaType}'.", nameof(images))
            };

            document.Append(@"\par {\pict").Append(pictureType);
            AppendPngDimensions(document, image);
            document.Append(' ').Append(Convert.ToHexString(image.Bytes.Span)).Append('}');
        }

        return document.Append('}').ToString();
    }

    private static void AppendEscapedText(StringBuilder target, string text)
    {
        foreach (var character in text)
        {
            switch (character)
            {
                case '\\':
                    target.Append(@"\\");
                    break;
                case '{':
                    target.Append(@"\{");
                    break;
                case '}':
                    target.Append(@"\}");
                    break;
                case '\n':
                    target.Append(@"\par ");
                    break;
                case '\t':
                    target.Append(@"\tab ");
                    break;
                default:
                    if (character is >= ' ' and <= '~')
                        target.Append(character);
                    else
                        target.Append(@"\u").Append(unchecked((short)character).ToString(CultureInfo.InvariantCulture)).Append('?');
                    break;
            }
        }
    }

    private static void AppendPngDimensions(StringBuilder target, InspirationClipboardImage image)
    {
        var bytes = image.Bytes.Span;
        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < 24 || !bytes[..8].SequenceEqual(pngSignature) ||
            !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
            return;

        var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue)
            return;

        target.Append(@"\picw").Append(width.ToString(CultureInfo.InvariantCulture))
            .Append(@"\pich").Append(height.ToString(CultureInfo.InvariantCulture));
    }
}
