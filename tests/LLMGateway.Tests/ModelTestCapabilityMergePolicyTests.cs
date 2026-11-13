using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class ModelTestCapabilityMergePolicyTests
{
    [Fact]
    public void Passed_unknown_capability_is_adopted()
    {
        var merged = ModelTestCapabilityMergePolicy.Merge(
            CapabilityProfile.Empty,
            new Dictionary<string, ModelTestResult>
            {
                [TestCapabilityKeys.ToolCalling] = ModelTestResult.Passed(TestCapabilityKeys.ToolCalling, "ok", TestSource.AutoTest)
            });

        Assert.Equal(CapabilityState.Supported, merged.Profile.GetState(Capability.ToolCalling));
        Assert.Empty(merged.Conflicts);
    }

    [Theory]
    [InlineData(TestStatus.Failed)]
    [InlineData(TestStatus.Inconclusive)]
    public void Non_passed_result_never_changes_explicit_capability(TestStatus status)
    {
        var current = CapabilityProfile.Empty.With(Capability.ToolCalling, CapabilityState.Unsupported);
        var result = new ModelTestResult(TestCapabilityKeys.ToolCalling, status, "network error", TestSource.AutoTest, DateTimeOffset.UtcNow);

        var merged = ModelTestCapabilityMergePolicy.Merge(current, new Dictionary<string, ModelTestResult> { [TestCapabilityKeys.ToolCalling] = result });

        Assert.Equal(CapabilityState.Unsupported, merged.Profile.GetState(Capability.ToolCalling));
        Assert.Empty(merged.Conflicts);
    }

    [Fact]
    public void Passed_conflict_requires_explicit_application()
    {
        var current = CapabilityProfile.Empty.With(Capability.Vision, CapabilityState.Unsupported);
        var results = new Dictionary<string, ModelTestResult>
        {
            [TestCapabilityKeys.Vision] = ModelTestResult.Passed(TestCapabilityKeys.Vision, "visible", TestSource.AutoTest)
        };

        var pending = ModelTestCapabilityMergePolicy.Merge(current, results);
        var applied = ModelTestCapabilityMergePolicy.Merge(current, results, applyConflicts: true);

        Assert.Equal(CapabilityState.Unsupported, pending.Profile.GetState(Capability.Vision));
        Assert.Equal(new[] { Capability.Vision }, pending.Conflicts);
        Assert.Equal(CapabilityState.Supported, applied.Profile.GetState(Capability.Vision));
        Assert.Equal(new[] { Capability.Vision }, applied.Conflicts);
    }
}
