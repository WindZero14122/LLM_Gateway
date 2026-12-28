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

public sealed class BailianNativeModelSelectionTests
{
    [Fact]
    public void Catalog_contains_only_the_four_fixed_token_plan_operations()
    {
        var models = BailianNativeModelCatalog.Models;
        Assert.Collection(models,
            model => Verify(model, ModelType.SpeechRecognition, "qwen-audio-3.0-asr-flash", "plan-asr", false),
            model => Verify(model, ModelType.SpeechSynthesis, "qwen-audio-3.0-tts-plus", "plan-tts", true),
            model => Verify(model, ModelType.ImageGeneration, "wan2.7-image", "plan-image", true),
            model => Verify(model, ModelType.VideoGeneration, "wan3.0-video", "plan-video", true));
    }

    [Theory]
    [InlineData("{}", true, null)]
    [InlineData("""{"provider_model_id":"plan-image"}""", true, "plan-image")]
    [InlineData("""{"provider_model_id":null}""", false, null)]
    [InlineData("""{"provider_model_id":42}""", false, null)]
    [InlineData("""{"provider_model_id":"plan-image "}""", false, "plan-image ")]
    [InlineData("""{"provider_model_id":"\ud800"}""", false, null)]
    public void Optional_id_is_a_bounded_opaque_local_selector(string json, bool accepted, string? id)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(accepted, BailianNativeModelResolver.TryReadOptionalProviderModelId(doc.RootElement, out var actual));
        Assert.Equal(id, actual);
    }

    [Theory]
    [InlineData("wrong-owner")]
    [InlineData("wrong-operation")]
    [InlineData("wrong-upstream")]
    [InlineData("disabled")]
    [InlineData("wrong-request")]
    [InlineData("missing-explicit")]
    public async Task Invalid_pair_neither_falls_back_nor_calls_upstream(string scenario)
    {
        await using var host = GatewayHost.CreateHost("http://127.0.0.1:0",
            new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "bailian-native-models", Guid.NewGuid().ToString("N"))));
        var repo = host.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = host.Services.GetRequiredService<IReversibleSecretProtector>();
        await repo.InitializeAsync();
        await repo.UpsertProviderAsync(new("plan", "Token Plan", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect("sk-sp-synthetic-fixture"), true, 0, Kind: ProviderKind.BailianTokenPlan));
        await repo.UpsertProviderAsync(new("unrelated", "Other", "https://fixture.example/v1",
            protector.Protect("synthetic-unused"), true, 1));
        var model = BailianNativeModelCatalog.ImageGeneration;
        var id = model.GetProviderModelId("plan");
        if (scenario != "missing-explicit")
        {
            await repo.UpsertProviderModelAsync(new(id, scenario == "wrong-owner" ? "unrelated" : "plan",
                scenario == "wrong-upstream" ? "unrecognized-upstream" : model.UpstreamModelId, model.DisplayName, "{}",
                scenario != "disabled", 0, PrimaryModelType: scenario == "wrong-operation" ? ModelType.Embedding : model.ModelType));
        }
        var runtime = host.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        if (scenario == "wrong-owner") Assert.Contains(id, runtime.CurrentSnapshot.NativeMediaModels.Keys);
        var ledger = new InMemoryUsageLedger();
        var service = new BailianImageGenerationService(runtime, new NoUpstreamFactory(), ledger,
            host.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianImageGenerationService>.Instance);
        var requestedId = scenario == "wrong-request" ? "another-provider-image" : scenario == "missing-explicit" ? id : null;

        var result = await service.GenerateAsync("plan", "fixture prompt", "1280*720", CancellationToken.None, requestedId);
        Assert.Equal(422, result.Status);
        Assert.Equal("bailian_image_generation_model_unavailable", result.Error);
        Assert.Empty(await ledger.GetRecentAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_native_route_does_not_send_with_original_key_after_switch_to_custom(bool explicitId)
    {
        await using var host = GatewayHost.CreateHost("http://127.0.0.1:0",
            new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "bailian-native-rebind", Guid.NewGuid().ToString("N"))));
        var repo = host.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = host.Services.GetRequiredService<IReversibleSecretProtector>();
        await repo.InitializeAsync();
        await repo.UpsertProviderAsync(new("plan", "Token Plan", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect("sk-sp-synthetic-fixture"), true, 0, Kind: ProviderKind.BailianTokenPlan));
        var native = BailianNativeModelCatalog.ImageGeneration;
        var id = native.GetProviderModelId("plan");
        await repo.UpsertProviderModelAsync(new(id, "plan", native.UpstreamModelId, native.DisplayName, "{}", true, 0,
            PrimaryModelType: native.ModelType));
        var runtime = host.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        var snapshot = runtime.CurrentSnapshot;
        var model = snapshot.NativeMediaModels[id];
        await repo.UpsertProviderAsync(new("unrelated", "Other", "https://fixture.example/v1",
            protector.Protect("synthetic-unused"), true, 1));
        Assert.True(await runtime.IsCurrentForNativeMediaDispatchAsync(snapshot, snapshot.Providers["plan"], native, CancellationToken.None));
        var custom = new StoredCustomModelConnection(model.ProviderId, id, model.UpstreamModelId, native.ModelType,
            UpstreamProtocol.OpenAiImages, "https://relay.example/", Guid.NewGuid().ToString("N"), protector.Protect("synthetic-custom-key"));
        await repo.SaveProviderModelConnectionAsync(model, model with { CustomConnectionJson = custom.Serialize() });
        Assert.Same(snapshot, runtime.CurrentSnapshot);
        var ledger = new InMemoryUsageLedger();
        var service = new BailianImageGenerationService(runtime, new NoUpstreamFactory(), ledger,
            host.Services.GetRequiredService<IProviderCredentialDispatchValidator>(), NullLogger<BailianImageGenerationService>.Instance);

        var result = await service.GenerateAsync("plan", "fixture prompt", "1280*720", CancellationToken.None, explicitId ? id : null);

        Assert.Equal(422, result.Status);
        Assert.Equal("bailian_image_generation_model_unavailable", result.Error);
        Assert.Empty(await ledger.GetRecentAsync());
    }

    private static void Verify(BailianNativeModel model, ModelType type, string upstreamId, string localId, bool fallback)
    {
        Assert.Equal(type, model.ModelType);
        Assert.Equal(upstreamId, model.UpstreamModelId);
        Assert.Equal(localId, model.GetProviderModelId("plan"));
        Assert.Equal(fallback, model.AllowsImplicitLegacy);
        Assert.StartsWith(BailianMediaProvider.TokenPlanBaseUrl + "/", model.TokenPlanEndpoint, StringComparison.Ordinal);
    }

    private sealed class NoUpstreamFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("An invalid model must not dispatch.");
    }
}
