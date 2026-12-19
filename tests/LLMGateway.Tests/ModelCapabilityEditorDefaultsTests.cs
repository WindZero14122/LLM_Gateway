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
    public void Reasoning_editor_unlocks_configured_strengths_when_supported()
    {
        var configured = new[] { ReasoningEffort.Low, ReasoningEffort.High };
        var editorValues = ModelCapabilityEditorDefaults.ResolveReasoningEfforts(
            CapabilityState.Supported,
            configured);
        Assert.Equal(configured, editorValues);
        Assert.True(ModelCapabilityEditorDefaults.IsEnabled(Capability.Reasoning, CapabilityState.Supported));
        Assert.False(ModelCapabilityEditorDefaults.IsEnabled(Capability.Reasoning, CapabilityState.Unsupported));
    }

    [Fact]
    public void New_Codex_OAuth_models_default_to_all_editor_reasoning_efforts()
    {
        var defaults = ModelCapabilityEditorDefaults.GetProviderSpecificNewModelReasoningEfforts(ProviderKind.CodexOAuth);

        Assert.Equal(
            new[] { ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.XHigh, ReasoningEffort.Max },
            defaults);
        Assert.DoesNotContain(ReasoningEffort.None, defaults!);
        Assert.DoesNotContain(ReasoningEffort.Minimal, defaults!);
        Assert.Equal(
            defaults,
            ModelCapabilityEditorDefaults.ResolveReasoningEfforts(CapabilityState.Supported, defaults));
    }

    [Fact]
    public void Existing_Codex_OAuth_models_resolve_all_editor_reasoning_efforts()
    {
        var resolved = ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
            CapabilityState.Supported,
            [ReasoningEffort.High],
            ProviderKind.CodexOAuth);

        Assert.Equal(
            new[] { ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.XHigh, ReasoningEffort.Max },
            resolved);
    }

    [Fact]
    public void Unsupported_Codex_OAuth_models_do_not_gain_reasoning_efforts()
        => Assert.Empty(ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
            CapabilityState.Unsupported,
            null,
            ProviderKind.CodexOAuth));

    [Fact]
    public void Explicit_Codex_OAuth_reasoning_values_keep_existing_unlock_semantics()
        => Assert.Equal(
            new[] { ReasoningEffort.High },
            ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
                CapabilityState.Unsupported,
                [ReasoningEffort.High],
                ProviderKind.CodexOAuth));

    [Fact]
    public void Provider_reasoning_override_does_not_affect_other_providers()
        => Assert.Equal(
            new[] { ReasoningEffort.High },
            ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
                CapabilityState.Supported,
                [ReasoningEffort.High],
                ProviderKind.AntigravityOAuth));

    [Theory]
    [InlineData(ProviderKind.AntigravityOAuth)]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey)]
    public void Other_new_models_keep_their_existing_reasoning_default_behavior(ProviderKind providerKind)
    {
        Assert.Null(ModelCapabilityEditorDefaults.GetProviderSpecificNewModelReasoningEfforts(providerKind));
        Assert.Equal(
            new[] { ReasoningEffort.Low, ReasoningEffort.High, ReasoningEffort.Max },
            ModelCapabilityEditorDefaults.ResolveReasoningEfforts(CapabilityState.Unknown, null));
    }

    [Fact]
    public void Reasoning_editor_preserves_configured_strengths_while_disabled()
    {
        var configured = new[] { ReasoningEffort.Medium, ReasoningEffort.Max };
        var editorValues = ModelCapabilityEditorDefaults.ResolveReasoningEfforts(
            CapabilityState.Unsupported,
            configured);

        Assert.Equal(configured, editorValues);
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
    [Theory]
    [InlineData(CapabilityState.Unknown, false, null)]
    [InlineData(CapabilityState.Unknown, true, CapabilityState.Supported)]
    [InlineData(CapabilityState.Unsupported, false, null)]
    [InlineData(CapabilityState.Unsupported, true, CapabilityState.Supported)]
    [InlineData(CapabilityState.Supported, true, null)]
    [InlineData(CapabilityState.Supported, false, CapabilityState.Unsupported)]
    public void Media_toggle_records_change_only_if_not_equal_to_initial_ui_value(
        CapabilityState stored, bool on, CapabilityState? change)
        => Assert.Equal(change, ModelCapabilityEditorDefaults.ResolveMediaToggleEdit(stored, on));

    [Fact]
    public void Hidden_flags_are_preserved_with_absent_and_explicit_unknown_distinct()
    {
        var stored = CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
        {
            [Capability.Streaming] = CapabilityState.Supported,
            [Capability.StructuredOutput] = CapabilityState.Unsupported,
            [Capability.ToolCalling] = CapabilityState.Unknown,
            [Capability.Audio] = CapabilityState.Unknown,
            [Capability.Reasoning] = CapabilityState.Unsupported,
            [Capability.Vision] = CapabilityState.Unknown
        });

        var unchanged = ModelCapabilityEditorDefaults.ResolveEditedCapabilities(
            stored, ModelType.Embedding, new Dictionary<Capability, CapabilityState>(), visionEnabled: null);
        Assert.Equal(stored, unchanged);
        Assert.False(unchanged.States.ContainsKey(Capability.Video));

        var edited = ModelCapabilityEditorDefaults.ResolveEditedCapabilities(
            stored, ModelType.TextGeneration, new Dictionary<Capability, CapabilityState>
            {
                [Capability.Video] = CapabilityState.Supported
            }, visionEnabled: false);
        Assert.True(edited.Supports(Capability.Video));
        foreach (var flag in new[] { Capability.Streaming, Capability.StructuredOutput, Capability.ToolCalling, Capability.Audio, Capability.Reasoning })
            Assert.Equal(stored.States[flag], edited.States[flag]);
    }
}
