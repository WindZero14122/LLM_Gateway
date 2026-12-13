namespace LLMGateway.Core;

/// <summary>Opt-in defaults scoped to a routing feature, never to all traffic for a provider.</summary>
public static class ReasoningDefaults
{
    public const string VisionSettingKey = "Mcp.VisionDefaultReasoningEffort";
    public const string ReviewSettingKey = "Inspiration.ReviewDefaultReasoningEffort";

    public static ReasoningEffort? Normalize(ReasoningEffort? effort)
        => effort is ReasoningEffort.Low or ReasoningEffort.Medium or ReasoningEffort.High
            or ReasoningEffort.XHigh or ReasoningEffort.Max ? effort : null;

    public static ReasoningEffort? Parse(string? value)
        => Enum.TryParse<ReasoningEffort>(value?.Trim(), true, out var effort) &&
           string.Equals(effort.ToString(), value?.Trim(), StringComparison.OrdinalIgnoreCase)
            ? Normalize(effort) : null;
}
