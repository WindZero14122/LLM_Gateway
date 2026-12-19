using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class ModelEditorProtocolLabelsTests
{
    [Theory]
    [InlineData(UpstreamProtocol.ChatCompletions, "Chat Completions")]
    [InlineData(UpstreamProtocol.Responses, "Responses")]
    [InlineData(UpstreamProtocol.AnthropicMessages, "Anthropic Messages")]
    public void Explicit_text_wire_protocol_and_type_show_the_same_relationship(UpstreamProtocol protocol, string label)
    {
        var context = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.ChatCompletions);
        var type = ModelType.TextGeneration;
        var typeLabel = ModelTypeEditorPolicy.LabelFor(type);
        Assert.Equal($"{typeLabel}（{label} 协议）", ModelEditorProtocolLabels.ModelTypeLabel(type, context, protocol));
        Assert.Equal($"{label}（{typeLabel}模型类型）", ModelEditorProtocolLabels.ProtocolLabel(type, context, protocol));
    }

    [Fact]
    public void Inherited_protocol_uses_only_the_selected_providers_effective_protocol()
    {
        var context = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.Responses);
        Assert.Contains("Responses", ModelEditorProtocolLabels.ProtocolLabel(ModelType.TextGeneration, context, null));
        Assert.Contains("Responses", ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, context));
        Assert.DoesNotContain("Chat Completions", ModelEditorProtocolLabels.ProtocolLabel(ModelType.TextGeneration, context, null));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, context with { ProviderProtocol = null }));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ProtocolLabel(ModelType.TextGeneration, context with { ProviderProtocol = (UpstreamProtocol)255 }, null));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, context with { ProviderKind = null }, UpstreamProtocol.Responses));
    }

    [Theory]
    [InlineData(ModelType.ImageGeneration)]
    [InlineData(ModelType.VideoGeneration)]
    [InlineData(ModelType.SpeechSynthesis)]
    [InlineData(ModelType.SpeechRecognition)]
    [InlineData(ModelType.Embedding)]
    [InlineData(ModelType.Rerank)]
    public void Metadata_alone_does_not_make_a_protocol_callable(ModelType type)
    {
        var context = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.ChatCompletions);
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol, ModelEditorProtocolLabels.ModelTypeLabel(type, context));
        Assert.Equal("Chat Completions", ModelEditorProtocolLabels.ProtocolLabel(type, context, UpstreamProtocol.ChatCompletions));
    }

    [Theory]
    [InlineData(ModelType.ImageGeneration)]
    [InlineData(ModelType.VideoGeneration)]
    [InlineData(ModelType.SpeechSynthesis)]
    [InlineData(ModelType.SpeechRecognition)]
    public void Native_Bailian_descriptor_is_scoped_to_exact_kind_and_type(ModelType type)
    {
        var context = new ModelEditorProtocolContext(ProviderKind.BailianTokenPlan, UpstreamProtocol.ChatCompletions,
            NativeProtocol: new(ProviderKind.BailianTokenPlan, type, "百炼原生"));
        var model = ModelTypeEditorPolicy.LabelFor(type);
        Assert.Equal($"{model}（百炼原生 协议）", ModelEditorProtocolLabels.ModelTypeLabel(type, context));
        Assert.Equal($"百炼原生（{model}模型类型）", ModelEditorProtocolLabels.ProtocolLabel(type, context, null));
        foreach (var other in new[] { context with { ProviderKind = ProviderKind.BailianPayAsYouGo },
                                     context with { NativeProtocol = new(ProviderKind.BailianTokenPlan, ModelType.Embedding, "百炼原生") },
                                     context with { NativeProtocol = null } })
            Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol, ModelEditorProtocolLabels.ModelTypeLabel(type, other));
        Assert.Equal("Responses", ModelEditorProtocolLabels.ProtocolLabel(type, context, UpstreamProtocol.Responses));
    }

    [Fact]
    public void Decision_labels_reuse_the_policy_but_never_imply_an_incompatible_endpoint_can_run()
    {
        var native = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.SystemOne,
            "https://workspace.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone");
        var generic = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.Responses, "https://example.org/v1");
        var type = ModelType.Decision;
        Assert.Contains("System One", ModelEditorProtocolLabels.ModelTypeLabel(type, native));
        Assert.Equal($"System One（{ModelTypeEditorPolicy.LabelFor(type)}模型类型）",
            ModelEditorProtocolLabels.ProtocolLabel(type, native, UpstreamProtocol.SystemOne));
        Assert.Equal("OpenAI Decisions", ModelEditorProtocolLabels.ProtocolLabel(type, native, UpstreamProtocol.OpenAiDecisions));
        Assert.Equal("System One", ModelEditorProtocolLabels.ProtocolLabel(type, generic, UpstreamProtocol.SystemOne));
        Assert.Contains("OpenAI Decisions", ModelEditorProtocolLabels.ModelTypeLabel(type, generic, UpstreamProtocol.OpenAiDecisions));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ModelTypeLabel(type, generic with { BaseUrl = "http://example.org" }, UpstreamProtocol.OpenAiDecisions));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ModelTypeLabel(type, generic with { ProviderKind = ProviderKind.CodexOAuth }, UpstreamProtocol.OpenAiDecisions));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol, ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, native));
    }

    [Fact]
    public void Fixed_routes_and_official_Gemini_require_real_known_provider_facts()
    {
        var codex = new ModelEditorProtocolContext(ProviderKind.CodexOAuth, UpstreamProtocol.ChatCompletions);
        var gemini = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.GoogleGemini);
        Assert.Contains("Responses", ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, codex));
        Assert.Equal("Anthropic Messages", ModelEditorProtocolLabels.ProtocolLabel(ModelType.TextGeneration, codex, UpstreamProtocol.AnthropicMessages));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol, ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, gemini));
        Assert.Contains("Google Gemini", ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, gemini with { OfficialGeminiEndpoint = true }));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ModelTypeLabel((ModelType)255, codex));
        Assert.Equal(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ProtocolLabel(ModelType.TextGeneration, codex, (UpstreamProtocol)255));
    }
    [Theory]
    [InlineData(ProviderKind.BailianTokenPlan)]
    [InlineData(ProviderKind.BailianPayAsYouGo)]
    public void Native_bailian_provider_kind_does_not_advertise_generic_chat(ProviderKind kind)
    {
        var context = new ModelEditorProtocolContext(kind, UpstreamProtocol.ChatCompletions,
            BailianMediaProvider.BaseUrl(kind));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ModelTypeLabel(ModelType.TextGeneration, context));
        Assert.Contains(ModelEditorProtocolLabels.NoCallingProtocol,
            ModelEditorProtocolLabels.ProtocolLabel(ModelType.TextGeneration, context, chosenProtocol: null));
        Assert.DoesNotContain("模型类型",
            ModelEditorProtocolLabels.ProtocolLabel(ModelType.TextGeneration, context, UpstreamProtocol.ChatCompletions));
    }
}
