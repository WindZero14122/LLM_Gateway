using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class RaceExecutionServiceTests
{
    private static void ConfigureContextServices(HttpContext context)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<JsonOptions>();
        context.RequestServices = services.BuildServiceProvider();
    }


    [Fact]
    public void Captured_race_usage_preserves_account_scope_and_real_loser_usage_without_inventing_cancelled_usage()
    {
        var pricing = new ProviderModelPricing(10m, 2m, null, 20m, "USD");
        var billed = new UsageTokens(100, 60, null, 12, null, 112);
        var delivered = new UsageTokens(200, null, null, 20, null, 220);
        var loser = new UsageAttempt("p", "m", "upstream", 200, true, false, billed, 10, 50,
            EstimatedCost: 0.004m, CostSource: "configured", OAuthAccountScopeKey: "fixture-account-a");
        var retry = new UsageAttempt("p", "m", "upstream", 499, false, true, UsageTokens.Unknown, null, 25,
            OAuthAccountScopeKey: "fixture-account-b");

        var loserProjected = RaceExecutionService.ProjectCapturedAttempt(loser, false, delivered, 32, pricing);
        Assert.False(loserProjected.IsWinner);
        Assert.Equal("fixture-account-a", loserProjected.OAuthAccountScopeKey);
        Assert.Equal(billed, loserProjected.Tokens);
        Assert.Equal(0.004m, loserProjected.EstimatedCost);

        var retryProjected = RaceExecutionService.ProjectCapturedAttempt(retry, false, delivered, 32, pricing);
        Assert.True(retryProjected.WasCancelled);
        Assert.Equal("fixture-account-b", retryProjected.OAuthAccountScopeKey);
        Assert.False(retryProjected.Tokens.HasAnyValue);
        Assert.Null(retryProjected.EstimatedCost);

        var winnerProjected = RaceExecutionService.ProjectCapturedAttempt(retry with { StatusCode = 200, WasCancelled = false },
            true, delivered, 32, pricing);
        Assert.True(winnerProjected.IsWinner);
        Assert.Equal("fixture-account-b", winnerProjected.OAuthAccountScopeKey);
        Assert.Equal(delivered, winnerProjected.Tokens);
        Assert.Equal(32L, winnerProjected.TimeToFirstMeaningfulOutputMilliseconds);
    }

    [Fact]
    public async Task First_meaningful_non_streaming_response_wins_and_cancels_the_loser()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = new GatewayCatalog();
            var slowProvider = new Provider("slow", "Slow", "https://slow.example/v1");
            var fastProvider = new Provider("fast", "Fast", "https://fast.example/v1");
            catalog.UpsertProvider(slowProvider);
            catalog.UpsertProvider(fastProvider);
            catalog.UpsertProviderModel(new ProviderModel("slow-model", "slow", "slow-upstream"));
            catalog.UpsertProviderModel(new ProviderModel("fast-model", "fast", "fast-upstream"));

            var configuration = new JsonFileDevelopmentConfigurationStore(
                Path.Combine(root, "gateway.json"),
                new TestProtector());
            configuration.SetProviderApiKey("slow", slowProvider.BaseUrl, "slow-secret");
            configuration.SetProviderApiKey("fast", fastProvider.BaseUrl, "fast-secret");

            var client = new DelayedRaceClient();
            var ledger = new InMemoryUsageLedger();
            var service = new RaceExecutionService(
                catalog,
                configuration,
                client,
                new MeaningfulOutputDetector(),
                new TestAuditSink(),
                ledger,
                new TestConcurrencyGate());
            var context = new DefaultHttpContext();
            ConfigureContextServices(context);
            context.Response.Body = new MemoryStream();
            var race = ExposedModel.Race(
                "auto-fast",
                "Auto Fast",
                new RaceModelConfig(new RaceModelMember("slow-model"), new RaceModelMember("fast-model")));

            await service.ForwardAsync(
                context,
                race,
                "{\"model\":\"auto-fast\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"stream\":false}",
                new CapabilityRequirements());

            context.Response.Body.Position = 0;
            var result = await new StreamReader(context.Response.Body).ReadToEndAsync();
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Contains("fast response", result, StringComparison.Ordinal);
            Assert.True(client.SlowRequestCancelled);

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
            Assert.Equal(StatusCodes.Status200OK, record.FinalStatusCode);
            var winner = Assert.Single(record.Attempts, static attempt => attempt.IsWinner);
            Assert.Equal("fast", winner.ProviderId);
            Assert.Equal("fast-model", winner.ProviderModelId);
            Assert.Equal("fast-upstream", winner.UpstreamModelId);
            var loser = Assert.Single(record.Attempts, static attempt => !attempt.IsWinner);
            Assert.Equal("slow", loser.ProviderId);
            Assert.Equal("slow-upstream", loser.UpstreamModelId);
            Assert.True(loser.WasCancelled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task First_meaningful_streaming_event_wins_and_is_forwarded_as_sse()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = new GatewayCatalog();
            var slowProvider = new Provider("slow", "Slow", "https://slow.example/v1");
            var fastProvider = new Provider("fast", "Fast", "https://fast.example/v1");
            catalog.UpsertProvider(slowProvider);
            catalog.UpsertProvider(fastProvider);
            catalog.UpsertProviderModel(new ProviderModel("slow-model", "slow", "slow-upstream"));
            catalog.UpsertProviderModel(new ProviderModel("fast-model", "fast", "fast-upstream"));

            var configuration = new JsonFileDevelopmentConfigurationStore(Path.Combine(root, "gateway.json"), new TestProtector());
            configuration.SetProviderApiKey("slow", slowProvider.BaseUrl, "slow-secret");
            configuration.SetProviderApiKey("fast", fastProvider.BaseUrl, "fast-secret");

            var client = new DelayedRaceClient();
            var ledger = new InMemoryUsageLedger();
            var service = new RaceExecutionService(catalog, configuration, client, new MeaningfulOutputDetector(), new TestAuditSink(), ledger, new TestConcurrencyGate());
            var context = new DefaultHttpContext();
            ConfigureContextServices(context);
            context.Response.Body = new MemoryStream();
            var race = ExposedModel.Race("auto-fast", "Auto Fast", new RaceModelConfig(new RaceModelMember("slow-model"), new RaceModelMember("fast-model")));

            await service.ForwardAsync(
                context,
                race,
                "{\"model\":\"auto-fast\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"stream\":true}",
                new CapabilityRequirements());

            context.Response.Body.Position = 0;
            var result = await new StreamReader(context.Response.Body).ReadToEndAsync();
            Assert.Equal("text/event-stream", context.Response.ContentType);
            Assert.Contains("fast stream", result, StringComparison.Ordinal);
            Assert.Contains("[DONE]", result, StringComparison.Ordinal);
            Assert.True(client.SlowRequestCancelled);

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.True(record.IsStreaming);
            Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
            Assert.Contains(record.Attempts, static attempt => attempt.IsWinner && attempt.ProviderId == "fast");
            Assert.Contains(record.Attempts, static attempt => attempt.WasCancelled && attempt.ProviderId == "slow");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Streaming_response_completion_followed_by_client_abort_is_recorded_as_succeeded_not_cancelled()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = new GatewayCatalog();
            var slowProvider = new Provider("slow", "Slow", "https://slow.example/v1");
            var fastProvider = new Provider("fast", "Fast", "https://fast.example/v1");
            catalog.UpsertProvider(slowProvider);
            catalog.UpsertProvider(fastProvider);
            catalog.UpsertProviderModel(new ProviderModel("slow-model", "slow", "slow-upstream"));
            catalog.UpsertProviderModel(new ProviderModel("fast-model", "fast", "fast-upstream"));

            var configuration = new JsonFileDevelopmentConfigurationStore(Path.Combine(root, "gateway.json"), new TestProtector());
            configuration.SetProviderApiKey("slow", slowProvider.BaseUrl, "slow-secret");
            configuration.SetProviderApiKey("fast", fastProvider.BaseUrl, "fast-secret");

            var client = new DelayedRaceClient();
            var ledger = new InMemoryUsageLedger();
            var service = new RaceExecutionService(catalog, configuration, client, new MeaningfulOutputDetector(), new TestAuditSink(), ledger, new TestConcurrencyGate());
            var cts = new CancellationTokenSource();
            var context = new DefaultHttpContext();
            ConfigureContextServices(context);
            context.RequestAborted = cts.Token;

            // Use a custom stream that triggers client abortion once [DONE] or all stream bytes have been written
            var abortingBody = new AbortingOnCompleteStream(new MemoryStream(), () => cts.Cancel());
            context.Response.Body = abortingBody;
            var race = ExposedModel.Race("auto-fast", "Auto Fast", new RaceModelConfig(new RaceModelMember("slow-model"), new RaceModelMember("fast-model")));

            await service.ForwardAsync(
                context,
                race,
                "{\"model\":\"auto-fast\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"stream\":true}",
                new CapabilityRequirements());

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.True(record.IsStreaming);
            Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
            Assert.Equal(StatusCodes.Status200OK, record.FinalStatusCode);
            Assert.Contains(record.Attempts, static attempt => attempt.IsWinner && attempt.ProviderId == "fast");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task All_failed_candidates_record_failed_final_status()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = new GatewayCatalog();
            var fastProvider = new Provider("fast", "Fast", "https://fast.example/v1");
            catalog.UpsertProvider(fastProvider);
            catalog.UpsertProviderModel(new ProviderModel("fast-model", "fast", "fast-upstream"));

            var configuration = new JsonFileDevelopmentConfigurationStore(Path.Combine(root, "gateway.json"), new TestProtector());
            configuration.SetProviderApiKey("fast", fastProvider.BaseUrl, "fast-secret");

            var client = new FailingRaceClient();
            var ledger = new InMemoryUsageLedger();
            var service = new RaceExecutionService(catalog, configuration, client, new MeaningfulOutputDetector(), new TestAuditSink(), ledger, new TestConcurrencyGate());
            var context = new DefaultHttpContext();
            ConfigureContextServices(context);
            context.Response.Body = new MemoryStream();
            var race = ExposedModel.Race("auto-fast", "Auto Fast", new RaceModelConfig(new RaceModelMember("fast-model")));

            await service.ForwardAsync(
                context,
                race,
                "{\"model\":\"auto-fast\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"stream\":false}",
                new CapabilityRequirements());

            Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
            Assert.Equal(StatusCodes.Status502BadGateway, record.FinalStatusCode);
            var attempt = Assert.Single(record.Attempts);
            Assert.False(attempt.IsWinner);
            Assert.False(attempt.WasCancelled);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, attempt.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class AbortingOnCompleteStream(Stream inner, Action onDoneDetected) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            var text = Encoding.UTF8.GetString(buffer, offset, count);
            if (text.Contains("[DONE]")) onDoneDetected();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            var text = Encoding.UTF8.GetString(buffer.Span);
            if (text.Contains("[DONE]")) onDoneDetected();
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
            var text = Encoding.UTF8.GetString(buffer, offset, count);
            if (text.Contains("[DONE]")) onDoneDetected();
        }
    }

    private sealed class DelayedRaceClient : IUpstreamClient
    {
        public bool SlowRequestCancelled { get; private set; }

        public async Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Endpoint.Host.Equals("slow.example", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    SlowRequestCancelled = true;
                    throw;
                }
            }
            else
            {
                await Task.Delay(TimeSpan.FromMilliseconds(30), cancellationToken);
            }

            var responseContent = request.IsStreaming
                ? "data: {\"choices\":[{\"delta\":{\"content\":\"\"}}]}\n\n" +
                  "data: {\"choices\":[{\"delta\":{\"content\":\"fast stream\"}}]}\n\n" +
                  "data: [DONE]\n\n"
                : "{\"choices\":[{\"message\":{\"content\":\"fast response\"}}]}";
            var content = new StringContent(responseContent, Encoding.UTF8, request.IsStreaming ? "text/event-stream" : "application/json");
            return new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }

    private sealed class FailingRaceClient : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
    }

    private sealed class TestProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext)
            => WindowsDpapiSecretProtector.EnvelopePrefix +
               Convert.ToBase64String(Encoding.UTF8.GetBytes("test:" + plaintext));

        public string Unprotect(string protectedValue)
        {
            var encoded = protectedValue[WindowsDpapiSecretProtector.EnvelopePrefix.Length..];
            var value = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            return value["test:".Length..];
        }
    }

    private sealed class TestAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent)
        {
        }
    }
}
