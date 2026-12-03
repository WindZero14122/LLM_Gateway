using LLMGateway.Providers;
using LLMGateway.Core;
using LLMGateway.Server;
using System.Net;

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
    public void Utf8_model_rewrite_matches_string_rewrite_and_preserves_unknown_values()
    {
        const string request = "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"你好🌱\"}],\"future_field\":{\"keep\":true}}";
        using var document = System.Text.Json.JsonDocument.Parse(request);

        var expected = OpenAiRequestJson.ReplaceModelId(request, "upstream-model");
        var actual = System.Text.Encoding.UTF8.GetString(
            OpenAiRequestJson.ReplaceModelIdUtf8(document.RootElement, "upstream-model").Span);

        Assert.Equal(expected, actual);
        Assert.Contains("\"future_field\":{\"keep\":true}", actual, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upstream_client_sends_the_provided_utf8_payload_without_changing_its_bytes()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"model\":\"upstream\",\"content\":\"你好🌱\"}");
        byte[]? observed = null;
        using var http = new HttpClient(new InspectingHandler(async request =>
        {
            observed = await request.Content!.ReadAsByteArrayAsync();
        }));
        var upstream = new OpenAiCompatibleUpstreamClient(http);

        using var response = await upstream.SendAsync(new UpstreamRequest(
            new Uri("http://127.0.0.1/v1/chat/completions"), "synthetic-key", string.Empty,
            IsStreaming: false, Utf8Body: payload));

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(payload, observed);
    }

    [Fact]
    public void Upstream_request_preserves_its_legacy_string_body_property()
    {
        const string json = "{\"model\":\"upstream\"}";
        var request = new UpstreamRequest(new Uri("http://127.0.0.1/v1/chat/completions"), "key", json, false);

        Assert.Equal(json, request.RawJson);
    }

    [Fact]
    public async Task Upstream_client_preserves_a_string_body_when_execution_metadata_is_present()
    {
        const string json = "{\"model\":\"upstream\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}";
        string? observed = null;
        using var http = new HttpClient(new InspectingHandler(async request =>
        {
            observed = await request.Content!.ReadAsStringAsync();
        }));
        var upstream = new OpenAiCompatibleUpstreamClient(http);
        var execution = new UpstreamExecutionContext(ProviderKind.OpenAiCompatibleApiKey,
            "http://127.0.0.1", "upstream", UpstreamProtocol.ChatCompletions);

        using var response = await upstream.SendAsync(new UpstreamRequest(
            new Uri("http://127.0.0.1/v1/chat/completions"), "synthetic-key", json,
            IsStreaming: false, ExecutionContext: execution));

        Assert.Equal(json, observed);
    }

    [Fact]
    public async Task Upstream_client_sends_the_transformed_deepseek_replay_body()
    {
        const string json = "{\"model\":\"public\",\"messages\":[{\"role\":\"assistant\",\"tool_calls\":[{\"id\":\"call-1\"}]}]}";
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var rewritten = System.Text.Encoding.UTF8.GetString(
            OpenAiRequestJson.ReplaceModelIdUtf8(document.RootElement, "upstream").Span);
        var expected = DeepSeekThinkingReplay.Apply(rewritten, _ => "cached-reasoning");
        string? observed = null;
        using var http = new HttpClient(new InspectingHandler(async request =>
        {
            observed = await request.Content!.ReadAsStringAsync();
        }));
        var upstream = new OpenAiCompatibleUpstreamClient(http);
        var execution = new UpstreamExecutionContext(ProviderKind.OpenAiCompatibleApiKey,
            "http://127.0.0.1", "upstream", UpstreamProtocol.ChatCompletions);

        using var response = await upstream.SendAsync(new UpstreamRequest(
            new Uri("http://127.0.0.1/v1/chat/completions"), "synthetic-key", expected,
            IsStreaming: false, ExecutionContext: execution));

        Assert.Equal(expected, observed);
    }

    [Fact]
    public void Deepseek_replay_accepts_the_shared_request_document_rewrite()
    {
        const string json = "{\"model\":\"public\",\"messages\":[{\"role\":\"assistant\",\"tool_calls\":[{\"id\":\"call-1\"}]}]}";
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var rewritten = OpenAiRequestJson.ReplaceModelIdUtf8(document.RootElement, "upstream");
        var upstreamJson = System.Text.Encoding.UTF8.GetString(rewritten.Span);
        var actual = DeepSeekThinkingReplay.Apply(upstreamJson, _ => "cached-reasoning");

        using var parsed = System.Text.Json.JsonDocument.Parse(actual);
        Assert.Equal("upstream", parsed.RootElement.GetProperty("model").GetString());
        Assert.Equal("cached-reasoning", parsed.RootElement.GetProperty("messages")[0].GetProperty("reasoning_content").GetString());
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

    private sealed class InspectingHandler(Func<HttpRequestMessage, Task> inspect) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await inspect(request);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}
