namespace LLMGateway.Core;

/// <summary>OpenCode Zen/Go use one opaque API key as a Bearer token.</summary>
public static class OpenCodeApiKeyFormat
{
    public static bool IsSingleToken(string? value)
        => !string.IsNullOrEmpty(value) &&
           !value.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character));
}
