namespace LLMGateway.Core;

/// <summary>Exact, reserved Codex internal model identities; never general-purpose aliases.</summary>
public static class CodexInternalModels
{
    public const string AutoReview = "codex-auto-review";

    public static bool IsInternalModel(string? slug)
        => string.Equals(slug, AutoReview, StringComparison.Ordinal);
}
