using System.IO.Compression;
using System.Text;

namespace LLMGateway.Server.Testing;

/// <summary>
/// Program-generated vision test images. The image is generated locally with
/// known ground truth, so the gateway never relies on external generation.
/// PNG 输出（v0.8.6）：多数视觉 API（含 DeepSeek）不接受 BMP，BMP 会 400。
/// </summary>
public static class VisionTestImage
{
    /// <summary>256×256 white image with a blue circle on the left and a red triangle on the right（PNG base64）。</summary>
    public static string BlueCircleRedTriangle()
    {
        const int width = 256;
        const int height = 256;
        var pixels = new byte[width * height * 3];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // Default white.
                var offset = (y * width + x) * 3;
                pixels[offset] = 255;
                pixels[offset + 1] = 255;
                pixels[offset + 2] = 255;

                // Blue circle centered at (100, 100), radius 60 (RGB).
                var dx = x - 100;
                var dy = y - 100;
                if (dx * dx + dy * dy <= 60 * 60)
                {
                    pixels[offset] = 0;      // R
                    pixels[offset + 1] = 0;  // G
                    pixels[offset + 2] = 255; // B
                }

                // Red triangle with vertices (170,170) (240,170) (205,240).
                if (InTriangle(x, y, (170, 170), (240, 170), (205, 240)))
                {
                    pixels[offset] = 255;    // R
                    pixels[offset + 1] = 0;  // G
                    pixels[offset + 2] = 0;  // B
                }
            }
        }

        return Convert.ToBase64String(EncodePng(width, height, pixels));
    }

    private static bool InTriangle(double px, double py, (double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
    {
        var v0x = c.X - a.X;
        var v0y = c.Y - a.Y;
        var v1x = b.X - a.X;
        var v1y = b.Y - a.Y;
        var v2x = px - a.X;
        var v2y = py - a.Y;
        var dot00 = v0x * v0x + v0y * v0y;
        var dot01 = v0x * v1x + v0y * v1y;
        var dot02 = v0x * v2x + v0y * v2y;
        var dot11 = v1x * v1x + v1y * v1y;
        var dot12 = v1x * v2x + v1y * v2y;
        var invDenom = 1.0 / (dot00 * dot11 - dot01 * dot01);
        var u = (dot11 * dot02 - dot01 * dot12) * invDenom;
        var v = (dot00 * dot12 - dot01 * dot02) * invDenom;
        return u >= 0 && v >= 0 && u + v <= 1;
    }

    /// <summary>编码 24-bit RGB 为 PNG（color type 2，zlib 压缩，含 CRC）。</summary>
    private static byte[] EncodePng(int width, int height, byte[] rgbPixels)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // IHDR
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, width);
        WriteBe(ihdr, 4, height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // color type: truecolor RGB
        WriteChunk(output, "IHDR", ihdr);

        // IDAT：每行前置 filter byte 0（None），zlib 压缩
        using (var raw = new MemoryStream())
        {
            for (var y = 0; y < height; y++)
            {
                raw.WriteByte(0);
                raw.Write(rgbPixels, y * width * 3, width * 3);
            }

            raw.Position = 0;
            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                raw.CopyTo(zlib);
            }

            WriteChunk(output, "IDAT", compressed.ToArray());
        }

        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        var lengthBytes = new byte[4];
        WriteBe(lengthBytes, 0, data.Length);
        output.Write(lengthBytes);
        output.Write(typeBytes);
        output.Write(data);
        var crcBytes = new byte[4];
        WriteBe(crcBytes, 0, unchecked((int)Crc32([.. typeBytes, .. data])));
        output.Write(crcBytes);
    }

    private static void WriteBe(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }
}
