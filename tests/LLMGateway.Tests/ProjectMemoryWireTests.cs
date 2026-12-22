using System.Text;
using LLMGateway.Infrastructure.Sync;
using Xunit;

namespace LLMGateway.Tests;

public class ProjectMemoryWireTests
{
    const string Id = "1234567890abcdef1234567890abcdef";
    static string Row(string extra) => "{\"id\":\"" + Id + "\",\"projectId\":\"" + Id + "\"," + extra + "}";
    static byte[] Envelope(params string[] rows) => Encoding.UTF8.GetBytes("{\"version\":1,\"records\":[" + string.Join(",", rows) + "]}");

    [Fact] public void LiveAndTombstoneHaveDifferentRequiredFields()
    {
        var live = Assert.Single(ProjectMemoryWire.Decode(Envelope(Row("\"state\":\"live\",\"createdUtcTicks\":1,\"content\":\"example\",\"tags\":[]"))));
        Assert.False(live.IsTombstone);
        Assert.True(Assert.Single(ProjectMemoryWire.Decode(Envelope(Row("\"state\":\"archived\"")))).IsTombstone);
        Assert.Empty(ProjectMemoryWire.Decode(Envelope()));
    }

    [Theory]
    [InlineData("\"state\":\"live\",\"createdUtcTicks\":1,\"content\":\"example\",\"tags\":[\"DEVELOPMENT- Standard\"]")]
    [InlineData("\"state\":\"archived\",\"tags\":[]")]
    [InlineData("\"state\":\"archived\",\"state\":\"archived\"")]
    [InlineData("\"state\":\"live\",\"createdUtcTicks\":1,\"content\":\"example\",\"tags\":[],\"workspaceId\":null")]
    public void MalformedOrProtectedRowRejectsEntireEnvelope(string fields) =>
        Assert.Throws<InvalidDataException>(() => ProjectMemoryWire.Decode(Envelope(Row(fields))));

    [Fact] public void ProductContentByteAndTagCharacterLimitsAreIndependent()
    {
        static byte[] Live(string content,string tag) => Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(
            new {version=1,records=new[]{new {state="live",createdUtcTicks=1L,id=Id,projectId=Id,content,tags=new[]{tag}}}}));
        Assert.Single(ProjectMemoryWire.Decode(Live(new string('x',16384),new string('中',64))));
        Assert.Throws<InvalidDataException>(()=>ProjectMemoryWire.Decode(Live(new string('x',16385),"ok")));
        Assert.Throws<InvalidDataException>(()=>ProjectMemoryWire.Decode(Live(new string('中',5462),"ok")));
        Assert.Throws<InvalidDataException>(()=>ProjectMemoryWire.Decode(Live("ok",new string('a',65))));
    }
    [Fact] public void DuplicateIdsMalformedUtf8FutureVersionAndOversizeRejected()
    {
        var row = Row("\"state\":\"archived\"");
        foreach (var bytes in new byte[][] { Envelope(row,row), [0xc0,0xaf], new byte[ProjectMemoryWire.MaxBytes + 1],
            Encoding.UTF8.GetBytes("{\"version\":2,\"records\":[]}") })
            Assert.Throws<InvalidDataException>(() => ProjectMemoryWire.Decode(bytes));
    }
}
