using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using Microsoft.AspNetCore.Http;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesChatCompletionsAdapterTests
{
    [Fact]
    public async Task Non_stream_responses_request_is_executed_as_chat_and_converted_back()
    {
        var client = new FakeUpstreamClient("""
            {"id":"chatcmpl_1","created":1700000000,"choices":[{"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}
            """);
        var adapter = new ResponsesChatCompletionsAdapter(client);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("p", "Provider", "https://example.test/v1");

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"input\":\"Hi\"}",
            "public-model",
            "upstream-model",
            "secret",
            streaming: false);

        context.Response.Body.Position = 0;
        using var response = JsonDocument.Parse(await new StreamReader(context.Response.Body).ReadToEndAsync());
        using var upstream = JsonDocument.Parse(client.Payloads.Single());
        Assert.Equal(200, result.StatusCode);
        Assert.Equal("hello", response.RootElement.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("upstream-model", upstream.RootElement.GetProperty("model").GetString());
        Assert.Equal("Hi", upstream.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal(4, result.Tokens.TotalTokens);
    }

    [Fact]
    public async Task Streaming_chat_chunks_are_written_as_responses_events()
    {
        var client = new FakeUpstreamClient("data: {\"id\":\"chatcmpl_1\",\"choices\":[{\"delta\":{\"content\":\"hello\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
        var adapter = new ResponsesChatCompletionsAdapter(client);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("p", "Provider", "https://example.test/v1");

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"stream\":true,\"input\":\"Hi\"}",
            "public-model",
            "upstream-model",
            "secret",
            streaming: true);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("response.output_text.delta", body, StringComparison.Ordinal);
        Assert.Contains("response.completed", body, StringComparison.Ordinal);
        Assert.Contains("hello", body, StringComparison.Ordinal);
    }

    private sealed class FakeUpstreamClient(string body) : IUpstreamClient
    {
        public List<string> Payloads { get; } = [];

        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            Payloads.Add(request.RawJson);
            var message = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, request.IsStreaming ? "text/event-stream" : "application/json")
            };
            return Task.FromResult(new UpstreamResponse(message));
        }
    }
}
