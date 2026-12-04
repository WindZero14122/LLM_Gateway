using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class CommandCodeModelTestServiceTests
{
    [Fact]
    public async Task Chat_text_test_uses_injected_client_and_records_http_success()
    {
        var resolver = new FakeResolver((_, _) => Json(HttpStatusCode.OK, ChatResponse("hello")));
        var ledger = new InMemoryUsageLedger();
        var service = Service(resolver, ledger);

        var results = await service.RunAsync(Provider(), Model(), [TestCapabilityKeys.Text], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Text].Status);
        Assert.Equal("/v1/chat/completions", resolver.LastPath);
        var entry = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(200, entry.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Succeeded, entry.FinalStatus);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task Http_errors_are_inconclusive_and_do_not_echo_error_body(int status)
    {
        const string secretMarker = "fake-token-should-not-be-saved";
        var resolver = new FakeResolver((_, _) => Json((HttpStatusCode)status, "{\"error\":{\"message\":\"" + secretMarker + "\"}}"));
        var service = Service(resolver);

        var results = await service.RunAsync(Provider(), Model(), [TestCapabilityKeys.Text], CancellationToken.None);
        var result = results[TestCapabilityKeys.Text];

        Assert.Equal(TestStatus.Inconclusive, result.Status);
        Assert.Contains("transport", result.MetricJson, StringComparison.Ordinal);
        Assert.Contains(status.ToString(), result.MetricJson, StringComparison.Ordinal);
        Assert.DoesNotContain(secretMarker, result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(secretMarker, result.MetricJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tool_probe_passes_only_for_a_valid_tool_call()
    {
        var body = "{\"choices\":[{\"message\":{\"tool_calls\":[{\"function\":{\"name\":\"lookup_test_value\",\"arguments\":\"{\\\"code\\\":\\\"42\\\"}\"}}]}}]}";
        var resolver = new FakeResolver((_, _) => Json(HttpStatusCode.OK, body));
        var results = await Service(resolver).RunAsync(Provider(), Model(), [TestCapabilityKeys.ToolCalling], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.ToolCalling].Status);
        Assert.Equal("/v1/chat/completions", resolver.LastPath);
    }

    [Fact]
    public async Task Vision_probe_uses_chat_completions_and_keeps_validated_success()
    {
        var resolver = new FakeResolver((_, _) => Json(HttpStatusCode.OK, ChatResponse("BLUE_CIRCLE_RED_TRIANGLE")));
        var model = Model(protocol: UpstreamProtocol.ChatCompletions);
        var results = await Service(resolver).RunAsync(Provider(), model, [TestCapabilityKeys.Vision], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
        Assert.Equal("/v1/chat/completions", resolver.LastPath);
    }

    [Fact]
    public async Task Failed_request_does_not_reuse_previous_usage_or_claim_success()
    {
        var replies = new Queue<HttpResponseMessage>([
            Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"ok\"}}],\"usage\":{\"prompt_tokens\":13,\"completion_tokens\":2,\"total_tokens\":15}}"),
            Json(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"fake-token-should-not-be-saved\"}}")
        ]);
        var resolver = new FakeResolver((_, _) => replies.Dequeue());
        var ledger = new InMemoryUsageLedger();
        var service = Service(resolver, ledger);

        await service.RunAsync(Provider(), Model(), [TestCapabilityKeys.Text], CancellationToken.None);
        var failed = await service.RunAsync(Provider(), Model(), [TestCapabilityKeys.Text], CancellationToken.None);
        var records = await ledger.GetRecentAsync();

        Assert.Equal(TestStatus.Inconclusive, failed[TestCapabilityKeys.Text].Status);
        var success = Assert.Single(records, static record => record.FinalStatusCode == 200);
        var failure = Assert.Single(records, static record => record.FinalStatusCode == 400);
        Assert.Equal(15, success.Attempts[0].Tokens.TotalTokens);
        Assert.Null(failure.Attempts[0].Tokens.TotalTokens);
        Assert.Equal(LogicalRequestStatus.Failed, failure.FinalStatus);
    }

    [Fact]
    public async Task Tls_failure_is_inconclusive_and_reports_a_safe_transport_category()
    {
        var resolver = new FakeResolver((_, _) => throw new HttpRequestException(
            HttpRequestError.SecureConnectionError,
            "private failure details",
            new IOException("secret inner detail")));
        var results = await Service(resolver).RunAsync(Provider(), Model(), [TestCapabilityKeys.Text], CancellationToken.None);

        var result = results[TestCapabilityKeys.Text];
        Assert.Equal(TestStatus.Inconclusive, result.Status);
        Assert.Contains("tls", result.MetricJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret inner detail", result.MetricJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private failure details", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_is_inconclusive_and_does_not_report_an_http_response()
    {
        var resolver = new FakeResolver((_, _) => throw new TaskCanceledException());
        var ledger = new InMemoryUsageLedger();
        var results = await Service(resolver, ledger).RunAsync(Provider(), Model(), [TestCapabilityKeys.Text], CancellationToken.None);

        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Text].Status);
        Assert.Contains("timeout", results[TestCapabilityKeys.Text].MetricJson, StringComparison.OrdinalIgnoreCase);
        var entry = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(0, entry.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, entry.FinalStatus);
        Assert.NotNull(entry.Attempts[0].FailureReason);
    }

    [Fact]
    public async Task Caller_cancellation_is_recorded_as_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var resolver = new FakeResolver((_, _) =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        var ledger = new InMemoryUsageLedger();

        var results = await Service(resolver, ledger).RunAsync(Provider(), Model(), [TestCapabilityKeys.Text], cancellation.Token);
        var entry = Assert.Single(await ledger.GetRecentAsync());

        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Text].Status);
        Assert.Equal("cancelled", Assert.Single(entry.Attempts).FailureReason);
        Assert.Equal(LogicalRequestStatus.Cancelled, entry.FinalStatus);
    }

    [Fact]
    public async Task Concurrent_runs_keep_usage_bound_to_each_model()
    {
        var bothRequestsArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        var resolver = new FakeResolver((request, _) =>
        {
            var payload = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (Interlocked.Increment(ref arrivals) == 2)
            {
                bothRequestsArrived.TrySetResult();
            }
            Assert.True(bothRequestsArrived.Task.Wait(TimeSpan.FromSeconds(5)));
            var total = payload.Contains("model-a", StringComparison.Ordinal) ? 101 : 202;
            var input = total - 1;
            return Json(HttpStatusCode.OK, $"{{\"choices\":[{{\"message\":{{\"content\":\"ok\"}}}}],\"usage\":{{\"prompt_tokens\":{input},\"completion_tokens\":1,\"total_tokens\":{total}}}}}");
        });
        var ledger = new InMemoryUsageLedger();
        var service = Service(resolver, ledger);

        var runA = Task.Run(() => service.RunAsync(Provider(), Model("model-a"), [TestCapabilityKeys.Text], CancellationToken.None));
        var runB = Task.Run(() => service.RunAsync(Provider(), Model("model-b"), [TestCapabilityKeys.Text], CancellationToken.None));
        await Task.WhenAll(runA, runB);

        var records = await ledger.GetRecentAsync();
        var a = Assert.Single(records, static record => record.PublicModelId.EndsWith("/model-a", StringComparison.Ordinal));
        var b = Assert.Single(records, static record => record.PublicModelId.EndsWith("/model-b", StringComparison.Ordinal));
        Assert.Equal(101, a.Attempts[0].Tokens.TotalTokens);
        Assert.Equal(202, b.Attempts[0].Tokens.TotalTokens);
    }

    [Fact]
    public async Task Token_speed_reuses_ttft_samples_without_an_extra_ledger_record()
    {
        var resolver = new FakeResolver((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"hello world\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        });
        var ledger = new InMemoryUsageLedger();

        var results = await Service(resolver, ledger).RunAsync(
            Provider(),
            Model(),
            [TestCapabilityKeys.Ttft, TestCapabilityKeys.TokenSpeed],
            CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Ttft].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.TokenSpeed].Status);
        Assert.Single(await ledger.GetRecentAsync());
    }

    private static ModelTestService Service(FakeResolver resolver, IUsageLedger? ledger = null)
        => new(new TestConcurrencyGate(), new Credentials(), ledger, resolver);

    private static Provider Provider()
        => new("commandcode-test", "CommandCode", "https://api.commandcode.ai/v1", ProviderKind.CommandCodeApiKey);

    private static ProviderModel Model(string modelId = "inclusionai/ling-3.1-flash:free", UpstreamProtocol? protocol = null)
        => new("ling-test-" + modelId, "commandcode-test", modelId, protocolOverride: protocol);

    private static string ChatResponse(string content)
        => "{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}]}";

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Credentials : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "test-key";
    }

    private sealed class FakeResolver : IProviderHttpClientResolver
    {
        private readonly HttpClient _client;
        public string? LastPath { get; private set; }

        public FakeResolver(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder)
        {
            _client = new HttpClient(new CallbackHandler((request, cancellationToken) =>
            {
                LastPath = request.RequestUri?.AbsolutePath;
                return Task.FromResult(responder(request, cancellationToken));
            }));
        }

        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose) => new(_client);
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => callback(request, cancellationToken);
    }
}
