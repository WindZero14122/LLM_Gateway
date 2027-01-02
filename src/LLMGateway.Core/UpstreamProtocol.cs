namespace LLMGateway.Core;

/// <summary>
/// Protocol spoken by a provider's upstream endpoint. The value is a routing
/// preference; adapters preserve the public protocol when the two sides differ.
/// </summary>
public enum UpstreamProtocol
{
    ChatCompletions = 0,
    Responses = 1,
    AnthropicMessages = 2,
    SystemOne = 3,
    OpenAiDecisions = 4,
    GoogleGemini = 5,
    OpenAiImages = 6,
    OpenAiVideos = 7,
    OpenAiSpeech = 8,
    OpenAiTranscriptions = 9,
    CompatibleRerank = 10,
    OpenAiEmbeddings = 11,
    CompatibleSystemOne = 12,
    BailianTextEmbedding = 13,
    BailianMultimodalEmbedding = 14,
    BailianRerank = 15,
    BailianImages = 16,
    BailianSpeech = 17,
    BailianTranscriptions = 18,
    BailianVideos = 19,
    MiMoSpeech = 20,
    MiMoTranscriptions = 21,
    BailianCompatibleImages = 22,
    BailianAudio3Transcriptions = 23,
    BailianAudio3Speech = 24,
    BailianAudio4Transcriptions = 25,
    BailianAudio4Speech = 26
}
