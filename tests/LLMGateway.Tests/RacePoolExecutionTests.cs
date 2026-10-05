using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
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

public sealed class RacePoolExecutionTests
{
    private const string NonStreamingRequest = "{\"model\":\"race\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}";
    private const string StreamingRequest = "{\"model\":\"race\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}";

    [Fact]
    public async Task Fallback_only_race_pool_executes_fallback_without_competition_members()
    {
        var specs = new[]
        {
            Candidate("backup-1", RaceMemberStage.Fallback, 10),
            Candidate("backup-2", RaceMemberStage.Fallback, 20)
        };
        var client = new RecordingUpstreamClient((request, _) =>
        {
            var id = ModelId(request);
            return Task.FromResult(id == "backup-1" ? Success(id) : Failure());
        });
        var fixture = CreateFixture(specs, client);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, NonStreamingRequest, new CapabilityRequirements());

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal("Fallback", Assert.Single(record.Attempts).PoolStage);
    }

    [Fact]
    public async Task Competition_winner_does_not_start_fallback()
    {
        var specs = new[] { Candidate("main", RaceMemberStage.Competition, 0), Candidate("backup", RaceMemberStage.Fallback, 0) };
        var client = new RecordingUpstreamClient((request, _) => Task.FromResult(
            request.Endpoint.Host.StartsWith("main.", StringComparison.Ordinal)
                ? Success("main")
                : throw new Xunit.Sdk.XunitException("Fallback must not be called when competition produces a winner.")));
        var fixture = CreateFixture(specs, client);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, NonStreamingRequest, new CapabilityRequirements());

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.DoesNotContain(client.Requests, request => request.Endpoint.Host.StartsWith("backup.", StringComparison.Ordinal));
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal("Competition", Assert.Single(record.Attempts).PoolStage);
    }

    [Fact]
    public async Task Failed_competition_tries_fallback_serially_in_priority_order_and_stops_after_success()
    {
        var specs = new[]
        {
            Candidate("main-a", RaceMemberStage.Competition, 0),
            Candidate("main-b", RaceMemberStage.Competition, 1),
            Candidate("backup-a", RaceMemberStage.Fallback, 10),
            Candidate("backup-b", RaceMemberStage.Fallback, 20),
            Candidate("backup-c", RaceMemberStage.Fallback, 30),
        };
        var fallbackCalls = new ConcurrentQueue<string>();
        var client = new RecordingUpstreamClient((request, _) =>
        {
            var id = ModelId(request);
            if (id.StartsWith("main-", StringComparison.Ordinal)) return Task.FromResult(Failure());
            fallbackCalls.Enqueue(id);
            return Task.FromResult(id == "backup-b" ? Success(id) : Failure());
        });
        var fixture = CreateFixture(specs, client);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, NonStreamingRequest, new CapabilityRequirements());

        Assert.Equal(new[] { "backup-a", "backup-b" }, fallbackCalls.ToArray());
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal("backup-b", Assert.Single(record.Attempts, attempt => attempt.IsWinner).ProviderModelId);
        Assert.DoesNotContain(record.Attempts, attempt => attempt.ProviderModelId == "backup-c");
    }

    [Fact]
    public async Task Race_fallback_starts_all_fallback_members_concurrently()
    {
        var specs = new[]
        {
            Candidate("main", RaceMemberStage.Competition, 0),
            Candidate("backup-a", RaceMemberStage.Fallback, 10),
            Candidate("backup-b", RaceMemberStage.Fallback, 20),
        };
        var bothFallbacksStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackStarts = 0;
        var client = new RecordingUpstreamClient(async (request, cancellationToken) =>
        {
            var id = ModelId(request);
            if (id == "main") return Failure();
            if (Interlocked.Increment(ref fallbackStarts) == 2) bothFallbacksStarted.TrySetResult();
            await bothFallbacksStarted.Task.WaitAsync(cancellationToken);
            return Success(id);
        });
        var fixture = CreateFixture(specs, client, fallbackMode: RaceFallbackMode.Race);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, NonStreamingRequest, new CapabilityRequirements());

        Assert.Equal(2, fallbackStarts);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Contains(record.Attempts, attempt => attempt.IsWinner && attempt.PoolStage == "Fallback");
    }

    [Fact]
    public async Task First_output_timeout_advances_to_fallback()
    {
        var specs = new[] { Candidate("main", RaceMemberStage.Competition, 0), Candidate("backup", RaceMemberStage.Fallback, 10) };
        var client = new RecordingUpstreamClient(async (request, cancellationToken) =>
        {
            if (ModelId(request) == "main")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return Success("backup");
        });
        var fixture = CreateFixture(specs, client, competitionTimeoutSeconds: 1);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, NonStreamingRequest, new CapabilityRequirements());

        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Contains(record.Attempts, attempt => attempt.ProviderModelId == "main" && attempt.FailureReason == "first_output_timeout");
        Assert.Contains(record.Attempts, attempt => attempt.ProviderModelId == "backup" && attempt.IsWinner);
    }

    [Theory]
    [InlineData(false, "backup")]
    [InlineData(true, "main")]
    public async Task Allow_unknown_capabilities_controls_which_stage_is_eligible(bool allowUnknown, string expectedWinner)
    {
        var specs = new[]
        {
            Candidate("main", RaceMemberStage.Competition, 0, CapabilityProfile.Empty),
            Candidate("backup", RaceMemberStage.Fallback, 10, CapabilityProfile.FromSupported(Capability.Vision)),
        };
        var client = new RecordingUpstreamClient((request, _) => Task.FromResult(Success(ModelId(request))));
        var fixture = CreateFixture(specs, client, allowUnknownCapabilities: allowUnknown);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, NonStreamingRequest, new CapabilityRequirements(Capability.Vision));

        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(expectedWinner, Assert.Single(record.Attempts, attempt => attempt.IsWinner).ProviderModelId);
        Assert.Contains(client.Requests, request => ModelId(request) == expectedWinner);
    }

    [Fact]
    public async Task Client_cancellation_during_competition_does_not_start_fallback()
    {
        var specs = new[] { Candidate("main", RaceMemberStage.Competition, 0), Candidate("backup", RaceMemberStage.Fallback, 10) };
        var mainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingUpstreamClient(async (_, cancellationToken) =>
        {
            mainStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Success("unreachable");
        });
        var fixture = CreateFixture(specs, client);
        using var abort = new CancellationTokenSource();
        var context = NewContext(abort.Token);

        var pending = fixture.Service.ForwardAsync(context, fixture.Race, NonStreamingRequest, new CapabilityRequirements());
        await mainStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        abort.Cancel();
        await pending;

        Assert.DoesNotContain(client.Requests, request => ModelId(request) == "backup");
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Cancelled, record.FinalStatus);
    }

    [Fact]
    public async Task Selected_stream_winner_failure_does_not_switch_provider_and_records_failure()
    {
        var specs = new[]
        {
            Candidate("main", RaceMemberStage.Competition, 0),
            Candidate("backup", RaceMemberStage.Fallback, 10),
        };
        var client = new RecordingUpstreamClient((request, _) =>
            Task.FromResult(ModelId(request) == "main" ? StreamingFailureAfterOutput() : Success("backup")));
        var fixture = CreateFixture(specs, client);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, StreamingRequest, new CapabilityRequirements());

        Assert.DoesNotContain(client.Requests, request => ModelId(request) == "backup");
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status502BadGateway, record.FinalStatusCode);
        var attempt = Assert.Single(record.Attempts);
        Assert.True(attempt.IsWinner);
        Assert.Equal("Competition", attempt.PoolStage);
    }

    [Fact]
    public async Task Winner_stream_dispose_failure_still_records_once_and_releases_provider_gate()
    {
        var specs = new[]
        {
            new CandidateSpec("main", "shared", RaceMemberStage.Competition, 0, CapabilityProfile.Empty),
            new CandidateSpec("backup", "shared", RaceMemberStage.Fallback, 10, CapabilityProfile.Empty),
        };
        var client = new RecordingUpstreamClient((request, _) => Task.FromResult(
            ModelId(request) == "main"
                ? StreamingFailureAfterOutput(throwOnDispose: true)
                : throw new Xunit.Sdk.XunitException("A selected streaming winner must not switch to fallback.")));
        var fixture = CreateFixture(specs, client, providerConcurrency: 1);

        var context = NewContext();
        await fixture.Service.ForwardAsync(context, fixture.Race, StreamingRequest, new CapabilityRequirements())
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(client.Requests);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status502BadGateway, record.FinalStatusCode);
        var attempt = Assert.Single(record.Attempts);
        Assert.True(attempt.IsWinner);
        Assert.Equal("Competition", attempt.PoolStage);

        using var gateTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var gateLease = await fixture.Gate.AcquireAsync("shared", 1, gateTimeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(4));
    }

    private static Fixture CreateFixture(
        IReadOnlyList<CandidateSpec> candidates,
        RecordingUpstreamClient client,
        RaceFallbackMode fallbackMode = RaceFallbackMode.Serial,
        bool allowUnknownCapabilities = false,
        int competitionTimeoutSeconds = 30,
        int providerConcurrency = 4)
    {
        var catalog = new GatewayCatalog();
        foreach (var providerId in candidates.Select(static candidate => candidate.ProviderId).Distinct(StringComparer.Ordinal))
        {
            catalog.UpsertProvider(new Provider(providerId, providerId, $"https://{providerId}.example/v1", testConcurrency: providerConcurrency));
        }
        foreach (var candidate in candidates)
        {
            catalog.UpsertProviderModel(new ProviderModel(candidate.ModelId, candidate.ProviderId, candidate.ModelId, candidate.Capabilities));
        }

        var configuration = new RaceModelConfig(
            candidates.Select(candidate => new RaceModelMember(candidate.ModelId, candidate.Priority, stage: candidate.Stage)),
            allowUnknownCapabilities,
            fallbackMode,
            competitionFirstOutputTimeoutSeconds: competitionTimeoutSeconds,
            fallbackFirstOutputTimeoutSeconds: 1);
        var ledger = new InMemoryUsageLedger();
        var gate = new TestConcurrencyGate();
        var service = new RaceExecutionService(
            catalog,
            new TestCredentialResolver(),
            client,
            new MeaningfulOutputDetector(),
            new TestAuditSink(),
            ledger,
            gate);
        return new Fixture(service, ExposedModel.Race("race", "Race", configuration), ledger, gate);
    }

    private static DefaultHttpContext NewContext(CancellationToken requestAborted = default)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<JsonOptions>();
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            RequestAborted = requestAborted,
            Response = { Body = new MemoryStream() },
        };
    }

    private static CandidateSpec Candidate(string modelId, RaceMemberStage stage, int priority, CapabilityProfile? capabilities = null)
        => new(modelId, modelId, stage, priority, capabilities ?? CapabilityProfile.Empty);

    private static string ModelId(UpstreamRequest request)
        => JsonDocument.Parse(request.RawJson).RootElement.GetProperty("model").GetString()!;

    private static UpstreamResponse Success(string content)
        => new(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"choices\":[{{\"message\":{{\"content\":\"{content}\"}}}}]}}", Encoding.UTF8, "application/json")
        });

    private static UpstreamResponse Failure()
        => new(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });

    private static UpstreamResponse StreamingFailureAfterOutput(bool throwOnDispose = false)
    {
        const string firstEvent = "data: {\"choices\":[{\"delta\":{\"content\":\"selected\"}}]}\n\n";
        return new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ThrowAfterBytesStream(Encoding.UTF8.GetBytes(firstEvent), throwOnDispose))
        });
    }

    private sealed record CandidateSpec(string ModelId, string ProviderId, RaceMemberStage Stage, int Priority, CapabilityProfile Capabilities);

    private sealed record Fixture(RaceExecutionService Service, ExposedModel Race, InMemoryUsageLedger Ledger, TestConcurrencyGate Gate);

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
        public string GetProviderApiKey(string providerId) => $"test-key-{providerId}";
    }

    private sealed class TestAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent) { }
    }

    private sealed class ThrowAfterBytesStream(byte[] prefix, bool throwOnDispose = false) : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_sent) return ValueTask.FromException<int>(new IOException("simulated stream failure"));
            _sent = true;
            var count = Math.Min(buffer.Length, prefix.Length);
            prefix.AsMemory(0, count).CopyTo(buffer);
            return ValueTask.FromResult(count);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing && throwOnDispose) throw new IOException("simulated stream disposal failure");
            base.Dispose(disposing);
        }
    }
}
