using LLMGateway.App;
using LLMGateway.Core;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ModelCardModalityLabelsTests
{
    [Theory]
    [InlineData(CapabilityState.Unknown, CapabilityState.Unknown, CapabilityState.Unknown, "上下文：1024k")]
    [InlineData(CapabilityState.Unsupported, CapabilityState.Unknown, CapabilityState.Supported, "音频  |  上下文：1024k")]
    [InlineData(CapabilityState.Supported, CapabilityState.Unsupported, CapabilityState.Unknown, "图片  |  上下文：1024k")]
    [InlineData(CapabilityState.Supported, CapabilityState.Supported, CapabilityState.Supported, "图片 · 视频 · 音频  |  上下文：1024k")]
    public void Only_explicitly_supported_input_modalities_appear_before_context(
        CapabilityState vision, CapabilityState video, CapabilityState audio, string expected)
    {
        var profile = new CapabilityProfile(new Dictionary<Capability, CapabilityState>
        {
            [Capability.Vision] = vision,
            [Capability.Video] = video,
            [Capability.Audio] = audio,
            [Capability.ToolCalling] = CapabilityState.Supported
        });

        Assert.Equal(expected, ModelCardModalityLabels.WithContext(profile, "上下文：1024k"));
    }
}
