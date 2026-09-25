using System.Text.Json;
using LLMGateway.Server.Compatibility;

namespace LLMGateway.Tests;

public sealed class SenseNovaLegacyChatAdapterTests
{
    [Fact]
    public void AdaptRequest_RenamesMaxTokensAndConvertsImageUrlObjectToString()
    {
        const string request = """
            {
              "model":"sense-model",
              "max_tokens":256,
              "temperature":0.2,
              "messages":[{"role":"user","content":[
                {"type":"text","text":"describe"},
                {"type":"image_url","image_url":{"url":"data:image/png;base64,AAA","detail":"high"}}
              ]}],
              "vendor_extension":{"keep":true}
            }
            """;

        using var document = JsonDocument.Parse(SenseNovaLegacyChatAdapter.AdaptRequest(request));
        var root = document.RootElement;

        Assert.False(root.TryGetProperty("max_tokens", out _));
        Assert.Equal(256, root.GetProperty("max_new_tokens").GetInt32());
        Assert.Equal(0.2, root.GetProperty("temperature").GetDouble());
        Assert.Equal("data:image/png;base64,AAA", root.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url").GetString());
        Assert.True(root.GetProperty("vendor_extension").GetProperty("keep").GetBoolean());
    }

    [Fact]
    public void AdaptRequest_DoesNotOverwriteAnExistingLegacyTokenLimit()
    {
        const string request = """{"max_tokens":50,"max_new_tokens":20}""";

        using var document = JsonDocument.Parse(SenseNovaLegacyChatAdapter.AdaptRequest(request));

        Assert.Equal(20, document.RootElement.GetProperty("max_new_tokens").GetInt32());
        Assert.False(document.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Fact]
    public void AdaptRequest_MapsMaxCompletionTokensWhenMaxTokensIsAbsent()
    {
        using var document = JsonDocument.Parse(SenseNovaLegacyChatAdapter.AdaptRequest("""{"max_completion_tokens":64}"""));

        Assert.Equal(64, document.RootElement.GetProperty("max_new_tokens").GetInt32());
        Assert.False(document.RootElement.TryGetProperty("max_completion_tokens", out _));
    }

    [Fact]
    public void AdaptResponse_ConvertsWrappedMessageAndPreservesUsageExtensions()
    {
        const string response = """
            {
              "status":0,
              "trace_id":"trace-1",
              "data":{
                "id":"legacy-id",
                "model":"sense-model",
                "choices":[{"message":"hello","finish_reason":"stop","vendor_choice":"x"}],
                "usage":{"input_tokens":3,"output_tokens":2,"knowledge_tokens":7,"vendor_usage":9},
                "vendor_data":"preserved"
              }
            }
            """;

        using var document = JsonDocument.Parse(SenseNovaLegacyChatAdapter.AdaptResponse(response));
        var root = document.RootElement;
        var choice = root.GetProperty("choices")[0];
        var usage = root.GetProperty("usage");

        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal("legacy-id", root.GetProperty("id").GetString());
        Assert.Equal("sense-model", root.GetProperty("model").GetString());
        Assert.Equal("assistant", choice.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("hello", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("x", choice.GetProperty("vendor_choice").GetString());
        Assert.Equal(3, usage.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(2, usage.GetProperty("completion_tokens").GetInt32());
        Assert.Equal(5, usage.GetProperty("total_tokens").GetInt32());
        Assert.Equal(7, usage.GetProperty("knowledge_tokens").GetInt32());
        Assert.Equal(9, usage.GetProperty("vendor_usage").GetInt32());
        Assert.Equal(0, root.GetProperty("status").GetInt32());
        Assert.Equal("trace-1", root.GetProperty("trace_id").GetString());
        Assert.Equal("preserved", root.GetProperty("vendor_data").GetString());
    }

    [Fact]
    public void AdaptResponse_PassesThroughAnAlreadyStandardResponseUnchanged()
    {
        const string response = "{ \"id\": \"standard\", \"choices\": [] }";

        Assert.Equal(response, SenseNovaLegacyChatAdapter.AdaptResponse(response));
    }

    [Fact]
    public void AdaptStreamingData_ConvertsWrappedStringDeltaAndPreservesDoneMarker()
    {
        const string chunk = """
            {"status":0,"data":{"id":"stream-id","model":"sense-model","choices":[{"delta":"partial","finish_reason":null}]}}
            """;

        var adapted = SenseNovaLegacyChatAdapter.AdaptStreamingData("data: " + chunk);
        using var document = JsonDocument.Parse(adapted[6..]);
        var root = document.RootElement;
        var delta = root.GetProperty("choices")[0].GetProperty("delta");

        Assert.Equal("chat.completion.chunk", root.GetProperty("object").GetString());
        Assert.Equal("assistant", delta.GetProperty("role").GetString());
        Assert.Equal("partial", delta.GetProperty("content").GetString());
        Assert.Equal("data: [DONE]", SenseNovaLegacyChatAdapter.AdaptStreamingData("data: [DONE]"));
        Assert.Equal("[DONE]", SenseNovaLegacyChatAdapter.AdaptStreamingData("[DONE]"));
    }

    [Fact]
    public void AdaptStreamingData_PassesThroughStandardChunksUnchanged()
    {
        const string chunk = "data: {\"id\":\"already-standard\",\"choices\":[]}";

        Assert.Equal(chunk, SenseNovaLegacyChatAdapter.AdaptStreamingData(chunk));
        Assert.Equal("event: message", SenseNovaLegacyChatAdapter.AdaptStreamingData("event: message"));
    }

    [Fact]
    public void AdaptMethods_ThrowJsonExceptionForMalformedJson()
    {
        Assert.ThrowsAny<JsonException>(() => SenseNovaLegacyChatAdapter.AdaptRequest("{"));
        Assert.ThrowsAny<JsonException>(() => SenseNovaLegacyChatAdapter.AdaptResponse("{"));
        Assert.ThrowsAny<JsonException>(() => SenseNovaLegacyChatAdapter.AdaptStreamingData("data: {"));
    }
}
