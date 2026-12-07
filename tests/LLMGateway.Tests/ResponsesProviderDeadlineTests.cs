using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class ResponsesProviderDeadlineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Managed_native_responses_continuation_retains_the_key_that_succeeded_after_401(bool portable)
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null, portableContext: portable);
        var repository = fixture.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        var protector = fixture.Services.GetRequiredService<IReversibleSecretProtector>();
        var snapshot = await repository.LoadAsync();
        var provider = Assert.Single(snapshot.Providers);
        var original = Assert.Single(snapshot.ProviderCredentials!);
        var backup = new StoredProviderCredential("backup-test-id", provider.Id, "Backup", protector.Protect("backup-test-key"),
            provider.BaseUrl, UpstreamProtocol.Responses, Enabled: true, SortOrder: 10);
        await repository.SaveProviderCredentialsAsync(provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [original, backup], original.Id, legacyKeyIsUnconfigured: false);
        await fixture.Runtime.ReloadAsync();

        using var handler = new NativeCredentialResponsesHandler();
        using var factory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var publicModel = Assert.Single(fixture.Catalog.GetEnabledModels()).PublicModelId;
        var first = fixture.CreateContext(CancellationToken.None, publicModel);
        await InvokeEndpointAsync(fixture, first, factory, ledger);
        Assert.Equal(200, first.Response.StatusCode);
        var firstUsage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(new[] { 401, 200 }, firstUsage.Attempts.Select(a => a.StatusCode));
        Assert.Equal(new[] { original.Id, backup.Id }, firstUsage.Attempts.Select(a => a.ProviderCredentialId));

        async Task<DefaultHttpContext> ContinueAsync()
        {
            var context = fixture.CreateContext(CancellationToken.None, publicModel);
            context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
            {
                model = publicModel, input = "continue", previous_response_id = "resp-credential-2"
            }));
            await InvokeEndpointAsync(fixture, context, factory, ledger);
            return context;
        }

        var continued = await ContinueAsync();
        Assert.Equal(200, continued.Response.StatusCode);
        Assert.Equal(new[] { "provider-test-key", "backup-test-key", "backup-test-key" }, handler.KeyParameters);
        Assert.Equal(new string?[] { null, null, "resp-credential-2" }, handler.PreviousResponseIds);

        snapshot = await repository.LoadAsync();
        await repository.SaveProviderCredentialsAsync(provider.Id, Assert.Single(snapshot.Providers).CredentialRevision,
            ProviderCredentialStrategy.PrimaryBackup, [original, backup with { Enabled = false }], original.Id, legacyKeyIsUnconfigured: false);
        await fixture.Runtime.ReloadAsync();
        var rejected = await ContinueAsync();
        Assert.Equal(409, rejected.Response.StatusCode);
        Assert.Contains("native_credential_unavailable", Encoding.UTF8.GetString(((MemoryStream)rejected.Response.Body).ToArray()));
        Assert.Equal(3, handler.KeyParameters.Count);
        Assert.Empty(Assert.Single(await ledger.GetRecentAsync(), record => record.FinalStatusCode == 409).Attempts);
    }

    [Fact]
    public async Task Single_concurrency_covers_stream_body_multiple_models_and_cancelled_waiters()
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null, singleConcurrency: true);
        using var handler = new HeldResponsesHandler();
        using var factory = new FakeHttpClientFactory(handler);
        using var cancelledWaiter = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelledRequest = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancelledWaiter.Token);
        var ledger = new InMemoryUsageLedger();
        var models = fixture.Catalog.GetEnabledModels().OrderBy(model => model.PublicModelId).ToArray();
        Assert.Equal(2, models.Length);

        Task InvokeAsync(DefaultHttpContext context) => ResponsesEndpoint.HandleAsync(context,
            fixture.Services.GetRequiredService<GatewayAuthenticator>(), fixture.Runtime, fixture.Catalog,
            factory, ledger, fixture.Services.GetRequiredService<ILoggerFactory>(),
            fixture.Services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            fixture.Services.GetRequiredService<ICodexResponsesExecutor>(),
            fixture.Services.GetRequiredService<CodexAccountResolver>(),
            fixture.Services.GetRequiredService<AntigravityResponsesAdapter>());

        var first = fixture.CreateContext(deadline.Token, models[0].PublicModelId, stream: true);
        var firstTask = InvokeAsync(first);
        await handler.BodyStarted.WaitAsync(deadline.Token);
        var cancelled = fixture.CreateContext(cancelledRequest.Token, models[1].PublicModelId);
        var cancelledTask = InvokeAsync(cancelled);
        var queued = Enumerable.Range(0, 7)
            .Select(_ => InvokeAsync(fixture.CreateContext(deadline.Token, models[1].PublicModelId)))
            .ToArray();

        try
        {
            var overflow = fixture.CreateContext(deadline.Token, models[1].PublicModelId);
            await InvokeAsync(overflow).WaitAsync(deadline.Token);
            Assert.Equal(StatusCodes.Status429TooManyRequests, overflow.Response.StatusCode);
            Assert.Contains("provider_queue_full", Encoding.UTF8.GetString(((MemoryStream)overflow.Response.Body).ToArray()), StringComparison.Ordinal);
            Assert.Equal(1, handler.Sends);
            Assert.All(queued, task => Assert.False(task.IsCompleted));

            cancelledWaiter.Cancel();
            await cancelledTask.WaitAsync(deadline.Token);
            var records = await ledger.GetRecentAsync();
            var cancelledRecord = Assert.Single(records, record => record.RequestId == cancelled.TraceIdentifier);
            Assert.Equal(499, cancelledRecord.FinalStatusCode);
            Assert.Empty(cancelledRecord.Attempts);
            var rejectedRecord = Assert.Single(records, record => record.RequestId == overflow.TraceIdentifier);
            Assert.Equal(LogicalRequestStatus.Rejected, rejectedRecord.FinalStatus);
            Assert.Empty(rejectedRecord.Attempts);
        }
        finally
        {
            handler.ReleaseBody();
            await Task.WhenAll([firstTask, cancelledTask, .. queued]).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(StatusCodes.Status200OK, first.Response.StatusCode);
        Assert.Equal(8, handler.Sends);
        Assert.Equal(8, (await ledger.GetRecentAsync()).Count(record => record.FinalStatus == LogicalRequestStatus.Succeeded));
    }

    [Fact]
    public async Task Single_concurrency_openai_responses_compaction_retries_rate_limit_and_returns_checkpoint()
    {
        await using var fixture = await TestFixture.CreateAsync(
            timeoutSeconds: null, portableContext: true, singleConcurrency: true);
        using var handler = new RateLimitedResponsesHandler(recoverAfterFirst: true);
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var model = Assert.Single(fixture.Catalog.GetEnabledModels(),
            item => item.DirectMapping?.ProviderModelId == "provider-model");
        var provider = Assert.IsType<Provider>(fixture.Catalog.FindProviderById("provider"));

        Assert.True(model.IsDirect);
        Assert.Equal(ProviderKind.OpenAiCompatibleApiKey, provider.Kind);
        Assert.Equal(1, provider.TestConcurrency);

        var context = fixture.CreateCompactionContext(CancellationToken.None, model.PublicModelId);
        await InvokeEndpointAsync(fixture, context, httpClientFactory, ledger);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Equal(handler.RequestBodies[0], handler.RequestBodies[1]);
        Assert.DoesNotContain("compaction_trigger", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("compact this conversation", handler.RequestBodies[0], StringComparison.Ordinal);

        context.Response.Body.Position = 0;
        using var compactResponse = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal("completed", compactResponse.RootElement.GetProperty("status").GetString());
        Assert.StartsWith("resp_compact_", compactResponse.RootElement.GetProperty("id").GetString());
        var compactItem = Assert.Single(compactResponse.RootElement.GetProperty("output").EnumerateArray());
        Assert.Equal("compaction", compactItem.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(compactItem.GetProperty("encrypted_content").GetString()));

        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal(StatusCodes.Status200OK, record.FinalStatusCode);
        Assert.Equal(
            new[] { StatusCodes.Status429TooManyRequests, StatusCodes.Status200OK },
            record.Attempts.Select(attempt => attempt.StatusCode).ToArray());
    }

    [Theory]
    [InlineData(true, "rate_limit_exceeded", true)]
    [InlineData(true, "insufficient_quota", false)]
    [InlineData(true, "unknown", false)]
    [InlineData(false, "rate_limit_exceeded", false)]
    public async Task Normal_inference_retries_only_classified_rate_limits_on_single_slot(
        bool singleConcurrency, string rateLimitCode, bool shouldRetry)
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null, singleConcurrency: singleConcurrency);
        using var handler = new RateLimitedResponsesHandler(recoverAfterFirst: true, rateLimitCode: rateLimitCode);
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var model = Assert.Single(fixture.Catalog.GetEnabledModels(),
            item => item.DirectMapping?.ProviderModelId == "provider-model");
        var context = fixture.CreateContext(CancellationToken.None, model.PublicModelId);

        await InvokeEndpointAsync(fixture, context, httpClientFactory, ledger);

        Assert.Equal(shouldRetry ? 200 : 429, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var response = await JsonDocument.ParseAsync(context.Response.Body);
        if (shouldRetry)
        {
            Assert.Equal("completed", response.RootElement.GetProperty("status").GetString());
            Assert.Equal(2, handler.RequestBodies.Count);
            Assert.Equal(handler.RequestBodies[0], handler.RequestBodies[1]);
        }
        else
        {
            Assert.Single(handler.RequestBodies);
            Assert.Equal(rateLimitCode, response.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(shouldRetry ? 200 : 429, record.FinalStatusCode);
        Assert.Equal(shouldRetry ? new[] { 429, 200 } : new[] { 429 },
            record.Attempts.Select(attempt => attempt.StatusCode).ToArray());
    }

    [Fact]
    public async Task Chat_stream_deadline_delivers_failure_and_records_504()
    {
        await using var fixture = await TestFixture.CreateAsync(1, UpstreamProtocol.ChatCompletions);
        using var handler = new WaitingHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(CancellationToken.None);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            model = fixture.Catalog.GetEnabledModels().Single().PublicModelId, input = "deadline test", stream = true
        })));

        await ResponsesEndpoint.HandleAsync(context,
            fixture.Services.GetRequiredService<GatewayAuthenticator>(), fixture.Runtime, fixture.Catalog,
            httpClientFactory, ledger, fixture.Services.GetRequiredService<ILoggerFactory>(),
            new ResponsesChatCompletionsAdapter(new StreamingDeadlineClient()),
            fixture.Services.GetRequiredService<ICodexResponsesExecutor>(),
            new CodexAccountResolver(fixture.Services.GetRequiredService<IOAuthCredentialRepository>()),
            fixture.Services.GetRequiredService<AntigravityResponsesAdapter>());

        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.Contains("event: response.created", body, StringComparison.Ordinal);
        Assert.Contains("event: response.failed", body, StringComparison.Ordinal);
        Assert.Contains("upstream_timeout", body, StringComparison.Ordinal);
        Assert.DoesNotContain("event: response.completed", body, StringComparison.Ordinal);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(504, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(504, Assert.Single(record.Attempts).StatusCode);
    }

    private sealed class StreamingDeadlineClient : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new WaitingStream())
            }));
    }

    private sealed class WaitingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task Api_key_provider_timeout_returns_504_and_records_ledger_status()
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: 1);
        using var handler = new WaitingHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(CancellationToken.None);

        await ResponsesEndpoint.HandleAsync(context,
            fixture.Services.GetRequiredService<GatewayAuthenticator>(), fixture.Runtime, fixture.Catalog,
            httpClientFactory, ledger, fixture.Services.GetRequiredService<ILoggerFactory>(),
            fixture.Services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            fixture.Services.GetRequiredService<ICodexResponsesExecutor>(),
            new CodexAccountResolver(fixture.Services.GetRequiredService<IOAuthCredentialRepository>()),
            fixture.Services.GetRequiredService<AntigravityResponsesAdapter>());

        Assert.True(handler.RequestStarted.IsCompletedSuccessfully);
        Assert.True(handler.RequestCancellationToken.IsCancellationRequested);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var response = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal("upstream_timeout", response.RootElement.GetProperty("error").GetProperty("code").GetString());

        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status504GatewayTimeout, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, Assert.Single(record.Attempts).StatusCode);
    }

    [Fact]
    public async Task Api_key_provider_without_timeout_is_cancelled_only_by_request_token()
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null);
        using var handler = new WaitingHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        using var requestCancellation = new CancellationTokenSource();
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(requestCancellation.Token);

        var request = ResponsesEndpoint.HandleAsync(context,
            fixture.Services.GetRequiredService<GatewayAuthenticator>(), fixture.Runtime, fixture.Catalog,
            httpClientFactory, ledger, fixture.Services.GetRequiredService<ILoggerFactory>(),
            fixture.Services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            fixture.Services.GetRequiredService<ICodexResponsesExecutor>(),
            new CodexAccountResolver(fixture.Services.GetRequiredService<IOAuthCredentialRepository>()),
            fixture.Services.GetRequiredService<AntigravityResponsesAdapter>());

        await handler.RequestStarted.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.False(handler.RequestCancellationToken.IsCancellationRequested);

        requestCancellation.Cancel();
        await request.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(handler.RequestCancellationToken.IsCancellationRequested);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status499ClientClosedRequest, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Cancelled, record.FinalStatus);
    }

    [Fact]
    public async Task Direct_responses_tls_reset_recovers_once_and_records_two_attempts()
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null);
        using var handler = new RecoveringTlsResponsesHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(CancellationToken.None);
        var modelId = Assert.Single(fixture.Catalog.GetEnabledModels()).PublicModelId;
        const string prompt = "核对 UTF-8 正文和 JSON 转义 😃\n\"";
        context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = modelId,
            input = prompt,
            metadata = new { test = "kept" }
        }));

        await InvokeEndpointAsync(fixture, context, httpClientFactory, ledger);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Equal(handler.RequestBodies[0], handler.RequestBodies[1]);
        using var sent = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.Equal("upstream-model", sent.RootElement.GetProperty("model").GetString());
        Assert.Equal(prompt, sent.RootElement.GetProperty("input").GetString());
        Assert.Equal("kept", sent.RootElement.GetProperty("metadata").GetProperty("test").GetString());
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal(StatusCodes.Status200OK, record.FinalStatusCode);
        Assert.Collection(record.Attempts,
            attempt =>
            {
                Assert.Equal(StatusCodes.Status502BadGateway, attempt.StatusCode);
                Assert.Equal("tls_socket_reset", attempt.FailureReason);
                Assert.False(attempt.IsWinner);
            },
            attempt =>
            {
                Assert.Equal(StatusCodes.Status200OK, attempt.StatusCode);
                Assert.Null(attempt.FailureReason);
                Assert.True(attempt.IsWinner);
            });
    }

    [Fact]
    public async Task Persistent_direct_responses_tls_reset_returns_specific_502_after_two_sends()
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null);
        using var handler = new PersistentTlsFailureHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(CancellationToken.None);

        await InvokeEndpointAsync(fixture, context, httpClientFactory, ledger);

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        Assert.Equal(2, handler.Sends);
        context.Response.Body.Position = 0;
        using var response = await JsonDocument.ParseAsync(context.Response.Body);
        var error = response.RootElement.GetProperty("error");
        Assert.Equal("upstream_request_failed", error.GetProperty("code").GetString());
        Assert.Contains("TLS negotiation", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status502BadGateway, record.FinalStatusCode);
        Assert.Equal(2, record.Attempts.Count);
        Assert.All(record.Attempts, attempt => Assert.Equal("tls_socket_reset", attempt.FailureReason));
    }

    [Fact]
    public async Task Direct_responses_internal_InvalidOperationException_returns_gateway_500()
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null);
        using var handler = new InvalidOperationResponsesHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(CancellationToken.None);

        await InvokeEndpointAsync(fixture, context, httpClientFactory, ledger);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var response = await JsonDocument.ParseAsync(context.Response.Body);
        var error = response.RootElement.GetProperty("error");
        Assert.Equal("gateway_internal_error", error.GetProperty("code").GetString());
        Assert.DoesNotContain("private implementation detail", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status500InternalServerError, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status500InternalServerError, Assert.Single(record.Attempts).StatusCode);
    }

    [Fact]
    public async Task Responses_provider_binding_mismatch_keeps_503_structured_code()
    {
        await using var fixture = await TestFixture.CreateAsync(timeoutSeconds: null);
        fixture.Catalog.UpsertProvider(new Provider("provider", "Responses test provider", "https://changed.invalid/v1",
            kind: ProviderKind.OpenAiCompatibleApiKey, protocol: UpstreamProtocol.Responses));
        using var handler = new UnexpectedResponsesHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(CancellationToken.None);

        await InvokeEndpointAsync(fixture, context, httpClientFactory, ledger);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var response = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal("provider_credential_binding_mismatch",
            response.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, handler.Sends);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, record.FinalStatusCode);
        Assert.Empty(record.Attempts);
    }

    [Fact]
    public async Task Compaction_turn_does_not_use_the_short_provider_timeout()
    {
        await using var fixture = await TestFixture.CreateAsync(
            timeoutSeconds: 1, portableContext: true);
        using var handler = new WaitingHandler();
        using var httpClientFactory = new FakeHttpClientFactory(handler);
        using var requestCancellation = new CancellationTokenSource();
        var ledger = new InMemoryUsageLedger();
        var context = fixture.CreateContext(requestCancellation.Token);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            model = fixture.Catalog.GetEnabledModels().Single().PublicModelId,
            stream = false,
            input = new object[]
            {
                new { type = "message", role = "user", content = "compact this conversation" },
                new { type = "compaction_trigger" }
            }
        })));

        var request = ResponsesEndpoint.HandleAsync(context,
            fixture.Services.GetRequiredService<GatewayAuthenticator>(), fixture.Runtime, fixture.Catalog,
            httpClientFactory, ledger, fixture.Services.GetRequiredService<ILoggerFactory>(),
            fixture.Services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            fixture.Services.GetRequiredService<ICodexResponsesExecutor>(),
            new CodexAccountResolver(fixture.Services.GetRequiredService<IOAuthCredentialRepository>()),
            fixture.Services.GetRequiredService<AntigravityResponsesAdapter>());

        await handler.RequestStarted.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        Assert.False(handler.RequestCancellationToken.IsCancellationRequested);

        requestCancellation.Cancel();
        await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(handler.RequestCancellationToken.IsCancellationRequested);
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly string _root;
        private readonly WebApplication _app;

        private TestFixture(string root, WebApplication app, GatewayRuntimeConfiguration runtime, GatewayCatalog catalog)
        {
            _root = root;
            _app = app;
            Runtime = runtime;
            Catalog = catalog;
        }

        public IServiceProvider Services => _app.Services;
        public GatewayRuntimeConfiguration Runtime { get; }
        public GatewayCatalog Catalog { get; }

        public static async Task<TestFixture> CreateAsync(int? timeoutSeconds, UpstreamProtocol protocol = UpstreamProtocol.Responses,
            bool portableContext = false, bool singleConcurrency = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "llmgateway-responses-deadline-" + Guid.NewGuid().ToString("N"));
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            if (portableContext)
            {
                await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
            }

            var secretProtector = new WindowsDpapiSecretProtector();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "Deadline test", LocalApiKey.ComputeSecretHash("sk-deadline-test"), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider(
                "provider", "Responses test provider", "https://upstream.invalid/v1",
                secretProtector.Protect("provider-test-key"), true, 0,
                TestConcurrency: singleConcurrency ? 1 : 4,
                TimeoutSeconds: timeoutSeconds,
                Protocol: protocol,
                Kind: ProviderKind.OpenAiCompatibleApiKey));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "provider-model", "provider", "upstream-model", "Responses test model", "{}", true, 0));
            if (singleConcurrency)
                await repository.UpsertProviderModelAsync(new StoredProviderModel(
                    "other-model", "provider", "other-upstream-model", "Other test model", "{}", true, 1));

            var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            try
            {
                var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
                await runtime.ReloadAsync();
                return new TestFixture(root, app, runtime, app.Services.GetRequiredService<GatewayCatalog>());
            }
            catch
            {
                await app.DisposeAsync();
                TryDelete(root);
                throw;
            }
        }

        public DefaultHttpContext CreateContext(CancellationToken requestAborted, string? modelId = null, bool stream = false)
        {
            modelId ??= Catalog.GetEnabledModels().Single().PublicModelId;
            var context = new DefaultHttpContext
            {
                RequestServices = Services,
                RequestAborted = requestAborted
            };
            context.Request.Headers.Authorization = "Bearer sk-deadline-test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { model = modelId, input = "deadline test", stream })));
            context.Response.Body = new MemoryStream();
            return context;
        }

        public DefaultHttpContext CreateCompactionContext(CancellationToken requestAborted, string modelId)
        {
            var context = CreateContext(requestAborted, modelId);
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                model = modelId,
                stream = false,
                input = new object[]
                {
                    new { type = "message", role = "user", content = "compact this conversation" },
                    new { type = "compaction_trigger" }
                },
                client_metadata = new Dictionary<string, string>
                {
                    ["x-codex-turn-metadata"] = "{\"request_kind\":\"compaction\"}"
                }
            })));
            return context;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            TryDelete(_root);
        }

        private static void TryDelete(string root)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // SQLite's process-local connection pool can retain the isolated fixture briefly.
            }
        }
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client;

        public FakeHttpClientFactory(HttpMessageHandler handler)
        {
            _client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("ResponsesProxy", name);
            return _client;
        }

        public void Dispose() => _client.Dispose();
    }

    private sealed class RecoveringTlsResponsesHandler : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (RequestBodies.Count == 1) throw TlsReset();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"resp-tls-recovered\",\"object\":\"response\",\"status\":\"completed\",\"output\":[]}",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private sealed class PersistentTlsFailureHandler : HttpMessageHandler
    {
        public int Sends { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Sends++;
            throw TlsReset();
        }
    }

    private sealed class InvalidOperationResponsesHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("private implementation detail");
    }

    private sealed class UnexpectedResponsesHandler : HttpMessageHandler
    {
        public int Sends { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static HttpRequestException TlsReset()
        => new(
            HttpRequestError.SecureConnectionError,
            "private",
            new IOException("private", new SocketException((int)SocketError.ConnectionReset)));

    private sealed class RateLimitedResponsesHandler(bool recoverAfterFirst, string rateLimitCode = "rate_limit_exceeded") : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (!recoverAfterFirst || RequestBodies.Count == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { error = new { type = "rate_limit_error", code = rateLimitCode } }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"resp-summary\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"A concise summary of the conversation.\"}]}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private sealed class NativeCredentialResponsesHandler : HttpMessageHandler
    {
        public List<string?> KeyParameters { get; } = [];
        public List<string?> PreviousResponseIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            KeyParameters.Add(request.Headers.Authorization?.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            PreviousResponseIds.Add(body.RootElement.TryGetProperty("previous_response_id", out var previous) ? previous.GetString() : null);
            var requestCount = KeyParameters.Count;
            var response = requestCount == 1 ? """{"error":{"code":"invalid_api_key"}}""" : JsonSerializer.Serialize(new
            {
                id = $"resp-credential-{requestCount}",
                @object = "response",
                status = "completed",
                output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "ok" } } } }
            });
            return new HttpResponseMessage(requestCount == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }

    private static Task InvokeEndpointAsync(
        TestFixture fixture,
        DefaultHttpContext context,
        IHttpClientFactory httpClientFactory,
        InMemoryUsageLedger ledger)
        => ResponsesEndpoint.HandleAsync(context,
            fixture.Services.GetRequiredService<GatewayAuthenticator>(), fixture.Runtime, fixture.Catalog,
            httpClientFactory, ledger, fixture.Services.GetRequiredService<ILoggerFactory>(),
            fixture.Services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            fixture.Services.GetRequiredService<ICodexResponsesExecutor>(),
            fixture.Services.GetRequiredService<CodexAccountResolver>(),
            fixture.Services.GetRequiredService<AntigravityResponsesAdapter>());

    private sealed class HeldResponsesHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sends;

        public Task BodyStarted => _started.Task;
        public int Sends => Volatile.Read(ref _sends);
        public void ReleaseBody() => _release.TrySetResult();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var send = Interlocked.Increment(ref _sends);
            var completed = JsonSerializer.Serialize(new { id = $"resp_{send}", status = "completed", output = Array.Empty<object>() });
            HttpContent content = send == 1
                ? new StreamContent(new HeldBodyStream(Encoding.UTF8.GetBytes($"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{completed}}}\n\n"), _started, _release.Task))
                : new StringContent(completed, Encoding.UTF8, "application/json");
            if (send == 1) content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private sealed class HeldBodyStream(byte[] body, TaskCompletionSource started, Task release) : MemoryStream(body)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                started.TrySetResult();
                await release.WaitAsync(cancellationToken);
                return await base.ReadAsync(buffer, cancellationToken);
            }
        }
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken _requestCancellationToken;

        public Task RequestStarted => _requestStarted.Task;
        public CancellationToken RequestCancellationToken => _requestCancellationToken;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requestCancellationToken = cancellationToken;
            _requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
