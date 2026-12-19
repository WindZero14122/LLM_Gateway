using System.Buffers.Binary;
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

public sealed class BailianTranscriptionTests
{
    private const string MockKey = "sk-sp-fixture-123";
    private const string StubReply = """
        {"output":{"text":"hello","sentence":{"words":[
        {"begin_time":12,"end_time":410,"text":"hello","punctuation":"."}]}},
        "usage":{"input_tokens":15,"output_tokens":2}}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Token_plan_uses_fixed_request_and_reports_source_words_without_fabricating_cost(bool explicitModel)
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        var provider = new StoredProvider("plan", "Bailian", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect(MockKey), true, 0, Kind: ProviderKind.BailianTokenPlan);
        await repository.UpsertProviderAsync(provider);

        var stored = await repository.LoadAsync();
        var model = Assert.Single(stored.ProviderModels);
        Assert.Equal(ModelType.SpeechRecognition, model.PrimaryModelType);
        Assert.Equal(CapabilityState.Supported, GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson)
            .GetState(Capability.Audio));

        // A manually configured generic alias must not surface this native media model.
        await repository.UpsertExposedModelAsync(new("alias", "asr-in-chat", "ASR", "Direct", model.Id, null, true, 0));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        Assert.Single(runtime.CurrentSnapshot.NativeMediaModels);
        Assert.Empty(runtime.CurrentSnapshot.Catalog.ExposedModels);

        var fake = new StubHandler(HttpStatusCode.OK, StubReply);
        var ledger = new InMemoryUsageLedger();
        var service = new BailianTranscriptionService(runtime, new StubFactory(fake), ledger,
            app.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianTranscriptionService>.Instance);
        var wave = Wave();
        Assert.Equal(1000, BailianWaveInput.ReadDurationMilliseconds(wave));
        var result = await service.TranscribeAsync(provider.Id, wave, 1000, CancellationToken.None, explicitModel ? model.Id : null);
        Assert.Equal(200, result.Status);
        Assert.Equal("hello", result.Text);
        Assert.Equal(new TranscriptWord(12, 410, "hello", "."), Assert.Single(result.Words!));
        Assert.Equal(1, fake.Count);
        Assert.Equal(MockKey, fake.SentKey);
        Assert.Equal(BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.TranscriptionPath, fake.Uri!.AbsoluteUri);
        using var json = JsonDocument.Parse(fake.Body!);
        var content = json.RootElement.GetProperty("input").GetProperty("messages")[0].GetProperty("content")[0];
        Assert.Equal("wav", json.RootElement.GetProperty("parameters").GetProperty("format").GetString());
        Assert.Equal("data:audio/wav;base64," + Convert.ToBase64String(wave), content.GetProperty("input_audio").GetProperty("data").GetString());
        var attempt = Assert.Single(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        Assert.Equal(15L, attempt.Tokens.InputTokens);
        Assert.Equal(model.Id, attempt.ProviderModelId);
        Assert.Null(attempt.EstimatedCost);
        Assert.DoesNotContain("hello", JsonSerializer.Serialize(attempt), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_mode_and_wrong_key_never_dispatch_or_create_usage()
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        var normal = new StoredProvider("ordinary", "Bailian", BailianMediaProvider.PayAsYouGoBaseUrl,
            protector.Protect("sk-normal-fixture"), true, 0, Kind: ProviderKind.BailianPayAsYouGo);
        await repository.UpsertProviderAsync(normal);
        var wrongKey = normal with { Id = "plan", Kind = ProviderKind.BailianTokenPlan, BaseUrl = BailianMediaProvider.TokenPlanBaseUrl };
        await repository.UpsertProviderAsync(wrongKey); // runtime must reject imported misbound keys too
        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertProviderAsync(wrongKey with { BaseUrl = "https://example.test" }));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpsertProviderAsync(normal with
        { Kind = ProviderKind.BailianTokenPlan, BaseUrl = BailianMediaProvider.TokenPlanBaseUrl }));

        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        var fake = new StubHandler(HttpStatusCode.OK, StubReply);
        var ledger = new InMemoryUsageLedger();
        var service = new BailianTranscriptionService(runtime, new StubFactory(fake), ledger,
            app.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianTranscriptionService>.Instance);
        Assert.Equal("bailian_token_plan_provider_required",
            (await service.TranscribeAsync("ordinary", Wave(), 1000, CancellationToken.None)).Error);
        Assert.Equal("bailian_token_plan_key_required",
            (await service.TranscribeAsync("plan", Wave(), 1000, CancellationToken.None)).Error);
        Assert.Equal(0, fake.Count);
        Assert.Empty(await ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Public_route_requires_a_local_key_and_explicit_cloud_consent()
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("local", "Local", LocalApiKey.ComputeSecretHash("test-local-key"), true, DateTime.UtcNow, null));
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var input = new { provider_id = "none", audio_wav_base64 = "not-base64" };
        using var unauthorized = await client.PostAsJsonAsync(BailianTranscriptionEndpoints.Route, input);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-local-key");
        using var needsConsent = await client.PostAsJsonAsync(BailianTranscriptionEndpoints.Route, input);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, needsConsent.StatusCode);
        Assert.Contains("transcription_cloud_consent_required", await needsConsent.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var invalid = await client.PostAsJsonAsync(BailianTranscriptionEndpoints.Route,
            new { input.provider_id, input.audio_wav_base64, allow_cloud_processing = true });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public void Wav_truncation_and_non_pcm_format_are_rejected()
    {
        var bytes = Wave();
        Assert.Throws<FormatException>(() => BailianWaveInput.ReadDurationMilliseconds(bytes[..^1]));
        bytes[20] = 3;
        Assert.Throws<FormatException>(() => BailianWaveInput.ReadDurationMilliseconds(bytes));
    }

    private static LocalAppDataDirectoryProvider Directories() => new("LLMGateway",
        Path.Combine(Path.GetTempPath(), "gateway-bailian-" + Guid.NewGuid().ToString("N")));

    private static byte[] Wave()
    {
        var result = new byte[32044];
        "RIFF"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        "WAVEfmt "u8.CopyTo(result.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28), 32000);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(34), 16);
        "data"u8.CopyTo(result.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(40), 32000);
        return result;
    }

    private sealed class StubFactory(StubHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(BailianTranscriptionService.HttpClientName, name);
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
