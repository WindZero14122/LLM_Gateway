using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class BailianSynthesisTests
{
    private const string MockKey = "sk-sp-tts-fixture";
    private const string Clip = "https://audio.example.test/out.wav?Signature=synthetic-secret";
    private const string Narration = "This private text should never reach logs.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Synthesis_uses_fixed_model_and_does_not_download_or_log_signed_url(bool explicitModel)
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new("plan", "Bailian", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect(MockKey), true, 0, Kind: ProviderKind.BailianTokenPlan));

        var native = BailianNativeModelCatalog.Synthesis;
        var modelId = native.GetProviderModelId("plan");
        if (explicitModel)
            await repository.UpsertProviderModelAsync(new(modelId, "plan", native.UpstreamModelId,
                native.DisplayName, "{}", true, 0, PrimaryModelType: native.ModelType));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        Assert.Empty(runtime.CurrentSnapshot.Catalog.ExposedModels);

        var reply = JsonSerializer.Serialize(new { output = new { audio = new { url = Clip, expires_at = 1900000000L } },
            usage = new { characters = 14, input_tokens = 5, output_tokens = 22, total_tokens = 27 } });
        var fake = new StubHandler(HttpStatusCode.OK, reply);
        var ledger = new InMemoryUsageLedger();
        var service = new BailianSynthesisService(runtime, new StubFactory(fake), ledger,
            app.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianSynthesisService>.Instance);

        var result = await service.SynthesizeAsync("plan", Narration, "mock-voice", "wav", CancellationToken.None, explicitModel ? modelId : null);
        Assert.Equal(200, result.Status);
        Assert.Equal(Clip, result.AudioUrl);
        Assert.Equal(1900000000L, result.ExpiresAt);
        Assert.Equal(14L, result.Characters);
        Assert.Equal(1, fake.Count);
        Assert.Equal(MockKey, fake.SentKey);
        Assert.Equal(BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.SynthesisPath, fake.Uri!.AbsoluteUri);
        using var request = JsonDocument.Parse(fake.Body!);
        Assert.Equal("qwen-audio-3.0-tts-plus", request.RootElement.GetProperty("model").GetString());
        var input = request.RootElement.GetProperty("input");
        Assert.Equal(Narration, input.GetProperty("text").GetString());
        Assert.Equal("mock-voice", input.GetProperty("voice").GetString());
        Assert.Equal("wav", input.GetProperty("format").GetString());
        Assert.Equal(22050, input.GetProperty("sample_rate").GetInt32());
        var attempt = Assert.Single(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        Assert.Equal(22L, attempt.Tokens.OutputTokens);
        Assert.Equal(explicitModel ? modelId : null, attempt.ProviderModelId);
        Assert.Null(attempt.EstimatedCost);
        var serialized = JsonSerializer.Serialize(attempt);
        Assert.DoesNotContain(Narration, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(Clip, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(MockKey, serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gateway_rejects_missing_permission_bad_fields_and_wrong_billing_mode()
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("local", "Local", LocalApiKey.ComputeSecretHash("test-local-key"), true, DateTime.UtcNow, null));
        await store.SetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey, "true");
        var ordinary = new StoredProvider("ordinary", "Bailian", BailianMediaProvider.PayAsYouGoBaseUrl,
            protector.Protect("sk-normal-fixture"), true, 0, Kind: ProviderKind.BailianPayAsYouGo);
        await store.UpsertProviderAsync(ordinary);
        await store.UpsertProviderAsync(ordinary with
        { Id = "misconfigured", Kind = ProviderKind.BailianTokenPlan, BaseUrl = BailianMediaProvider.TokenPlanBaseUrl });
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        const string route = BailianSynthesisEndpoints.Route;
        var input = new { provider_id = ordinary.Id, text = Narration, voice = "mock-voice" };
        using var unauthorized = await client.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-local-key");
        using var needsConsent = await client.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, needsConsent.StatusCode);
        Assert.Contains("speech_cloud_consent_required", await needsConsent.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(needsConsent.Headers.Contains("X-LLMGateway-Trace-Id"));
        Assert.True(needsConsent.Headers.CacheControl?.NoStore == true);
        using var invalid = await client.PostAsJsonAsync(route,
            new { input.provider_id, input.text, input.voice, format = "opus", allow_cloud_processing = true });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var mode = await client.PostAsJsonAsync(route, new { input.provider_id, input.text, input.voice, allow_cloud_processing = true });
        Assert.Contains("bailian_token_plan_provider_required", await mode.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var key = await client.PostAsJsonAsync(route,
            new { provider_id = "misconfigured", input.text, input.voice, allow_cloud_processing = true });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, key.StatusCode);
        Assert.Contains("bailian_token_plan_key_required", await key.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("file:///tmp/a.wav")]
    [InlineData("http://audio.example.test/x.wav")]
    [InlineData("https://example.test@other.example.test/x.wav")]
    [InlineData("https://127.0.0.1/x.wav")]
    public async Task Unusable_upstream_url_fails_without_second_request(string url)
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new("plan", "Bailian", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect(MockKey), true, 0, Kind: ProviderKind.BailianTokenPlan));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        var reply = JsonSerializer.Serialize(new { output = new { audio = new { url } } });
        var fake = new StubHandler(HttpStatusCode.OK, reply);
        var service = new BailianSynthesisService(runtime, new StubFactory(fake), new InMemoryUsageLedger(),
            app.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianSynthesisService>.Instance);
        var result = await service.SynthesizeAsync("plan", Narration, "mock-voice", "wav", CancellationToken.None);
        Assert.Equal(502, result.Status);
        Assert.Equal("bailian_synthesis_invalid_response", result.Error);
        Assert.Null(result.AudioUrl);
        Assert.Equal(1, fake.Count);
    }

    private static LocalAppDataDirectoryProvider Directories() => new("LLMGateway",
        Path.Combine(Path.GetTempPath(), "gateway-bailian-tts-" + Guid.NewGuid().ToString("N")));

    private sealed class StubFactory(StubHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(BailianSynthesisService.HttpClientName, name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class StubHandler(HttpStatusCode status, string reply) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public string? SentKey { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            SentKey = request.Headers.Authorization?.Parameter;
            Uri = request.RequestUri;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(reply) };
        }
    }
}
