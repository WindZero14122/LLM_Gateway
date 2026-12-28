namespace LLMGateway.Core;

/// <summary>Protocol choices for a model connection with its own endpoint and credential.</summary>
public static class CustomModelProtocolPolicy
{
    public const string RoutePrefix = "custom-model:";

    public static bool IsRouteId(string? id) => id?.StartsWith(RoutePrefix, StringComparison.OrdinalIgnoreCase) == true;

    private static readonly IReadOnlyList<(UpstreamProtocol Protocol, string Label)> Text = Array.AsReadOnly(new[]
    {
        (UpstreamProtocol.ChatCompletions, "Chat Completions"),
        (UpstreamProtocol.Responses, "Responses"),
        (UpstreamProtocol.AnthropicMessages, "Anthropic Messages"),
        (UpstreamProtocol.GoogleGemini, "Google Gemini")
    });

    private static readonly IReadOnlyList<(UpstreamProtocol Protocol, string Label)> Decisions = Array.AsReadOnly(
        DecisionModelProtocolPolicy.Labels.Where(static entry => entry.Protocol != UpstreamProtocol.SystemOne).ToArray());

    public static IReadOnlyList<(UpstreamProtocol Protocol, string Label)> Choices(ModelType type)
    {
        if (type == ModelType.TextGeneration) return Text;
        if (type == ModelType.Decision) return Decisions;

        var choices = new List<(UpstreamProtocol, string)>();
        if (CompatibleModelProtocolPolicy.ProtocolFor(type) is { } protocol &&
            CompatibleModelProtocolPolicy.LabelFor(protocol) is { } label)
            choices.Add((protocol, label));
        choices.AddRange(VendorModelProtocols.All.Where(item => item.Type == type)
            .Select(static item => (item.Protocol, item.Label)));
        return choices.AsReadOnly();
    }

    public static bool TryValidate(ModelType type, UpstreamProtocol protocol, string? baseUrl, out Uri? endpoint)
    {
        endpoint = null;
        return Choices(type).Any(choice => choice.Protocol == protocol) &&
               SpecialModelEndpointPolicy.TryReadBaseUrl(baseUrl?.Trim(), out endpoint);
    }
}
