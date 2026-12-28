using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class SystemOneDecisionServiceTests
{
    private const string Endpoint = "https://ws-test.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone";
    private const string Request = """{"model":"bailian-judge","state":{"data":"private fixture"},"questions":{"q":{"type":"choice","criteria":{"a":"Yes","b":"No"}}}}""";
    private const string Response = """{"answers":{"q":{"type":"choice","choice":"a","confidence":0.9,"probabilities":{"a":0.9,"b":0.1}}},"usage":{"input_tokens":1234}}""";

    [Theory]
    [InlineData("https://compatible.example/api/v1", UpstreamProtocol.CompatibleSystemOne, ModelType.Decision, 200)]
    [InlineData("https://compatible.example/api/v1", UpstreamProtocol.SystemOne, ModelType.Decision, 422)]
    [InlineData("https://compatible.example/api/v1/systemone", UpstreamProtocol.SystemOne, ModelType.Decision, 200)]
    [InlineData("https://compatible.example/api/v1", UpstreamProtocol.CompatibleSystemOne, ModelType.TextGeneration, 422)]
    [InlineData("https://compatible.example/api/v1?token=bad", UpstreamProtocol.CompatibleSystemOne, ModelType.Decision, 422)]
    public async Task Ordinary_provider_SystemOne_requires_explicit_decision_model_and_matching_endpoint(
        string endpoint, UpstreamProtocol protocol, ModelType type, int expectedStatus)
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-generic-systemone-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new("compatible", "Compatible", endpoint, protector.Protect("fixture-compat-key"), true, 0,
            Protocol: UpstreamProtocol.Responses));
        await repository.UpsertProviderModelAsync(new("model", "compatible", "judge-v2", "Judge", "{}", true, 0,
            Protocol: protocol, PrimaryModelType: type,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([type])));
        await repository.UpsertExposedModelAsync(new("exposed", "bailian-judge", "Judge", "Direct", "model", null, true, 0));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().InitializeAsync();
        var handler = new CompatibleSystemOneHandler();
        using var client = new HttpClient(handler);
        var service = new SystemOneDecisionService(app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ProviderCredentialSelector>(), new Resolver(client), new TestConcurrencyGate(),
            new InMemoryUsageLedger(), NullLogger<SystemOneDecisionService>.Instance);

        var result = await service.ExecutePublicAsync(Request, "generic-systemone", CancellationToken.None);

        Assert.Equal(expectedStatus, result.StatusCode);
        Assert.Equal(expectedStatus == 200 ? 1 : 0, handler.SendCount);
        Assert.Equal(expectedStatus == 200 ? Response : null, result.Body);
    }

    [Theory]
    [InlineData(401, 200, 2, "backup")]
    [InlineData(429, 429, 1, "primary")]
    [InlineData(403, 403, 1, "primary")]
    [InlineData(302, 502, 1, "primary")]
    [InlineData(299, 502, 1, "primary")]
    public async Task Sends_only_to_registered_workspace_and_only_rotates_on_401(int first, int status, int sends, string finalCredential)
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-systemone-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var provider = new StoredProvider("workspace", "Bailian", Endpoint, string.Empty, true, 0, Protocol: UpstreamProtocol.SystemOne);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(provider with { ProtectedApiKey = protector.Protect(ProviderApiKeyConstants.UnconfiguredMarker) });
        var persistedProvider = Assert.Single((await repository.LoadAsync()).Providers, entry => entry.Id == provider.Id);
        await repository.SaveProviderCredentialsAsync(persistedProvider.Id, persistedProvider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [new("primary", provider.Id, "Primary", protector.Protect("fake-primary"), Endpoint, UpstreamProtocol.SystemOne, true, 0),
             new("backup", provider.Id, "Backup", protector.Protect("fake-backup"), Endpoint, UpstreamProtocol.SystemOne, true, 1)],
            migratedLegacyCredentialId: "primary", legacyKeyIsUnconfigured: true);
        await repository.UpsertProviderModelAsync(new("model", provider.Id, "decision-model", "Judge", "{}", true, 0,
            PricingJson: JsonSerializer.Serialize(new ProviderModelPricing(1, null, null, null, "CNY")), PrimaryModelType: ModelType.Decision));
        await repository.UpsertExposedModelAsync(new("exposed", "bailian-judge", "Judge", "Direct", "model", null, true, 0));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().InitializeAsync();
        var ledger = new InMemoryUsageLedger();
        using var client = new HttpClient(new Handler(first));
        var service = new SystemOneDecisionService(app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ProviderCredentialSelector>(), new Resolver(client), new TestConcurrencyGate(), ledger,
            NullLogger<SystemOneDecisionService>.Instance);

        var outcome = await service.ExecutePublicAsync(Request, "request", CancellationToken.None);

        Assert.Equal(status, outcome.StatusCode);
        Assert.Equal(status == 200 ? Response : null, outcome.Body);
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(sends, usage.Attempts.Count);
        Assert.Equal(finalCredential, usage.Attempts[^1].ProviderCredentialId);
        Assert.Equal(status == 200 ? 1234L : (long?)null, usage.Attempts[^1].Tokens.InputTokens);
        Assert.Null(usage.Attempts[^1].Tokens.OutputTokens);
        Assert.DoesNotContain("private fixture", JsonSerializer.Serialize(usage));
        Assert.DoesNotContain("fake-backup", JsonSerializer.Serialize(usage));
    }

    [Fact]
    public async Task Revoked_credential_is_rejected_before_direct_systemone_http_send()
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-systemone-revoke-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        var provider = new StoredProvider("workspace", "Bailian", Endpoint, protector.Protect("fake-key"), true, 0,
            Protocol: UpstreamProtocol.SystemOne);
        await repository.UpsertProviderAsync(provider);
        await repository.UpsertProviderModelAsync(new("model", provider.Id, "decision-model", "Judge", "{}", true, 0));
        await repository.UpsertExposedModelAsync(new("exposed", "bailian-judge", "Judge", "Direct", "model", null, true, 0));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().InitializeAsync();

        var handler = new CountingHandler();
        using var client = new HttpClient(handler);
        var ledger = new InMemoryUsageLedger();
        var service = new SystemOneDecisionService(
            app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ProviderCredentialSelector>(),
            new Resolver(client),
            new TestConcurrencyGate(),
            ledger,
            NullLogger<SystemOneDecisionService>.Instance,
            new RejectingDispatchValidator("provider_credential_unavailable"));

        var outcome = await service.ExecutePublicAsync(Request, "request-revoked", CancellationToken.None);

        Assert.Equal(503, outcome.StatusCode);
        Assert.Equal("provider_credential_unavailable", outcome.ErrorCode);
        Assert.Equal(0, handler.SendCount);
        Assert.Empty(Assert.Single(await ledger.GetRecentAsync()).Attempts);
    }

    [Fact]
    public async Task Http_endpoint_requires_local_key_and_wrong_protocols_reject_before_upstream()
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-systemone-http-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new("key", "Local", LocalApiKey.ComputeSecretHash("fixture-key"), true, DateTime.UtcNow, null));
        await app.StartAsync();
        var catalog = app.Services.GetRequiredService<GatewayCatalog>();
        catalog.UpsertProvider(new Provider("workspace", "Bailian", Endpoint, protocol: UpstreamProtocol.SystemOne));
        catalog.UpsertProviderModel(new ProviderModel("model", "workspace", "decision-model"));
        catalog.UpsertExposedModel(ExposedModel.Direct("bailian-judge", "Judge", new DirectModelMapping("model")));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        using var unauthorized = await PostAsync("/v1/systemone", Request);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-key");
        using var unknown = await PostAsync("/v1/systemone", Request.Replace("bailian-judge", "unknown", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var malformed = await PostAsync("/v1/systemone", "{");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Contains("systemone_invalid_request", await malformed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var chat = await PostAsync("/v1/chat/completions", """{"model":"bailian-judge","messages":[{"role":"user","content":"test"}]}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, chat.StatusCode);
        Assert.Contains("systemone_wrong_endpoint", await chat.Content.ReadAsStringAsync());
        using var responses = await PostAsync("/v1/responses", """{"model":"bailian-judge","input":"test"}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, responses.StatusCode);
        using var messages = await PostAsync("/v1/messages", """{"model":"bailian-judge","max_tokens":10,"messages":[{"role":"user","content":"test"}]}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, messages.StatusCode);
        Assert.DoesNotContain("bailian-judge", await client.GetStringAsync("/v1/models/codex"));

        Task<HttpResponseMessage> PostAsync(string path, string data) => client.PostAsync(path, new StringContent(data, Encoding.UTF8, "application/json"));
    }

    [Fact]
    public async Task SystemOne_internal_InvalidOperationException_is_not_classified_as_client_json_error()
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-systemone-internal-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var provider = new StoredProvider("workspace", "Bailian", Endpoint, string.Empty, true, 0,
            Protocol: UpstreamProtocol.SystemOne);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(provider with { ProtectedApiKey = protector.Protect("systemone-test-key") });
        await repository.UpsertProviderModelAsync(new("model", provider.Id, "decision-model", "Judge", "{}", true, 0));
        await repository.UpsertExposedModelAsync(new("exposed", "bailian-judge", "Judge", "Direct", "model", null, true, 0));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        var ledger = new InMemoryUsageLedger();
        var service = new SystemOneDecisionService(app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ProviderCredentialSelector>(), new ThrowingResolver(),
            new TestConcurrencyGate(), ledger, NullLogger<SystemOneDecisionService>.Instance);

        var outcome = await service.ExecutePublicAsync(Request, "request-systemone-internal", CancellationToken.None);

        Assert.Equal(StatusCodes.Status500InternalServerError, outcome.StatusCode);
        Assert.Equal("gateway_internal_error", outcome.ErrorCode);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status500InternalServerError, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Empty(record.Attempts);
    }

    [Fact]
    public async Task SystemOne_provider_deadline_returns_504()
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-systemone-timeout-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var provider = new StoredProvider("workspace", "Bailian", Endpoint, string.Empty, true, 0,
            TimeoutSeconds: 1, Protocol: UpstreamProtocol.SystemOne);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(provider with { ProtectedApiKey = protector.Protect("systemone-test-key") });
        await repository.UpsertProviderModelAsync(new("model", provider.Id, "decision-model", "Judge", "{}", true, 0));
        await repository.UpsertExposedModelAsync(new("exposed", "bailian-judge", "Judge", "Direct", "model", null, true, 0));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().InitializeAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new WaitingHandler(started));
        var ledger = new InMemoryUsageLedger();
        var service = new SystemOneDecisionService(app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ProviderCredentialSelector>(), new Resolver(client),
            new TestConcurrencyGate(), ledger, NullLogger<SystemOneDecisionService>.Instance);

        var outcome = await service.ExecutePublicAsync(Request, "request-systemone-timeout", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(started.Task.IsCompletedSuccessfully);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, outcome.StatusCode);
        Assert.Equal("upstream_timeout", outcome.ErrorCode);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status504GatewayTimeout, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, Assert.Single(record.Attempts).StatusCode);
    }

    [Fact]
    public async Task OpenAI_Decisions_model_routes_to_provider_decisions_endpoint_and_returns_answers()
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-decisions-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        const string baseUrl = "https://decisions.example.test/v1";
        const string decisionResponse = """
            {"model":"gpt-decision","answers":[{"name":"q","type":"choice","choice":"a","confidence":0.9,
              "probabilities":[{"value":"a","probability":0.9},{"value":"b","probability":0.1}]}],
             "usage":{"input_tokens":17,"output_tokens":3}}
            """;
        var provider = new StoredProvider("decisions", "Decisions", baseUrl, string.Empty, true, 0);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(provider with { ProtectedApiKey = protector.Protect("decision-key") });
        await repository.UpsertProviderModelAsync(new("model", provider.Id, "gpt-decision", "Decision", "{}", true, 0,
            Protocol: UpstreamProtocol.OpenAiDecisions, ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.Decision]),
            PrimaryModelType: ModelType.Decision));
        await repository.UpsertExposedModelAsync(new("exposed", "decision-public", "Decision", "Direct", "model", null, true, 0));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().InitializeAsync();
        var ledger = new InMemoryUsageLedger();
        using var client = new HttpClient(new OpenAiDecisionHandler(baseUrl + "/decisions"));
        var service = new SystemOneDecisionService(app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ProviderCredentialSelector>(), new Resolver(client), new TestConcurrencyGate(), ledger,
            NullLogger<SystemOneDecisionService>.Instance);

        var outcome = await service.ExecutePublicAsync(Request.Replace("bailian-judge", "decision-public", StringComparison.Ordinal),
            "request-decisions", CancellationToken.None);

        Assert.Equal(200, outcome.StatusCode);
        using var expected = JsonDocument.Parse(decisionResponse);
        using var actual = JsonDocument.Parse(outcome.Body!);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
        var usage = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(17, usage.Attempts[0].Tokens.InputTokens);
        Assert.Equal(3, usage.Attempts[0].Tokens.OutputTokens);
    }

    [Fact]
    public async Task OpenAI_Decisions_rejects_score_questions_without_silent_protocol_fallback()
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-decisions-score-" + Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        const string baseUrl = "https://decisions.example.test/v1";
        var provider = new StoredProvider("decisions", "Decisions", baseUrl, string.Empty, true, 0);
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(provider with { ProtectedApiKey = protector.Protect("decision-key") });
        await repository.UpsertProviderModelAsync(new("model", provider.Id, "gpt-decision", "Decision", "{}", true, 0,
            Protocol: UpstreamProtocol.OpenAiDecisions, ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.Decision]),
            PrimaryModelType: ModelType.Decision));
        await repository.UpsertExposedModelAsync(new("exposed", "decision-public", "Decision", "Direct", "model", null, true, 0));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().InitializeAsync();
        var ledger = new InMemoryUsageLedger();
        using var client = new HttpClient(new OpenAiDecisionHandler(baseUrl + "/decisions", shouldReceiveRequest: false));
        var service = new SystemOneDecisionService(app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ProviderCredentialSelector>(), new Resolver(client), new TestConcurrencyGate(), ledger,
            NullLogger<SystemOneDecisionService>.Instance);
        const string scoreRequest = """{"model":"decision-public","state":{"value":"x"},"questions":{"score":{"type":"score","criteria":["low","high"]}}}""";

        var outcome = await service.ExecutePublicAsync(scoreRequest, "request-score", CancellationToken.None);

        Assert.Equal(422, outcome.StatusCode);
        Assert.Equal("decision_question_type_unsupported", outcome.ErrorCode);
    }

    [Fact]
    public void Missing_bailian_confidence_cannot_auto_apply()
    {
        var result = InspirationPriorityDecisionRequestBuilder.ParseBailianResponse(
            """{"answers":{"priority":{"type":"choice","choice":"P1"}}}""", "decision-model");
        var application = InspirationPriorityDecisionPolicy.Evaluate(result,
            InspirationPriorityDecisionSettings.Default with { AutoApply = true, MinimumConfidence = 0 });
        Assert.True(application.NeedsConfirmation);
        Assert.Null(application.PriorityToApply);
    }

    private sealed class Handler(int first) : HttpMessageHandler
    {
        private int _sends;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(++_sends == 1 ? "fake-primary" : "fake-backup", request.Headers.Authorization?.Parameter);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("decision-model", document.RootElement.GetProperty("model").GetString());
            Assert.Equal("private fixture", document.RootElement.GetProperty("state").GetProperty("data").GetString());
            var status = _sends == 1 ? first : 200;
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(status == 200 ? Response : "private fixture", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class Resolver(HttpClient client) : IProviderHttpClientResolver
    {
        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose) => new(client);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int SendCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response) });
        }
    }

    private sealed class CompatibleSystemOneHandler : HttpMessageHandler
    {
        public int SendCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendCount++;
            Assert.Equal("https://compatible.example/api/v1/systemone", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture-compat-key", request.Headers.Authorization?.Parameter);
            using var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("judge-v2", sent.RootElement.GetProperty("model").GetString());
            using var original = JsonDocument.Parse(Request);
            Assert.True(JsonElement.DeepEquals(original.RootElement.GetProperty("questions"), sent.RootElement.GetProperty("questions")));
            Assert.True(JsonElement.DeepEquals(original.RootElement.GetProperty("state"), sent.RootElement.GetProperty("state")));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response) };
        }
    }

    private sealed class RejectingDispatchValidator(string code) : IProviderCredentialDispatchValidator
    {
        public ValueTask<string?> ValidateAsync(
            ProviderKind kind,
            string providerId,
            string? credentialId,
            string apiKey,
            string baseUrl,
            UpstreamProtocol protocol,
            int? expectedCredentialRevision,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<string?>(code);
    }

    private sealed class ThrowingResolver : IProviderHttpClientResolver
    {
        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
            => throw new InvalidOperationException("private implementation detail");
    }

    private sealed class OpenAiDecisionHandler(string expectedEndpoint, bool shouldReceiveRequest = true) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.True(shouldReceiveRequest, "The request must be rejected before reaching the upstream.");
            Assert.Equal(expectedEndpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal("decision-key", request.Headers.Authorization?.Parameter);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("gpt-decision", document.RootElement.GetProperty("model").GetString());
            Assert.Equal("q", document.RootElement.GetProperty("questions")[0].GetProperty("name").GetString());
            Assert.Equal("a", document.RootElement.GetProperty("questions")[0].GetProperty("choices")[0].GetProperty("value").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"model":"gpt-decision","answers":[{"name":"q","type":"choice","choice":"a","confidence":0.9,"probabilities":[{"value":"a","probability":0.9},{"value":"b","probability":0.1}]}],"usage":{"input_tokens":17,"output_tokens":3}}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class WaitingHandler(TaskCompletionSource started) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
