using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;
using LLMGateway.Providers;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class CodexPromptCacheRegressionTests
{
    private const string Initial = """{"model":"m","instructions":"stable rules","input":"question"}""";
    private const string Reply = """{"id":"resp_one","object":"response","status":"completed","output":[{"type":"reasoning","id":"rs_one","status":"completed","summary":[],"encrypted_content":"opaque_source"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]}""";
    private const string Full = """{"model":"m","instructions":"stable rules","prompt_cache_key":"stable-thread","store":false,"input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"question"}]},{"type":"reasoning","id":"rs_one","summary":[],"encrypted_content":"opaque_source"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"next"}]}]}""";

    [Fact]
    public void Full_history_keeps_ordinary_native_reasoning_only_on_its_verified_source_route()
    {
        var store = new ResponsesConversationReplayStore();
        var first = store.PreparePortableRequest(Initial, "account/model-a", "key", true, true);
        Assert.True(store.TryStorePortableCompleted(first.PortableRequestJson, Reply, false, "account/model-a", "key", true));
        var same = store.PreparePortableRequest(Full, "account/model-a", "key", true, true);
        Assert.Equal(Full, same.UpstreamRequestJson);
        Assert.DoesNotContain("opaque_source", same.PortableRequestJson);
        var other = store.PreparePortableRequest(Full, "account/model-b", "key", true, true);
        Assert.DoesNotContain("opaque_source", other.UpstreamRequestJson);
        Assert.Contains("answer", other.UpstreamRequestJson);
        Assert.DoesNotContain("opaque_source", store.PreparePortableRequest(Full, "account/model-a", "other-key", true, true).UpstreamRequestJson);
        Assert.DoesNotContain("opaque_source", new ResponsesConversationReplayStore().PreparePortableRequest(Full, "account/model-a", "key", true, true).UpstreamRequestJson);
    }

    [Fact]
    public void Expired_or_tampered_native_reasoning_cannot_gain_source_route_provenance()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new ResponsesConversationReplayStore(8, 65536, 16384, 8, TimeSpan.FromMinutes(1), () => now);
        Assert.True(store.TryStorePortableCompleted(Initial, Reply, false, "route", "key", true));
        Assert.DoesNotContain("tampered", store.PreparePortableRequest(Full.Replace("opaque_source", "tampered"), "route", "key", true, true).UpstreamRequestJson);
        now = now.AddMinutes(2);
        Assert.DoesNotContain("opaque_source", store.PreparePortableRequest(Full, "route", "key", true, true).UpstreamRequestJson);
    }

    [Fact]
    public void An_evicted_old_reasoning_does_not_prevent_new_verified_reasoning_from_warming_up()
    {
        var store = new ResponsesConversationReplayStore(1, 65536, 16384, 8, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        Assert.True(store.TryStorePortableCompleted(Initial, Reply, false, "route", "key", true));
        var recentReply = Reply.Replace("resp_one", "resp_two").Replace("rs_one", "rs_two").Replace("opaque_source", "opaque_recent");
        Assert.True(store.TryStorePortableCompleted(Initial, recentReply, false, "route", "key", true));
        var request = JsonNode.Parse(Full)!.AsObject();
        request["input"]!.AsArray().Add(JsonNode.Parse("""{"type":"reasoning","id":"rs_two","summary":[],"encrypted_content":"opaque_recent"}"""));
        var upstream = store.PreparePortableRequest(request.ToJsonString(), "route", "key", true, true).UpstreamRequestJson;
        Assert.DoesNotContain("opaque_source", upstream); Assert.Contains("opaque_recent", upstream);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rebuilt_instructions_are_a_stable_prefix_and_not_inherited(bool portable)
    {
        var store = new ResponsesConversationReplayStore();
        Assert.True(store.TryStorePortableCompleted(Initial, Reply, false, "source", "key"));
        const string next = """{"model":"m","previous_response_id":"resp_one","instructions":"current rules","input":"next"}""";
        var request = portable ? store.PreparePortableRequest(next, "chat", "key", false).UpstreamRequestJson : store.PrepareRequest(next, "chat", true, "key");
        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream"));
        Assert.Equal("current rules", chat.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("stable rules", request);
    }

    [Theory]
    [InlineData("session-id")]
    [InlineData("session_id")]
    [InlineData("thread-id")]
    public void Reads_current_cli_headers_before_cache_key(string header)
        => Assert.Equal("header-value", CodexSessionAffinity.Resolve(Full, name => name == header ? "header-value" : null));

    [Theory]
    [InlineData("client_metadata", "session_id")]
    [InlineData("client_metadata", "thread_id")]
    [InlineData("metadata", "sessionId")]
    public void Reads_current_and_legacy_client_identity(string container, string field)
    {
        var request = JsonNode.Parse(Full)!.AsObject();
        request[container] = new JsonObject { [field] = "body-value" };
        Assert.Equal("body-value", CodexSessionAffinity.Resolve(request.ToJsonString()));
    }

    [Fact]
    public async Task Cache_key_fallback_reaches_actual_codex_transport_and_stays_stable()
    {
        var handler = new RecordingHandler();
        var client = new CodexResponsesClient(new HttpClient(handler), CodexCompatibilityProfile.Create(new Uri("https://example.invalid/responses"), "test", "test"));
        for (var n = 0; n < 2; n++) { await using var response = await client.SendAsync("fake", Full, false); }
        Assert.Equal(new[] { "stable-thread", "stable-thread" }, handler.Sessions);
        Assert.Equal("stable-thread", CodexSessionAffinity.Resolve(Full, _ => "\r\ninvalid"));
    }

    [Fact]
    public async Task Codex_http_responses_replays_turn_state_and_filters_untrusted_headers()
    {
        const string localKey = "sk-test-codex-cache";
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-codex-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "key", "Test", LocalApiKey.ComputeSecretHash(localKey), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider(
                "codex", "OpenAI", "", "", true, 0, Kind: ProviderKind.CodexOAuth));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "model", "codex", "gpt-test", "GPT", "{}", true, 0));
            await using var configured = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var services = configured.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var model = Assert.Single(catalog.GetEnabledModels()).PublicModelId;
            var tokens = new TestTokens();
            var handler = new RoutingHandler();
            using var upstreamTransport = new HttpClient(handler);
            var executor = new CodexResponsesExecutor(tokens, new CodexResponsesClient(upstreamTransport,
                CodexCompatibilityProfile.Create(new Uri("https://codex.example.invalid/responses"), "test", "test")));
            var accounts = new CodexAccountResolver(new TestAccounts());

            // Exercise the same handler over HTTP; bridge only the local OAuth/network fakes.
            Task Forward(HttpContext context)
            {
                context.RequestServices = services;
                return ResponsesEndpoint.HandleAsync(context,
                    services.GetRequiredService<GatewayAuthenticator>(), runtime, catalog,
                    services.GetRequiredService<IHttpClientFactory>(), new InMemoryUsageLedger(),
                    services.GetRequiredService<ILoggerFactory>(),
                    services.GetRequiredService<ResponsesChatCompletionsAdapter>(), executor, accounts,
                    services.GetRequiredService<AntigravityResponsesAdapter>());
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var app = builder.Build();
            app.MapPost("/v1/responses", (RequestDelegate)Forward);
            await app.StartAsync();
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri(app.Urls.Single()) };

            HttpRequestMessage Request(string input)
            {
                var message = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { model, input, stream = true }),
                        Encoding.UTF8, "application/json")
                };
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localKey);
                message.Headers.TryAddWithoutValidation("session-id", "sticky-session");
                return message;
            }

            using var first = Request("first turn input");
            using var firstReply = await http.SendAsync(first);
            Assert.True(firstReply.IsSuccessStatusCode, await firstReply.Content.ReadAsStringAsync());
            var turnState = firstReply.Headers.GetValues("x-codex-turn-state").Single();
            Assert.Equal("issued-turn-state", turnState);

            using var next = Request("tool result");
            next.Headers.TryAddWithoutValidation("x-codex-turn-state", turnState);
            next.Headers.TryAddWithoutValidation("thread-id", "my-thread");
            next.Headers.TryAddWithoutValidation("x-client-request-id", "my-request");
            next.Headers.TryAddWithoutValidation("x-codex-turn-metadata", """{"turn": "second"}""");
            next.Headers.TryAddWithoutValidation("x-codex-window-id", "my-window");
            next.Headers.TryAddWithoutValidation("x-codex-parent-thread-id", "my-parent");
            next.Headers.TryAddWithoutValidation("x-codex-beta-features", "alpha,beta");
            next.Headers.TryAddWithoutValidation("Cookie", "bad=not-forwarded");
            next.Headers.TryAddWithoutValidation("X-Evil", "also-not-forwarded");
            using var secondReply = await http.SendAsync(next);
            Assert.True(secondReply.IsSuccessStatusCode, await secondReply.Content.ReadAsStringAsync());

            // Real HTTP rejects CR/LF before endpoint dispatch; inject directly to also test
            // sanitization of malformed/duplicate values from in-process callers.
            var malformed = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
            malformed.Request.Method = HttpMethods.Post;
            malformed.Request.Path = "/v1/responses";
            malformed.Request.Headers.Authorization = "Bearer " + localKey;
            malformed.Request.Headers["x-codex-turn-state"] = "bad\r\nvalue";
            malformed.Request.Headers["x-codex-window-id"] = " \t ";
            malformed.Request.Headers["x-client-request-id"] = new Microsoft.Extensions.Primitives.StringValues(["one", "two"]);
            malformed.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { model, input = "test", stream = true })));
            await Forward(malformed);
            Assert.Equal(StatusCodes.Status200OK, malformed.Response.StatusCode);

            Assert.Collection(handler.Requests,
                sent =>
                {
                    Assert.Equal("sticky-session", sent["session-id"]);
                    Assert.False(sent.ContainsKey("x-codex-turn-state"));
                },
                sent =>
                {
                    Assert.Equal("sticky-session", sent["session-id"]);
                    Assert.Equal("issued-turn-state", sent["x-codex-turn-state"]);
                    Assert.Equal("my-thread", sent["thread-id"]);
                    Assert.Equal("my-request", sent["x-client-request-id"]);
                    Assert.Equal("""{"turn": "second"}""", sent["x-codex-turn-metadata"]);
                    Assert.Equal("my-window", sent["x-codex-window-id"]);
                    Assert.Equal("my-parent", sent["x-codex-parent-thread-id"]);
                    Assert.Equal("alpha,beta", sent["x-codex-beta-features"]);
                    Assert.Equal("Bearer test-upstream-token", sent["Authorization"]);
                    foreach (var denied in new[] { "session_id", "Cookie", "X-Evil" })
                        Assert.False(sent.ContainsKey(denied));
                },
                sent =>
                {
                    foreach (var denied in new[] { "x-codex-turn-state", "x-codex-window-id", "x-client-request-id" })
                        Assert.False(sent.ContainsKey(denied));
                });
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData("{\"mode\":\"implicit\",\"ttl\":\"30m\"}")]
    [InlineData("{\"mode\":\"explicit\"}")]
    public void Race_style_responses_chat_responses_round_trip_keeps_cache_controls(string options)
    {
        var request = JsonNode.Parse(Initial)!.AsObject();
        request["prompt_cache_key"] = "thread"; request["prompt_cache_retention"] = "24h";
        request["prompt_cache_options"] = JsonNode.Parse(options);
        request["input"] = JsonNode.Parse("""[{"role":"user","content":[{"type":"input_text","text":"stable prefix","prompt_cache_breakpoint":{"mode":"explicit","ttl":"30m"}}]}]""");
        var chat = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request.ToJsonString(), "pool");
        var roundTrip = JsonNode.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(chat, "candidate"))!;
        foreach (var field in new[] { "prompt_cache_key", "prompt_cache_retention", "prompt_cache_options" })
            Assert.True(JsonNode.DeepEquals(request[field], roundTrip[field]));
        Assert.Equal("explicit", roundTrip["input"]![1]!["content"]![0]!["prompt_cache_breakpoint"]!["mode"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("prompt_cache_key", "42")]
    [InlineData("prompt_cache_retention", "\"forever\"")]
    [InlineData("prompt_cache_options", "{\"mode\":\"auto\"}")]
    [InlineData("prompt_cache_options", "{\"prewarm\":true}")]
    [InlineData("prompt_cache_options", "{\"ttl\":\"12h\"}")]
    public void Cache_conversion_rejects_invalid_or_responses_only_semantics(string field, string value)
    {
        var request = JsonNode.Parse(Initial)!.AsObject(); request[field] = JsonNode.Parse(value);
        Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request.ToJsonString(), "upstream"));
    }

    [Theory]
    [InlineData("30m")]
    [InlineData("12h")]
    public void Content_breakpoint_ttl_overrides_survive_both_protocols(string ttl)
    {
        var request = JsonNode.Parse(Initial)!.AsObject();
        request.Remove("instructions");
        request["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(
            new JsonObject { ["type"] = "input_text", ["text"] = "prefix", ["prompt_cache_breakpoint"] = new JsonObject { ["mode"] = "explicit", ["ttl"] = ttl } }) });
        var chat = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request.ToJsonString(), "pool");
        var roundTrip = JsonNode.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(chat, "candidate"))!;
        Assert.Equal(ttl, roundTrip["input"]![0]!["content"]![0]!["prompt_cache_breakpoint"]!["ttl"]!.GetValue<string>());
    }

    [Fact]
    public void Anthropic_cache_enable_is_explicit_and_independent_of_openai_key()
    {
        const string chat = """{"model":"m","prompt_cache_key":"thread","messages":[{"role":"user","content":"hello"}]}""";
        var plain = JsonNode.Parse(AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(chat, "claude"))!;
        Assert.Null(plain["cache_control"]); Assert.Null(plain["prompt_cache_key"]);
        var enabled = JsonNode.Parse(AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(chat, "claude", enablePromptCaching: true))!;
        Assert.Equal("ephemeral", enabled["cache_control"]!["type"]!.GetValue<string>());
        var explicitRequest = JsonNode.Parse(chat)!.AsObject(); explicitRequest["cache_control"] = new JsonObject { ["type"] = "ephemeral", ["ttl"] = "1h" };
        var custom = JsonNode.Parse(AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(explicitRequest.ToJsonString(), "claude", enablePromptCaching: true))!;
        Assert.Equal("1h", custom["cache_control"]!["ttl"]!.GetValue<string>());
        explicitRequest["cache_control"]!["ttl"] = "forever";
        Assert.Throws<ProtocolAdapterException>(() => AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(explicitRequest.ToJsonString(), "claude"));
    }

    [Fact]
    public void Responses_and_deepseek_cache_fields_are_read_without_changing_input_totals()
    {
        var responses = OpenAiUsageParser.Parse("""{"usage":{"input_tokens":1000,"input_tokens_details":{"cached_tokens":900,"cache_write_tokens":50},"output_tokens":10,"output_tokens_details":{"reasoning_tokens":3}}}""");
        Assert.Equal(1000, responses.InputTokens); Assert.Equal(900, responses.CachedReadTokens); Assert.Equal(50, responses.CacheWriteTokens); Assert.Equal(3, responses.ReasoningTokens);
        var deepseek = OpenAiUsageParser.Parse("""{"usage":{"prompt_tokens":1000,"prompt_cache_hit_tokens":900,"prompt_cache_miss_tokens":100}}""");
        Assert.Equal(900, deepseek.CachedReadTokens); Assert.Equal(0.9m, deepseek.CacheHitRate);
        var explicitZero = OpenAiUsageParser.Parse("""{"usage":{"prompt_tokens":1000,"prompt_tokens_details":{"cached_tokens":0},"prompt_cache_hit_tokens":900}}""");
        Assert.Equal(0, explicitZero.CachedReadTokens);
    }

    [Fact]
    public void Partial_cache_coverage_uses_paired_sample_input_instead_of_all_input()
    {
        var attempts = new[] { Attempt(new(1000, 900, null, 10, null, 1010)), Attempt(new(1000, null, null, 10, null, 1010)), Attempt(new(null, 500, null, 10, null, null)) };
        var summary = UsageAggregator.Summarize([new("r", DateTimeOffset.UtcNow, "m", false, 200, 1, attempts)]);
        Assert.Equal(2000, summary.InputTokens); Assert.Equal(1400, summary.CachedReadTokens);
        Assert.Equal(0.9m, summary.CacheHitRate); Assert.Equal(0.5m, summary.CacheMeasurementCoverage); Assert.Equal(1, summary.CacheMeasuredAttemptCount);
        var unknown = UsageAggregator.Summarize([new("r2", DateTimeOffset.UtcNow, "m", false, 200, 1, [attempts[1]])]);
        Assert.Null(unknown.CacheHitRate); Assert.Equal(0m, unknown.CacheMeasurementCoverage);
    }

    private static UsageAttempt Attempt(UsageTokens tokens) => new("p", "m", "m", 200, true, false, tokens, null, 1);

    [Fact]
    public async Task Native_anthropic_responses_path_enables_cache_without_forwarding_openai_key()
    {
        var upstream = new AnthropicUpstream();
        var adapter = new ResponsesAnthropicMessagesAdapter(upstream);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("p", "Claude", "https://api.anthropic.com/v1", protocol: UpstreamProtocol.AnthropicMessages);
        var result = await adapter.ExecuteAsync(context, provider,
            """{"model":"public","input":"hello","prompt_cache_key":"thread","text":{"format":{"type":"text"}}}""",
            "public", "claude", "fake", false, CancellationToken.None);
        Assert.True(result.IsSuccessStatusCode);
        var sent = JsonNode.Parse(upstream.Request!.RawJson)!;
        Assert.Equal("ephemeral", sent["cache_control"]!["type"]!.GetValue<string>());
        Assert.Null(sent["prompt_cache_key"]);
        Assert.Equal(900, result.Tokens.CachedReadTokens);
    }

    [Fact]
    public async Task Streaming_native_provenance_is_available_before_upstream_eof()
    {
        var store = new ResponsesConversationReplayStore();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new ResponsesEndpoint.UsageCapture
        {
            StoreCompletedReplay = (payload, streaming) =>
            {
                var stored = store.TryStorePortableCompleted(Initial, payload, streaming, "route", "key", true);
                if (stored) ready.TrySetResult();
                return stored;
            }
        };
        var bytes = System.Text.Encoding.UTF8.GetBytes("data: {\"type\":\"response.completed\",\"response\":" + Reply + "}\n\n");
        using var content = new StreamContent(new HoldEofStream(bytes, release.Task));
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var copying = ResponsesEndpoint.CopyResponsesBodyAsync(context, content, true, CancellationToken.None, capture);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(copying.IsCompleted);
            Assert.Equal(Full, store.PreparePortableRequest(Full, "route", "key", true, true).UpstreamRequestJson);
        }
        finally { release.TrySetResult(); }
        await copying.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class AnthropicUpstream : IUpstreamClient
    {
        public UpstreamRequest? Request { get; private set; }
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("""{"id":"msg","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":100,"cache_read_input_tokens":900,"output_tokens":10}}""") }));
        }
    }

    private sealed class HoldEofStream(byte[] bytes, Task release) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < bytes.Length)
            {
                var count = Math.Min(buffer.Length, bytes.Length - _offset);
                bytes.AsMemory(_offset, count).CopyTo(buffer); _offset += count; return count;
            }
            await release.WaitAsync(cancellationToken); return 0;
        }
    }
    private sealed class TestTokens : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new OAuthAccessTokenLease(accountId, "test-upstream-token",
                DateTimeOffset.UtcNow.AddHours(1), "fake-workspace", AccountSubjectId: "fake-subject"));

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class TestAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("codex", "codex", OAuthProviderKind.Codex,
                "Test", null, "fake-subject", true, OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, """{"chatgptAccountId":"fake-workspace"}"""));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        public List<Dictionary<string, string>> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.Headers.ToDictionary(entry => entry.Key, entry => entry.Value.Single(),
                StringComparer.OrdinalIgnoreCase));
            var reply = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"type\":\"response.completed\",\"response\":" + Reply + "}\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
            reply.Headers.TryAddWithoutValidation("x-codex-turn-state", "issued-turn-state");
            return Task.FromResult(reply);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Sessions { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sessions.Add(request.Headers.GetValues("session-id").Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }
}
