using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class AnthropicMessagesEndpointTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_direct_route_forwards_messages_and_records_usage_once(bool streaming)
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(streaming
            ? Response(HttpStatusCode.OK, NativeStream(), "text/event-stream")
            : Response(HttpStatusCode.OK, NativeMessage(), "application/json")));
        var fixture = DirectFixture(upstream);
        var context = NewContext(streaming ? Request(stream: true) : Request());
        context.Request.Headers["anthropic-version"] = "2023-06-01";
        context.Request.Headers["anthropic-beta"] = "test-beta";

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Contains(streaming ? "event: message_stop" : "native-text", ReadResponse(context), StringComparison.Ordinal);
        var sent = Assert.Single(upstream.Requests);
        Assert.Equal("upstream-model", JsonDocument.Parse(sent.RawJson).RootElement.GetProperty("model").GetString());
        Assert.Equal("2023-06-01", sent.Headers!["anthropic-version"]);
        Assert.Equal("test-beta", sent.Headers["anthropic-beta"]);
        Assert.Equal(UpstreamAuthentication.ApiKeyHeader, sent.Authentication);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal(streaming, record.IsStreaming);
    }

    [Fact]
    public async Task Native_credential_binding_mismatch_keeps_503_code()
    {
        var fixture = DirectFixture(new RecordingUpstreamClient((_, _) =>
                throw new InvalidOperationException("upstream must not be reached")),
            credentials: new ThrowingCredentialResolver(
                new ProviderCredentialUnavailableException("provider_credential_binding_mismatch")));
        var context = NewContext(Request());

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Contains("provider_credential_binding_mismatch", ReadResponse(context), StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.Single(await fixture.Ledger.GetRecentAsync()).FinalStatusCode);
        Assert.Empty(Assert.Single(await fixture.Ledger.GetRecentAsync()).Attempts);
    }

    [Fact]
    public async Task Native_internal_InvalidOperationException_returns_gateway_500()
    {
        var upstream = new RecordingUpstreamClient((_, _) => throw new InvalidOperationException("private implementation detail"));
        var fixture = DirectFixture(upstream);
        var context = NewContext(Request());

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        var body = ReadResponse(context);
        Assert.Contains("gateway_internal_error", body, StringComparison.Ordinal);
        Assert.DoesNotContain("private implementation detail", body, StringComparison.Ordinal);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status500InternalServerError, Assert.Single(record.Attempts).StatusCode);
    }

    [Fact]
    public async Task Native_client_cancellation_is_recorded_as_499_without_an_error_body()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new RecordingUpstreamClient(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        });
        var fixture = DirectFixture(upstream, timeoutSeconds: null);
        using var cancellation = new CancellationTokenSource();
        var context = NewContext(Request());
        context.RequestAborted = cancellation.Token;

        var forward = fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await forward.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(StatusCodes.Status499ClientClosedRequest, context.Response.StatusCode);
        Assert.Equal(string.Empty, ReadResponse(context));
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Cancelled, record.FinalStatus);
        Assert.True(Assert.Single(record.Attempts).WasCancelled);
        Assert.Equal(StatusCodes.Status499ClientClosedRequest, record.Attempts[0].StatusCode);
    }

    [Fact]
    public async Task Native_provider_deadline_is_recorded_as_504()
    {
        var upstream = new RecordingUpstreamClient(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        });
        var fixture = DirectFixture(upstream, timeoutSeconds: 1);
        var context = NewContext(Request());

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(StatusCodes.Status504GatewayTimeout, context.Response.StatusCode);
        Assert.Contains("upstream_timeout", ReadResponse(context), StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, Assert.Single(await fixture.Ledger.GetRecentAsync()).FinalStatusCode);
    }

    [Fact]
    public async Task Native_transport_failure_is_recorded_as_502()
    {
        var fixture = DirectFixture(new RecordingUpstreamClient((_, _) => throw new HttpRequestException("private transport detail")));
        var context = NewContext(Request());

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        Assert.Contains("upstream_request_failed", ReadResponse(context), StringComparison.Ordinal);
        Assert.DoesNotContain("private transport detail", ReadResponse(context), StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.Single(await fixture.Ledger.GetRecentAsync()).FinalStatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_stream_without_message_stop_is_not_recorded_as_success(bool withOutput)
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(
            Response(HttpStatusCode.OK, NativeTruncatedStream(withOutput), "text/event-stream")));
        var fixture = DirectFixture(upstream);
        var context = NewContext(Request(stream: true));

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        var body = ReadResponse(context);
        Assert.Contains(withOutput ? "native-text" : "message_start", body, StringComparison.Ordinal);
        Assert.DoesNotContain("message_stop", body, StringComparison.Ordinal);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status502BadGateway, record.Attempts[0].StatusCode);
    }

    [Fact]
    public async Task Native_stream_read_failure_is_recorded_as_failed()
    {
        var upstream = new RecordingUpstreamClient((_, _) =>
        {
            var content = new StreamContent(new TruncatedReadStream(Encoding.UTF8.GetBytes(NativeTruncatedStream(withOutput: true))));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        });
        var fixture = DirectFixture(upstream);
        var context = NewContext(Request(stream: true));

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        Assert.Contains("native-text", ReadResponse(context), StringComparison.Ordinal);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status502BadGateway, record.Attempts[0].StatusCode);
    }

    [Theory]
    [InlineData(false, StatusCodes.Status504GatewayTimeout)]
    [InlineData(true, StatusCodes.Status499ClientClosedRequest)]
    public async Task Native_stream_cancellation_after_output_keeps_committed_status_and_records_failure(
        bool clientCancelled, int finalStatus)
    {
        using var clientCancellation = new CancellationTokenSource();
        var responseFeature = new CommittedResponseFeature();
        var lifetime = new RecordingLifetimeFeature { RequestAborted = clientCancellation.Token };
        var upstream = new RecordingUpstreamClient((_, _) =>
        {
            var content = new StreamContent(new CancelAfterOutputStream(
                Encoding.UTF8.GetBytes(NativeTruncatedStream(withOutput: true)), () =>
                {
                    responseFeature.Committed = true;
                    if (clientCancelled) clientCancellation.Cancel();
                }));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        });
        var fixture = DirectFixture(upstream, timeoutSeconds: null);
        var context = NewContext(Request(stream: true));
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Contains("native-text", ReadResponse(context), StringComparison.Ordinal);
        Assert.Equal(!clientCancelled, lifetime.Aborted);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(finalStatus, record.FinalStatusCode);
        Assert.Equal(clientCancelled ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed, record.FinalStatus);
    }

    [Fact]
    public async Task Native_stream_crlf_preserves_cumulative_usage()
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(
            Response(HttpStatusCode.OK, NativeStream().Replace("\n", "\r\n", StringComparison.Ordinal), "text/event-stream")));
        var fixture = DirectFixture(upstream);
        var context = NewContext(Request(stream: true));

        await fixture.Proxy.ForwardAsync(context, ReadRequest(context), "public-model");

        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal(3, record.Attempts[0].Tokens.InputTokens);
        Assert.Equal(2, record.Attempts[0].Tokens.OutputTokens);
        Assert.Equal(5, record.Attempts[0].Tokens.TotalTokens);
    }

    [Fact]
    public async Task Chat_upstream_adapter_converts_request_and_response()
    {
        var upstream = new RecordingUpstreamClient((request, _) =>
        {
            using var sent = JsonDocument.Parse(request.RawJson);
            Assert.Equal("upstream-model", sent.RootElement.GetProperty("model").GetString());
            Assert.Equal(UpstreamAuthentication.ApiKeyHeader, request.Authentication);
            return Task.FromResult(Response(HttpStatusCode.OK, NativeMessage(), "application/json"));
        });
        var provider = new Provider("p", "P", "https://provider.example/v1", protocol: UpstreamProtocol.ChatCompletions);
        var context = NewContext(Request());
        var adapter = new ChatCompletionsAnthropicMessagesAdapter(upstream);

        var result = await adapter.ExecuteAsync(context, provider, Request(), "public-model", "upstream-model", "provider-key", false);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Contains("native-text", ReadResponse(context), StringComparison.Ordinal);
        Assert.Equal(UpstreamAuthentication.ApiKeyHeader, Assert.Single(upstream.Requests).Authentication);
    }

    [Fact]
    public async Task Race_route_converts_messages_and_returns_anthropic_message()
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Response(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"race-answer\"},\"finish_reason\":\"stop\"}]}", "application/json")));
        var catalog = new GatewayCatalog();
        catalog.UpsertProvider(new Provider("race-p", "Race Provider", "https://race.example/v1"));
        catalog.UpsertProviderModel(new ProviderModel("race-pm", "race-p", "race-upstream",
            CapabilityProfile.FromSupported(Capability.TextGeneration)));
        var ledger = new InMemoryUsageLedger();
        var race = new RaceExecutionService(catalog, new TestCredentialResolver(), upstream,
            new MeaningfulOutputDetector(), new TestAuditSink(), ledger, new TestConcurrencyGate());
        var proxy = Proxy(catalog, upstream, ledger, new AnthropicRaceMessagesRelay(race), chatProxy: null);
        catalog.UpsertExposedModel(ExposedModel.Race("race-model", "Race", new RaceModelConfig(new RaceModelMember("race-pm"))));
        var context = NewContext(Request(model: "race-model"));

        await proxy.ForwardAsync(context, ReadRequest(context), "race-model");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        using var response = JsonDocument.Parse(ReadResponse(context));
        Assert.Equal("message", response.RootElement.GetProperty("type").GetString());
        Assert.Contains("race-answer", response.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Single(await ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Missing_chat_terminal_does_not_synthesize_message_stop()
    {
        var context = NewContext(Request(stream: true));
        await using var bridge = new ChatToAnthropicMessagesStream(context, "public-model");
        await bridge.CompleteAsync(context.RequestAborted);

        Assert.False(bridge.HasTerminal);
        Assert.Empty(ReadResponse(context));
        Assert.DoesNotContain("message_stop", ReadResponse(context), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_stream_output_without_terminal_aborts_without_message_stop()
    {
        var context = NewContext(Request(stream: true));
        await using var bridge = new ChatToAnthropicMessagesStream(context, "public-model");
        await bridge.WriteAsync(Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"partial\"},\"finish_reason\":null}]}\n\n"), context.RequestAborted);

        await Assert.ThrowsAsync<IOException>(() => bridge.CompleteAsync(context.RequestAborted));

        var body = ReadResponse(context);
        Assert.True(bridge.HasOutput);
        Assert.False(bridge.HasTerminal);
        Assert.Contains("partial", body, StringComparison.Ordinal);
        Assert.DoesNotContain("message_stop", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_stream_finish_reason_is_a_valid_terminal_without_done_frame()
    {
        var context = NewContext(Request(stream: true));
        await using var bridge = new ChatToAnthropicMessagesStream(context, "public-model");
        await bridge.WriteAsync(Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"complete\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"), context.RequestAborted);

        await bridge.CompleteAsync(context.RequestAborted);

        Assert.True(bridge.HasTerminal);
        Assert.False(bridge.HasError);
        Assert.Contains("message_stop", ReadResponse(context), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gateway_errors_use_anthropic_error_envelope()
    {
        var context = NewContext(Request());
        await AnthropicMessagesProxy.WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, "unsupported", "invalid_request_error");

        using var body = JsonDocument.Parse(ReadResponse(context));
        Assert.Equal("error", body.RootElement.GetProperty("type").GetString());
        Assert.Equal("invalid_request_error", body.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal("unsupported", body.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Count_tokens_returns_authenticated_501_with_explicit_error_type()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-anthropic-tests-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("anthropic-test", "Anthropic test",
            LocalApiKey.ComputeSecretHash("sk-anthropic-test"), true, DateTime.UtcNow, null));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages/count_tokens")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-anthropic-test");

        using var response = await client.SendAsync(request);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Equal("error", body.RootElement.GetProperty("type").GetString());
        Assert.Equal("unverified_count_unsupported", body.RootElement.GetProperty("error").GetProperty("type").GetString());
        await app.StopAsync();
        await app.DisposeAsync();
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static (AnthropicMessagesProxy Proxy, InMemoryUsageLedger Ledger) DirectFixture(
        IUpstreamClient upstream,
        IProviderCredentialResolver? credentials = null,
        int? timeoutSeconds = 30)
    {
        var catalog = new GatewayCatalog();
        var provider = new Provider("native", "Native", "https://native.example/v1", timeoutSeconds: timeoutSeconds,
            protocol: UpstreamProtocol.AnthropicMessages);
        catalog.UpsertProvider(provider);
        catalog.UpsertProviderModel(new ProviderModel("native-model", provider.Id, "upstream-model"));
        catalog.UpsertExposedModel(ExposedModel.Direct("public-model", "Public", new DirectModelMapping("native-model")));
        var ledger = new InMemoryUsageLedger();
        var raceService = new RaceExecutionService(catalog, new TestCredentialResolver(), upstream,
            new MeaningfulOutputDetector(), new TestAuditSink(), ledger, new TestConcurrencyGate());
        return (Proxy(catalog, upstream, ledger, new AnthropicRaceMessagesRelay(raceService), chatProxy: null, credentials), ledger);
    }

    private static AnthropicMessagesProxy Proxy(GatewayCatalog catalog, IUpstreamClient upstream, InMemoryUsageLedger ledger,
        AnthropicRaceMessagesRelay relay, ChatCompletionProxy? chatProxy, IProviderCredentialResolver? credentials = null)
        => new(catalog, new FixedModelRouter(catalog), credentials ?? new TestCredentialResolver(), upstream, ledger,
            new TestAuditSink(), chatProxy, relay);

    private static DefaultHttpContext NewContext(string body)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider(), Response = { Body = new MemoryStream() } };
        context.TraceIdentifier = Guid.NewGuid().ToString("N");
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.ContentLength = Encoding.UTF8.GetByteCount(body);
        return context;
    }

    private static string Request(string model = "public-model", bool stream = false)
        => JsonSerializer.Serialize(new { model, max_tokens = 64, stream, messages = new[] { new { role = "user", content = "hello" } } });

    private static string NativeMessage()
        => "{\"id\":\"msg-native\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"upstream-model\",\"content\":[{\"type\":\"text\",\"text\":\"native-text\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":3,\"output_tokens\":2}}";

    private static string NativeStream()
        => "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg-native\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"upstream-model\",\"content\":[],\"usage\":{\"input_tokens\":3,\"output_tokens\":0}}}\n\n" +
           "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
           "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"native-text\"}}\n\n" +
           "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null},\"usage\":{\"output_tokens\":2}}\n\n" +
           "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    private static string NativeTruncatedStream(bool withOutput)
        => "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg-truncated\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"upstream-model\",\"content\":[],\"usage\":{\"input_tokens\":3,\"output_tokens\":0}}}\n\n" +
           (withOutput
               ? "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"native-text\"}}\n\n"
               : string.Empty);

    private static UpstreamResponse Response(HttpStatusCode status, string body, string contentType)
        => new(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType) });

    private static string ReadRequest(HttpContext context)
    {
        context.Request.Body.Position = 0;
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static string ReadResponse(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private sealed class RecordingUpstreamClient(Func<UpstreamRequest, CancellationToken, Task<UpstreamResponse>> handler) : IUpstreamClient
    {
        private readonly ConcurrentQueue<UpstreamRequest> _requests = new();
        public IReadOnlyList<UpstreamRequest> Requests => _requests.ToArray();
        public async Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            _requests.Enqueue(request);
            return await handler(request, cancellationToken);
        }
    }

    private sealed class TestCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "provider-key";
    }

    private sealed class ThrowingCredentialResolver(Exception exception) : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => throw exception;
    }

    private sealed class TestAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent) { }
    }

    private sealed class CommittedResponseFeature : HttpResponseFeature
    {
        public bool Committed { get; set; }
        public override bool HasStarted => Committed;
        public override int StatusCode
        {
            get => base.StatusCode;
            set
            {
                if (Committed) throw new InvalidOperationException("Response headers already sent.");
                base.StatusCode = value;
            }
        }
    }

    private sealed class RecordingLifetimeFeature : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    private sealed class CancelAfterOutputStream(byte[] content, Action commit) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var result = base.ReadAsync(buffer, cancellationToken);
            if (!result.IsCompletedSuccessfully || result.Result != 0) return result;
            commit();
            return ValueTask.FromException<int>(new TaskCanceledException("Simulated cancellation after output."));
        }
    }

    private sealed class TruncatedReadStream(byte[] content) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var result = base.ReadAsync(buffer, cancellationToken);
            return result.IsCompletedSuccessfully && result.Result == 0
                ? ValueTask.FromException<int>(new IOException("Simulated upstream stream truncation."))
                : result;
        }
    }
}
