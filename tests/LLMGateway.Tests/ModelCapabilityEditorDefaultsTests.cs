using LLMGateway.Core;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ModelCapabilityEditorDefaultsTests
{
    [Fact]
    public void Vision_switch_defaults_to_enabled_only_when_not_explicitly_unsupported()
    {
        Assert.True(ModelCapabilityEditorDefaults.IsEnabled(Capability.Vision, CapabilityState.Unknown));
        Assert.True(ModelCapabilityEditorDefaults.IsEnabled(Capability.Vision, CapabilityState.Supported));
        Assert.False(ModelCapabilityEditorDefaults.IsEnabled(Capability.Vision, CapabilityState.Unsupported));
    }

    [Fact]
    public void Reasoning_switch_defaults_to_disabled_until_explicitly_supported()
    {
        Assert.False(ModelCapabilityEditorDefaults.IsEnabled(Capability.Reasoning, CapabilityState.Unknown));
        Assert.True(ModelCapabilityEditorDefaults.IsEnabled(Capability.Reasoning, CapabilityState.Supported));
        Assert.False(ModelCapabilityEditorDefaults.IsEnabled(Capability.Reasoning, CapabilityState.Unsupported));
    }

    [Fact]
    public void Text_model_editor_sets_text_support_and_preserves_other_states()
    {
        var stored = CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
        {
            [Capability.TextGeneration] = CapabilityState.Unsupported,
            [Capability.ToolCalling] = CapabilityState.Supported
        });
        var edited = new Dictionary<Capability, CapabilityState>
        {
            [Capability.ToolCalling] = CapabilityState.Unsupported,
            [Capability.Reasoning] = CapabilityState.Supported
        };

        var resolved = ModelCapabilityEditorDefaults.ResolveEditedCapabilities(
            stored,
            ModelType.TextGeneration,
            edited,
            visionEnabled: false);

        Assert.Equal(CapabilityState.Supported, resolved.GetState(Capability.TextGeneration));
        Assert.Equal(CapabilityState.Unsupported, resolved.GetState(Capability.Vision));
        Assert.Equal(CapabilityState.Unsupported, resolved.GetState(Capability.ToolCalling));
        Assert.Equal(CapabilityState.Supported, resolved.GetState(Capability.Reasoning));
    }

    [Fact]
    public void Non_text_model_editor_keeps_existing_text_declaration()
    {
        var stored = CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
        {
            [Capability.TextGeneration] = CapabilityState.Supported,
            [Capability.Vision] = CapabilityState.Unknown
        });

        var resolved = ModelCapabilityEditorDefaults.ResolveEditedCapabilities(
            stored,
            ModelType.Embedding,
            new Dictionary<Capability, CapabilityState>(),
            visionEnabled: true);

        Assert.Equal(CapabilityState.Supported, resolved.GetState(Capability.TextGeneration));
        Assert.Equal(CapabilityState.Supported, resolved.GetState(Capability.Vision));
    }
}
