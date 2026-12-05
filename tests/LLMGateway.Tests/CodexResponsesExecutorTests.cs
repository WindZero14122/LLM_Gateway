using System.Net;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Core.OAuth;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Server;
using LLMGateway.Server.Diagnostics;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lease_for_a_rebound_account_is_never_sent(bool rebindOnRetry)
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var tokens = new FakeTokens(attempt => rebindOnRetry && attempt == 1 ? "old-workspace" : "new-workspace");
        var executor = new CodexResponsesExecutor(tokens, client);
        var capture = new CodexExecutionCapture
        {
            ReplayAccountBinding = new CodexReplayAccountBinding("a", "old-workspace", null)
        };

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{}", false,
            useFastMode: false, allowTransportRetry: false, executionCapture: capture, sessionId: null));
        Assert.Equal("oauth_account_changed", exception.Code);
        Assert.Equal(rebindOnRetry ? 1 : 0, calls);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Message_ids_are_normalized_deterministically_for_streaming_and_non_streaming_requests(bool streaming)
    {
        var sentBodies = new List<string>();
        var acceptsEventStream = new List<bool>();
        var handler = new Handler(request =>
        {
            sentBodies.Add(request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty);
            acceptsEventStream.Add(request.Headers.Accept.Any(static header => header.MediaType == "text/event-stream"));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(new FakeTokens(), client);
        const string ordinaryMessageId = "item_93be4fae-5833-4aa2-89ff-e79ee76f8270";
        const string systemMessageId = "item_85bcab92-f4db-4857-9c9e-c05269f926ef";
        const string preservedMessageId = "msg_1234567890abcdef";
        const string preservedCallId = "call_keep_123";
        var rawJson = JsonSerializer.Serialize(new
        {
            model = "m",
            stream = streaming,
            input = new object[]
            {
                new
                {
                    type = "message",
                    id = ordinaryMessageId,
                    role = "user",
                    content = new[] { new { type = "input_text", text = "hello" } }
                },
                new
                {
                    type = "message",
                    id = systemMessageId,
                    role = "system",
                    content = new[] { new { type = "input_text", text = "follow the instructions" } }
                },
                new { type = "message", id = preservedMessageId, role = "assistant", content = "previous reply" },
                new { type = "function_call", id = "fc_preserved_123", call_id = preservedCallId, name = "lookup", arguments = "{}" },
                new { type = "function_call_output", call_id = preservedCallId, output = "lookup result" }
            }
        });
        var provider = new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth);

        using (var firstResponse = await executor.ExecuteAsync(provider, "a", rawJson, streaming))
        {
            Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)firstResponse.StatusCode);
        }
        using (var repeatedResponse = await executor.ExecuteAsync(provider, "a", rawJson, streaming))
        {
            Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)repeatedResponse.StatusCode);
        }

        Assert.Equal(new[] { streaming, streaming }, acceptsEventStream);
        Assert.Equal(2, sentBodies.Count);
        using var firstDocument = JsonDocument.Parse(sentBodies[0]);
        using var repeatedDocument = JsonDocument.Parse(sentBodies[1]);
        var firstInput = firstDocument.RootElement.GetProperty("input");
        var repeatedInput = repeatedDocument.RootElement.GetProperty("input");

        var firstUserMessage = firstInput[0];
        var repeatedUserMessage = repeatedInput[0];
        var mappedUserId = firstUserMessage.GetProperty("id").GetString();
        Assert.StartsWith("msg_", mappedUserId);
        Assert.NotEqual(ordinaryMessageId, mappedUserId);
        Assert.Equal(mappedUserId, repeatedUserMessage.GetProperty("id").GetString());
        Assert.Equal("user", firstUserMessage.GetProperty("role").GetString());
        Assert.Equal("hello", firstUserMessage.GetProperty("content")[0].GetProperty("text").GetString());

        var firstSystemMessage = firstInput[1];
        var repeatedSystemMessage = repeatedInput[1];
        var mappedSystemId = firstSystemMessage.GetProperty("id").GetString();
        Assert.StartsWith("msg_", mappedSystemId);
        Assert.NotEqual(systemMessageId, mappedSystemId);
        Assert.Equal(mappedSystemId, repeatedSystemMessage.GetProperty("id").GetString());
        Assert.Equal("developer", firstSystemMessage.GetProperty("role").GetString());
        Assert.Equal("follow the instructions", firstSystemMessage.GetProperty("content")[0].GetProperty("text").GetString());

        Assert.Equal(preservedMessageId, firstInput[2].GetProperty("id").GetString());
        Assert.Equal("fc_preserved_123", firstInput[3].GetProperty("id").GetString());
        Assert.Equal(preservedCallId, firstInput[3].GetProperty("call_id").GetString());
        Assert.Equal(preservedCallId, firstInput[4].GetProperty("call_id").GetString());
    }

    [Fact]
    public async Task Long_request_preserves_all_128_function_call_and_output_pairs()
    {
        var input = new List<object>(capacity: 257)
        {
            new { type = "message", role = "user", id = "item_93be4fae-5833-4aa2-89ff-e79ee76f8270", content = "long history" }
        };
        for (var index = 0; index < 128; index++)
        {
            var callId = $"call_{index:D3}";
            input.Add(new
            {
                type = "function_call",
                id = $"fc_{index:D3}",
                call_id = callId,
                name = "lookup",
                arguments = JsonSerializer.Serialize(new { index, query = $"query-{index:D3}" })
            });
            input.Add(new
            {
                type = "function_call_output",
                call_id = callId,
                output = $"result-{index:D3}"
            });
        }

        var rawJson = JsonSerializer.Serialize(new { model = "m", input });
        string? sent = null;
        var handler = new Handler(request =>
        {
            sent = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var client = new CodexResponsesClient(new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(new FakeTokens(), client);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            rawJson,
            streaming: false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.NotEqual(rawJson, sent);
        using var document = JsonDocument.Parse(sent!);
        var sentInput = document.RootElement.GetProperty("input");
        Assert.Equal(257, sentInput.GetArrayLength());
        Assert.StartsWith("msg_", sentInput[0].GetProperty("id").GetString());
        for (var index = 0; index < 128; index++)
        {
            var call = sentInput[index * 2 + 1];
            var output = sentInput[index * 2 + 2];
            var callId = $"call_{index:D3}";
            Assert.Equal("function_call", call.GetProperty("type").GetString());
            Assert.Equal($"fc_{index:D3}", call.GetProperty("id").GetString());
            Assert.Equal(callId, call.GetProperty("call_id").GetString());
            Assert.Equal("lookup", call.GetProperty("name").GetString());
            Assert.Equal(JsonSerializer.Serialize(new { index, query = $"query-{index:D3}" }), call.GetProperty("arguments").GetString());
            Assert.Equal("function_call_output", output.GetProperty("type").GetString());
            Assert.Equal(callId, output.GetProperty("call_id").GetString());
            Assert.Equal($"result-{index:D3}", output.GetProperty("output").GetString());
        }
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

    private sealed class FakeTokens(
        Func<int, string?>? getWorkspace = null,
        Func<int, (string? ChatGptAccountId, string? SubjectId)>? getIdentity = null) : IOAuthTokenCoordinator
    {
        public int AcquireCount { get; private set; }
        public int InvalidateCount { get; private set; }
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
        {
            AcquireCount++;
            var identity = getIdentity?.Invoke(AcquireCount) ??
                           (getWorkspace?.Invoke(AcquireCount) ?? "chatgpt-account", getWorkspace is null ? "subject" : null);
            return Task.FromResult(new OAuthAccessTokenLease(
                accountId,
                "access-" + AcquireCount,
                DateTimeOffset.UtcNow.AddHours(1),
                identity.ChatGptAccountId,
                AccountSubjectId: identity.SubjectId));
        }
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

    private static CodexOAuthProvider CreateQuotaProvider(Func<HttpRequestMessage, HttpResponseMessage> callback)
    {
        var options = CodexOAuthOptions.Create(
            CodexOAuthDefaults.AuthorizationEndpoint,
            CodexOAuthDefaults.TokenEndpoint,
            CodexOAuthDefaults.ClientId);
        var client = new CodexOAuthClient(new HttpClient(new Handler(callback)), options);
        return new CodexOAuthProvider(client, new InMemoryOAuthLoginTransactionStore());
    }

    [Fact]
    public async Task Quota_protection_blocks_request_when_remaining_percent_below_3_percent()
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var oauthProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"rate_limits\":{\"primary\":{\"used_percent\":97.5,\"window_minutes\":300,\"reset_at\":\"" +
                DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                Encoding.UTF8,
                "application/json")
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture();
        var (context, store, session, output) = DiagnosticResponseTests.Fixture("/v1/responses", 409, "application/json");
        var previousDiagnostic = DiagnosticExecution.Current;
        DiagnosticExecution.Current = session;
        try
        {
            using var response = await executor.ExecuteAsync(
                new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
                "a",
                "{\"model\":\"m\"}",
                streaming: false,
                useFastMode: false,
                allowTransportRetry: true,
                executionCapture: capture,
                sessionId: null);

            Assert.Equal(HttpStatusCode.Conflict, (HttpStatusCode)response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("codex_quota_protection_blocked", capture.FailureReason);
            var body = await response.Content.ReadAsStringAsync();
            using (var document = JsonDocument.Parse(body))
            {
                var error = document.RootElement.GetProperty("error");
                Assert.Equal("codex_quota_protection_blocked", error.GetProperty("code").GetString());
                Assert.Equal("quota_protection_error", error.GetProperty("type").GetString());
                Assert.Contains("OpenAI account 5-hour quota remaining is 2.5% (below the configured 3% safety threshold)", error.GetProperty("message").GetString());
                Assert.Contains("automatically blocked to prevent account exhaustion", error.GetProperty("message").GetString());
            }
            Assert.Equal(1, tokens.AcquireCount);
            Assert.Equal(0, sends);

            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            await using var diagnosticStream = new DiagnosticResponseStream(output, context, session);
            await diagnosticStream.WriteAsync(Encoding.UTF8.GetBytes(body));
            await diagnosticStream.CompleteAsync();

            using var normalized = JsonDocument.Parse(output.ToArray());
            Assert.Equal("codex_quota_protection_blocked", normalized.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Contains(session.TraceId, normalized.RootElement.GetProperty("error").GetProperty("message").GetString());
            var record = Assert.Single(store.Records);
            Assert.Equal("quota_protection", record.FailureStage);
            Assert.Equal("codex_quota_protection_blocked", record.ErrorCode);
            Assert.Equal("5-hour", record.Configuration["quota_protection.window"]);
            Assert.Equal("2.5", record.Configuration["quota_protection.remaining_percent"]);
            Assert.Equal("3", record.Configuration["quota_protection.threshold_percent"]);
        }
        finally
        {
            DiagnosticExecution.Current = previousDiagnostic;
        }
    }

    [Fact]
    public async Task Quota_protection_uses_a_live_snapshot_instead_of_a_stale_high_snapshot()
    {
        var tokens = new FakeTokens();
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var staleSnapshot = new CodexOAuthUsageSnapshot(
            DateTimeOffset.UtcNow,
            "pro",
            "pro",
            new CodexOAuthUsageWindow(10m, 300, DateTimeOffset.UtcNow.AddHours(2)),
            null,
            null);
        var quotaReads = 0;
        var oauthProvider = CreateQuotaProvider(request =>
        {
            quotaReads++;
            Assert.Equal(CodexOAuthDefaults.UsageEndpoint, request.RequestUri);
            Assert.Equal("access-1", request.Headers.Authorization?.Parameter);
            Assert.Equal("chatgpt-account", request.Headers.GetValues("ChatGPT-Account-Id").Single());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"rate_limits\":{\"primary\":{\"used_percent\":99.5,\"window_minutes\":300,\"reset_at\":\"" +
                    DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture();

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.Conflict, (HttpStatusCode)response.StatusCode);
        Assert.Equal("codex_quota_protection_blocked", capture.FailureReason);
        Assert.Equal(1, quotaReads);
        Assert.Equal(1, tokens.AcquireCount);
        Assert.Equal(0, inferenceSends);
        Assert.False(capture.UpstreamRequestSent);
    }

    [Fact]
    public async Task Quota_protection_refreshes_a_rejected_preflight_token_and_uses_the_refreshed_lease()
    {
        var tokens = new FakeTokens();
        var quotaReads = 0;
        var oauthProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            if (quotaReads == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("private auth response") };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"rate_limits\":{\"primary\":{\"used_percent\":10,\"window_minutes\":300,\"reset_at\":\"" +
                    DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        string? inferenceAuthorization = null;
        var client = new CodexResponsesClient(new HttpClient(new Handler(request =>
        {
            inferenceAuthorization = request.Headers.Authorization?.Parameter;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture();

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(2, quotaReads);
        Assert.Equal(2, tokens.AcquireCount);
        Assert.Equal(1, tokens.InvalidateCount);
        Assert.Equal("access-2", inferenceAuthorization);
        Assert.True(capture.UpstreamRequestSent);
    }

    [Fact]
    public async Task Quota_protection_blocks_inference_when_live_quota_cannot_be_verified()
    {
        var tokens = new FakeTokens();
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var oauthProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("private upstream response")
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture();

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (HttpStatusCode)response.StatusCode);
        Assert.Equal("codex_quota_protection_unavailable", capture.FailureReason);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("codex_quota_protection_unavailable", body, StringComparison.Ordinal);
        Assert.DoesNotContain("private upstream response", body, StringComparison.Ordinal);
        Assert.Equal(1, tokens.AcquireCount);
        Assert.Equal(0, inferenceSends);
        Assert.False(capture.UpstreamRequestSent);
    }

    [Fact]
    public async Task Quota_protection_blocks_inference_when_live_snapshot_has_no_usable_window()
    {
        var tokens = new FakeTokens();
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var oauthProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"credits\":{\"has_credits\":true,\"unlimited\":false,\"balance\":\"1\"}}", Encoding.UTF8, "application/json")
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture();

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (HttpStatusCode)response.StatusCode);
        Assert.Equal("codex_quota_protection_unavailable", capture.FailureReason);
        Assert.Contains("codex_quota_protection_unavailable", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, inferenceSends);
        Assert.False(capture.UpstreamRequestSent);
    }

    [Fact]
    public async Task Quota_protection_allows_a_live_snapshot_with_one_active_window_when_it_is_not_blocked()
    {
        var tokens = new FakeTokens();
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var oauthProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"rate_limits\":{\"primary\":{\"used_percent\":10,\"window_minutes\":300,\"reset_at\":\"" +
                DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                Encoding.UTF8,
                "application/json")
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture();

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Null(capture.FailureReason);
        Assert.Equal(1, inferenceSends);
        Assert.True(capture.UpstreamRequestSent);
    }

    [Fact]
    public async Task Quota_protection_rechecks_the_refreshed_token_before_a_401_retry()
    {
        var tokens = new FakeTokens();
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(inferenceSends == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaReads = 0;
        var oauthProvider = CreateQuotaProvider(request =>
        {
            quotaReads++;
            Assert.Equal("access-" + quotaReads, request.Headers.Authorization?.Parameter);
            var usedPercent = quotaReads == 1 ? 10 : 99.5m;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"rate_limits\":{\"primary\":{\"used_percent\":" + usedPercent.ToString(CultureInfo.InvariantCulture) +
                    ",\"window_minutes\":300,\"reset_at\":\"" +
                    DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture();

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.Conflict, (HttpStatusCode)response.StatusCode);
        Assert.Equal("codex_quota_protection_blocked", capture.FailureReason);
        Assert.Equal(2, quotaReads);
        Assert.Equal(1, inferenceSends);
        Assert.Equal(2, tokens.AcquireCount);
        Assert.Equal(1, tokens.InvalidateCount);
        Assert.True(capture.UpstreamRequestSent);
        Assert.Single(capture.Attempts.Attempts);
    }

    [Fact]
    public async Task Local_request_size_rejection_happens_before_token_acquisition_and_quota_lookup()
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaReads = 0;
        var oauthProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"rate_limits\":{\"primary\":{\"used_percent\":10,\"window_minutes\":300,\"reset_at\":\"" +
                    DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture { RequestBodyLimitBytes = 1 };

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (HttpStatusCode)response.StatusCode);
        Assert.Equal(0, tokens.AcquireCount);
        Assert.Equal(0, quotaReads);
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task Quota_protection_allows_request_when_remaining_percent_is_exactly_3_percent_or_above()
    {
        var tokens = new FakeTokens();
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var oauthProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"rate_limits\":{\"primary\":{\"used_percent\":97,\"window_minutes\":300,\"reset_at\":\"" +
                DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                Encoding.UTF8,
                "application/json")
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(1, tokens.AcquireCount);
    }

    [Fact]
    public async Task Quota_protection_reads_the_live_snapshot_for_the_same_oauth_identity()
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var oauthProvider = CreateQuotaProvider(request =>
        {
            Assert.Equal("access-1", request.Headers.Authorization?.Parameter);
            Assert.Equal("chatgpt-account", request.Headers.GetValues("ChatGPT-Account-Id").Single());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"rate_limits\":{\"primary\":{\"used_percent\":10,\"window_minutes\":300,\"reset_at\":\"" +
                    DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task Quota_protection_allows_resolved_auto_review_request_below_threshold()
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaReads = 0;
        var oauthProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"rate_limits\":{\"primary\":{\"used_percent\":97.5,\"window_minutes\":300,\"reset_at\":\"" +
                    DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: oauthProvider);
        var capture = new CodexExecutionCapture { IsAutoReviewRequest = true };

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"codex-auto-review\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: null);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Null(capture.FailureReason);
        Assert.Equal(1, tokens.AcquireCount);
        Assert.Equal(1, sends);
        Assert.Equal(0, quotaReads);
    }

    [Fact]
    public async Task Retries_HttpRequestException_ResponseEnded_before_headers_and_records_attempts()
    {
        var calls = 0;
        var sessions = new List<string>();
        var capture = new CodexExecutionCapture();
        var handler = new Handler(request =>
        {
            sessions.Add(request.Headers.GetValues("session_id").Single());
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
        Assert.Single(sessions.Distinct());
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

