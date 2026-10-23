using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class InspirationPriorityDecisionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.PriorityDecision.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task OpenAi_decision_uses_fixed_https_endpoint_and_bearer_secret_without_logging_payloads()
    {
        var handler = new CaptureHandler(request =>
        {
            Assert.Equal("https://api.openai.com/v1/decisions", request.RequestUri!.ToString());
            Assert.Equal("Bearer api-secret", request.Headers.Authorization!.ToString());
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("input", body);
            Assert.DoesNotContain("api-secret", body);
            return Json("""
                {
                  "model":"gpt-6-luna",
                  "answers":[{"name":"priority","type":"choice","choice":"P1","confidence":0.9,
                    "probabilities":[
                      {"value":"P0","probability":0.02},
                      {"value":"P1","probability":0.9},
                      {"value":"P2","probability":0.05},
                      {"value":"P3","probability":0.03}
                    ]}],
                  "usage":{"input_tokens":41,"output_tokens":5}
                }
                """);
        });
        var ledger = new InMemoryUsageLedger();
        var service = CreateService(handler, ledger);
        var settings = InspirationPriorityDecisionSettings.Default with
        {
            Engine = InspirationPriorityDecisionEngine.OpenAiDecisions,
            OpenAiApiKeyProtected = "protected:test"
        };

        var result = await service.ExecuteAsync(settings, new InspirationPriorityDecisionInput(
            "title", "body", null, []), "request-1");

        Assert.Equal(InspirationPriority.P1, result.Priority);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(41, usage.Attempts[0].Tokens.InputTokens);
        Assert.Equal(5, usage.Attempts[0].Tokens.OutputTokens);
        Assert.Equal(LogicalRequestStatus.Succeeded, usage.FinalStatus);
    }

    [Fact]
    public async Task TypeSafe_server_error_is_reported_without_forwarding_response_body()
    {
        var handler = new CaptureHandler(request =>
        {
            Assert.Equal("https://api.typesafe.ai/v1/systemone", request.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("sensitive upstream detail", Encoding.UTF8, "application/json")
            };
        });
        var ledger = new InMemoryUsageLedger();
        var service = CreateService(handler, ledger);
        var settings = InspirationPriorityDecisionSettings.Default with
        {
            Engine = InspirationPriorityDecisionEngine.TypeSafeSystemOne,
            TypeSafeApiKeyProtected = "protected:test"
        };

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.ExecuteAsync(settings, new InspirationPriorityDecisionInput("title", "body", null, []), "request-2"));

        Assert.Contains("HTTP 401", exception.Message);
        Assert.DoesNotContain("sensitive upstream detail", exception.Message);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(401, usage.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, usage.FinalStatus);
    }

    [Fact]
    public async Task Response_body_read_is_bounded_by_the_service_deadline()
    {
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new BlockingContent()
        });
        var ledger = new InMemoryUsageLedger();
        var service = CreateService(handler, ledger, TimeSpan.FromMilliseconds(50));
        var settings = InspirationPriorityDecisionSettings.Default with
        {
            Engine = InspirationPriorityDecisionEngine.OpenAiDecisions,
            OpenAiApiKeyProtected = "protected:test"
        };

        var exception = await Assert.ThrowsAsync<TimeoutException>(() => service.ExecuteAsync(
            settings, new InspirationPriorityDecisionInput("title", "body", null, []), "request-timeout"));

        Assert.Contains("截止时间", exception.Message);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(504, usage.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, usage.FinalStatus);
    }

    [Fact]
    public async Task Invalid_choice_still_records_usage_reported_by_the_service()
    {
        var handler = new CaptureHandler(_ => Json("""
            {
              "model":"gpt-6-luna",
              "answers":[{"name":"priority","type":"choice","choice":"0","confidence":0.9,
                "probabilities":[{"value":"P0","probability":0.25},{"value":"P1","probability":0.25},
                  {"value":"P2","probability":0.25},{"value":"P3","probability":0.25}]}],
              "usage":{"input_tokens":77,"output_tokens":4}
            }
            """));
        var ledger = new InMemoryUsageLedger();
        var service = CreateService(handler, ledger);
        var settings = InspirationPriorityDecisionSettings.Default with
        {
            Engine = InspirationPriorityDecisionEngine.OpenAiDecisions,
            OpenAiApiKeyProtected = "protected:test"
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExecuteAsync(
            settings, new InspirationPriorityDecisionInput("title", "body", null, []), "request-invalid-choice"));

        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(77, usage.Attempts[0].Tokens.InputTokens);
        Assert.Equal(4, usage.Attempts[0].Tokens.OutputTokens);
        Assert.Equal(LogicalRequestStatus.Failed, usage.FinalStatus);
    }

    [Fact]
    public async Task Caller_cancellation_is_recorded_as_cancelled_not_failed()
    {
        var handler = new CaptureHandler(_ => Json("""
            {
              "model":"gpt-6-luna",
              "answers":[{"name":"priority","type":"choice","choice":"P1","confidence":0.9,
                "probabilities":[{"value":"P0","probability":0.02},{"value":"P1","probability":0.9},
                  {"value":"P2","probability":0.05},{"value":"P3","probability":0.03}]}]
            }
            """));
        var ledger = new InMemoryUsageLedger();
        var service = CreateService(handler, ledger);
        var settings = InspirationPriorityDecisionSettings.Default with
        {
            Engine = InspirationPriorityDecisionEngine.OpenAiDecisions,
            OpenAiApiKeyProtected = "protected:test"
        };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteAsync(
            settings, new InspirationPriorityDecisionInput("title", "body", null, []), "request-cancelled",
            cancellation.Token));

        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(499, usage.FinalStatusCode);
        Assert.True(usage.Attempts[0].WasCancelled);
        Assert.Equal(LogicalRequestStatus.Cancelled, usage.FinalStatus);
    }

    private InspirationPriorityDecisionService CreateService(
        CaptureHandler handler,
        InMemoryUsageLedger ledger,
        TimeSpan? timeout = null)
    {
        var config = new SqliteGatewayConfigurationRepository(
            new LocalAppDataDirectoryProvider("GatewayData", _root));
        return new InspirationPriorityDecisionService(
            new HttpClient(handler),
            config,
            new TestProtector(),
            ledger,
            timeout);
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class BlockingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new BlockingReadStream());
    }

    private sealed class BlockingReadStream : Stream
    {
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

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class TestProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "protected:" + plaintext;
        public string Unprotect(string protectedValue)
            => protectedValue == "protected:test" ? "api-secret" : throw new InvalidOperationException("Invalid test secret.");
    }
}
