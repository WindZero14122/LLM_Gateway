using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class CodexChatCompletionsAdapterTests
{
    [Fact]
    public async Task Non_stream_chat_request_is_executed_as_responses_and_converted_back()
    {
        var executor = new FakeExecutor(_ => """
            {
              "id":"resp_1",
              "created_at":1700000000,
              "status":"completed",
              "output":[{"type":"message","content":[{"type":"output_text","text":"hello"}]}],
              "usage":{"input_tokens":3,"output_tokens":1,"total_tokens":4}
            }
            """);
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}",
            "gpt-upstream",
            streaming: false);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        using var response = JsonDocument.Parse(body);
        using var upstream = JsonDocument.Parse(executor.Payloads.Single());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("hello", response.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("gpt-upstream", upstream.RootElement.GetProperty("model").GetString());
        Assert.False(upstream.RootElement.TryGetProperty("messages", out _));
        Assert.Equal(4, result.Tokens.TotalTokens);
    }

    [Fact]
    public async Task Chat_adapter_preserves_cache_key_and_prefers_header_session_identity()
    {
        var executor = new FakeExecutor(_ => """
            {"id":"resp_1","status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":1,"total_tokens":2}}
            """);
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        context.Request.Headers["session_id"] = "header-session";
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        const string request = """
            {"model":"public-model","messages":[{"role":"user","content":"Hi"}],"prompt_cache_key":"stable-cache","metadata":{"session_id":"body-session"}}
            """;

        var result = await adapter.ExecuteAsync(context, provider, request, "gpt-upstream", streaming: false);

        using var upstream = JsonDocument.Parse(executor.Payloads.Single());
        Assert.Equal("stable-cache", upstream.RootElement.GetProperty("prompt_cache_key").GetString());
        Assert.Equal("header-session", Assert.Single(executor.SessionIds));
        Assert.True(result.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Chat_adapter_uses_prompt_cache_key_as_session_fallback()
    {
        var executor = new FakeExecutor(_ => "{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[]}");
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);

        await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"messages\":[],\"prompt_cache_key\":\"cache-session\"}",
            "gpt-upstream",
            streaming: false);

        Assert.Equal("cache-session", Assert.Single(executor.SessionIds));
    }

    [Fact]
    public async Task Streaming_responses_events_are_written_as_chat_sse()
    {
        var executor = new FakeExecutor(_ => "data: {\"type\":\"response.output_text.delta\",\"delta\":\"hello\"}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\"}}\n\n");
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}",
            "gpt-upstream",
            streaming: true);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("chat.completion.chunk", body, StringComparison.Ordinal);
        Assert.Contains("hello", body, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", body, StringComparison.Ordinal);
        Assert.True(result.TimeToFirstMeaningfulOutputMilliseconds is not null);
    }

    [Fact]
    public async Task Fast_mode_overrides_client_service_tier_for_oauth_model()
    {
        var executor = new FakeExecutor(_ => "{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[]}");
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);

        await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"service_tier\":\"default\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}",
            "gpt-upstream",
            streaming: false,
            useFastMode: true);

        using var upstream = JsonDocument.Parse(executor.Payloads.Single());
        Assert.Equal("priority", upstream.RootElement.GetProperty("service_tier").GetString());
    }

    private static CodexChatCompletionsAdapter CreateAdapter(FakeExecutor executor)
    {
        var repository = new FakeCredentialRepository();
        return new CodexChatCompletionsAdapter(executor, new CodexAccountResolver(repository));
    }

    private sealed class FakeExecutor(Func<string, string> responseFactory) : ICodexResponsesExecutor
    {
        public List<string> Payloads { get; } = [];
        public List<string?> SessionIds { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            CancellationToken cancellationToken = default)
        {
            Payloads.Add(rawJson);
            var message = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseFactory(rawJson), Encoding.UTF8, streaming ? "text/event-stream" : "application/json")
            };
            return Task.FromResult(new UpstreamResponse(message));
        }

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            bool useFastMode,
            bool allowTransportRetry,
            CodexExecutionCapture? executionCapture,
            string? sessionId,
            CancellationToken cancellationToken = default)
        {
            SessionIds.Add(sessionId);
            return ExecuteAsync(provider, accountId, CodexFastModeRequest.Apply(rawJson, useFastMode), streaming, cancellationToken);
        }
    }

    private sealed class FakeCredentialRepository : IOAuthCredentialRepository
    {
        private static readonly OAuthAccount Account = new(
            "account",
            "oauth",
            OAuthProviderKind.Codex,
            "GPT OAuth",
            "user@example.test",
            "subject",
            true,
            OAuthAccountState.Ready,
            DateTimeOffset.UtcNow.AddHours(1),
            null,
            null,
            null,
            null,
            null,
            "{}");

        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(Account);

        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
