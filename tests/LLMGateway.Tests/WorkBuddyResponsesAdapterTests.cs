using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.WorkBuddy;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LLMGateway.Tests;

public sealed class WorkBuddyResponsesAdapterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_finish_chunks_preserve_entire_text_and_final_usage(bool streaming)
    {
        var sse = string.Concat(new[] { "", "DS", "H_WORKBUDDY", "_OK" }.Select(text => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text }, finish_reason = "" } } }) + "\n\n")) +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":8,\"total_tokens\":18}}\n\ndata: [DONE]\n\n";
        var adapter = new WorkBuddyResponsesAdapter(CreateChatAdapter(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") })));
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await adapter.ExecuteAsync(context, new Provider("wb", "WorkBuddy", "https://copilot.tencent.com", ProviderKind.WorkBuddyOAuth), "{\"model\":\"m\",\"input\":\"hi\"}", "m", "m", streaming);
        Assert.True(result.IsSuccessStatusCode);
        var finalJson = streaming ? result.Body!.Split('\n').Where(l => l.StartsWith("data: ")).Select(l => l[6..]).Single(l => l.Contains("\"response.completed\"")) : result.Body!;
        using var doc = JsonDocument.Parse(finalJson);
        var response = streaming ? doc.RootElement.GetProperty("response") : doc.RootElement;
        Assert.Equal("DSH_WORKBUDDY_OK", response.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(18, response.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public async Task Nonstreaming_converts_responses_input_to_chat_and_returns_responses_json()
    {
        string? sentPath = null;
        string? sentBody = null;
        var handler = new Handler(request =>
        {
            sentPath = request.RequestUri!.AbsolutePath;
            sentBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"id\":\"chatcmpl-wb1\",\"choices\":[{\"delta\":{\"content\":\"Hello from WorkBuddy\"},\"finish_reason\":null}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\n\n" +
                    "data: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        });

        var chatAdapter = CreateChatAdapter(handler);
        var responsesAdapter = new WorkBuddyResponsesAdapter(chatAdapter);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var requestJson = """
        {
            "model": "glm-5.3",
            "input": [
                {
                    "type": "message",
                    "role": "user",
                    "content": [{"type": "input_text", "text": "Hello world"}]
                }
            ],
            "stream": false
        }
        """;

        var provider = new Provider("wb", "WorkBuddy", "https://copilot.tencent.com", ProviderKind.WorkBuddyOAuth);
        var result = await responsesAdapter.ExecuteAsync(context, provider, requestJson, "glm-5.3", "glm-5.3", streaming: false);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("/v2/chat/completions", sentPath);
        Assert.NotNull(sentBody);

        // Verify Responses JSON structure in result
        using var responseDoc = JsonDocument.Parse(result.Body!);
        var root = responseDoc.RootElement;
        Assert.Equal("response", root.GetProperty("object").GetString());
        var output = root.GetProperty("output");
        Assert.True(output.GetArrayLength() > 0);
        var message = output[0];
        Assert.Equal("message", message.GetProperty("type").GetString());
        var textContent = message.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Equal("Hello from WorkBuddy", textContent);
    }

    [Fact]
    public async Task Streaming_converts_chat_sse_to_responses_sse_stream()
    {
        var handler = new Handler(request =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"id\":\"chatcmpl-wb2\",\"choices\":[{\"delta\":{\"content\":\"Hello streaming\"},\"finish_reason\":null}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\n\n" +
                    "data: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        });

        var chatAdapter = CreateChatAdapter(handler);
        var responsesAdapter = new WorkBuddyResponsesAdapter(chatAdapter);
        var context = new DefaultHttpContext();
        var responseBodyStream = new MemoryStream();
        context.Response.Body = responseBodyStream;

        var requestJson = """
        {
            "model": "glm-5.3",
            "input": "Hello streaming",
            "stream": true
        }
        """;

        var provider = new Provider("wb", "WorkBuddy", "https://copilot.tencent.com", ProviderKind.WorkBuddyOAuth);
        var result = await responsesAdapter.ExecuteAsync(context, provider, requestJson, "glm-5.3", "glm-5.3", streaming: true);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(200, context.Response.StatusCode);

        responseBodyStream.Position = 0;
        using var reader = new StreamReader(responseBodyStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();

        // Must emit Responses stream events
        Assert.Contains("response.output_item.added", text);
        Assert.Contains("response.output_text.delta", text);
        Assert.Contains("Hello streaming", text);
        Assert.Contains("response.completed", text);
    }

    [Fact]
    public async Task Upstream_error_status_is_preserved_in_responses()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"invalid token\",\"code\":\"unauthorized\"}}", Encoding.UTF8, "application/json")
        });

        var chatAdapter = CreateChatAdapter(handler);
        var responsesAdapter = new WorkBuddyResponsesAdapter(chatAdapter);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var requestJson = "{\"model\":\"glm-5.3\",\"input\":\"test\",\"stream\":false}";
        var provider = new Provider("wb", "WorkBuddy", "https://copilot.tencent.com", ProviderKind.WorkBuddyOAuth);
        var result = await responsesAdapter.ExecuteAsync(context, provider, requestJson, "glm-5.3", "glm-5.3", streaming: false);

        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(401, result.StatusCode);
        Assert.Equal(401, context.Response.StatusCode);
        Assert.Contains("workbuddy_upstream_error", result.Body);
    }

    [Fact]
    public async Task Stream_business_error_preserves_details_and_never_completes()
    {
        var chat = CreateChatAdapter(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"},\"finish_reason\":null}]}\n\ndata: {\"code\":11128,\"requestId\":\"request-123\",\"retry_policy\":{\"retry\":false}}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }));
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await new WorkBuddyResponsesAdapter(chat).ExecuteAsync(context, new Provider("wb", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth), "{\"model\":\"public\",\"input\":\"hi\"}", "public", "model", true);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(502, result.StatusCode);
        Assert.Contains("response.failed", result.Body);
        Assert.Contains("request-123", result.Body);
        Assert.Contains("11128", result.Body);
        Assert.DoesNotContain("response.completed", result.Body);
    }

    private static WorkBuddyChatCompletionsAdapter CreateChatAdapter(HttpMessageHandler handler)
    {
        return new WorkBuddyChatCompletionsAdapter(
            new Factory(new HttpClient(handler)),
            new WorkBuddyOAuthAccountResolver(new Credentials(), new Tokens()),
            WorkBuddyOAuthOptions.CreateDefault());
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }

    private sealed class Factory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Tokens : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new OAuthAccessTokenLease(accountId, "test-token", DateTimeOffset.UtcNow.AddHours(1)));

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class Credentials : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("wb", "wb", OAuthProviderKind.WorkBuddy, "test", null, "test", true, OAuthAccountState.Ready, null, null, null, null, null, null, "{}"));

        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
