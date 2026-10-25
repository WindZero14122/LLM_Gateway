using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class CommandCodeRequestPolicyTests
{
    [Fact]
    public void Retry_delays_cover_the_configured_retry_budget()
    {
        for (var retryIndex = 0; retryIndex < CommandCodeRequestPolicy.MaxRetries; retryIndex++)
        {
            Assert.True(CommandCodeRequestPolicy.GetRetryDelay(retryIndex) > TimeSpan.Zero);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CommandCodeRequestPolicy.GetRetryDelay(CommandCodeRequestPolicy.MaxRetries));
    }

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

    [Fact]
    public void NormalizeResponsesRequest_RemovesCodexToolSearchHistoryForDeepSeek()
    {
        const string json = """
            {
              "reasoning":{"effort":"high","summary":"auto"},
              "input":[
                {"type":"message","role":"user","content":"find tools"},
                {"type":"tool_search_call","call_id":"search-1","arguments":{"query":"mcp"}},
                {"type":"tool_search_output","call_id":"search-1","tools":[]},
                {"type":"message","role":"assistant","content":"found"}
              ]
            }
            """;

        using var normalized = JsonDocument.Parse(CommandCodeRequestPolicy.NormalizeResponsesRequest(
            json, "deepseek/deepseek-v4.1-flash"));
        var root = normalized.RootElement;
        Assert.Equal("high", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(root.GetProperty("reasoning").TryGetProperty("summary", out _));
        Assert.DoesNotContain(root.GetProperty("input").EnumerateArray(),
            static item => item.TryGetProperty("type", out var type) &&
                           type.GetString() is "tool_search_call" or "tool_search_output");
        Assert.Equal(2, root.GetProperty("input").GetArrayLength());
    }

    [Fact]
    public void NormalizeResponsesRequest_LeavesReasoningSummaryForOtherModels()
    {
        const string json = """{"reasoning":{"effort":"high","summary":"auto"},"input":[]}""";

        Assert.Equal(json, CommandCodeRequestPolicy.NormalizeResponsesRequest(json, "other/model"));
    }

    [Theory]
    [InlineData("deepseek/deepseek-v4.1-flash")]
    [InlineData("DeepSeek/DeepSeek-V4.1-Flash")]
    [InlineData("deepseek-v4.1-flash")]
    public void NormalizeResponsesRequest_RemovesReasoningSummaryForDeepSeekAliases(string modelId)
    {
        const string json = """{"reasoning":{"effort":"high","summary":"auto"}}""";

        using var normalized = JsonDocument.Parse(
            CommandCodeRequestPolicy.NormalizeResponsesRequest(json, modelId));
        Assert.False(normalized.RootElement.GetProperty("reasoning").TryGetProperty("summary", out _));
    }

    [Fact]
    public void NormalizeResponsesRequest_LeavesReasoningSummaryForLookalikeProvider()
    {
        const string json = """{"reasoning":{"effort":"high","summary":"auto"}}""";

        Assert.Equal(json, CommandCodeRequestPolicy.NormalizeResponsesRequest(
            json, "another/deepseek-v4.1-flash"));
    }

    [Theory]
    [InlineData("function_call_output")]
    [InlineData("custom_tool_call_output")]
    public void RequiresPostToolContinuation_RecognizesFinalToolOutputForExactModel(string type)
    {
        var json = $$"""{"input":[{"type":"function_call","call_id":"call-1"},{"type":"{{type}}","call_id":"call-1","output":"done"}]}""";

        Assert.True(CommandCodeRequestPolicy.RequiresPostToolContinuation(
            json, "deepseek/deepseek-v4.1-flash"));
    }

    [Fact]
    public void RequiresPostToolContinuation_IgnoresTrailingItemsThatCommandCodeRemoves()
    {
        const string json = """
            {"input":[
              {"type":"function_call","call_id":"call-1"},
              {"type":"function_call_output","call_id":"call-1","output":"done"},
              {"type":"tool_search_output","call_id":"search-1","tools":[]}
            ]}
            """;

        Assert.True(CommandCodeRequestPolicy.RequiresPostToolContinuation(
            json, "deepseek/deepseek-v4.1-flash"));
    }

    [Theory]
    [InlineData("another/deepseek-v4.1-flash")]
    [InlineData("other/model")]
    public void RequiresPostToolContinuation_LeavesLookalikeModelsUntouched(string model)
    {
        const string json = """{"input":[{"type":"function_call_output","call_id":"call-1","output":"done"}]}""";

        Assert.False(CommandCodeRequestPolicy.RequiresPostToolContinuation(json, model));
    }

    [Theory]
    [InlineData("""{"input":[{"type":"function_call_output","call_id":"call-1","output":"done"},{"type":"message","role":"user","content":"new task"}]}""")]
    [InlineData("""{"input":"continue"}""")]
    [InlineData("""{"input":[]}""")]
    [InlineData("""{"input":[null,{"type":"message","role":"user","content":"new task"}]}""")]
    public void RequiresPostToolContinuation_RequiresLastVisibleInputItemToBeToolOutput(string json)
    {
        Assert.False(CommandCodeRequestPolicy.RequiresPostToolContinuation(
            json, "DeepSeek/DeepSeek-V4.1-Flash"));
    }

    [Fact]
    public void RequiresPostToolContinuation_FailsOpenForMalformedJson()
    {
        Assert.False(CommandCodeRequestPolicy.RequiresPostToolContinuation(
            """{"input":""", "deepseek-v4.1-flash"));
    }

    [Theory]
    [InlineData("{\"type\":\"invalid_request_error\",\"code\":\"\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}")]
    [InlineData("{\"error\":{\"type\":\"invalid_request_error\",\"code\":null,\"message\":\"invalid request error trace_id: 6550DEA8E1455E262210F5BD6F6F53A6\"}}")]
    [InlineData("{\"type\":\"invalid_request_error\",\"message\":\"{\\\"type\\\":\\\"invalid_request_error\\\",\\\"code\\\":\\\"\\\",\\\"message\\\":\\\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\\\"}\\n\"}")]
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
    [InlineData(400, "deepseek/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"message\":\"{\\\"type\\\":\\\"invalid_request_error\\\",\\\"message\\\":\\\"Invalid input field 'tools' trace_id: 6550dea8e1455e262210f5bd6f6f53a6\\\"}\\n\"}")]
    [InlineData(400, "deepseek/deepseek-v4.1-flash", "{\"type\":\"invalid_request_error\",\"message\":\"{\\\"type\\\":\\\"invalid_request_error\\\",\\\"code\\\":\\\"\\\",\\\"message\\\":\\\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\\\"}\",\"error\":{\"type\":\"server_error\",\"message\":\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\"}}")]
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
    public async Task UpstreamClient_RetriesWrappedTransient400ThenReturnsSuccess()
    {
        var count = 0;
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
        {
            count++;
            return Task.FromResult(count == 1
                ? WrappedErrorResponse()
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }));
        var collector = new UpstreamAttemptCollector();
        var sut = new OpenAiCompatibleUpstreamClient(httpClient);

        using var response = await sut.SendAsync(CreateRequest(collector));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(2, count);
        Assert.Equal("invalid_request_error_transient", collector.Attempts[0].FailureReason);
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
        Assert.Equal(5, count);
        Assert.Contains("last response remains readable", body, StringComparison.Ordinal);
        Assert.Equal(5, collector.Attempts.Count);
        Assert.Equal(5, collector.Attempts[^1].AttemptIndex);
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

            Assert.Equal(oversized ? 1 : 5, count);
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

    private static HttpResponseMessage WrappedErrorResponse()
        => new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"type\":\"invalid_request_error\",\"message\":\"{\\\"type\\\":\\\"invalid_request_error\\\",\\\"code\\\":\\\"\\\",\\\"message\\\":\\\"invalid request error trace_id: 6550dea8e1455e262210f5bd6f6f53a6\\\"}\\n\"}",
                Encoding.UTF8,
                "application/json")
        };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }
}
