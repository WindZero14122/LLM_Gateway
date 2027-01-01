using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class ProviderBasicTestSummaryTests
{
    [Fact]
    public void Summarize_WhenAllBasicTestsPassed_ReturnsPassed()
    {
        var results = Results(
            (TestCapabilityKeys.Text, TestStatus.Passed),
            (TestCapabilityKeys.ToolCalling, TestStatus.Passed),
            (TestCapabilityKeys.Vision, TestStatus.Passed));

        Assert.Equal("基础测试：通过", ProviderBasicTestSummary.Format(results));
    }

    [Fact]
    public void Summarize_WhenAllBasicTestsFailed_ReturnsFailed()
    {
        var results = Results(
            (TestCapabilityKeys.Text, TestStatus.Failed),
            (TestCapabilityKeys.ToolCalling, TestStatus.Failed),
            (TestCapabilityKeys.Vision, TestStatus.Failed));

        Assert.Equal("基础测试：不通过", ProviderBasicTestSummary.Format(results));
    }

    [Fact]
    public void Summarize_WhenSomeTestsPassedAndSomeFailed_ReturnsPartial()
    {
        var results = Results(
            (TestCapabilityKeys.Text, TestStatus.Passed),
            (TestCapabilityKeys.ToolCalling, TestStatus.Failed),
            (TestCapabilityKeys.Vision, TestStatus.Passed));

        Assert.Equal("基础测试：部分通过", ProviderBasicTestSummary.Format(results));
    }

    [Fact]
    public void Summarize_WhenAnyBasicTestIsInconclusive_ReturnsPartial()
    {
        var results = Results(
            (TestCapabilityKeys.Text, TestStatus.Passed),
            (TestCapabilityKeys.ToolCalling, TestStatus.Inconclusive),
            (TestCapabilityKeys.Vision, TestStatus.Passed));

        Assert.Equal("基础测试：部分通过", ProviderBasicTestSummary.Format(results));
    }

    [Fact]
    public void Summarize_WhenOneBasicTestIsMissing_ReturnsPartial()
    {
        var results = Results(
            (TestCapabilityKeys.Text, TestStatus.Passed),
            (TestCapabilityKeys.ToolCalling, TestStatus.Passed));

        Assert.Equal("基础测试：部分通过", ProviderBasicTestSummary.Format(results));
    }

    [Fact]
    public void Summarize_WhenOnlyFailuresArePresentButSomeTestsAreMissing_ReturnsPartial()
    {
        var results = Results(
            (TestCapabilityKeys.Text, TestStatus.Failed),
            (TestCapabilityKeys.ToolCalling, TestStatus.Failed));

        Assert.Equal("基础测试：部分通过", ProviderBasicTestSummary.Format(results));
    }

    [Fact]
    public void Summarize_WhenThereAreNoBasicTestResults_ReturnsUntested()
    {
        Assert.Equal("基础测试：未测试", ProviderBasicTestSummary.Format(
            new Dictionary<string, ModelTestResult>()));
    }

    [Fact]
    public void Summarize_WhenAllBasicTestsAreUntested_ReturnsUntested()
    {
        var results = Results(
            (TestCapabilityKeys.Text, TestStatus.Untested),
            (TestCapabilityKeys.ToolCalling, TestStatus.Untested),
            (TestCapabilityKeys.Vision, TestStatus.Untested));

        Assert.Equal("基础测试：未测试", ProviderBasicTestSummary.Format(results));
        Assert.Empty(ProviderBasicTestSummary.Format(results, hideUntested: true));
    }

    [Fact]
    public void Summarize_IgnoresResultsOutsideBasicSuite()
    {
        var results = Results((TestCapabilityKeys.Streaming, TestStatus.Passed));

        Assert.Equal("基础测试：未测试", ProviderBasicTestSummary.Format(results));
    }

    private static IReadOnlyDictionary<string, ModelTestResult> Results(
        params (string Capability, TestStatus Status)[] values)
        => values.ToDictionary(
            item => item.Capability,
            item => item.Status switch
            {
                TestStatus.Passed => ModelTestResult.Passed(item.Capability, "passed", TestSource.AutoTest),
                TestStatus.Failed => ModelTestResult.Failed(item.Capability, "failed", TestSource.AutoTest),
                TestStatus.Inconclusive => ModelTestResult.Inconclusive(item.Capability, "inconclusive", TestSource.AutoTest),
                _ => new ModelTestResult(item.Capability, TestStatus.Untested, "untested", TestSource.AutoTest, DateTimeOffset.UtcNow)
            });
}
