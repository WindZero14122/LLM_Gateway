namespace LLMGateway.Core;

/// <summary>Billing modes for the dedicated native Bailian media adapters.</summary>
public static class BailianMediaProvider
{
    public const string TokenPlanBaseUrl = "https://token-plan.cn-beijing.maas.aliyuncs.com";
    public const string PayAsYouGoBaseUrl = "https://dashscope.aliyuncs.com";
    public const string TranscriptionPath = "/api/v1/services/aigc/multimodal-generation/generation";
    public const string TranscriptionModel = "qwen-audio-3.0-asr-flash";
    public const string SynthesisPath = "/api/v1/services/audio/tts/SpeechSynthesizer";
    public const string SynthesisModel = "qwen-audio-3.0-tts-plus";
    public const string ImageGenerationPath = TranscriptionPath;
    public const string ImageGenerationModel = "wan2.7-image";
    public const string VideoGenerationPath = "/api/v1/services/aigc/video-generation/video-synthesis";
    public const string VideoTaskPath = "/api/v1/tasks/";
    public const string VideoGenerationModel = "wan3.0-video";

    public static string TranscriptionModelId(string providerId) => BailianNativeModelCatalog.Transcription.GetProviderModelId(providerId);

    public static bool IsNativeMedia(ProviderKind kind)
        => kind is ProviderKind.BailianTokenPlan or ProviderKind.BailianPayAsYouGo;

    public static string BaseUrl(ProviderKind kind) => kind switch
    {
        ProviderKind.BailianTokenPlan => TokenPlanBaseUrl,
        ProviderKind.BailianPayAsYouGo => PayAsYouGoBaseUrl,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static bool HasFixedEndpoint(ProviderKind kind, string value)
        => IsNativeMedia(kind) && string.Equals(value, BaseUrl(kind), StringComparison.Ordinal);

    public static bool AcceptsApiKey(ProviderKind kind, string value)
    {
        if (!IsNativeMedia(kind) || value.Length is < 9 or > 256 ||
            !value.StartsWith("sk-", StringComparison.Ordinal) ||
            !value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return false;
        var isPlanKey = value.StartsWith("sk-sp-", StringComparison.Ordinal);
        return isPlanKey == (kind == ProviderKind.BailianTokenPlan);
    }
}
