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
    GoogleGemini = 5
}
