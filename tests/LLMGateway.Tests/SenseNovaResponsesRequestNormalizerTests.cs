using System.Text.Json;
using LLMGateway.Server.Compatibility;

namespace LLMGateway.Tests;

public sealed class SenseNovaResponsesRequestNormalizerTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("{\"value\":1}")]
    [InlineData("{\"input\":\"hello\"}")]
    [InlineData("{\"input\":[null,\"text\",7]}")]
    public void Normalize_LeavesRequestsWithoutInputItemMetadataUnchanged(string json)
    {
        Assert.Equal(json, SenseNovaResponsesRequestNormalizer.Normalize(json));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"source\":\"codex\"}")]
    public void Normalize_RemovesPrivateMetadataRegardlessOfItsValue(string metadataValue)
    {
        var json = "{\"model\":\"sense\",\"input\":[{" +
                   "\"type\":\"message\",\"role\":\"user\",\"internal_chat_message_metadata_passthrough\":" +
                   metadataValue + ",\"content\":[{\"type\":\"input_text\",\"text\":\"hello\"}]}]}";

        var normalized = SenseNovaResponsesRequestNormalizer.Normalize(json);
        using var document = JsonDocument.Parse(normalized);
        var item = document.RootElement.GetProperty("input")[0];

        Assert.False(item.TryGetProperty("internal_chat_message_metadata_passthrough", out _));
        Assert.Equal("message", item.GetProperty("type").GetString());
        Assert.Equal("user", item.GetProperty("role").GetString());
        Assert.Equal("hello", item.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Normalize_RemovesOnlyTheTopLevelFieldOnInputObjects()
    {
        const string json = """
            {
              "model":"sense",
              "input":[
                {
                  "type":"message",
                  "phase":"final",
                  "internal_chat_message_metadata_passthrough":{"private":true},
                  "content":[{"type":"input_text","text":"keep"}],
                  "metadata":{"internal_chat_message_metadata_passthrough":"user data"}
                },
                {
                  "type":"function_call",
                  "name":"tool",
                  "arguments":"{\"internal_chat_message_metadata_passthrough\":\"user argument\"}"
                }
              ],
              "tools":[{"type":"function","name":"tool","parameters":{"type":"object"}}],
              "reasoning":{"effort":"high","summary":"auto"}
            }
            """;

        var normalized = SenseNovaResponsesRequestNormalizer.Normalize(json);
        using var document = JsonDocument.Parse(normalized);
        var root = document.RootElement;
        var message = root.GetProperty("input")[0];
        var functionCall = root.GetProperty("input")[1];

        Assert.False(message.TryGetProperty("internal_chat_message_metadata_passthrough", out _));
        Assert.Equal("final", message.GetProperty("phase").GetString());
        Assert.Equal("user data", message.GetProperty("metadata").GetProperty("internal_chat_message_metadata_passthrough").GetString());
        Assert.Equal("{\"internal_chat_message_metadata_passthrough\":\"user argument\"}", functionCall.GetProperty("arguments").GetString());
        Assert.Equal("tool", root.GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.Equal("high", root.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public void Normalize_LeavesJsonUnchangedWhenPrivateFieldIsNestedOnly()
    {
        const string json = "{\"input\":[{\"metadata\":{\"internal_chat_message_metadata_passthrough\":1}}]}";

        Assert.Equal(json, SenseNovaResponsesRequestNormalizer.Normalize(json));
    }
}
