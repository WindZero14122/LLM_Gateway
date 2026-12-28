using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ModelTypeNormalizationTests
{
    [Fact]
    public void Decision_model_protocols_are_limited_to_system_one_and_openai_decisions()
    {
        Assert.Equal(new[] { UpstreamProtocol.SystemOne, UpstreamProtocol.CompatibleSystemOne, UpstreamProtocol.OpenAiDecisions },
            DecisionModelProtocolPolicy.Labels.Select(item => item.Protocol).ToArray());
        Assert.Equal(UpstreamProtocol.SystemOne,
            DecisionModelProtocolPolicy.ResolveInitialProtocol(null, UpstreamProtocol.ChatCompletions));
        Assert.Equal(UpstreamProtocol.OpenAiDecisions,
            DecisionModelProtocolPolicy.ResolveInitialProtocol(null, UpstreamProtocol.OpenAiDecisions));
        Assert.Equal(UpstreamProtocol.OpenAiDecisions,
            DecisionModelProtocolPolicy.ResolveInitialProtocol(UpstreamProtocol.OpenAiDecisions, UpstreamProtocol.ChatCompletions));
        Assert.Equal("OpenAI Decisions", DecisionModelProtocolPolicy.LabelFor(UpstreamProtocol.OpenAiDecisions));
    }

    [Fact]
    public void ProviderModel_defaults_to_TextGeneration_when_types_unspecified()
    {
        var model = new ProviderModel(
            id: "test-1",
            providerId: "prov-1",
            modelId: "gpt-4o");

        Assert.Single(model.ModelTypes);
        Assert.Equal(ModelType.TextGeneration, model.ModelTypes[0]);
        Assert.Equal(ModelType.TextGeneration, model.PrimaryModelType);
    }

    [Fact]
    public void ProviderModel_supports_multitype_and_explicit_primary()
    {
        var model = new ProviderModel(
            id: "test-2",
            providerId: "prov-1",
            modelId: "bge-reranker-large",
            modelTypes: new[] { ModelType.Rerank, ModelType.Embedding },
            primaryModelType: ModelType.Rerank);

        Assert.Equal(2, model.ModelTypes.Count);
        Assert.Contains(ModelType.Rerank, model.ModelTypes);
        Assert.Contains(ModelType.Embedding, model.ModelTypes);
        Assert.Equal(ModelType.Rerank, model.PrimaryModelType);
    }

    [Fact]
    public void ModelTypes_json_roundtrip_preserves_distinct_order()
    {
        var types = new[] { ModelType.Decision, ModelType.TextGeneration };
        var json = GatewayConfigurationJson.SerializeModelTypes(types);
        var restored = GatewayConfigurationJson.DeserializeModelTypes(json);

        Assert.Equal(2, restored.Count);
        Assert.Equal(ModelType.Decision, restored[0]);
        Assert.Equal(ModelType.TextGeneration, restored[1]);
    }

    [Fact]
    public void ModelTypes_deserialize_empty_or_invalid_defaults_to_TextGeneration()
    {
        Assert.Equal(new[] { ModelType.TextGeneration }, GatewayConfigurationJson.DeserializeModelTypes(null));
        Assert.Equal(new[] { ModelType.TextGeneration }, GatewayConfigurationJson.DeserializeModelTypes(""));
        Assert.Equal(new[] { ModelType.TextGeneration }, GatewayConfigurationJson.DeserializeModelTypes("[]"));
        Assert.Equal(new[] { ModelType.TextGeneration }, GatewayConfigurationJson.DeserializeModelTypes("[\"InvalidType\"]"));
    }

    [Fact]
    public void Model_type_editor_initial_selection_prefers_a_valid_stored_primary()
    {
        var selected = new[] { ModelType.Embedding, ModelType.Rerank };

        Assert.Equal(ModelType.Rerank, ModelTypeEditorPolicy.ResolveInitialType(selected, ModelType.Rerank));
        Assert.Equal(ModelType.Embedding, ModelTypeEditorPolicy.ResolveInitialType(selected, ModelType.TextGeneration));
        Assert.Equal(ModelType.Embedding, ModelTypeEditorPolicy.ResolveInitialType(selected, null));
    }

    [Fact]
    public void Model_type_editor_initial_selection_ignores_invalid_values_and_defaults_to_TextGeneration()
    {
        Assert.Equal(
            ModelType.Decision,
            ModelTypeEditorPolicy.ResolveInitialType(new[] { (ModelType)999, ModelType.Decision }, null));
        Assert.Equal(
            ModelType.TextGeneration,
            ModelTypeEditorPolicy.ResolveInitialType(Array.Empty<ModelType>(), ModelType.Embedding));
        Assert.Equal("向量嵌入", ModelTypeEditorPolicy.LabelFor(ModelType.Embedding));
    }
}
