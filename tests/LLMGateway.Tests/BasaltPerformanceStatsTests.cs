using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class BasaltPerformanceStatsTests
{
    [Fact]
    public async Task Responses_streaming_to_basalt_requests_usage_and_records_ttft_and_speed()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-basalt-perf-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "Test", LocalApiKey.ComputeSecretHash("sk-test"), true, DateTime.UtcNow, null));
            var protector = new WindowsDpapiSecretProtector();
            await repository.UpsertProviderAsync(new StoredProvider(
                "provider-basalt", "Basalt", "http://127.0.0.1:18082/v1",
                protector.Protect("basalt-managed-test-key"), true, 0,
                Kind: ProviderKind.Basalt, Protocol: UpstreamProtocol.ChatCompletions));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "pm-basalt", "provider-basalt", "qwen4", "Qwen4", "{}", true, 0));

            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var ledger = new InMemoryUsageLedger();
            var upstream = new DelayedBasaltUpstreamClient(headerLatencyMs: 5, firstChunkDelayMs: 30, finalChunkDelayMs: 80);
            var adapter = new ResponsesChatCompletionsAdapter(upstream);

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Headers.Authorization = "Bearer sk-test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                model = modelId,
                input = "Say hello.",
                stream = true
            })));
            context.Response.Body = new MemoryStream();

            await ResponsesEndpoint.HandleAsync(
                context,
                services.GetRequiredService<GatewayAuthenticator>(),
                runtime,
                catalog,
                services.GetRequiredService<IHttpClientFactory>(),
                ledger,
                services.GetRequiredService<ILoggerFactory>(),
                adapter,
                new UnusedCodexExecutor(),
                new CodexAccountResolver(new UnusedAccounts()),
                services.GetRequiredService<AntigravityResponsesAdapter>());

            using var sent = JsonDocument.Parse(Assert.Single(upstream.Payloads));
            Assert.True(sent.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());

            context.Response.Body.Position = 0;
            var downstream = await new StreamReader(context.Response.Body).ReadToEndAsync();
            Assert.Contains("response.completed", downstream, StringComparison.Ordinal);
            Assert.Contains("\"output_tokens\":20", downstream, StringComparison.Ordinal);

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal(200, record.FinalStatusCode);
            var attempt = Assert.Single(record.Attempts);
            Assert.NotNull(attempt.TimeToFirstMeaningfulOutputMilliseconds);
            Assert.True(attempt.TimeToFirstMeaningfulOutputMilliseconds >= 0);
            Assert.True(attempt.DurationMilliseconds > attempt.TimeToFirstMeaningfulOutputMilliseconds,
                $"Expected duration ({attempt.DurationMilliseconds}ms) > TTFT ({attempt.TimeToFirstMeaningfulOutputMilliseconds}ms).");
            Assert.Equal(20, attempt.Tokens.OutputTokens);

            var performance = UsagePerformanceAggregator.Aggregate([record]).ByProviderId["provider-basalt"];
            Assert.Equal(1, performance.TimeToFirstTokenSampleCount);
            Assert.Equal(1, performance.OutputTokenSpeedSampleCount);
            Assert.True(performance.AverageOutputTokensPerSecond > 0);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_streaming_to_basalt_captures_usage_without_leaking_unrequested_usage_chunk(bool clientRequestedUsage)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-basalt-chat-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "Test", LocalApiKey.ComputeSecretHash("sk-test"), true, DateTime.UtcNow, null));
            var protector = new WindowsDpapiSecretProtector();
            await repository.UpsertProviderAsync(new StoredProvider(
                "provider-basalt", "Basalt", "http://127.0.0.1:18082/v1",
                protector.Protect("basalt-managed-test-key"), true, 0,
                Kind: ProviderKind.Basalt, Protocol: UpstreamProtocol.ChatCompletions));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "pm-basalt", "provider-basalt", "qwen4", "Qwen4", "{}", true, 0));

            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var ledger = new InMemoryUsageLedger();
            var upstream = new DelayedBasaltUpstreamClient(headerLatencyMs: 5, firstChunkDelayMs: 30, finalChunkDelayMs: 80);
            var proxy = new ChatCompletionProxy(
                catalog,
                services.GetRequiredService<IModelRouter>(),
                upstream,
                runtime,
                services.GetRequiredService<IAuditSink>(),
                services.GetRequiredService<IMeaningfulOutputDetector>(),
                ledger,
                services.GetRequiredService<RaceExecutionService>(),
                runtime,
                codexChatCompletionsAdapter: services.GetRequiredService<CodexChatCompletionsAdapter>(),
                chatCompletionsResponsesAdapter: services.GetRequiredService<ChatCompletionsResponsesAdapter>(),
                antigravityChatCompletionsAdapter: services.GetRequiredService<AntigravityChatCompletionsAdapter>());

            var payload = clientRequestedUsage
                ? JsonSerializer.Serialize(new
                {
                    model = modelId,
                    messages = new[] { new { role = "user", content = "Say hello." } },
                    stream = true,
                    stream_options = new { include_usage = true }
                })
                : JsonSerializer.Serialize(new
                {
                    model = modelId,
                    messages = new[] { new { role = "user", content = "Say hello." } },
                    stream = true
                });

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Headers.Authorization = "Bearer sk-test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
            context.Response.Body = new MemoryStream();

            await proxy.ForwardAsync(context);

            using var sent = JsonDocument.Parse(Assert.Single(upstream.Payloads));
            Assert.True(sent.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());

            context.Response.Body.Position = 0;
            var downstream = await new StreamReader(context.Response.Body).ReadToEndAsync();
            Assert.Contains("hello", downstream, StringComparison.Ordinal);
            Assert.Contains("data: [DONE]", downstream, StringComparison.Ordinal);
            if (clientRequestedUsage)
            {
                Assert.Contains("\"usage\"", downstream, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain("\"choices\":[]", downstream, StringComparison.Ordinal);
                Assert.DoesNotContain("\"usage\"", downstream, StringComparison.Ordinal);
            }

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal(200, record.FinalStatusCode);
            var attempt = Assert.Single(record.Attempts);
            Assert.NotNull(attempt.TimeToFirstMeaningfulOutputMilliseconds);
            Assert.True(attempt.DurationMilliseconds > attempt.TimeToFirstMeaningfulOutputMilliseconds,
                $"Expected duration ({attempt.DurationMilliseconds}ms) > TTFT ({attempt.TimeToFirstMeaningfulOutputMilliseconds}ms).");
            Assert.Equal(20, attempt.Tokens.OutputTokens);

            var performance = UsagePerformanceAggregator.Aggregate([record]).ByProviderId["provider-basalt"];
            Assert.Equal(1, performance.TimeToFirstTokenSampleCount);
            Assert.Equal(1, performance.OutputTokenSpeedSampleCount);
            Assert.True(performance.AverageOutputTokensPerSecond > 0);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class DelayedBasaltUpstreamClient(int headerLatencyMs, int firstChunkDelayMs, int finalChunkDelayMs) : IUpstreamClient
    {
        public List<string> Payloads { get; } = [];

        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            var body = request.Utf8Body is { } utf8
                ? Encoding.UTF8.GetString(utf8.Span)
                : request.RawJson;
            Payloads.Add(body);
            request.ExecutionContext?.AttemptCollector?.Add(new UpstreamTransportAttempt(1, StatusCodes.Status200OK, headerLatencyMs));
            var stream = new DelayedSseStream(firstChunkDelayMs, finalChunkDelayMs);
            var content = new StreamContent(stream);
            content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        }
    }

    private sealed class DelayedSseStream(int firstChunkDelayMs, int finalChunkDelayMs) : Stream
    {
        private readonly string[] _chunks =
        [
            "data: {\"id\":\"chatcmpl-1\",\"choices\":[{\"delta\":{\"content\":\"hello\"},\"finish_reason\":null}]}\n\n",
            "data: {\"id\":\"chatcmpl-1\",\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n",
            "data: {\"id\":\"chatcmpl-1\",\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":20,\"total_tokens\":30}}\n\n",
            "data: [DONE]\n\n"
        ];
        private int _index;
        private int _offset;
        private byte[] _current = [];

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= _current.Length)
            {
                if (_index >= _chunks.Length)
                {
                    return 0;
                }

                if (_index == 0 && firstChunkDelayMs > 0)
                {
                    await Task.Delay(firstChunkDelayMs, cancellationToken).ConfigureAwait(false);
                }
                else if (_index == 1 && finalChunkDelayMs > 0)
                {
                    await Task.Delay(finalChunkDelayMs, cancellationToken).ConfigureAwait(false);
                }

                _current = Encoding.UTF8.GetBytes(_chunks[_index++]);
                _offset = 0;
            }

            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class UnusedCodexExecutor : ICodexResponsesExecutor
    {
        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class UnusedAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
