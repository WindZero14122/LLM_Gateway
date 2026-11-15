namespace LLMGateway.Core;

/// <summary>Presentation and validation rules shared by the model type editor.</summary>
public static class ModelTypeEditorPolicy
{
    public static IReadOnlyList<(ModelType Type, string Label)> Labels { get; } = Array.AsReadOnly(new[]
    {
        (ModelType.TextGeneration, "文本生成"),
        (ModelType.ImageGeneration, "图像生成"),
        (ModelType.VideoGeneration, "视频生成"),
        (ModelType.SpeechSynthesis, "语音合成 (TTS)"),
        (ModelType.SpeechRecognition, "语音识别 (ASR)"),
        (ModelType.Embedding, "向量嵌入"),
        (ModelType.Rerank, "重排序"),
        (ModelType.Decision, "判断 / 决策")
    });

    /// <summary>Returns the selectable primary type for a current selection.</summary>
    public static ModelType ResolvePrimary(ModelType? preferred, IEnumerable<ModelType> selected)
    {
        var types = NormalizeSelection(selected);
        return preferred is { } value && types.Contains(value) ? value : types[0];
    }

    /// <summary>Drops unknown enum values, removes duplicates, and guarantees at least one type.</summary>
    public static IReadOnlyList<ModelType> NormalizeSelection(IEnumerable<ModelType> selected)
    {
        var types = selected
            .Where(static type => Enum.IsDefined(type))
            .Distinct()
            .ToArray();
        return types.Length == 0 ? new[] { ModelType.TextGeneration } : types;
    }

    public static string LabelFor(ModelType type)
        => Labels.First(item => item.Type == type).Label;

    /// <summary>Builds the compact summary shown by the model type selector.</summary>
    public static string FormatSelection(IEnumerable<ModelType> selected)
    {
        var types = selected
            .Where(static type => Enum.IsDefined(type))
            .Distinct()
            .ToArray();
        return types.Length switch
        {
            0 => "请选择模型类型",
            1 => LabelFor(types[0]),
            _ => LabelFor(types[0]) + $" 等 {types.Length} 项"
        };
    }
}
