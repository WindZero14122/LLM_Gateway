namespace LLMGateway.Core;

/// <summary>Only verified operations already served by the dedicated Bailian Token Plan adapters.</summary>
public static class BailianNativeModelCatalog
{
    public static BailianNativeModel Transcription { get; } = new(ModelType.SpeechRecognition,
        BailianMediaProvider.TranscriptionModel, "-asr", BailianMediaProvider.TranscriptionPath, AllowsImplicitLegacy: false);
    public static BailianNativeModel Synthesis { get; } = new(ModelType.SpeechSynthesis,
        BailianMediaProvider.SynthesisModel, "-tts", BailianMediaProvider.SynthesisPath, AllowsImplicitLegacy: true);
    public static BailianNativeModel ImageGeneration { get; } = new(ModelType.ImageGeneration,
        BailianMediaProvider.ImageGenerationModel, "-image", BailianMediaProvider.ImageGenerationPath, AllowsImplicitLegacy: true);
    public static BailianNativeModel VideoGeneration { get; } = new(ModelType.VideoGeneration,
        BailianMediaProvider.VideoGenerationModel, "-video", BailianMediaProvider.VideoGenerationPath, AllowsImplicitLegacy: true);

    public static IReadOnlyList<BailianNativeModel> Models { get; } =
        Array.AsReadOnly(new[] { Transcription, Synthesis, ImageGeneration, VideoGeneration });
}

public sealed record BailianNativeModel(
    ModelType ModelType, string UpstreamModelId, string LocalIdSuffix, string EndpointPath, bool AllowsImplicitLegacy)
{
    public string DisplayName => UpstreamModelId;
    public string ProtocolDisplayName => "百炼原生";
    public string TokenPlanEndpoint => BailianMediaProvider.TokenPlanBaseUrl + EndpointPath;
    public string GetProviderModelId(string providerId) => providerId + LocalIdSuffix;
}
