using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Core.OAuth;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;
using LLMGateway.Server;
using LLMGateway.Server.Diagnostics;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexResponsesExecutorTests
{
    [Theory]
    [InlineData(false, true, """{"service_tier":"default"}""", "priority")]
    [InlineData(false, false, """{"service_tier":"auto"}""", "auto")]
    [InlineData(true, true, """{ "service_tier" : "default" }""", "default")]
    [InlineData(true, true, """{ "service_tier" : "unrecognized" }""", null)]
    [InlineData(true, true, """{ "service_tier" : ["priority"] }""", null)]
    [InlineData(true, true, """{ "service_tier" : "priority", "service_tier" : "default" }""", null)]
    [InlineData(true, true, """{"service_tier":"\ud800"}""", null)]
    [InlineData(true, true, """{"service_tier":"\udc00"}""", null)]
    [InlineData(true, true, """{"service_tier":"pri\u006frity"}""", "priority")]
    [InlineData(true, true, "{}", null)]
    public async Task Records_only_the_final_wire_service_tier(bool native, bool fast, string body, string? expected)
    {
        string? sent = null;
        var handler = new Handler(request =>
        {
            sent = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        using var http = new HttpClient(handler);
        var executor = new CodexResponsesExecutor(new FakeTokens(), new CodexResponsesClient(http,
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test")));
        var capture = new CodexExecutionCapture { PreserveNativeWirePayload = native };
        using var response = await executor.ExecuteAsync(new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a", body, streaming: false, useFastMode: fast, allowTransportRetry: false, executionCapture: capture, sessionId: null);

        if (native) Assert.Equal(body, sent);
        Assert.Equal(expected, capture.RequestedServiceTier);
    }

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
        var handler = new Handler(request =>
        {
            calls++;
            Assert.Equal("same-session", request.Headers.GetValues("session-id").Single());
            Assert.Equal("same-turn", request.Headers.GetValues("x-codex-turn-state").Single());
            Assert.Equal("access-" + calls, request.Headers.Authorization!.Parameter);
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
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{\"model\":\"m\"}", false,
            useFastMode: false, allowTransportRetry: true, executionCapture: null, sessionId: "same-session",
            forwardedHeaders: new Dictionary<string, string> { ["x-codex-turn-state"] = "same-turn" },
            cancellationToken: CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(2, tokens.AcquireCount);
        Assert.Equal(1, tokens.InvalidateCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("native-session")]
    public async Task Statistics_wire_path_does_not_normalize_synthesize_session_or_resend(string? session)
    {
        const string raw = """
            {"model":"m", "temperature":0.7, "max_output_tokens":1,
             "prompt_cache_key":"not-a-session-header", "input":[{"role":"system","content":"fixture"}]}
            """;
        var calls = 0;
        using var transport = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal(raw, request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var actualSession = request.Headers.TryGetValues("session-id", out var values) ? Assert.Single(values) : null;
            Assert.Equal(session, actualSession);
            Assert.Equal("native-turn", Assert.Single(request.Headers.GetValues("x-codex-turn-state")));
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, new CodexResponsesClient(transport,
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test")),
            oauthProvider: CreateQuotaProvider(_ => UsageResponse(HttpStatusCode.OK)));
        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", raw, false,
            useFastMode: true, allowTransportRetry: true,
            executionCapture: new CodexExecutionCapture { PreserveNativeWirePayload = true }, sessionId: session,
            forwardedHeaders: new Dictionary<string, string> { ["x-codex-turn-state"] = "native-turn" },
            cancellationToken: CancellationToken.None);

        Assert.Equal(401, response.StatusCode);
        Assert.Equal(1, calls);
        Assert.Equal(1, tokens.AcquireCount);
        Assert.Equal(0, tokens.InvalidateCount);
    }

    [Theory]
    [InlineData(true, true, "0.178.1-alpha.2", "0.178.1-alpha.2")]
    [InlineData(true, true, "invalid version", null)]
    [InlineData(true, true, null, null)]
    [InlineData(true, false, "0.178.1", null)]
    [InlineData(false, true, "0.178.1", null)]
    public async Task Only_the_native_statistics_path_and_builtin_profile_use_valid_client_versions(
        bool statistics, bool builtIn, string? suppliedVersion, string? detectedVersion)
    {
        using var transport = new HttpClient(new Handler(request =>
        {
            Assert.Equal(detectedVersion ?? CodexOAuthDefaults.ClientVersion, Assert.Single(request.Headers.GetValues("Version")));
            Assert.Equal(detectedVersion is null ? "fixture/default" : "codex_cli_rs/" + detectedVersion,
                Assert.Single(request.Headers.GetValues("User-Agent")));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var profile = CodexCompatibilityProfile.Create(CodexOAuthDefaults.ResponsesEndpoint, "test", "fixture/default")
            with { UseDetectedClientVersion = builtIn };
        var executor = new CodexResponsesExecutor(new FakeTokens(), new CodexResponsesClient(transport, profile));
        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{\"model\":\"m\"}", false,
            useFastMode: false, allowTransportRetry: false,
            executionCapture: new CodexExecutionCapture
            {
                PreserveNativeWirePayload = statistics,
                NativeClientVersion = suppliedVersion
            },
            sessionId: null, forwardedHeaders: null, cancellationToken: CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
    }

    [Fact]
    public async Task Turn_state_is_not_retried_with_a_different_account_identity()
    {
        var calls = 0;
        using var transport = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal("private-turn", request.Headers.GetValues("x-codex-turn-state").Single());
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }));
        var tokens = new FakeTokens(getIdentity: attempt => ("workspace", "user-" + attempt));
        var executor = new CodexResponsesExecutor(tokens, new CodexResponsesClient(transport,
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test")));

        var error = await Assert.ThrowsAsync<OAuthTokenException>(() => executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{}", false,
            useFastMode: false, allowTransportRetry: true, executionCapture: null, sessionId: "session",
            forwardedHeaders: new Dictionary<string, string> { ["x-codex-turn-state"] = "private-turn" },
            cancellationToken: CancellationToken.None));
        Assert.Equal("oauth_account_changed", error.Code);
        Assert.Equal(1, calls);
        Assert.Equal(2, tokens.AcquireCount);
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
    public async Task Approval_reviewer_request_with_zero_temperature_reaches_codex_without_the_unsupported_field()
    {
        string? sent = null;
        using var transport = new HttpClient(new Handler(request =>
        {
            sent = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(sent!);
            var hasTemperature = document.RootElement.TryGetProperty("temperature", out _);
            return new HttpResponseMessage(hasTemperature ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        }));
        var tokens = new FakeTokens();
        var executor = new CodexResponsesExecutor(tokens, new CodexResponsesClient(transport,
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test")));
        const string request = """
            {"model":"m","temperature":0,"input":[{"role":"developer","content":"Review this proposed action."},{"type":"function_call","id":"fc_fixture","call_id":"call_fixture","name":"read_fixture","arguments":"{\"temperature\":3}"}]}
            """;

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", request, false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(1, tokens.AcquireCount);
        Assert.Equal(0, tokens.InvalidateCount);
        using var received = JsonDocument.Parse(sent!);
        Assert.False(received.RootElement.TryGetProperty("temperature", out _));
        var input = received.RootElement.GetProperty("input");
        Assert.Equal("Review this proposed action.", input[0].GetProperty("content").GetString());
        Assert.Equal("call_fixture", input[1].GetProperty("call_id").GetString());
        Assert.Equal("{\"temperature\":3}", input[1].GetProperty("arguments").GetString());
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
        Func<int, (string? ChatGptAccountId, string? SubjectId)>? getIdentity = null,
        Func<int, string>? getAccessToken = null) : IOAuthTokenCoordinator
    {
        private int _acquireCount;
        private int _invalidateCount;
        public int AcquireCount => Volatile.Read(ref _acquireCount);
        public int InvalidateCount => Volatile.Read(ref _invalidateCount);
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _acquireCount);
            var identity = getIdentity?.Invoke(attempt) ??
                           (getWorkspace?.Invoke(attempt) ?? "chatgpt-account", getWorkspace is null ? "subject" : null);
            return Task.FromResult(new OAuthAccessTokenLease(
                accountId,
                getAccessToken?.Invoke(attempt) ?? "access-" + attempt,
                DateTimeOffset.UtcNow.AddHours(1),
                identity.ChatGptAccountId,
                AccountSubjectId: identity.SubjectId));
        }
        public Task<OAuthAccessTokenLease> AcquireAfterRejectedAsync(
            string accountId,
            OAuthAccessTokenLease rejectedLease,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _invalidateCount);
            return AcquireAsync(accountId, cancellationToken);
        }
        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _invalidateCount);
            return Task.CompletedTask;
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => callback(request, cancellationToken);
    }

    private static CodexOAuthProvider CreateQuotaProvider(Func<HttpRequestMessage, HttpResponseMessage> callback)
    {
        var options = CodexOAuthOptions.Create(
            CodexOAuthDefaults.AuthorizationEndpoint,
            CodexOAuthDefaults.TokenEndpoint,
            CodexOAuthDefaults.ClientId);
        return new CodexOAuthProvider(
            new CodexOAuthClient(new HttpClient(new Handler(callback)), options),
            new InMemoryOAuthLoginTransactionStore());
    }

    [Fact]
    public async Task Smart_quota_protection_allows_request_when_reset_is_under_ten_minutes_even_below_threshold()
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var now = DateTimeOffset.UtcNow;
        var quotaProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"rate_limits\":{\"primary\":{\"used_percent\":99,\"window_minutes\":300,\"reset_at\":\"" +
                now.AddMinutes(5).ToString("O") +
                "\"},\"secondary\":{\"used_percent\":99,\"window_minutes\":10080,\"reset_at\":\"" +
                now.AddDays(3).ToString("O") + "\"}}}",
                Encoding.UTF8,
                "application/json")
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);
        var capture = new CodexExecutionCapture();
        var (context, store, session, output) = DiagnosticResponseTests.Fixture("/v1/responses", 200, "application/json");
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

            Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
            Assert.Equal(1, sends);
            Assert.Null(capture.FailureReason);

            session.Fail(502, "simulated_after_bypass");
            await session.SaveAsync();
            var record = Assert.Single(store.Records);
            Assert.Equal("True", record.Configuration["quota_protection.smart_bypass"]);
        }
        finally
        {
            DiagnosticExecution.Current = previousDiagnostic;
        }
    }

    [Fact]
    public async Task Smart_quota_protection_fails_closed_when_usage_cannot_be_verified()
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);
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
        Assert.Equal(0, sends);
    }

    private static HttpResponseMessage UsageResponse(HttpStatusCode status, decimal usedPercent = 10m)
        => new(status)
        {
            Content = new StringContent(
                "{\"rate_limits\":{\"primary\":{\"used_percent\":" +
                usedPercent.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                ",\"window_minutes\":300,\"reset_at\":\"" + DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                Encoding.UTF8,
                "application/json")
        };
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quota_protection_blocks_request_when_remaining_percent_below_3_percent(bool statistics)
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaProvider = CreateQuotaProvider(_ => UsageResponse(HttpStatusCode.OK, 97.5m));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);
        var capture = new CodexExecutionCapture { PreserveNativeWirePayload = statistics };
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
    public async Task Local_request_size_rejection_happens_before_token_acquisition_and_live_quota_lookup()
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var historyStore = new FakeQuotaHistoryStore(null);
        var quotaReads = 0;
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return UsageResponse(HttpStatusCode.OK);
        });
        var executor = new CodexResponsesExecutor(tokens, client, historyStore, oauthProvider: quotaProvider);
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
        Assert.Null(historyStore.LastReadScopeKey);
        Assert.Equal(0, quotaReads);
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task Quota_protection_allows_request_when_remaining_percent_is_exactly_3_percent_or_above()
    {
        var tokens = new FakeTokens();
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaReads = 0;
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return UsageResponse(HttpStatusCode.OK, 97m);
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(1, tokens.AcquireCount);
        Assert.Equal(1, quotaReads);
    }

    [Fact]
    public async Task Quota_protection_does_not_reuse_cache_across_account_scopes()
    {
        var tokens = new FakeTokens(getIdentity: attempt => attempt == 1
            ? ("chatgpt-account-one", "subject-one")
            : ("chatgpt-account-two", "subject-two"));
        var sends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaReads = 0;
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return UsageResponse(HttpStatusCode.OK);
        });
        var executor = new CodexResponsesExecutor(
            tokens,
            client,
            oauthProvider: quotaProvider,
            preflightCache: new CodexLiveQuotaPreflightCache());

        using var first = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            false);
        using var second = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)second.StatusCode);
        Assert.Equal(2, quotaReads);
        Assert.Equal(2, sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quota_protection_allows_resolved_auto_review_request_without_live_read(bool statistics)
    {
        var tokens = new FakeTokens();
        var sends = 0;
        var quotaReads = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return UsageResponse(HttpStatusCode.OK, 99.5m);
        });
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);
        var capture = new CodexExecutionCapture
        {
            PreserveNativeWirePayload = statistics,
            IsAutoReviewRequest = !statistics,
            HasAuthenticatedAutoReviewRoute = statistics
        };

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
    public async Task Quota_protection_cache_avoids_repeated_live_reads_within_ttl()
    {
        var tokens = new FakeTokens(getAccessToken: _ => "shared-access-token");
        var quotaReads = 0;
        var sends = 0;
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return UsageResponse(HttpStatusCode.OK);
        });
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);
        var provider = new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth);

        using var first = await executor.ExecuteAsync(provider, "a", "{\"model\":\"m\"}", false);
        using var second = await executor.ExecuteAsync(provider, "a", "{\"model\":\"m\"}", false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)second.StatusCode);
        Assert.Equal(1, quotaReads);
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task Quota_protection_merges_concurrent_live_reads_for_the_same_account()
    {
        var tokens = new FakeTokens();
        var quotaReads = 0;
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = CodexOAuthOptions.Create(
            CodexOAuthDefaults.AuthorizationEndpoint,
            CodexOAuthDefaults.TokenEndpoint,
            CodexOAuthDefaults.ClientId);
        var quotaProvider = new CodexOAuthProvider(
            new CodexOAuthClient(new HttpClient(new AsyncHandler(async (_, cancellationToken) =>
            {
                Interlocked.Increment(ref quotaReads);
                readStarted.TrySetResult();
                return await releaseRead.Task.WaitAsync(cancellationToken);
            })), options),
            new InMemoryOAuthLoginTransactionStore());
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);
        var provider = new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth);

        var first = executor.ExecuteAsync(provider, "a", "{\"model\":\"m\"}", false);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = executor.ExecuteAsync(provider, "a", "{\"model\":\"m\"}", false);
        Assert.Equal(1, Volatile.Read(ref quotaReads));
        releaseRead.TrySetResult(UsageResponse(HttpStatusCode.OK));

        using var firstResponse = await first.WaitAsync(TimeSpan.FromSeconds(5));
        using var secondResponse = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)secondResponse.StatusCode);
        Assert.Equal(1, Volatile.Read(ref quotaReads));
        Assert.Equal(2, tokens.AcquireCount);
    }

    [Fact]
    public async Task Quota_usage_401_refreshes_token_and_reads_usage_again()
    {
        var tokens = new FakeTokens();
        var quotaReads = 0;
        var quotaTokens = new List<string?>();
        var quotaProvider = CreateQuotaProvider(request =>
        {
            quotaReads++;
            quotaTokens.Add(request.Headers.Authorization?.Parameter);
            return quotaReads == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("private auth response") }
                : UsageResponse(HttpStatusCode.OK);
        });
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{\"model\":\"m\"}", false);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(2, quotaReads);
        Assert.Collection(quotaTokens,
            token => Assert.Equal("access-1", token),
            token => Assert.Equal("access-2", token));
        Assert.Equal(2, tokens.AcquireCount);
        Assert.Equal(1, tokens.InvalidateCount);
    }

    [Fact]
    public async Task Quota_usage_401_does_not_send_turn_state_after_account_rebind()
    {
        var tokens = new FakeTokens(getIdentity: attempt => ("chatgpt-account", attempt == 1 ? "subject" : "rebound-subject"));
        var quotaReads = 0;
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return quotaReads == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("private auth response") }
                : UsageResponse(HttpStatusCode.OK);
        });
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: null,
            sessionId: "session",
            forwardedHeaders: new Dictionary<string, string> { ["x-codex-turn-state"] = "turn-state" },
            cancellationToken: CancellationToken.None));

        Assert.Equal("oauth_account_changed", exception.Code);
        Assert.Equal(1, quotaReads);
        Assert.Equal(0, inferenceSends);
    }

    [Fact]
    public async Task Inference_401_rechecks_quota_with_refreshed_token_before_retry()
    {
        var tokens = new FakeTokens();
        var quotaTokens = new List<string?>();
        var quotaProvider = CreateQuotaProvider(request =>
        {
            quotaTokens.Add(request.Headers.Authorization?.Parameter);
            return UsageResponse(HttpStatusCode.OK);
        });
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(inferenceSends == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: new CodexExecutionCapture(),
            sessionId: null);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Collection(quotaTokens,
            token => Assert.Equal("access-1", token),
            token => Assert.Equal("access-2", token));
        Assert.Equal(2, tokens.AcquireCount);
        Assert.Equal(1, tokens.InvalidateCount);
        Assert.Equal(2, inferenceSends);
    }

    [Fact]
    public async Task Transient_usage_failure_after_401_uses_the_recent_in_memory_snapshot()
    {
        var tokens = new FakeTokens(getAccessToken: _ => "stable-access-token");
        var quotaReads = 0;
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return quotaReads == 1
                ? UsageResponse(HttpStatusCode.OK)
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("private usage failure") };
        });
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(inferenceSends == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var executor = new CodexResponsesExecutor(
            tokens,
            client,
            oauthProvider: quotaProvider,
            preflightCache: new CodexLiveQuotaPreflightCache());

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: new CodexExecutionCapture(),
            sessionId: null);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(2, quotaReads);
        Assert.Equal(2, inferenceSends);
        Assert.Equal(2, tokens.AcquireCount);
    }

    [Fact]
    public async Task Quota_protection_refuses_replay_when_account_changes_after_401()
    {
        var tokens = new FakeTokens(getIdentity: attempt => ("chatgpt-account", attempt == 1 ? "subject" : "changed-subject"));
        var quotaReads = 0;
        var quotaProvider = CreateQuotaProvider(_ =>
        {
            quotaReads++;
            return UsageResponse(HttpStatusCode.OK);
        });
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var capture = new CodexExecutionCapture
        {
            ReplayAccountBinding = new CodexReplayAccountBinding("a", "chatgpt-account", "subject")
        };
        var executor = new CodexResponsesExecutor(tokens, client, oauthProvider: quotaProvider);

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "a",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: capture,
            sessionId: "session",
            forwardedHeaders: new Dictionary<string, string> { ["x-codex-turn-state"] = "turn-state" },
            cancellationToken: CancellationToken.None));

        Assert.Equal("oauth_account_changed", exception.Code);
        Assert.Equal(1, quotaReads);
        Assert.Equal(1, inferenceSends);
    }

    [Theory]
    [InlineData(97.5, HttpStatusCode.Conflict)]
    [InlineData(10.0, HttpStatusCode.OK)]
    public async Task Transient_live_failure_uses_recent_account_snapshot_for_quota_decision(decimal usedPercent, HttpStatusCode expectedStatus)
    {
        var tokens = new FakeTokens();
        var now = DateTimeOffset.UtcNow;
        var historyStore = new FakeQuotaHistoryStore(new CodexOAuthUsageSnapshot(
            now.AddMinutes(-2), "pro", "pro", new CodexOAuthUsageWindow(usedPercent, 300, now.AddHours(2)), null, null));
        var quotaProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("private upstream response")
        });
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var capture = new CodexExecutionCapture();
        var executor = new CodexResponsesExecutor(tokens, client, historyStore, oauthProvider: quotaProvider);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{\"model\":\"m\"}", false,
            useFastMode: false, allowTransportRetry: true, executionCapture: capture, sessionId: null);

        Assert.Equal(expectedStatus, (HttpStatusCode)response.StatusCode);
        Assert.Equal(OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account", "subject"), historyStore.LastReadScopeKey);
        Assert.Equal(expectedStatus == HttpStatusCode.OK ? 1 : 0, inferenceSends);
        Assert.DoesNotContain("private upstream response", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        if (expectedStatus == HttpStatusCode.Conflict)
        {
            Assert.Equal("codex_quota_protection_blocked", capture.FailureReason);
        }
    }

    [Fact]
    public async Task Transient_live_failure_without_recent_snapshot_fails_closed()
    {
        var tokens = new FakeTokens();
        var historyStore = new FakeQuotaHistoryStore(new CodexOAuthUsageSnapshot(
            DateTimeOffset.UtcNow.AddMinutes(-6), "pro", "pro", new CodexOAuthUsageWindow(10m, 300, DateTimeOffset.UtcNow.AddHours(2)), null, null));
        var quotaProvider = CreateQuotaProvider(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("private upstream response")
        });
        var inferenceSends = 0;
        var client = new CodexResponsesClient(new HttpClient(new Handler(_ =>
        {
            inferenceSends++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        })), CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));
        var capture = new CodexExecutionCapture();
        var executor = new CodexResponsesExecutor(tokens, client, historyStore, oauthProvider: quotaProvider);

        using var response = await executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth), "a", "{\"model\":\"m\"}", false,
            useFastMode: false, allowTransportRetry: true, executionCapture: capture, sessionId: null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (HttpStatusCode)response.StatusCode);
        Assert.Equal("codex_quota_protection_unavailable", capture.FailureReason);
        Assert.DoesNotContain("private upstream response", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, inferenceSends);
    }

    private sealed class FakeQuotaHistoryStore(
        CodexOAuthUsageSnapshot? snapshot,
        string? snapshotScopeKey = null) : ICodexOAuthQuotaHistoryStore
    {
        private static readonly string DefaultScopeKey = OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account", "subject")!;
        public string? LastReadScopeKey { get; private set; }
        public Task RecordAsync(string providerId, string accountId, string accountScopeKey, CodexOAuthUsageSnapshot s, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<CodexOAuthUsageSnapshot>> GetAsync(string providerId, string accountId, string accountScopeKey, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CodexOAuthUsageSnapshot>>([]);
        public Task<CodexOAuthUsageSnapshot?> GetLatestAsync(string providerId, string accountId, string accountScopeKey, CancellationToken cancellationToken = default)
        {
            LastReadScopeKey = accountScopeKey;
            return Task.FromResult(accountScopeKey == (snapshotScopeKey ?? DefaultScopeKey) ? snapshot : null);
        }
    }

    [Fact]
    public async Task Retries_HttpRequestException_ResponseEnded_before_headers_and_records_attempts()
    {
        var calls = 0;
        var sessions = new List<string>();
        var capture = new CodexExecutionCapture();
        var handler = new Handler(request =>
        {
            sessions.Add(request.Headers.GetValues("session-id").Single());
            Assert.Equal("stable-turn", request.Headers.GetValues("x-codex-turn-state").Single());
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
            sessionId: null,
            forwardedHeaders: new Dictionary<string, string> { ["x-codex-turn-state"] = "stable-turn" },
            cancellationToken: CancellationToken.None);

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
        Assert.Equal(expectedSessionId, captured.Headers.GetValues("session-id").Single());
    }
}

