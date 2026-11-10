using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.WorkBuddy;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class WorkBuddyChatAdapterTests
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, " ")]
    [InlineData(true, " ")]
    public async Task Empty_finish_with_done_is_incomplete(bool streaming, string reason)
    {
        var payload = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = "partial" }, finish_reason = reason } } });
        var adapter = CreateAdapter(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: " + payload + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }));
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await adapter.ExecuteAsync(context, new Provider("p", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth), "{\"messages\":[]}", "model", streaming);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal("upstream_incomplete", result.FailureReason);
    }

    [Fact]
    public async Task Catalog_uses_real_token_and_upstream_cli_roster()
    {
        string? authorization = null;
        var client = new WorkBuddyOAuthClient(new HttpClient(new Handler(request =>
        {
            Assert.Equal("/v3/config", request.RequestUri!.AbsolutePath);
            authorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":0,\"data\":{\"agents\":[{\"name\":\"cli\",\"models\":[\"chat-a\",\"image-a\"]}],\"models\":[{\"id\":\"chat-a\",\"name\":\"Chat A\"},{\"id\":\"image-a\",\"tags\":[\"text-to-image\"]},{\"id\":\"extra-chat\",\"maxOutputTokens\":4096},{\"id\":\"other\"}]}}", Encoding.UTF8, "application/json") };
        })));
        var models = await client.DiscoverModelsAsync(new OAuthAccountContext("p", null, "actual-account-token"));
        Assert.Equal("Bearer actual-account-token", authorization);
        Assert.Equal(new[] { "chat-a", "extra-chat" }, models.Select(model => model.UpstreamModelId));
    }

    [Fact]
    public async Task Nonstreaming_aggregates_fragmented_tool_calls_and_uses_v2()
    {
        string? path = null;
        string? sent = null;
        var handler = new Handler(request =>
        {
            path = request.RequestUri!.AbsolutePath;
            sent = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call1\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{\\\"x\\\":\"}}]},\"finish_reason\":null}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"1}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        });
        var adapter = CreateAdapter(handler);
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await adapter.ExecuteAsync(context, new Provider("p", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth),
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", "model", false);
        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal("/v2/chat/completions", path);
        using var request = JsonDocument.Parse(sent!);
        Assert.Equal("system", request.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
        using var body = JsonDocument.Parse(result.Body!);
        var call = body.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("tool_calls")[0];
        Assert.Equal("lookup", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"x\":1}", call.GetProperty("function").GetProperty("arguments").GetString());
        Assert.False(body.RootElement.TryGetProperty("usage", out _));
    }

    [Fact]
    public async Task Incomplete_stream_is_not_reported_as_success()
    {
        var adapter = CreateAdapter(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n") }));
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await adapter.ExecuteAsync(context, new Provider("p", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth), "{\"messages\":[]}", "model", false);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(502, context.Response.StatusCode);
    }

    [Fact]
    public async Task Transport_error_returns_502_to_client()
    {
        var adapter = CreateAdapter(new Handler(_ => throw new HttpRequestException("secret diagnostic")));
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await adapter.ExecuteAsync(context, new Provider("p", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth), "{\"messages\":[]}", "model", false);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(502, context.Response.StatusCode);
        Assert.DoesNotContain("secret diagnostic", result.Body);
    }

    [Fact]
    public async Task Json_error_envelope_with_http_200_is_not_reported_as_stream_success()
    {
        var adapter = CreateAdapter(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":11128}", Encoding.UTF8, "application/json") }));
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await adapter.ExecuteAsync(context, new Provider("p", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth), "{\"messages\":[]}", "model", true);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(400, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Business_rejection_is_terminal_and_is_never_retried(bool streaming, bool partial)
    {
        var sends = 0;
        var adapter = CreateAdapter(new Handler(request =>
        {
            sends++;
            Assert.Equal("SaaS", request.Headers.GetValues("X-Product").Single());
            Assert.True(request.Headers.Contains("X-No-Department-Info"));
            var prefix = partial ? "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"},\"finish_reason\":null}]}\n\n" : "";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(prefix + "data: {\"code\":\"11128\",\"requestId\":\"test-request\",\"retry_policy\":{\"retry\":false}}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }));
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await adapter.ExecuteAsync(context, new Provider("p", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth), "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", "model", streaming);
        Assert.Equal(1, sends);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal("workbuddy_channel_rejected", result.FailureReason);
        Assert.Equal(11128, result.Error!.BusinessCode);
        Assert.False(result.Error.RetryAllowed);
        Assert.Contains("test-request", result.Body);
        Assert.DoesNotContain("[DONE]", result.Body);
        Assert.Equal(streaming && partial ? 502 : 400, result.StatusCode);
    }

    [Fact]
    public async Task Diagnostic_business_error_keeps_stage_and_redacts_request()
    {
        var fixture = DiagnosticResponseTests.Fixture("/v1/chat/completions", 200, "application/json");
        var previous = LLMGateway.Core.Diagnostics.DiagnosticExecution.Current;
        LLMGateway.Core.Diagnostics.DiagnosticExecution.Current = fixture.Session;
        try
        {
            await using var output = new LLMGateway.Server.Diagnostics.DiagnosticResponseStream(fixture.Output, fixture.Context, fixture.Session);
            fixture.Context.Response.Body = output;
            var adapter = CreateAdapter(new Handler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"code\":11128,\"requestId\":\"upstream-request\",\"retry_policy\":{\"retry\":false}}", Encoding.UTF8, "application/json") }));
            await adapter.ExecuteAsync(fixture.Context, new Provider("p", "WorkBuddy", "", ProviderKind.WorkBuddyOAuth), "{\"messages\":[{\"role\":\"user\",\"content\":\"private-body-marker\"}]}", "model", false);
            await output.CompleteAsync();
            var record = Assert.Single(fixture.Store.Records);
            Assert.Equal("workbuddy_channel_rejected", record.ErrorCode);
            Assert.Equal("workbuddy_upstream_http", record.FailureStage);
            var serialized = JsonSerializer.Serialize(record);
            Assert.DoesNotContain("private-body-marker", serialized);
            Assert.DoesNotContain("test-token", serialized);
            Assert.Contains("11128", serialized);
            var body = Encoding.UTF8.GetString(fixture.Output.ToArray());
            Assert.Equal(2, body.Split(fixture.Session.TraceId).Length);
        }
        finally { LLMGateway.Core.Diagnostics.DiagnosticExecution.Current = previous; }
    }

    private static WorkBuddyChatCompletionsAdapter CreateAdapter(HttpMessageHandler handler) => new(new Factory(new HttpClient(handler)), new WorkBuddyOAuthAccountResolver(new Credentials(), new Tokens()), WorkBuddyOAuthOptions.CreateDefault());
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request)); }
    private sealed class Factory(HttpClient client) : IHttpClientFactory { public HttpClient CreateClient(string name) => client; }
    private sealed class Tokens : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(new OAuthAccessTokenLease(accountId, "test-token", DateTimeOffset.UtcNow.AddHours(1)));
        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class Credentials : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult<OAuthAccount?>(new OAuthAccount("p", "p", OAuthProviderKind.WorkBuddy, "test", null, "test", true, OAuthAccountState.Ready, null, null, null, null, null, null, "{}"));
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
