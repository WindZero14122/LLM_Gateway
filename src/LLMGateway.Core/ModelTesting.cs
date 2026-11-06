namespace LLMGateway.Core;

/// <summary>Provenance of a model capability/test conclusion.</summary>
public static class TestSource
{
    public const string UserConfigured = "UserConfigured";
    public const string BuiltIn = "BuiltIn";
    public const string AutoTest = "AutoTest";
    public const string ProviderInfo = "ProviderInfo";
}

/// <summary>
/// Latest result of a single model capability or performance test. The detail
/// string is user-facing; the metric JSON carries structured numbers (TTFT,
/// tokens/s, context tier, retrieval score, cache hit ratio, ...).
/// </summary>
public sealed record ModelTestResult(
    string CapabilityName,
    TestStatus Status,
    string Detail,
    string Source,
    DateTimeOffset TestedAtUtc,
    long? DurationMilliseconds = null,
    string? MetricJson = null,
    string? RawRequest = null,
    string? RawResponse = null)
{
    public static ModelTestResult Passed(string capabilityName, string detail, string source, long? durationMs = null, string? metricJson = null, string? rawRequest = null, string? rawResponse = null)
        => new(capabilityName, TestStatus.Passed, detail, source, DateTimeOffset.UtcNow, durationMs, metricJson, TruncatePayload(rawRequest), TruncatePayload(rawResponse));

    public static ModelTestResult Failed(string capabilityName, string detail, string source, long? durationMs = null, string? metricJson = null, string? rawRequest = null, string? rawResponse = null)
        => new(capabilityName, TestStatus.Failed, detail, source, DateTimeOffset.UtcNow, durationMs, metricJson, TruncatePayload(rawRequest), TruncatePayload(rawResponse));

    public static ModelTestResult Inconclusive(string capabilityName, string detail, string source, long? durationMs = null, string? metricJson = null, string? rawRequest = null, string? rawResponse = null)
        => new(capabilityName, TestStatus.Inconclusive, detail, source, DateTimeOffset.UtcNow, durationMs, metricJson, TruncatePayload(rawRequest), TruncatePayload(rawResponse));

    public static string? TruncatePayload(string? text, int maxChars = 8192)
    {
        if (text is null || text.Length <= maxChars)
        {
            return text;
        }

        return text[..maxChars] + $"... [截断，共 {text.Length} 字符]";
    }
}

/// <summary>Names used as keys in a ProviderModel's latest test result map.</summary>
public static class TestCapabilityKeys
{
    public const string Text = "Text";
    public const string Streaming = "Streaming";
    public const string Reasoning = "Reasoning";
    public const string ToolCalling = "ToolCalling";
    public const string Vision = "Vision";
    public const string Video = "Video";
    public const string ContextLimit = "ContextLimit";
    public const string ContextAttention = "ContextAttention";
    public const string Ttft = "Ttft";
    public const string TokenSpeed = "TokenSpeed";
    public const string PromptCache = "PromptCache";
    public const string ProviderConnection = "ProviderConnection";
}
