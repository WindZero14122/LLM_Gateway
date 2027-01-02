namespace LLMGateway.Core;

public sealed record VendorModelProtocol(UpstreamProtocol Protocol, ModelType Type, string Label, string GatewayPath, string UpstreamPath);

public static class VendorModelProtocols
{
    public const string MultimodalPath = "/api/v1/services/aigc/multimodal-generation/generation";
    public const string SpeechSynthesizerPath = "/api/v1/services/audio/tts/SpeechSynthesizer";
    public const string VideoPath = "/api/v1/services/aigc/video-generation/video-synthesis";
    public const string TaskPath = "/api/v1/tasks/";
    public const string TextEmbeddingPath = "/api/v1/services/embeddings/text-embedding/text-embedding";
    public const string MultimodalEmbeddingPath = "/api/v1/services/embeddings/multimodal-embedding/multimodal-embedding";
    public const string RerankPath = "/api/v1/services/rerank/text-rerank/text-rerank";
    private const string MiMoPath = "/v1/chat/completions";
    private const string CompatibleImagesPath = "/compatible-mode/v1/images/generations";

    public static IReadOnlyList<VendorModelProtocol> All { get; } = Array.AsReadOnly<VendorModelProtocol>(
    [
        new(UpstreamProtocol.BailianTextEmbedding, ModelType.Embedding, "百炼原生文本向量", TextEmbeddingPath, TextEmbeddingPath),
        new(UpstreamProtocol.BailianMultimodalEmbedding, ModelType.Embedding, "百炼原生多模态向量", MultimodalEmbeddingPath, MultimodalEmbeddingPath),
        new(UpstreamProtocol.BailianRerank, ModelType.Rerank, "百炼原生重排序", RerankPath, RerankPath),
        new(UpstreamProtocol.BailianImages, ModelType.ImageGeneration, "百炼原生文生图", "/v1/bailian/images", MultimodalPath),
        new(UpstreamProtocol.BailianSpeech, ModelType.SpeechSynthesis, "百炼原生语音合成（Qwen3-TTS 系列）", "/v1/bailian/audio/speech", MultimodalPath),
        new(UpstreamProtocol.BailianAudio3Speech, ModelType.SpeechSynthesis, "百炼原生语音合成（Qwen-Audio-3.0-TTS 系列）", "/v1/bailian/audio3/speech", SpeechSynthesizerPath),
        new(UpstreamProtocol.BailianAudio4Speech, ModelType.SpeechSynthesis, "百炼原生语音合成（Qwen-Audio-4-TTS 系列）", "/v1/bailian/audio4/speech", SpeechSynthesizerPath),
        new(UpstreamProtocol.BailianTranscriptions, ModelType.SpeechRecognition, "百炼原生语音识别（Qwen3-ASR 系列）", "/v1/bailian/audio/transcriptions", MultimodalPath),
        new(UpstreamProtocol.BailianAudio3Transcriptions, ModelType.SpeechRecognition, "百炼原生语音识别（Qwen-Audio-3.0-ASR 系列）", "/v1/bailian/audio3/transcriptions", MultimodalPath),
        new(UpstreamProtocol.BailianAudio4Transcriptions, ModelType.SpeechRecognition, "百炼原生语音识别（Qwen-Audio-4-ASR 系列）", "/v1/bailian/audio4/transcriptions", MultimodalPath),
        new(UpstreamProtocol.BailianVideos, ModelType.VideoGeneration, "百炼原生视频生成", "/v1/bailian/videos", VideoPath),
        new(UpstreamProtocol.MiMoSpeech, ModelType.SpeechSynthesis, "小米 MiMo 语音合成", "/v1/mimo/audio/speech", MiMoPath),
        new(UpstreamProtocol.MiMoTranscriptions, ModelType.SpeechRecognition, "小米 MiMo 语音识别", "/v1/mimo/audio/transcriptions", MiMoPath),
        new(UpstreamProtocol.BailianCompatibleImages, ModelType.ImageGeneration, "百炼 OpenAI Images", "/v1/images/generations", CompatibleImagesPath)
    ]);

    public static VendorModelProtocol? Find(UpstreamProtocol? protocol) => All.FirstOrDefault(item => item.Protocol == protocol);

    public static bool TryResolve(VendorModelProtocol protocol, string? baseUrl, out Uri? endpoint)
    {
        endpoint = null;
        if (!SpecialModelEndpointPolicy.TryReadBaseUrl(baseUrl, out var uri)) return false;
        endpoint = SpecialModelEndpointPolicy.ResolveOperation(uri!, protocol.UpstreamPath);
        return true;
    }
}
