using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ModelTypeNormalizationTests
{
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
    public void Model_type_editor_primary_follows_selection_and_requires_a_selected_type()
    {
        var selected = new[] { ModelType.Embedding, ModelType.Rerank };

        Assert.Equal(ModelType.Rerank, ModelTypeEditorPolicy.ResolvePrimary(ModelType.Rerank, selected));
        Assert.Equal(ModelType.Embedding, ModelTypeEditorPolicy.ResolvePrimary(ModelType.TextGeneration, selected));
        Assert.Equal(ModelType.TextGeneration, ModelTypeEditorPolicy.ResolvePrimary(ModelType.Decision, Array.Empty<ModelType>()));
    }

    [Fact]
    public void Model_type_editor_selection_removes_duplicates_and_invalid_values()
    {
        var selected = ModelTypeEditorPolicy.NormalizeSelection(
            new[] { ModelType.Decision, ModelType.Embedding, ModelType.Decision, (ModelType)999 });

        Assert.Equal(new[] { ModelType.Decision, ModelType.Embedding }, selected);
        Assert.Equal("向量嵌入", ModelTypeEditorPolicy.LabelFor(ModelType.Embedding));
    }

    [Fact]
    public void Model_type_editor_summary_describes_current_selection()
    {
        Assert.Equal("请选择模型类型", ModelTypeEditorPolicy.FormatSelection(Array.Empty<ModelType>()));
        Assert.Equal("向量嵌入", ModelTypeEditorPolicy.FormatSelection(new[] { ModelType.Embedding }));
        Assert.Equal("向量嵌入 等 2 项", ModelTypeEditorPolicy.FormatSelection(
            new[] { ModelType.Embedding, ModelType.Rerank, ModelType.Embedding }));
    }
}
