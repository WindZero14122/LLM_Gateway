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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class SystemOneDecisionServiceTests
{
    private const string Endpoint = "https://ws-test.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone";
    private const string Request = """{"model":"bailian-judge","state":{"data":"private fixture"},"questions":{"q":{"type":"choice","criteria":{"a":"Yes","b":"No"}}}}""";
    private const string Response = """{"answers":{"q":{"type":"choice","choice":"a","confidence":0.9,"probabilities":{"a":0.9,"b":0.1}}},"usage":{"input_tokens":1234}}""";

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
        await repository.SaveProviderConfigurationAsync(new(provider, provider.Id, 0, ProviderCredentialStrategy.PrimaryBackup,
            [new("primary", provider.Id, "Primary", protector.Protect("fake-primary"), Endpoint, UpstreamProtocol.SystemOne, true, 0),
             new("backup", provider.Id, "Backup", protector.Protect("fake-backup"), Endpoint, UpstreamProtocol.SystemOne, true, 1)],
            "primary", true));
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
        public HttpClient GetClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose) => client;
    }
}
