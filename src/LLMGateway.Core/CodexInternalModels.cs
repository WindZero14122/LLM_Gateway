namespace LLMGateway.Core;

/// <summary>Exact Codex feature model identities; these never become public catalog entries.</summary>
public static class CodexInternalModels
{
    /// <summary>The client's hidden model used for automatic thread titles.</summary>
    public const string ThreadTitle = "gpt-5.6-luna";

    /// <summary>The current Codex desktop title model observed in routed title requests.</summary>
    public const string CurrentThreadTitle = "gpt-6-luna";

    public const string AutoReview = "codex-auto-review";
    public const string UnifiedContextWindowCapProperty = "unified_context_window_cap";
    public static bool IsAutoReviewModel(string? slug) => string.Equals(slug, AutoReview, StringComparison.Ordinal);
    public static bool IsInternalModel(string? slug) => IsThreadTitleModel(slug) || IsAutoReviewModel(slug);

    public static bool IsThreadTitleModel(string? slug)
        => string.Equals(slug, ThreadTitle, StringComparison.Ordinal) ||
           string.Equals(slug, CurrentThreadTitle, StringComparison.Ordinal);
}
