using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;

namespace LLMGateway.Tests;

public sealed class InternalModelPickerCatalogTests
{
    [Fact]
    public void EmptySystemOneAndNativeMediaCannotBreakChatPickers()
    {
        var empty = new StoredProvider("pending", "未配置", "", "", false, 0, Protocol: UpstreamProtocol.SystemOne);
        Assert.False(InternalModelPickerCatalog.Includes(empty));
        Assert.True(InternalModelPickerCatalog.Includes(empty with { BaseUrl = "https://example.invalid" }));
        Assert.False(InternalModelPickerCatalog.Includes(empty with { Kind = ProviderKind.BailianTokenPlan }));
        Assert.True(InternalModelPickerCatalog.Includes(empty with { Kind = ProviderKind.CodexOAuth, Protocol = UpstreamProtocol.Responses }));
    }

    [Fact]
    public void ManualVisionIncludesEditorDefaultsAndAliasesButNotDisabledOrIncompatibleRoutes()
    {
        var catalog = new GatewayCatalog();
        var on = new CapabilityProfile([Capability.Vision]);
        var off = new CapabilityProfile(new Dictionary<Capability, CapabilityState> { [Capability.Vision] = CapabilityState.Unsupported });
        catalog.ReplaceAll(
            [new Provider("api", "API", "https://example.invalid"),
             new Provider("oauth", "Codex", "", ProviderKind.CodexOAuth),
             new Provider("acp", "ACP", "", ProviderKind.AcpAgent),
             new Provider("off", "Off", "", ProviderKind.AntigravityOAuth, isEnabled: false)],
            [new ProviderModel("known", "api", "known", on),
             new ProviderModel("oauth-model", "oauth", "imported", publicModelId: "legacy"),
             new ProviderModel("unsupported", "api", "unsupported", off),
             new ProviderModel("disabled", "api", "disabled", on, isEnabled: false),
             new ProviderModel("hidden", "off", "hidden", on),
             new ProviderModel("agent", "acp", "agent", on),
             new ProviderModel("embedding", "api", "embedding", modelTypes: [ModelType.Embedding]),
             new ProviderModel("decision", "api", "decision", on, protocolOverride: UpstreamProtocol.SystemOne)],
            [ExposedModel.Direct("visible", "Alias", new DirectModelMapping("known")),
             ExposedModel.Direct("disabled-provider", "Disabled provider", new DirectModelMapping("hidden")),
             ExposedModel.Direct("disabled-target", "Disabled model", new DirectModelMapping("disabled")),
             ExposedModel.Direct("inactive", "Inactive", new DirectModelMapping("known", false))]);

        var ids = catalog.GetInternalModels()
            .Where(model => InternalModelPickerCatalog.CanSelectForVision(model, catalog))
            .Select(model => model.PublicModelId).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["API/known", "Codex/imported", "visible"], ids);
        Assert.Equal("Codex/imported", catalog.FindEnabledByPublicModelId("legacy")!.PublicModelId);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void UntestedMemberHonorsPoolPolicy(bool reuse, bool allowUnknown, bool expected)
    {
        var catalog = new GatewayCatalog();
        var pool = ExposedModel.Race("pool", "Pool", new RaceModelConfig([new RaceModelMember("candidate")],
            allowUnknownCapabilities: allowUnknown, enableInternalReuse: reuse));
        catalog.ReplaceAll([new Provider("api", "API", "https://example.invalid")],
            [new ProviderModel("candidate", "api", "unknown")], [pool]);
        Assert.Equal(expected, InternalModelPickerCatalog.CanSelectForVision(pool, catalog));
        Assert.Equal(expected, ImageRecognitionTools.CanUseRaceForVision(pool, catalog));
    }

    [Fact]
    public void SpeechRecognitionPickerIncludesOnlyEnabledAsrModelsIncludingBailianNativeMedia()
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            [new Provider("api", "API", "https://example.invalid"),
             new Provider("acp", "ACP", "", ProviderKind.AcpAgent),
             new Provider("off", "Off", "https://off.invalid", isEnabled: false)],
            [new ProviderModel("asr-1", "api", "whisper-1", modelTypes: [ModelType.SpeechRecognition]),
             new ProviderModel("chat-1", "api", "gpt-5", modelTypes: [ModelType.TextGeneration]),
             new ProviderModel("tts-1", "api", "tts-1", modelTypes: [ModelType.SpeechSynthesis]),
             new ProviderModel("embed-1", "api", "text-embedding-3-small", modelTypes: [ModelType.Embedding]),
             new ProviderModel("asr-disabled", "api", "whisper-off", isEnabled: false, modelTypes: [ModelType.SpeechRecognition]),
             new ProviderModel("asr-hidden", "off", "whisper-hidden", modelTypes: [ModelType.SpeechRecognition]),
             new ProviderModel("asr-acp", "acp", "whisper-acp", modelTypes: [ModelType.SpeechRecognition])],
            [ExposedModel.Direct("asr-alias", "ASR Alias", new DirectModelMapping("asr-1")),
             ExposedModel.Race("asr-pool", "ASR Pool", new RaceModelConfig([new RaceModelMember("asr-1")], enableInternalReuse: true))]);

        var snapshot = new StoredGatewaySnapshot(
            Providers:
            [
                new StoredProvider("bailian-plan", "百炼套餐", BailianMediaProvider.TokenPlanBaseUrl, "", true, 0, Kind: ProviderKind.BailianTokenPlan),
                new StoredProvider("bailian-off", "百炼停用", BailianMediaProvider.PayAsYouGoBaseUrl, "", false, 1, Kind: ProviderKind.BailianPayAsYouGo)
            ],
            ProviderModels:
            [
                new StoredProviderModel("bailian-plan-asr", "bailian-plan", BailianMediaProvider.TranscriptionModel, BailianMediaProvider.TranscriptionModel, "{}", true, 0,
                    ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.SpeechRecognition]), PrimaryModelType: ModelType.SpeechRecognition),
                new StoredProviderModel("bailian-plan-tts", "bailian-plan", BailianMediaProvider.SynthesisModel, BailianMediaProvider.SynthesisModel, "{}", true, 1,
                    ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.SpeechSynthesis]), PrimaryModelType: ModelType.SpeechSynthesis),
                new StoredProviderModel("bailian-off-asr", "bailian-off", BailianMediaProvider.TranscriptionModel, BailianMediaProvider.TranscriptionModel, "{}", true, 2,
                    ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.SpeechRecognition]), PrimaryModelType: ModelType.SpeechRecognition)
            ],
            ExposedModels: [],
            LocalApiKeys: [],
            RacePools: []);

        var options = InternalModelPickerCatalog.ListSpeechRecognitionOptions(snapshot, catalog);
        Assert.Equal(["API/whisper-1", "asr-alias", "bailian-plan-asr"], options.Select(o => o.SettingValue).Order(StringComparer.Ordinal).ToArray());
        Assert.Contains(options, o => o.SettingValue == "bailian-plan-asr" && o.DisplayText == "qwen-audio-3.0-asr-flash · 百炼套餐");
    }
}
