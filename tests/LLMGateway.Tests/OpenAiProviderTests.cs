using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class OpenAiProviderTests
{
    [Fact]
    public void Replacing_model_id_preserves_unknown_request_fields()
    {
        const string request = "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"future_field\":{\"keep\":true}}";

        var rewritten = OpenAiRequestJson.ReplaceModelId(request, "upstream-model");

        Assert.Contains("\"model\":\"upstream-model\"", rewritten, StringComparison.Ordinal);
        Assert.Contains("\"future_field\":{\"keep\":true}", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sse_reader_combines_multiline_data_and_honors_done_marker()
    {
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            "event: message\n" +
            "data: {\"delta\":\n" +
            "data: {\"content\":\"hello\"}}\n\n" +
            "data: [DONE]\n\n"));

        var events = new List<ServerSentEvent>();
        await foreach (var @event in ServerSentEvents.ReadAsync(stream))
        {
            events.Add(@event);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("message", events[0].Event);
        Assert.Contains("\n", events[0].Data, StringComparison.Ordinal);
        Assert.True(events[1].IsDone);
    }
}
