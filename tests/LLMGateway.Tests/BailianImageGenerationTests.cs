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

public sealed class BailianImageGenerationTests
{
    private const string MockKey = "sk-sp-tts-fixture";
    private const string Clip = "https://audio.example.test/out.png?Signature=synthetic-secret";
    private const string Prompt = "A confidential storyboard for a documentary.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Image_generation_uses_fixed_model_and_does_not_download_or_log_signed_url(bool explicitModel)
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new("plan", "Bailian", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect(MockKey), true, 0, Kind: ProviderKind.BailianTokenPlan));

        var native = BailianNativeModelCatalog.ImageGeneration;
        var modelId = native.GetProviderModelId("plan");
        if (explicitModel)
            await repository.UpsertProviderModelAsync(new(modelId, "plan", native.UpstreamModelId,
                native.DisplayName, "{}", true, 0, PrimaryModelType: native.ModelType));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        Assert.Empty(runtime.CurrentSnapshot.Catalog.ExposedModels);

        var reply = JsonSerializer.Serialize(new
        {
            output = new { choices = new[] { new { message = new { content = new object[] { new { text = "ignored" }, new { image = Clip } } } } } },
            usage = new { image_count = 1, width = 1280, height = 720, input_tokens = 5, output_tokens = 22, total_tokens = 27 }
        });
        var fake = new StubHandler(HttpStatusCode.OK, reply);
        var ledger = new InMemoryUsageLedger();
        var service = new BailianImageGenerationService(runtime, new StubFactory(fake), ledger,
            app.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianImageGenerationService>.Instance);

        var result = await service.GenerateAsync("plan", Prompt, "1280*720", CancellationToken.None, explicitModel ? modelId : null);
        Assert.Equal(200, result.Status);
        Assert.Equal(Clip, result.ImageUrl);
        Assert.Equal(1L, result.ImageCount);
        Assert.Equal(1280L, result.Width);
        Assert.Equal(720L, result.Height);
        Assert.Equal(1, fake.Count);
        Assert.Equal(MockKey, fake.SentKey);
        Assert.Equal(BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.ImageGenerationPath, fake.Uri!.AbsoluteUri);
        using var request = JsonDocument.Parse(fake.Body!);
        Assert.Equal("wan2.7-image", request.RootElement.GetProperty("model").GetString());
        var message = request.RootElement.GetProperty("input").GetProperty("messages")[0];
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal(Prompt, message.GetProperty("content")[0].GetProperty("text").GetString());
        var parameters = request.RootElement.GetProperty("parameters");
        Assert.Equal("1280*720", parameters.GetProperty("size").GetString());
        Assert.Equal(1, parameters.GetProperty("n").GetInt32());
        var attempt = Assert.Single(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        Assert.Equal(22L, attempt.Tokens.OutputTokens);
        Assert.Equal(explicitModel ? modelId : null, attempt.ProviderModelId);
        Assert.Null(attempt.EstimatedCost);
        var serialized = JsonSerializer.Serialize(attempt);
        Assert.DoesNotContain(Prompt, serialized, StringComparison.Ordinal);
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
        const string route = BailianImageGenerationEndpoints.Route;
        var input = new { provider_id = ordinary.Id, prompt = Prompt };
        using var unauthorized = await client.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-local-key");
        using var needsConsent = await client.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, needsConsent.StatusCode);
        Assert.Contains("image_generation_cloud_consent_required", await needsConsent.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(needsConsent.Headers.Contains("X-LLMGateway-Trace-Id"));
        Assert.True(needsConsent.Headers.CacheControl?.NoStore == true);
        using var invalid = await client.PostAsJsonAsync(route,
            new { input.provider_id, input.prompt, aspect_ratio = "2:1", allow_cloud_processing = true });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var referenceImage = await client.PostAsJsonAsync(route,
            new { input.provider_id, input.prompt, image = "https://example.test/x.png", allow_cloud_processing = true });
        Assert.Equal(HttpStatusCode.BadRequest, referenceImage.StatusCode);
        using var mode = await client.PostAsJsonAsync(route, new { input.provider_id, input.prompt, allow_cloud_processing = true });
        Assert.Contains("bailian_token_plan_provider_required", await mode.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var key = await client.PostAsJsonAsync(route,
            new { provider_id = "misconfigured", input.prompt, allow_cloud_processing = true });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, key.StatusCode);
        Assert.Contains("bailian_token_plan_key_required", await key.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Http_route_accepts_explicit_canonical_model_and_rejects_malformed_or_wrong_id_without_send()
    {
        var reply = JsonSerializer.Serialize(new
        {
            output = new { choices = new[] { new { message = new { content = new[] { new { image = Clip } } } } } }
        });
        var fake = new StubHandler(HttpStatusCode.OK, reply);
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories(), null,
            services => services.AddSingleton<IHttpClientFactory>(new StubFactory(fake)));
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("local", "Local", LocalApiKey.ComputeSecretHash("test-local-key"), true, DateTime.UtcNow, null));
        await store.UpsertProviderAsync(new("plan", "Fixture", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect(MockKey), true, 0, Kind: ProviderKind.BailianTokenPlan));
        var native = BailianNativeModelCatalog.ImageGeneration;
        var modelId = native.GetProviderModelId("plan");
        await store.UpsertProviderModelAsync(new(modelId, "plan", native.UpstreamModelId, native.DisplayName, "{}", true, 0,
            PrimaryModelType: native.ModelType));
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-local-key");
        var route = BailianImageGenerationEndpoints.Route;
        using var bad = await client.PostAsJsonAsync(route, new
        {
            provider_id = "plan", provider_model_id = 42, prompt = "example", allow_cloud_processing = true
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var wrong = await client.PostAsJsonAsync(route, new
        {
            provider_id = "plan", provider_model_id = "plan-tts", prompt = "example", allow_cloud_processing = true
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Equal(0, fake.Count);
        using var good = await client.PostAsJsonAsync(route, new
        {
            provider_id = "plan", provider_model_id = modelId, prompt = "example", allow_cloud_processing = true
        });
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal(1, fake.Count);
        Assert.Equal(native.TokenPlanEndpoint, fake.Uri!.AbsoluteUri);
        Assert.DoesNotContain(modelId, fake.Body!, StringComparison.Ordinal);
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
        var reply = JsonSerializer.Serialize(new { output = new
        { choices = new[] { new { message = new { content = new[] { new { image = url } } } } } } });
        var fake = new StubHandler(HttpStatusCode.OK, reply);
        var service = new BailianImageGenerationService(runtime, new StubFactory(fake), new InMemoryUsageLedger(),
            app.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianImageGenerationService>.Instance);
        var result = await service.GenerateAsync("plan", Prompt, "1280*720", CancellationToken.None);
        Assert.Equal(502, result.Status);
        Assert.Equal("bailian_image_generation_invalid_response", result.Error);
        Assert.Null(result.ImageUrl);
        Assert.Equal(1, fake.Count);
    }

    private static LocalAppDataDirectoryProvider Directories() => new("LLMGateway",
        Path.Combine(Path.GetTempPath(), "gateway-bailian-image-" + Guid.NewGuid().ToString("N")));

    private sealed class StubFactory(StubHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(BailianImageGenerationService.HttpClientName, name);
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
