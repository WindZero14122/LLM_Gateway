using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class SenseNovaResponsesRoutingTests : IAsyncLifetime
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "llm-gateway-sensenova-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _upstreamBodies = [];
    private WebApplication _upstream = null!;
    private WebApplication _gateway = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var upstreamBuilder = WebApplication.CreateBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        upstreamBuilder.Logging.ClearProviders();
        _upstream = upstreamBuilder.Build();
        _upstream.MapPost("/v1/responses", async (HttpContext context) =>
        {
            Assert.Equal("Bearer provider-secret", context.Request.Headers.Authorization.ToString());
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            _upstreamBodies.Add(body);
            using var request = JsonDocument.Parse(body);
            if (request.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
            {
                return Results.Text("""
                    event: response.output_text.delta
                    data: {"type":"response.output_text.delta","delta":"hello","output_index":0,"content_index":0}

                    event: response.completed
                    data: {"type":"response.completed","response":{"id":"resp_sensenova_stream","object":"response","status":"completed","error":null,"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}}

                    """, "text/event-stream");
            }
            var responseBody = request.RootElement.TryGetProperty("tools", out _)
                ? """
                  {"id":"resp_sensenova_tool","object":"response","status":"completed","model":"glm-5.2","error":null,"output":[{"type":"function_call","id":"fc_sensenova_1","call_id":"call_sensenova_1","name":"lookup_test_value","arguments":"{\"code\":\"42\"}"}],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}
                  """
                : request.RootElement.GetProperty("input").ToString().Contains("input_image", StringComparison.Ordinal)
                ? """
                  {"id":"resp_sensenova_vision","object":"response","status":"completed","model":"glm-5.2","error":null,"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"BLUE_CIRCLE_RED_TRIANGLE"}]}],"usage":{"input_tokens":88,"output_tokens":17,"total_tokens":105}}
                  """
                : """
                  {"id":"resp_sensenova_1","object":"response","status":"completed","model":"glm-5.2","error":null,"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hello"}]}],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}
                  """;
            return Results.Text(responseBody, "application/json");
        });
        await _upstream.StartAsync();

        var directories = new LocalAppDataDirectoryProvider("LLMGateway", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "test-key", "Desktop", LocalApiKey.ComputeSecretHash("sk-local-sensenova"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "sensenova", "商汤日日新", _upstream.Urls.First() + "/v1",
            new WindowsDpapiSecretProtector().Protect("provider-secret"), true, 0,
            Kind: ProviderKind.SenseNovaResponsesApiKey,
            Protocol: UpstreamProtocol.ChatCompletions));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "sensenova-model", "sensenova", "glm-5.2", "GLM 5.2",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.ToolCalling)),
            true, 0, Protocol: UpstreamProtocol.ChatCompletions));

        _gateway = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        await _gateway.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_gateway.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_gateway is not null)
        {
            await _gateway.StopAsync();
            await _gateway.DisposeAsync();
        }
        if (_upstream is not null)
        {
            await _upstream.StopAsync();
            await _upstream.DisposeAsync();
        }
        try { Directory.Delete(_temporaryRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task Chat_downstream_uses_responses_upstream_even_when_old_model_override_is_chat()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""
                {"model":"商汤日日新/GLM 5.2","messages":[{"role":"user","content":"hi"}],"stream":false}
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-sensenova");

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        Assert.Contains("hello", body, StringComparison.Ordinal);
        using var upstream = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.Equal("glm-5.2", upstream.RootElement.GetProperty("model").GetString());
        Assert.True(upstream.RootElement.TryGetProperty("input", out _));
        Assert.False(upstream.RootElement.TryGetProperty("messages", out _));
    }

    [Fact]
    public async Task Chat_downstream_converts_responses_function_call_with_null_error()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""
                {"model":"商汤日日新/GLM 5.2","messages":[{"role":"user","content":"lookup 42"}],"tools":[{"type":"function","function":{"name":"lookup_test_value","parameters":{"type":"object"}}}],"stream":false}
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-sensenova");

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var chat = JsonDocument.Parse(body);
        var choice = chat.RootElement.GetProperty("choices")[0];
        var call = choice.GetProperty("message").GetProperty("tool_calls")[0];
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        Assert.Equal("lookup_test_value", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Contains("42", call.GetProperty("function").GetProperty("arguments").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_text_test_accepts_responses_success_with_null_error()
    {
        var provider = new Provider("sensenova-test", "商汤日日新", _upstream.Urls.First() + "/v1", ProviderKind.SenseNovaResponsesApiKey);
        var model = new ProviderModel("sensenova-test-model", provider.Id, "glm-5.2");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [TestCapabilityKeys.Text], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Text].Status);
        Assert.Contains("文本生成正常", results[TestCapabilityKeys.Text].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_tool_test_accepts_responses_function_call_with_null_error()
    {
        var provider = new Provider("sensenova-test", "商汤日日新", _upstream.Urls.First() + "/v1", ProviderKind.SenseNovaResponsesApiKey);
        var model = new ProviderModel("sensenova-test-model", provider.Id, "glm-5.2");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [TestCapabilityKeys.ToolCalling], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.ToolCalling].Status);
        Assert.Contains("lookup_test_value", results[TestCapabilityKeys.ToolCalling].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_vision_test_accepts_responses_success_with_null_error()
    {
        var provider = new Provider("sensenova-test", "商汤日日新", _upstream.Urls.First() + "/v1", ProviderKind.SenseNovaResponsesApiKey);
        var model = new ProviderModel("sensenova-test-model", provider.Id, "glm-5.2");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [TestCapabilityKeys.Vision], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
        Assert.Contains("识别出蓝色圆形和红色三角形", results[TestCapabilityKeys.Vision].Detail, StringComparison.Ordinal);
        using var upstream = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.Contains("input_image", upstream.RootElement.GetProperty("input").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Responses_continuation_replays_history_instead_of_forwarding_previous_response_id()
    {
        async Task<HttpResponseMessage> PostAsync(string payload)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-sensenova");
            return await _client.SendAsync(request);
        }

        using var first = await PostAsync("""
            {"model":"商汤日日新/GLM 5.2","input":"hi","stream":false}
            """);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var next = await PostAsync("""
            {"model":"商汤日日新/GLM 5.2","previous_response_id":"resp_sensenova_1","input":"next","stream":false}
            """);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);

        Assert.Equal(2, _upstreamBodies.Count);
        using var replayed = JsonDocument.Parse(_upstreamBodies[1]);
        Assert.False(replayed.RootElement.TryGetProperty("previous_response_id", out _));
        var history = replayed.RootElement.GetProperty("input");
        Assert.Equal(JsonValueKind.Array, history.ValueKind);
        Assert.True(history.GetArrayLength() >= 3);
    }

    [Fact]
    public async Task Streaming_chat_downstream_receives_converted_chat_chunks()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""
                {"model":"商汤日日新/GLM 5.2","messages":[{"role":"user","content":"hi"}],"stream":true}
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-sensenova");

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("hello", body, StringComparison.Ordinal);
        Assert.Contains("[DONE]", body, StringComparison.Ordinal);
        using var upstream = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.True(upstream.RootElement.GetProperty("stream").GetBoolean());
    }

    private sealed class FixedCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "provider-secret";
    }
}
