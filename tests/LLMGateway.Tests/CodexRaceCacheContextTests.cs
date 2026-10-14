using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Providers.Codex;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class CodexRaceCacheContextTests
{
    [Fact]
    public async Task Responses_race_preserves_both_session_header_spellings_and_cache_key_through_codex_candidate()
    {
        var fixture = new Fixture();
        var calls = new[]
        {
            (Header: "session_id", Session: "stable-session-underscored", Cache: "cache-key-underscored"),
            (Header: "session_id", Session: "stable-session-underscored", Cache: "cache-key-underscored"),
            (Header: "sessionId", Session: "stable-session-camel", Cache: "cache-key-camel"),
            (Header: "sessionId", Session: "stable-session-camel", Cache: "cache-key-camel")
        };

        for (var index = 0; index < calls.Length; index++)
        {
            var call = calls[index];
            var context = new DefaultHttpContext
            {
                TraceIdentifier = $"codex-race-{index}",
                RequestServices = fixture.RootServices,
                Response = { Body = new MemoryStream() }
            };
            context.Request.Headers[call.Header] = call.Session;
            await fixture.Relay.ForwardAsync(context, fixture.Race, ResponsesRequest(call.Cache));

            context.Response.Body.Position = 0;
            var responseBody = await new StreamReader(context.Response.Body).ReadToEndAsync();
            Assert.True(context.Response.StatusCode == StatusCodes.Status200OK,
                $"Call {index} returned HTTP {context.Response.StatusCode}: {responseBody}; ledger={JsonSerializer.Serialize(await fixture.Ledger.GetRecentAsync())}; captured={fixture.Executor.SessionIds.Count}");
            using var response = JsonDocument.Parse(responseBody);
            Assert.Equal("ok", response.RootElement.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        }

        Assert.Equal(calls.Select(static call => call.Session), fixture.Executor.SessionIds);
        Assert.Equal(calls.Select(static call => call.Cache), fixture.Executor.CacheKeys);

        var records = await fixture.Ledger.GetRecentAsync();
        Assert.True(records.Count == calls.Length,
            $"Expected {calls.Length} ledger records, got {records.Count}: {JsonSerializer.Serialize(records)}");
        Assert.All(records, record =>
        {
            var recordJson = JsonSerializer.Serialize(record);
            Assert.True(record.PublicModelId == "race-public", $"Unexpected ledger model: {recordJson}");
            Assert.True(record.FinalStatus == LogicalRequestStatus.Succeeded, $"Unexpected ledger status: {recordJson}");
            Assert.True(record.FinalStatusCode == StatusCodes.Status200OK, $"Unexpected ledger HTTP status: {recordJson}");
            Assert.True(record.Attempts.Count == 1, $"Expected one ledger attempt: {recordJson}");
            var attempt = record.Attempts[0];
            Assert.True(attempt.IsWinner, $"Ledger attempt was not marked as winner: {recordJson}");
            Assert.True(attempt.ProviderModelId == "codex-provider-model", $"Unexpected ledger provider model: {recordJson}");
            Assert.True(attempt.Tokens.TotalTokens == 12, $"Unexpected ledger token count: {recordJson}");
        });
    }

    private static string ResponsesRequest(string cacheKey)
        => $$"""
            {"model":"race-public","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"hello"}]}],"prompt_cache_key":"{{cacheKey}}","stream":false}
            """;

    private sealed class Fixture
    {
        public Fixture()
        {
            var provider = new Provider("codex-provider", "Codex OAuth", string.Empty, ProviderKind.CodexOAuth);
            var providerModel = new ProviderModel("codex-provider-model", provider.Id, "gpt-6.1-sol", protocolOverride: UpstreamProtocol.ChatCompletions);
            var catalog = new GatewayCatalog();
            catalog.ReplaceAll([provider], [providerModel], []);
            Race = ExposedModel.Race("race-public", "Race", new RaceModelConfig(
                [new RaceModelMember(providerModel.Id)],
                fallbackMode: RaceFallbackMode.Serial,
                competitionFirstOutputTimeoutSeconds: 5,
                fallbackFirstOutputTimeoutSeconds: 5));

            Ledger = new InMemoryUsageLedger();
            var runtime = (GatewayRuntimeConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(GatewayRuntimeConfiguration));
            SetField(runtime, "_sync", new object());
            SetField(runtime, "_thinkingReplayHosts", Array.Empty<string>());
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOptions<JsonOptions>();
            RootServices = services.BuildServiceProvider();
            var deferred = new DeferredServices(RootServices);
            var candidateTransport = new RaceCandidateTransport(deferred);
            var raceService = new RaceExecutionService(
                catalog,
                new TestCredentialResolver(),
                new UnusedUpstreamClient(),
                new MeaningfulOutputDetector(),
                new TestAuditSink(),
                Ledger,
                new TestConcurrencyGate(),
                runtime,
                candidateTransport: candidateTransport);

            Executor = new CapturingCodexExecutor();
            var codexAccount = new OAuthAccount(
                provider.Id,
                provider.Id,
                OAuthProviderKind.Codex,
                provider.Name,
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
            var codex = new CodexChatCompletionsAdapter(
                Executor,
                new CodexAccountResolver(new FakeCredentialRepository(codexAccount)));
            var antigravity = new AntigravityChatCompletionsAdapter(
                new TestHttpClientFactory(),
                (AntigravityOAuthAccountResolver)RuntimeHelpers.GetUninitializedObject(typeof(AntigravityOAuthAccountResolver)),
                new TestTokenCoordinator(),
                AntigravityOAuthOptions.CreateDefault());
            var proxy = new ChatCompletionProxy(
                catalog,
                new FixedModelRouter(catalog),
                new UnusedUpstreamClient(),
                new TestCredentialResolver(),
                new TestAuditSink(),
                new MeaningfulOutputDetector(),
                Ledger,
                raceService,
                runtime,
                new DeepSeekReasoningCache(),
                codex,
                new ChatCompletionsResponsesAdapter(new UnusedUpstreamClient()),
                antigravity);
            // Bind the candidate transport and proxy with a deferred service
            // provider to break their constructor cycle.
            deferred.Proxy = proxy;
            Relay = new RaceResponsesRelay(raceService);
        }

        public ExposedModel Race { get; }
        public InMemoryUsageLedger Ledger { get; }
        public CapturingCodexExecutor Executor { get; }
        public RaceResponsesRelay Relay { get; }
        public IServiceProvider RootServices { get; }

        private static void SetField(object instance, string fieldName, object value)
        {
            var field = typeof(GatewayRuntimeConfiguration).GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new MissingFieldException(typeof(GatewayRuntimeConfiguration).FullName, fieldName);
            field.SetValue(instance, value);
        }
    }

    private sealed class DeferredServices(IServiceProvider fallback) : IServiceProvider
    {
        public ChatCompletionProxy? Proxy { get; set; }
        public object? GetService(Type serviceType)
            => serviceType == typeof(ChatCompletionProxy) ? Proxy : fallback.GetService(serviceType);
    }

    private sealed class CapturingCodexExecutor : ICodexResponsesExecutor
    {
        public List<string?> SessionIds { get; } = [];
        public List<string?> CacheKeys { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            CancellationToken cancellationToken = default)
            => Capture(rawJson, null, streaming);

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
            => Capture(rawJson, sessionId, streaming);

        private Task<UpstreamResponse> Capture(string rawJson, string? sessionId, bool streaming)
        {
            using var request = JsonDocument.Parse(rawJson);
            SessionIds.Add(sessionId);
            CacheKeys.Add(request.RootElement.TryGetProperty("prompt_cache_key", out var cacheKey) && cacheKey.ValueKind == JsonValueKind.String
                ? cacheKey.GetString()
                : null);
            const string body = """{"id":"resp-test","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}],"usage":{"input_tokens":10,"output_tokens":2,"total_tokens":12}}""";
            // Race candidates stream to first output even for buffered callers.
            var payload = streaming
                ? "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ok\"}\n\n" +
                  "data: {\"type\":\"response.completed\",\"response\":" + body + "}\n\n"
                : body;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    payload,
                    Encoding.UTF8,
                    streaming ? "text/event-stream" : "application/json")
            };
            return Task.FromResult(new UpstreamResponse(response));
        }
    }

    private sealed class FakeCredentialRepository(OAuthAccount account) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(string.Equals(accountId, account.Id, StringComparison.Ordinal) ||
                string.Equals(accountId, account.ProviderId, StringComparison.Ordinal) ? account : null);

        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SaveAsync(OAuthAccount value, OAuthCredential credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class TestCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "test-key";
    }

    private sealed class TestAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent) { }
    }

    private sealed class UnusedUpstreamClient : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The Codex race candidate should use the candidate transport.");
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class TestTokenCoordinator : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
