namespace LLMGateway.Core;

/// <summary>Exact, reserved Codex internal model identities; never general-purpose aliases.</summary>
public static class CodexInternalModels
{
    public const string AutoReview = "codex-auto-review";
    public const string ThreadTitle = "gpt-5.6-luna";

    // This model is also usable through an explicit public mapping. Only a
    // positively identified title request may use the implicit OAuth route.
    public static bool IsThreadTitleModel(string? slug)
        => string.Equals(slug, ThreadTitle, StringComparison.Ordinal);

    public static bool IsInternalModel(string? slug)
        => string.Equals(slug, AutoReview, StringComparison.Ordinal);
}
