using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Server;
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
        var sessionIds = new List<string>();
        var handler = new Handler(request =>
        {
            calls++;
            sessionIds.Add(request.Headers.GetValues("session_id").Single());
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
        Assert.Equal(2, sessionIds.Count);
        Assert.Equal(sessionIds[0], sessionIds[1]);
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
            """{"model":"m","max_output_tokens":128,"stream":true,"input":[{"type":"message","role":"system","content":[{"type":"input_text","text":"Use the current request instructions."}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"Hello"}]}]}""",
            true);

        using var document = JsonDocument.Parse(sent!);
        Assert.False(document.RootElement.TryGetProperty("max_output_tokens", out _));
        Assert.True(document.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("m", document.RootElement.GetProperty("model").GetString());
        var input = document.RootElement.GetProperty("input");
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("Use the current request instructions.", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("user", input[1].GetProperty("role").GetString());
    }

    [Fact]
    public async Task Rewrites_system_message_even_when_max_output_tokens_is_absent()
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
            """{"model":"m","input":[{"role":"system","content":"Current instructions"},{"type":"function_call","role":"system","name":"tool","arguments":"{}"}]}""",
            false);

        using var document = JsonDocument.Parse(sent!);
        var input = document.RootElement.GetProperty("input");
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("function_call", input[1].GetProperty("type").GetString());
        Assert.Equal("system", input[1].GetProperty("role").GetString());
    }

    [Fact]
    public async Task Portable_current_instructions_reach_codex_as_developer_messages()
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
        var prepared = new ResponsesConversationReplayStore().PreparePortableRequest(
            """{"model":"m","instructions":"Current request instructions","input":"Hello"}""",
            "codex-route",
            null,
            includeNativeToolReasoning: false);

        Assert.DoesNotContain("Current request instructions", prepared.PortableRequestJson, StringComparison.Ordinal);
        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            prepared.UpstreamRequestJson,
            false);

        using var document = JsonDocument.Parse(sent!);
        var input = document.RootElement.GetProperty("input");
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("Current request instructions", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("user", input[1].GetProperty("role").GetString());
        Assert.Equal("Hello", input[1].GetProperty("content")[0].GetProperty("text").GetString());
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
    [Fact]
    public async Task Quota_protection_blocks_request_when_remaining_percent_below_3_percent()
    {
        var tokens = new FakeTokens();
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var historyStore = new FakeQuotaHistoryStore(new CodexOAuthUsageSnapshot(
            DateTimeOffset.UtcNow,
            "pro",
            "pro",
            new CodexOAuthUsageWindow(97.5m, 300, DateTimeOffset.UtcNow.AddHours(2)), // 2.5% remaining
            null,
            null));
        var executor = new CodexResponsesExecutor(tokens, client, historyStore);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            false);

        Assert.Equal(HttpStatusCode.Conflict, (HttpStatusCode)response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("OpenAI account quota remaining is 2.5% in the current cycle (below 3% safety threshold)", body);
        Assert.Contains("automatically blocked to prevent account exhaustion", body);
        Assert.Equal(0, tokens.AcquireCount);
    }

    [Fact]
    public async Task Quota_protection_allows_request_when_remaining_percent_is_exactly_3_percent_or_above()
    {
        var tokens = new FakeTokens();
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var historyStore = new FakeQuotaHistoryStore(new CodexOAuthUsageSnapshot(
            DateTimeOffset.UtcNow,
            "pro",
            "pro",
            new CodexOAuthUsageWindow(97.0m, 300, DateTimeOffset.UtcNow.AddHours(2)), // exactly 3.0% remaining
            null,
            null));
        var executor = new CodexResponsesExecutor(tokens, client, historyStore);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(1, tokens.AcquireCount);
    }

    private sealed class FakeQuotaHistoryStore(CodexOAuthUsageSnapshot? snapshot) : ICodexOAuthQuotaHistoryStore
    {
        public Task RecordAsync(string providerId, string accountId, CodexOAuthUsageSnapshot s, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<CodexOAuthUsageSnapshot>> GetAsync(string providerId, string accountId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CodexOAuthUsageSnapshot>>([]);
        public Task<CodexOAuthUsageSnapshot?> GetLatestAsync(string providerId, string accountId, CancellationToken cancellationToken = default) => Task.FromResult(snapshot);
    }

    [Fact]
    public async Task Retries_HttpRequestException_ResponseEnded_before_headers_and_records_attempts()
    {
        var calls = 0;
        var capture = new CodexExecutionCapture();
        var handler = new Handler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended", new IOException("response ended"));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, client);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            capture,
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(2, calls);
        Assert.Equal(1, tokens.AcquireCount);
        Assert.Collection(capture.Attempts.Attempts,
            first => { Assert.Equal(0, first.StatusCode); Assert.Equal("ResponseEnded", first.FailureReason); },
            second => Assert.Equal((int)HttpStatusCode.OK, second.StatusCode));
    }

    [Fact]
    public async Task Retries_HttpIOException_ResponseEnded_before_headers()
    {
        var calls = 0;
        var capture = new CodexExecutionCapture();
        var handler = new Handler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, "response ended", new IOException("response ended"));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, client);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            capture,
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(2, calls);
        Assert.Collection(capture.Attempts.Attempts,
            first => { Assert.Equal(0, first.StatusCode); Assert.Equal("ResponseEnded", first.FailureReason); },
            second => Assert.Equal((int)HttpStatusCode.OK, second.StatusCode));
    }

    [Fact]
    public async Task TransportRetry_Disabled_Throws_Immediately()
    {
        var calls = 0;
        var capture = new CodexExecutionCapture();
        var handler = new Handler(_ =>
        {
            calls++;
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended", new IOException("response ended"));
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, client);

        await Assert.ThrowsAsync<CodexTransportException>(() => executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: false,
            capture,
            CancellationToken.None));

        Assert.Equal(1, calls);
        Assert.Single(capture.Attempts.Attempts);
    }

    [Fact]
    public async Task Unauthorized_And_ResponseEnded_Share_Single_Send_Budget()
    {
        var calls = 0;
        var capture = new CodexExecutionCapture();
        var handler = new Handler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                // 1st attempt: 401 Unauthorized -> refreshes token and retries (2nd attempt)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{}")
                };
            }
            if (calls == 2)
            {
                // 2nd attempt: ResponseEnded -> transport retry (3rd attempt)
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended", new IOException("response ended"));
            }

            // 3rd attempt: Success
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, client);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            capture,
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(3, calls);
        Assert.Equal(2, tokens.AcquireCount);
        Assert.Equal(1, tokens.InvalidateCount);
        Assert.Equal(3, capture.Attempts.Attempts.Count);
    }


    [Fact]
    public async Task ExecuteAsync_forwards_explicit_session_id_to_upstream()
    {
        HttpRequestMessage? captured = null;
        var handler = new Handler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, client);
        const string expectedSessionId = "downstream-session-998877";

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: null,
            sessionId: expectedSessionId);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.NotNull(captured);
        Assert.Equal(expectedSessionId, captured.Headers.GetValues("session_id").Single());
    }
}

