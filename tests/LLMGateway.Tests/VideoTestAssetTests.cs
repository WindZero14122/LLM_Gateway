using System.Text;
using System.Buffers.Binary;
using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class VideoTestAssetTests
{
    [Fact]
    public void Built_in_asset_is_a_decodable_base64_mp4_fixture_shape()
    {
        var bytes = VideoTestAsset.Mp4Bytes.ToArray();

        Assert.True(bytes.Length > 512);
        Assert.Equal("ftyp", Encoding.ASCII.GetString(bytes, 4, 4));
        Assert.StartsWith("data:video/mp4;base64,", VideoTestAsset.DataUrl, StringComparison.Ordinal);
        Assert.Equal(bytes.Length, VideoTestAsset.ByteLength);

        var atoms = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; offset + 8 <= bytes.Length;)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            var type = Encoding.ASCII.GetString(bytes, offset + 4, 4);
            Assert.True(size >= 8 && offset + size <= bytes.Length, $"Invalid MP4 atom {type} at {offset} with size {size}.");
            atoms.Add(type);
            offset += checked((int)size);
        }

        Assert.Contains("ftyp", atoms);
        Assert.Contains("mdat", atoms);
        Assert.Contains("moov", atoms);
    }
}
