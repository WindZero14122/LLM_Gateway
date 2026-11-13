namespace LLMGateway.Core;

/// <summary>Safely applies evidence from automatic model tests to declared capabilities.</summary>
public static class ModelTestCapabilityMergePolicy
{
    public sealed record MergeResult(CapabilityProfile Profile, IReadOnlyList<Capability> Conflicts);

    private static readonly IReadOnlyDictionary<string, Capability> CapabilityByTestKey =
        new Dictionary<string, Capability>(StringComparer.Ordinal)
        {
            [TestCapabilityKeys.Text] = Capability.TextGeneration,
            [TestCapabilityKeys.Streaming] = Capability.Streaming,
            [TestCapabilityKeys.Reasoning] = Capability.Reasoning,
            [TestCapabilityKeys.ToolCalling] = Capability.ToolCalling,
            [TestCapabilityKeys.Vision] = Capability.Vision,
            [TestCapabilityKeys.Video] = Capability.Video
        };

    public static MergeResult Merge(
        CapabilityProfile current,
        IReadOnlyDictionary<string, ModelTestResult> results,
        bool applyConflicts = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(results);

        var merged = current;
        var conflicts = new List<Capability>();
        foreach (var (key, result) in results)
        {
            if (!CapabilityByTestKey.TryGetValue(key, out var capability) || result.Status != TestStatus.Passed)
            {
                continue;
            }

            var currentState = merged.GetState(capability);
            if (currentState == CapabilityState.Unknown ||
                (currentState == CapabilityState.Unsupported && applyConflicts))
            {
                merged = merged.With(capability, CapabilityState.Supported);
            }

            if (currentState == CapabilityState.Unsupported)
            {
                conflicts.Add(capability);
            }
        }

        return new MergeResult(merged, Array.AsReadOnly(conflicts.Distinct().ToArray()));
    }
}
