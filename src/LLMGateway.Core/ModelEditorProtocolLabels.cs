namespace LLMGateway.Core;

/// <summary>A trusted descriptor for a provider's dedicated native operation, not a model's inferred metadata.</summary>
public readonly record struct ModelEditorNativeProtocol(ProviderKind ProviderKind, ModelType ModelType, string ProtocolDisplayName);

/// <summary>Selected-provider facts for display only. ProviderProtocol is its exact effective inherited protocol.</summary>
public readonly record struct ModelEditorProtocolContext(
    ProviderKind? ProviderKind,
    UpstreamProtocol? ProviderProtocol,
    string? BaseUrl = null,
    ModelEditorNativeProtocol? NativeProtocol = null,
    bool OfficialGeminiEndpoint = false,
    string? UpstreamModelId = null);

/// <summary>Reciprocal labels for the model editor only; this neither validates stored config nor selects a runtime route.</summary>
public static class ModelEditorProtocolLabels
{
    public const string NoCallingProtocol = "暂无调用协议";
    private const string InheritProviderProtocol = "继承供应商协议";

    public static string ModelTypeLabel(ModelType type, in ModelEditorProtocolContext context, UpstreamProtocol? chosenProtocol = null)
    {
        var model = ModelTypeEditorPolicy.Labels.FirstOrDefault(x => x.Type == type).Label ?? "未知模型类型";
        var callable = CallableProtocolLabel(type, context, chosenProtocol);
        return callable is null ? $"{model}（{NoCallingProtocol}）" : $"{model}（{callable} 协议）";
    }

    public static string ProtocolLabel(ModelType type, in ModelEditorProtocolContext context, UpstreamProtocol? chosenProtocol)
    {
        var model = ModelTypeEditorPolicy.Labels.FirstOrDefault(x => x.Type == type).Label;
        var callable = CallableProtocolLabel(type, context, chosenProtocol);
        if (chosenProtocol is { } choice)
        {
            var protocol = ProtocolBaseLabel(choice);
            return callable is null || model is null ? protocol : $"{callable}（{model}模型类型）";
        }

        if (callable is null || model is null)
            return $"{InheritProviderProtocol}（{NoCallingProtocol}）";

        return IsNativeDescriptor(type, context)
            ? $"{callable}（{model}模型类型）"
            : $"{InheritProviderProtocol}（{callable} · {model}模型类型）";
    }

    private static string? CallableProtocolLabel(ModelType type, in ModelEditorProtocolContext context, UpstreamProtocol? choice)
    {
        if (context.ProviderKind is not { } kind)
            return null;

        if (IsNativeDescriptor(type, context))
            return choice is null ? context.NativeProtocol!.Value.ProtocolDisplayName : null;

        var effective = choice ?? context.ProviderProtocol;
        if (type == ModelType.Decision)
        {
            if (kind != ProviderKind.OpenAiCompatibleApiKey ||
                effective is not { } protocol || !DecisionModelProtocolPolicy.IsSupported(protocol))
                return null;

            var isSystemOneEndpoint = context.BaseUrl is { } url && BailianSystemOneProtocol.IsEndpoint(url);
            var supported = protocol == UpstreamProtocol.SystemOne
                ? isSystemOneEndpoint
                : context.ProviderProtocol != UpstreamProtocol.SystemOne && !isSystemOneEndpoint &&
                  Uri.TryCreate(context.BaseUrl, UriKind.Absolute, out var https) &&
                  https.Scheme == Uri.UriSchemeHttps && https.UserInfo.Length == 0 &&
                  https.Query.Length == 0 && https.Fragment.Length == 0;
            return supported ? DecisionModelProtocolPolicy.LabelFor(protocol) : null;
        }

        if (type is ModelType.Embedding or ModelType.Rerank &&
            kind == ProviderKind.OpenAiCompatibleApiKey &&
            context.ProviderProtocol is UpstreamProtocol.ChatCompletions or UpstreamProtocol.Responses &&
            effective == UpstreamProtocol.ChatCompletions &&
            context.UpstreamModelId is { Length: > 0 } modelId &&
            Uri.TryCreate(context.BaseUrl, UriKind.Absolute, out var endpoint))
        {
            if (BailianSpecialTextCatalog.IsBailianHost(endpoint))
                return BailianSpecialTextCatalog.TryResolve(context.BaseUrl!, modelId, type, out var special, out _)
                    ? special!.ProtocolDisplayName : null;
            if (type == ModelType.Embedding && BailianSpecialTextCatalog.IsGenericEmbeddingEndpoint(endpoint))
                return "OpenAI Embeddings";
        }

        // Do not infer a callable text protocol from arbitrary non-text model metadata.
        if (type != ModelType.TextGeneration || context.ProviderProtocol == UpstreamProtocol.SystemOne ||
            (context.BaseUrl is { } baseUrl && BailianSystemOneProtocol.IsEndpoint(baseUrl)))
            return null;

        return kind switch
        {
            ProviderKind.CodexOAuth or ProviderKind.SenseNovaResponsesApiKey
                => MatchFixed(choice, UpstreamProtocol.Responses),
            ProviderKind.SenseNovaLegacyApiKey
                => MatchFixed(choice, UpstreamProtocol.ChatCompletions),
            ProviderKind.Basalt
                => effective == UpstreamProtocol.ChatCompletions ? ProtocolBaseLabel(UpstreamProtocol.ChatCompletions) : null,
            ProviderKind.AcpAgent => choice is null ? "ACP" : null,
            ProviderKind.AntigravityOAuth => choice is null ? "Cloud Code Assist" : null,
            ProviderKind.OpenAiCompatibleApiKey when effective == UpstreamProtocol.GoogleGemini
                => context.OfficialGeminiEndpoint ? ProtocolBaseLabel(UpstreamProtocol.GoogleGemini) : null,
            ProviderKind.OpenAiCompatibleApiKey or ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey
                or ProviderKind.CommandCodeApiKey or ProviderKind.SenseNovaApiKey
                => effective is UpstreamProtocol.ChatCompletions or UpstreamProtocol.Responses or UpstreamProtocol.AnthropicMessages
                    ? ProtocolBaseLabel(effective.Value) : null,
            // A display-only provider stub or a distinct adapter with no editor-visible wire protocol.
            _ => null
        };
    }

    private static bool IsNativeDescriptor(ModelType type, in ModelEditorProtocolContext context)
        => context.ProviderKind == ProviderKind.BailianTokenPlan &&
           type is ModelType.ImageGeneration or ModelType.VideoGeneration or ModelType.SpeechSynthesis or ModelType.SpeechRecognition &&
           context.NativeProtocol is { } descriptor && descriptor.ProviderKind == context.ProviderKind &&
           descriptor.ModelType == type && !string.IsNullOrWhiteSpace(descriptor.ProtocolDisplayName);

    private static string? MatchFixed(UpstreamProtocol? choice, UpstreamProtocol fixedProtocol)
        => choice is null || choice == fixedProtocol ? ProtocolBaseLabel(fixedProtocol) : null;

    private static string ProtocolBaseLabel(UpstreamProtocol protocol)
        => protocol switch
        {
            UpstreamProtocol.ChatCompletions => "Chat Completions",
            UpstreamProtocol.Responses => "Responses",
            UpstreamProtocol.AnthropicMessages => "Anthropic Messages",
            UpstreamProtocol.GoogleGemini => "Google Gemini",
            _ when DecisionModelProtocolPolicy.IsSupported(protocol) => DecisionModelProtocolPolicy.LabelFor(protocol),
            _ => NoCallingProtocol
        };
}
