namespace LLMGateway.Core;

public static class CompatibleModelProtocolPolicy
{
    public static UpstreamProtocol? ProtocolFor(ModelType type) => type switch
    {
        ModelType.ImageGeneration => UpstreamProtocol.OpenAiImages,
        ModelType.VideoGeneration => UpstreamProtocol.OpenAiVideos,
        ModelType.SpeechSynthesis => UpstreamProtocol.OpenAiSpeech,
        ModelType.SpeechRecognition => UpstreamProtocol.OpenAiTranscriptions,
        ModelType.Rerank => UpstreamProtocol.CompatibleRerank,
        ModelType.Embedding => UpstreamProtocol.OpenAiEmbeddings,
        _ => null
    };

    public static string? LabelFor(UpstreamProtocol protocol) => protocol switch
    {
        UpstreamProtocol.OpenAiImages => "OpenAI Images",
        UpstreamProtocol.OpenAiVideos => "OpenAI Videos",
        UpstreamProtocol.OpenAiSpeech => "OpenAI Speech",
        UpstreamProtocol.OpenAiTranscriptions => "OpenAI Transcriptions",
        UpstreamProtocol.CompatibleRerank => "兼容 Rerank",
        UpstreamProtocol.OpenAiEmbeddings => "OpenAI Embeddings",
        _ => VendorModelProtocols.Find(protocol)?.Label
    };

    public static string? RequestPath(ModelType type) => type switch
    {
        ModelType.ImageGeneration => "/v1/images/generations",
        ModelType.VideoGeneration => "/v1/videos",
        ModelType.SpeechSynthesis => "/v1/audio/speech",
        ModelType.SpeechRecognition => "/v1/audio/transcriptions",
        ModelType.Rerank => "/v1/rerank",
        ModelType.Embedding => "/v1/embeddings",
        _ => null
    };

    // Only derive a fixed path on the configured origin. Native Bailian contracts are separate.
    public static bool TryResolve(ModelType type, string? baseUrl, out Uri? endpoint)
    {
        endpoint = null;
        if (RequestPath(type) is not { } path || !SpecialModelEndpointPolicy.TryReadBaseUrl(baseUrl, out var uri))
            return false;
        endpoint = SpecialModelEndpointPolicy.ResolveOperation(uri!, path);
        return true;
    }

    public static bool IsCompatibleProviderProtocol(UpstreamProtocol? protocol)
        => protocol is UpstreamProtocol.ChatCompletions or UpstreamProtocol.Responses;

    public static bool IsDedicated(UpstreamProtocol? protocol)
        => protocol is { } value && LabelFor(value) is not null;
}
