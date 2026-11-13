namespace LLMGateway.Core;

/// <summary>Canonical public API base URLs for the built-in OpenCode providers.</summary>
public static class OpenCodeProviderEndpoints
{
    public const string ZenBaseUrl = "https://opencode.ai/zen/v1";
    public const string GoBaseUrl = "https://opencode.ai/inference/go/openai/v1";
    public const string GoModelsUrl = "https://opencode.ai/inference/go/v1/models";
    public const string LegacyGoBaseUrl = "https://opencode.ai/zen/go/v1";
}
