namespace LLMGateway.Core;

/// <summary>Summarizes the Text, ToolCalling, and Vision results for a model's basic test suite.</summary>
public static class ProviderBasicTestSummary
{
    private static readonly string[] BasicCapabilityKeys =
    [
        TestCapabilityKeys.Text,
        TestCapabilityKeys.ToolCalling,
        TestCapabilityKeys.Vision
    ];

    /// <summary>Returns a concise Chinese summary for the three basic test capabilities.</summary>
    public static string Format(IReadOnlyDictionary<string, ModelTestResult> results, bool hideUntested = false)
    {
        ArgumentNullException.ThrowIfNull(results);

        var statuses = BasicCapabilityKeys
            .Where(results.ContainsKey)
            .Select(key => results[key].Status)
            .Where(status => status != TestStatus.Untested)
            .ToArray();

        if (statuses.Length == 0)
        {
            return hideUntested ? string.Empty : "基础测试：未测试";
        }

        if (statuses.Length == BasicCapabilityKeys.Length && statuses.All(status => status == TestStatus.Passed))
        {
            return "基础测试：通过";
        }

        if (statuses.Length == BasicCapabilityKeys.Length && statuses.All(status => status == TestStatus.Failed))
        {
            return "基础测试：不通过";
        }

        return "基础测试：部分通过";
    }
}
