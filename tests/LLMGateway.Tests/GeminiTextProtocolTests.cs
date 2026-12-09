using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Tests;

public sealed class GeminiTextProtocolTests
{
    private const string Root = "https://generativelanguage.googleapis.com/v1beta";
    private const string Model = "gemini-flash-latest";
    private const string Chat = """
        {"messages":[{"role":"developer","content":"Be concise."},{"role":"user","content":"Hi"}],
         "temperature":0.2,"max_completion_tokens":42,"stream_options":{"include_usage":true}}
        """;
    private const string Native = """
        {"candidates":[{"content":{"parts":[{"text":"secret thought","thought":true},{"text":"Hello"}]},
        "finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":5,"thoughtsTokenCount":2,
        "cachedContentTokenCount":3,"totalTokenCount":17}}
        """;

    [Fact]
    public async Task Native_api_uses_google_header_and_converts_text_and_usage()
    {
        using var handler = new DelegateHandler(async (request, token) =>
        {
            Assert.Equal($"{Root}/models/{Model}:generateContent", request.RequestUri!.AbsoluteUri);
            Assert.Equal("test-gemini-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var json = payload.RootElement;
            Assert.Equal("Be concise.", json.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
            Assert.Equal("Hi", json.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
            Assert.Equal(42, json.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
            Assert.False(json.TryGetProperty("messages", out _));
            return Reply(HttpStatusCode.OK, Native);
        });

        using var http = new HttpClient(handler);
        await using var response = await new OpenAiCompatibleUpstreamClient(http).SendAsync(Request(false));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var choice = json.RootElement.GetProperty("choices")[0];
        Assert.Equal("Hello", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        Assert.Equal(7, json.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32());
        Assert.Equal(3, json.RootElement.GetProperty("usage").GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
    }

    [Fact]
    public async Task Native_stream_translates_chunks_and_emits_usage_and_terminal_frame()
    {
        using var handler = new DelegateHandler((request, _) =>
        {
            Assert.Equal($"{Root}/models/{Model}:streamGenerateContent?alt=sse", request.RequestUri!.AbsoluteUri);
            Assert.Single(request.Headers.GetValues("x-goog-api-key"));
            return Task.FromResult(Reply(HttpStatusCode.OK,
                "data: " + JsonDocument.Parse(Native).RootElement.GetRawText().Replace("\r", "").Replace("\n", "") + "\n\n", "text/event-stream"));
        });
        using var http = new HttpClient(handler);
        await using var response = await new OpenAiCompatibleUpstreamClient(http).SendAsync(Request(true));
        await using var body = await response.OpenStreamAsync();
        var chunks = new List<ServerSentEvent>();
        await foreach (var frame in ServerSentEvents.ReadAsync(body)) chunks.Add(frame);
        Assert.Equal(3, chunks.Count);
        Assert.Contains("Hello", chunks[0].Data, StringComparison.Ordinal);
        Assert.DoesNotContain("secret thought", chunks[0].Data, StringComparison.Ordinal);
        Assert.Contains("cached_tokens", chunks[1].Data, StringComparison.Ordinal);
        Assert.True(chunks[2].IsDone);
    }

    [Fact]
    public async Task Native_error_withholds_raw_body_and_tools_are_rejected_before_sending()
    {
        var count = 0;
        using var handler = new DelegateHandler((_, _) =>
        {
            count++;
            return Task.FromResult(Reply(HttpStatusCode.BadRequest, """{"error":{"message":"private token test"}}"""));
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleUpstreamClient(http);
        await using var response = await client.SendAsync(Request(false));
        Assert.Equal(400, response.StatusCode);
        Assert.DoesNotContain("private token test", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var rejected = await Assert.ThrowsAsync<ProtocolAdapterException>(() => client.SendAsync(
            Request(false) with { RawJson = """{"messages":[{"role":"user","content":"Hi"}],"tools":[{}]}""" }));
        Assert.Equal("unsupported_protocol_feature", rejected.Code);
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("https://example.com/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com@other.example/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/openai")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta?key=pasted")]
    public void Gemini_key_target_is_restricted_to_official_native_address(string url)
        => Assert.False(GeminiTextProtocolAdapter.IsOfficialEndpoint(url));

    private static UpstreamRequest Request(bool stream) =>
        new(new Uri(Root), "test-gemini-key", Chat, stream, new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer must-not-forward",
            ["Cookie"] = "must-not-forward"
        }, ExecutionContext: new(ProviderKind.OpenAiCompatibleApiKey, Root, Model, UpstreamProtocol.GoogleGemini));

    private static HttpResponseMessage Reply(HttpStatusCode code, string body, string type = "application/json")
        => new(code) { Content = new StringContent(body, Encoding.UTF8, type) };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> call) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => call(request, cancellationToken);
    }
}
