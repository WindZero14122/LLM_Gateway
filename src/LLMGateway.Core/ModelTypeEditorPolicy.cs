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

    /// <summary>Selects the stored primary type when possible, otherwise the first valid type.</summary>
    public static ModelType ResolveInitialType(IEnumerable<ModelType> selected, ModelType? preferred)
    {
        var types = selected
            .Where(static type => Enum.IsDefined(type))
            .Distinct()
            .ToArray();
        return preferred is { } value && types.Contains(value)
            ? value
            : types.FirstOrDefault(ModelType.TextGeneration);
    }

    public static string LabelFor(ModelType type)
        => Labels.First(item => item.Type == type).Label;
}
