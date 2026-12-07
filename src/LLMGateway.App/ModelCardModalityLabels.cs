using LLMGateway.Core;

namespace LLMGateway.App;

internal static class ModelCardModalityLabels
{
    private static readonly (Capability Capability, string Label)[] Inputs =
    [
        (Capability.Vision, "图片"),
        (Capability.Video, "视频"),
        (Capability.Audio, "音频")
    ];

    internal static string WithContext(CapabilityProfile profile, string context)
    {
        var labels = Inputs.Where(item => profile.GetState(item.Capability) == CapabilityState.Supported)
            .Select(static item => item.Label).ToArray();
        return labels.Length == 0 ? context : string.Join(" · ", labels) + "  |  " + context;
    }
}
