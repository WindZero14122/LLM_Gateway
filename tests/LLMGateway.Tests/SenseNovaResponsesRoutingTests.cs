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
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class SenseNovaResponsesRoutingTests : IAsyncLifetime
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "llm-gateway-sensenova-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _upstreamBodies = [];
    private readonly List<string> _upstreamPaths = [];
    private HttpStatusCode _upstreamStatusCode = HttpStatusCode.OK;
    private string? _rateLimitErrorCode;
    private string? _rateLimitBodyOverride;
    private bool _truncateVisionResponse;
    private bool _rejectCodexPrivateInputMetadata;
    private TimeSpan _upstreamDelay = TimeSpan.Zero;
    private WebApplication _upstream = null!;
    private WebApplication _gateway = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var upstreamBuilder = WebApplication.CreateBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        upstreamBuilder.Logging.ClearProviders();
        _upstream = upstreamBuilder.Build();
        _upstream.MapPost("/v1/responses", (Delegate)((HttpContext context) => HandleUpstreamRequestAsync(context, responsesProtocol: true)));
        _upstream.MapPost("/v1/chat/completions", (Delegate)((HttpContext context) => HandleUpstreamRequestAsync(context, responsesProtocol: false)));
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
    public async Task Disabled_provider_can_be_tested_but_public_routing_remains_off()
    {
        var provider = await DisableSenseNovaAsync();
        var model = new ProviderModel("sensenova-model", provider.Id, "glm-5.2");
        var validator = _gateway.Services.GetRequiredService<StoredProviderCredentialDispatchValidator>();
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver(),
            credentialDispatchValidator: validator);

        var repository = _gateway.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        var revision = Assert.Single((await repository.LoadAsync()).Providers).CredentialRevision;
        var results = await service.RunAsync(provider, model,
            [TestCapabilityKeys.Text, TestCapabilityKeys.ToolCalling, TestCapabilityKeys.Vision], CancellationToken.None, revision);
        Assert.All(results.Values, result => Assert.Equal(TestStatus.Passed, result.Status));
        Assert.Equal(3, _upstreamPaths.Count);
        Assert.All(_upstreamPaths, path => Assert.Equal("/v1/responses", path));

        Assert.Equal("provider_credential_unavailable", await validator.ValidateAsync(
            provider.Kind, provider.Id, null, "provider-secret", provider.BaseUrl, provider.Protocol, null));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""
                {"model":"商汤日日新/GLM 5.2","messages":[{"role":"user","content":"hi"}],"stream":false}
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-sensenova");
        using var publicResponse = await _client.SendAsync(request);
        Assert.False(publicResponse.IsSuccessStatusCode);
        Assert.Equal(3, _upstreamPaths.Count);
        Assert.False(Assert.Single((await repository.LoadAsync()).Providers).Enabled);
    }

    [Theory]
    [InlineData(true, "provider-secret", null, false)]
    [InlineData(false, "stale-provider-secret", null, false)]
    [InlineData(false, "provider-secret", "other-provider-credential", false)]
    [InlineData(false, "provider-secret", null, true)]
    public async Task Manual_test_still_rejects_stale_enabled_snapshot_or_invalid_key(
        bool snapshotEnabled, string apiKey, string? credentialId, bool staleRevision)
    {
        var disabled = await DisableSenseNovaAsync();
        var provider = new Provider(disabled.Id, disabled.Name, disabled.BaseUrl, disabled.Kind,
            isEnabled: snapshotEnabled, protocol: disabled.Protocol);
        var validator = _gateway.Services.GetRequiredService<StoredProviderCredentialDispatchValidator>();
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver(apiKey),
            providerCredentialId: credentialId, credentialDispatchValidator: validator);
        var model = new ProviderModel("sensenova-model", provider.Id, "glm-5.2");

        var repository = _gateway.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        var revision = Assert.Single((await repository.LoadAsync()).Providers).CredentialRevision;
        var results = await service.RunAsync(provider, model,
            [TestCapabilityKeys.Text, TestCapabilityKeys.Ttft], CancellationToken.None,
            staleRevision ? revision + 1 : revision);
        Assert.All(results.Values, result => Assert.NotEqual(TestStatus.Passed, result.Status));
        Assert.Null(results[TestCapabilityKeys.Text].RawRequest);
        Assert.Empty(_upstreamPaths);
    }

    private async Task<Provider> DisableSenseNovaAsync()
    {
        var repository = _gateway.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        var stored = Assert.Single((await repository.LoadAsync()).Providers);
        await repository.UpsertProviderAsync(stored with { Enabled = false });
        await _gateway.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        return new Provider(stored.Id, stored.Name, stored.BaseUrl, stored.Kind, isEnabled: false,
            protocol: stored.Protocol);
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
        Assert.Contains("\"input\"", results[TestCapabilityKeys.Text].RawRequest, StringComparison.Ordinal);
        Assert.DoesNotContain("\"messages\"", results[TestCapabilityKeys.Text].RawRequest, StringComparison.Ordinal);
        Assert.Contains("output_text", results[TestCapabilityKeys.Text].RawResponse, StringComparison.Ordinal);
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
        Assert.False(upstream.RootElement.TryGetProperty("max_output_tokens", out _));
    }

    [Fact]
    public async Task Model_vision_test_does_not_impose_budget_for_model_responses_override()
    {
        var provider = new Provider("compatible-test", "Compatible", _upstream.Urls.First() + "/v1",
            ProviderKind.OpenAiCompatibleApiKey, protocol: UpstreamProtocol.ChatCompletions);
        var model = new ProviderModel("compatible-model", provider.Id, "glm-5.2",
            protocolOverride: UpstreamProtocol.Responses);
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [TestCapabilityKeys.Vision], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
        Assert.Equal("/v1/responses", Assert.Single(_upstreamPaths));
        using var upstream = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.False(upstream.RootElement.TryGetProperty("max_output_tokens", out _));
    }

    [Fact]
    public async Task Model_vision_test_does_not_impose_token_budget_for_chat_upstream()
    {
        var provider = new Provider("compatible-test", "Compatible", _upstream.Urls.First() + "/v1",
            ProviderKind.OpenAiCompatibleApiKey, protocol: UpstreamProtocol.ChatCompletions);
        var model = new ProviderModel("compatible-model", provider.Id, "glm-5.2");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [TestCapabilityKeys.Vision], CancellationToken.None);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
        Assert.Equal("/v1/chat/completions", Assert.Single(_upstreamPaths));
        using var upstream = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.False(upstream.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Truncated_vision_response_is_inconclusive_instead_of_claiming_image_support(bool responsesProtocol)
    {
        _truncateVisionResponse = true;
        var provider = new Provider("sensenova-test", "商汤日日新", _upstream.Urls.First() + "/v1",
            responsesProtocol ? ProviderKind.SenseNovaResponsesApiKey : ProviderKind.OpenAiCompatibleApiKey);
        var model = new ProviderModel("sensenova-test-model", provider.Id, "glm-5.2");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [TestCapabilityKeys.Vision], CancellationToken.None);

        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Vision].Status);
        Assert.Contains("截断", results[TestCapabilityKeys.Vision].Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(TestCapabilityKeys.Text, "RateLimitExceeded.EndpointTPMExceeded", "TPM")]
    [InlineData(TestCapabilityKeys.Streaming, "RateLimitExceeded.EndpointRPMExceeded", "RPM")]
    [InlineData(TestCapabilityKeys.ToolCalling, "RateLimitExceeded.EndpointTPMExceeded", "TPM")]
    [InlineData(TestCapabilityKeys.Vision, "RateLimitExceeded.EndpointRPMExceeded", "RPM")]
    public async Task Basic_model_tests_treat_429_as_inconclusive_without_leaking_body_or_retrying(
        string testKey, string errorCode, string expectedDiagnostic)
    {
        _upstreamStatusCode = HttpStatusCode.TooManyRequests;
        _rateLimitErrorCode = errorCode;
        var provider = new Provider("sensenova-test", "商汤日日新", _upstream.Urls.First() + "/v1", ProviderKind.SenseNovaResponsesApiKey);
        var model = new ProviderModel("sensenova-test-model", provider.Id, "glm-5.2");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [testKey], CancellationToken.None);
        var result = results[testKey];

        Assert.Equal(TestStatus.Inconclusive, result.Status);
        Assert.Contains(expectedDiagnostic, result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FAKE_UPSTREAM_SECRET", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("unsupported", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Single(_upstreamBodies);
    }

    [Theory]
    [InlineData("not-json FAKE_UPSTREAM_SECRET")]
    [InlineData("{\"error\":null,\"message\":\"FAKE_UPSTREAM_SECRET\"}")]
    [InlineData("{\"error\":{\"code\":429,\"message\":\"FAKE_UPSTREAM_SECRET\"}}")]
    [InlineData("[{\"error\":{\"code\":\"RateLimitExceeded.EndpointTPMExceeded\",\"message\":\"FAKE_UPSTREAM_SECRET\"}}]")]
    public async Task Unexpected_429_body_shapes_are_safe_and_not_retried(string responseBody)
    {
        _upstreamStatusCode = HttpStatusCode.TooManyRequests;
        _rateLimitBodyOverride = responseBody;
        var provider = new Provider("sensenova-test", "商汤日日新", _upstream.Urls.First() + "/v1", ProviderKind.SenseNovaResponsesApiKey);
        var model = new ProviderModel("sensenova-test-model", provider.Id, "glm-5.2");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver());

        var results = await service.RunAsync(provider, model, [TestCapabilityKeys.Text], CancellationToken.None);
        var result = results[TestCapabilityKeys.Text];

        Assert.Equal(TestStatus.Inconclusive, result.Status);
        Assert.DoesNotContain("FAKE_UPSTREAM_SECRET", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("unsupported", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Single(_upstreamBodies);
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

    [Theory]
    [InlineData("null")]
    [InlineData("{\"source\":\"codex\"}")]
    public async Task Responses_request_removes_codex_private_input_metadata_and_preserves_business_payload(string privateMetadata)
    {
        _rejectCodexPrivateInputMetadata = true;
        var payload = """
            {
              "model":"商汤日日新/GLM 5.2",
              "input":[
                {
                  "type":"message",
                  "role":"user",
                  "internal_chat_message_metadata_passthrough": PRIVATE_METADATA,
                  "content":[{"type":"input_text","text":"retain business content"}]
                },
                {
                  "type":"function_call",
                  "call_id":"call_1",
                  "name":"lookup_test_value",
                  "arguments":"{\"internal_chat_message_metadata_passthrough\":\"business argument\"}"
                }
              ],
              "stream":false
            }
            """.Replace("PRIVATE_METADATA", privateMetadata, StringComparison.Ordinal);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-sensenova");

        using var response = await _client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, responseBody);
        using var upstream = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal(2, input.GetArrayLength());
        Assert.False(input[0].TryGetProperty("internal_chat_message_metadata_passthrough", out _));
        Assert.False(input[1].TryGetProperty("internal_chat_message_metadata_passthrough", out _));
        Assert.Equal("retain business content", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("{\"internal_chat_message_metadata_passthrough\":\"business argument\"}",
            input[1].GetProperty("arguments").GetString());
    }

    [Fact]
    public async Task Responses_request_without_codex_private_metadata_still_passes_strict_upstream()
    {
        _rejectCodexPrivateInputMetadata = true;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent("""
                {"model":"商汤日日新/GLM 5.2","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"ordinary request"}]}],"stream":false}
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-sensenova");

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var upstream = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.Equal("ordinary request", upstream.RootElement.GetProperty("input")[0]
            .GetProperty("content")[0].GetProperty("text").GetString());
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

    [Fact]
    public async Task Internal_non_streaming_review_request_honors_sensenova_minimum_timeout_floor()
    {
        var repository = _gateway.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        var stored = Assert.Single((await repository.LoadAsync()).Providers);
        await repository.UpsertProviderAsync(stored with { TimeoutSeconds = 1 });
        await _gateway.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        _upstreamDelay = TimeSpan.FromMilliseconds(1200);

        var internalService = _gateway.Services.GetRequiredService<InternalModelExecutionService>();
        var result = await internalService.ExecuteAsync(
            """{"model":"商汤日日新/GLM 5.2","stream":false,"messages":[{"role":"system","content":"review"},{"role":"user","content":"idea"}]}""",
            "inspiration-review-timeout-floor");

        Assert.True(result.IsSuccessStatusCode, result.Body);
        Assert.Contains("hello", result.Body, StringComparison.Ordinal);
        Assert.Equal("/v1/responses", Assert.Single(_upstreamPaths));
    }

    private sealed class FixedCredentialResolver(string key = "provider-secret") : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => key;
    }

    private async Task<IResult> HandleUpstreamRequestAsync(HttpContext context, bool responsesProtocol)
    {
        Assert.Equal("Bearer provider-secret", context.Request.Headers.Authorization.ToString());
        if (_upstreamDelay > TimeSpan.Zero)
        {
            await Task.Delay(_upstreamDelay, context.RequestAborted);
        }
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync();
        _upstreamBodies.Add(body);
        _upstreamPaths.Add(context.Request.Path.Value ?? string.Empty);
        using var request = JsonDocument.Parse(body);

        if (_rejectCodexPrivateInputMetadata &&
            request.RootElement.TryGetProperty("input", out var inputItems) && inputItems.ValueKind == JsonValueKind.Array &&
            inputItems.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("internal_chat_message_metadata_passthrough", out _)))
        {
            return Results.Text("{\"error\":{\"message\":\"unknown field internal_chat_message_metadata_passthrough\"}}",
                "application/json", statusCode: StatusCodes.Status400BadRequest);
        }

        if (_upstreamStatusCode != HttpStatusCode.OK)
        {
            var errorCode = _rateLimitErrorCode ?? "RateLimitExceeded.EndpointTPMExceeded";
            var errorBody = _rateLimitBodyOverride ?? JsonSerializer.Serialize(new
            {
                error = new { code = errorCode, message = "FAKE_UPSTREAM_SECRET must not be exposed" }
            });
            return Results.Text(errorBody, "application/json", statusCode: (int)_upstreamStatusCode);
        }

        if (request.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
        {
            var streamBody = responsesProtocol
                ? """
                  event: response.output_text.delta
                  data: {"type":"response.output_text.delta","delta":"hello","output_index":0,"content_index":0}

                  event: response.completed
                  data: {"type":"response.completed","response":{"id":"resp_sensenova_stream","object":"response","status":"completed","error":null,"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}}

                  """
                : """
                  data: {"id":"chatcmpl_stream","choices":[{"delta":{"content":"hello"},"finish_reason":null}]}

                  data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

                  data: [DONE]

                  """;
            return Results.Text(streamBody, "text/event-stream");
        }

        var hasTools = request.RootElement.TryGetProperty("tools", out _);
        var inputContainsImage = request.RootElement.GetRawText().Contains("input_image", StringComparison.Ordinal) ||
                                 request.RootElement.GetRawText().Contains("image_url", StringComparison.Ordinal);
        if (responsesProtocol)
        {
            var responseBody = hasTools
                ? """
                  {"id":"resp_sensenova_tool","object":"response","status":"completed","model":"glm-5.2","error":null,"output":[{"type":"function_call","id":"fc_sensenova_1","call_id":"call_sensenova_1","name":"lookup_test_value","arguments":"{\"code\":\"42\"}"}],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}
                  """
                : inputContainsImage && _truncateVisionResponse
                ? """
                  {"id":"resp_sensenova_vision_cutoff","object":"response","status":"incomplete","model":"glm-5.2","error":null,"incomplete_details":{"reason":"max_output_tokens"},"output":[],"usage":{"input_tokens":88,"output_tokens":512,"total_tokens":600}}
                  """
                : inputContainsImage
                ? """
                  {"id":"resp_sensenova_vision","object":"response","status":"completed","model":"glm-5.2","error":null,"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"BLUE_CIRCLE_RED_TRIANGLE"}]}],"usage":{"input_tokens":88,"output_tokens":17,"total_tokens":105}}
                  """
                : """
                  {"id":"resp_sensenova_1","object":"response","status":"completed","model":"glm-5.2","error":null,"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hello"}]}],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}
                  """;
            return Results.Text(responseBody, "application/json");
        }

        var chatResponse = hasTools
            ? """
              {"id":"chatcmpl_tool","choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup_test_value","arguments":"{\"code\":\"42\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}
              """
            : inputContainsImage
            ? JsonSerializer.Serialize(new
            {
                id = "chatcmpl_vision",
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            role = "assistant",
                            content = _truncateVisionResponse ? string.Empty : "BLUE_CIRCLE_RED_TRIANGLE"
                        },
                        finish_reason = _truncateVisionResponse ? "length" : "stop"
                    }
                },
                usage = new { prompt_tokens = 88, completion_tokens = 17, total_tokens = 105 }
            })
            : """
              {"id":"chatcmpl_text","choices":[{"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}
              """;
        return Results.Text(chatResponse, "application/json");
    }
}
