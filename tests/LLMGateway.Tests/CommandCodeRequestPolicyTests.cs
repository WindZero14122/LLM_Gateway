using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class CommandCodeRequestPolicyTests
{
    [Fact]
    public void NormalizeResponsesRequest_RemovesStoreAndAdaptsDeepSeekInput()
    {
        const string json = """
            {"store":true,"tool_choice":{"type":"function","name":"run"},"input":[
              {"type":"message","role":"user","content":"question"},
              {"type":"function_call_output","call_id":"call-1","output":"done"},
              {"type":"message","role":"system","content":"first"},
              {"type":"message","role":"developer","content":"second"},
              {"type":"message","role":"system","content":"third"}]}
            """;

        using var normalized = JsonDocument.Parse(CommandCodeRequestPolicy.NormalizeResponsesRequest(json, "deepseek/deepseek-v4.1-flash"));
        var root = normalized.RootElement;
        Assert.False(root.TryGetProperty("store", out _));
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        var input = root.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("first", input[0].GetProperty("content").GetString());
        Assert.Equal("second", input[1].GetProperty("content").GetString());
        Assert.Equal("third", input[2].GetProperty("content").GetString());
        Assert.All(input.Take(3), item => Assert.Equal("system", item.GetProperty("role").GetString()));
        Assert.Equal("user", input[3].GetProperty("role").GetString());
        Assert.Equal("function_call_output", input[4].GetProperty("type").GetString());
    }

    [Fact]
    public void NormalizeResponsesRequest_DowngradesForcedToolChoice()
    {
        const string json = """{"tool_choice":"required","input":[]}""";
        using var normalized = JsonDocument.Parse(CommandCodeRequestPolicy.NormalizeResponsesRequest(json));
        Assert.Equal("auto", normalized.RootElement.GetProperty("tool_choice").GetString());
    }

    [Theory]
    [InlineData("{\"type\":\"invalid_request_error\",\"code\":\"\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}")]
    [InlineData("{\"error\":{\"type\":\"invalid_request_error\",\"code\":null,\"message\":\"invalid request error trace_id: 6550DEA8E1455E262210F5BD6F6F53A6\"}}")]
    public void IsRetryableError_RecognizesExactTransientEnvelope(string body)
    {
        Assert.True(CommandCodeRequestPolicy.IsRetryableError(400, body, "deepseek/deepseek-v4.1-flash", out var traceId));
        Assert.Equal("6550DEA8E1455E262210F5BD6F6F53A6", traceId, ignoreCase: true);
    }

    [Theory]
    [InlineData(400, "another/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"code\":\"\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}")]
    [InlineData(422, "deepseek/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"code\":\"\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}")]
    [InlineData(400, "deepseek/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"code\":\"bad_parameter\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}")]
    [InlineData(400, "deepseek/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}")]
    [InlineData(400, "deepseek/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"code\":\"\",\"message\":\"Invalid input field 'tools' trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}")]
    [InlineData(400, "deepseek/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"code\":\"\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a\"}")]
    public void IsRetryableError_RejectsOtherErrors(int status, string model, string body)
    {
        Assert.False(CommandCodeRequestPolicy.IsRetryableError(status, body, model, out var traceId));
        Assert.Null(traceId);
    }

    [Fact]
    public async Task UpstreamClient_RetriesResponseEndedThenReturnsSuccessAndCollectsAttempts()
    {
        var count = 0;
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
        {
            count++;
            if (count == 1)
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "Response ended prematurely.");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }));
        var collector = new UpstreamAttemptCollector();
        var sut = new OpenAiCompatibleUpstreamClient(httpClient);

        using var response = await sut.SendAsync(CreateRequest(collector));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(2, count);
        Assert.Collection(collector.Attempts,
            attempt => { Assert.Equal(1, attempt.AttemptIndex); Assert.Equal(0, attempt.StatusCode); Assert.Equal("ResponseEnded", attempt.FailureReason); },
            attempt => { Assert.Equal(2, attempt.AttemptIndex); Assert.Equal(200, attempt.StatusCode); Assert.Null(attempt.FailureReason); });
    }

    [Fact]
    public async Task UpstreamClient_RetriesTransient400ThenReturnsSuccessAndCollectsAttempts()
    {
        var count = 0;
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
        {
            count++;
            return Task.FromResult(count == 1
                ? ErrorResponse()
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }));
        var collector = new UpstreamAttemptCollector();
        var sut = new OpenAiCompatibleUpstreamClient(httpClient);

        using var response = await sut.SendAsync(CreateRequest(collector));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(2, count);
        Assert.Collection(collector.Attempts,
            attempt => { Assert.Equal(1, attempt.AttemptIndex); Assert.Equal(400, attempt.StatusCode); Assert.NotNull(attempt.TraceId); },
            attempt => { Assert.Equal(2, attempt.AttemptIndex); Assert.Equal(200, attempt.StatusCode); Assert.Null(attempt.TraceId); });
    }

    [Fact]
    public async Task UpstreamClient_RetriesResponseEndedForNonDeepSeekCommandCodeModel()
    {
        var count = 0;
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
        {
            count++;
            if (count == 1)
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "Response ended prematurely.");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }));
        var collector = new UpstreamAttemptCollector();
        var sut = new OpenAiCompatibleUpstreamClient(httpClient);

        using var response = await sut.SendAsync(CreateRequest(collector, "stealth/glyph-cluster:free"));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(2, count);
        Assert.Collection(collector.Attempts,
            attempt => { Assert.Equal(1, attempt.AttemptIndex); Assert.Equal(0, attempt.StatusCode); Assert.Equal("ResponseEnded", attempt.FailureReason); },
            attempt => { Assert.Equal(2, attempt.AttemptIndex); Assert.Equal(200, attempt.StatusCode); Assert.Null(attempt.FailureReason); });
    }

    [Fact]
    public async Task UpstreamClient_DoesNotRetryTransient400ForNonDeepSeekCommandCodeModel()
    {
        var count = 0;
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
        {
            count++;
            return Task.FromResult(ErrorResponse());
        }));
        var collector = new UpstreamAttemptCollector();
        var sut = new OpenAiCompatibleUpstreamClient(httpClient);

        using var response = await sut.SendAsync(CreateRequest(collector, "stealth/glyph-cluster:free"));

        Assert.Equal(400, response.StatusCode);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task UpstreamClient_StopsAfterThreeSendsAndPreservesFinalErrorBody()
    {
        var count = 0;
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
        {
            count++;
            return Task.FromResult(ErrorResponse("\"diagnostic\":\"last response remains readable\""));
        }));
        var collector = new UpstreamAttemptCollector();
        var sut = new OpenAiCompatibleUpstreamClient(httpClient);

        using var response = await sut.SendAsync(CreateRequest(collector));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(400, response.StatusCode);
        Assert.Equal(3, count);
        Assert.Contains("last response remains readable", body, StringComparison.Ordinal);
        Assert.Equal(3, collector.Attempts.Count);
        Assert.Equal(3, collector.Attempts[^1].AttemptIndex);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task UpstreamClient_DoesNotRetryWhenRetryIsDisabledOrErrorBodyExceedsInspectionLimit()
    {
        foreach (var oversized in new[] { false, true })
        {
            var count = 0;
            using var httpClient = new HttpClient(new StubHandler((_, _) =>
            {
                count++;
                var suffix = oversized ? "\"diagnostic\":\"" + new string('x', CommandCodeRequestPolicy.MaxErrorInspectBytes + 100) + "\"" : string.Empty;
                return Task.FromResult(ErrorResponse(suffix));
            }));
            var context = new UpstreamExecutionContext(
                ProviderKind.CommandCodeApiKey,
                "https://api.commandcode.ai/provider/v1",
                "deepseek/deepseek-v4.1-flash",
                UpstreamProtocol.Responses,
                AllowRetry: true);
            using var response = await new OpenAiCompatibleUpstreamClient(httpClient)
                .SendAsync(new UpstreamRequest(new Uri("https://api.commandcode.ai/provider/v1/responses"), "key", "{}", false, ExecutionContext: context));

            Assert.Equal(oversized ? 1 : 3, count);
        }
    }

    private static UpstreamRequest CreateRequest(UpstreamAttemptCollector collector, string upstreamModelId = "deepseek/deepseek-v4.1-flash")
        => new(
            new Uri("https://api.commandcode.ai/provider/v1/responses"),
            "test-key",
            """{"store":true,"tool_choice":"required","input":[{"type":"message","role":"developer","content":"x"}]}""",
            false,
            ExecutionContext: new UpstreamExecutionContext(
                ProviderKind.CommandCodeApiKey,
                "https://api.commandcode.ai/provider/v1",
                upstreamModelId,
                UpstreamProtocol.Responses,
                AttemptCollector: collector));

    private static HttpResponseMessage ErrorResponse(string suffix = "")
        => new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"error\":{\"type\":\"invalid_request_error\",\"code\":\"\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}" +
                (suffix.Length == 0 ? "}" : "," + suffix + "}"),
                Encoding.UTF8,
                "application/json")
        };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }
}
