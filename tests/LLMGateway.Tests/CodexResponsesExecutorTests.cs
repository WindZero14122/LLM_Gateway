using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexResponsesExecutorTests
{
    [Fact]
    public async Task Non_codex_provider_is_rejected_before_token_access()
    {
        var tokens = new FakeTokens();
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(tokens, client);

        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.OpenAiCompatibleApiKey), "a", "{}", false));
        Assert.Equal(0, tokens.AcquireCount);
    }

    [Fact]
    public async Task Unauthorized_response_forces_one_refresh_and_retries()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(calls == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, client);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{\"model\":\"m\"}", false);

        Assert.Equal(2, calls);
        Assert.Equal(2, tokens.AcquireCount);
        Assert.Equal(1, tokens.InvalidateCount);
    }

    [Fact]
    public async Task Removes_codex_unsupported_max_output_tokens_before_sending()
    {
        string? sent = null;
        var handler = new Handler(request =>
        {
            sent = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(new FakeTokens(), client);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\",\"max_output_tokens\":128,\"stream\":true,\"input\":[]}",
            true);

        using var document = JsonDocument.Parse(sent!);
        Assert.False(document.RootElement.TryGetProperty("max_output_tokens", out _));
        Assert.True(document.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("m", document.RootElement.GetProperty("model").GetString());
    }

    private sealed class FakeTokens : IOAuthTokenCoordinator
    {
        public int AcquireCount { get; private set; }
        public int InvalidateCount { get; private set; }
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new OAuthAccessTokenLease(accountId, "access-" + ++AcquireCount, DateTimeOffset.UtcNow.AddHours(1)));
        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
        {
            InvalidateCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }
}
