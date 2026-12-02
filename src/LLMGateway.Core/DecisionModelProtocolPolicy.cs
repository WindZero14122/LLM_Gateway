namespace LLMGateway.Core;

/// <summary>Protocol choices and validation shared by the decision-model editor and runtime routing.</summary>
public static class DecisionModelProtocolPolicy
{
    public static IReadOnlyList<(UpstreamProtocol Protocol, string Label)> Labels { get; } = Array.AsReadOnly(new[]
    {
        (UpstreamProtocol.SystemOne, "System One"),
        (UpstreamProtocol.OpenAiDecisions, "OpenAI Decisions")
    });

    public static bool IsDecisionModel(IReadOnlyList<ModelType> modelTypes, ModelType? primaryModelType)
        => primaryModelType == ModelType.Decision || modelTypes.Contains(ModelType.Decision);

    public static bool IsSupported(UpstreamProtocol protocol)
        => protocol is UpstreamProtocol.SystemOne or UpstreamProtocol.OpenAiDecisions;

    public static UpstreamProtocol ResolveInitialProtocol(UpstreamProtocol? stored, UpstreamProtocol inherited)
        => stored is { } value && IsSupported(value) ? value : inherited switch
        {
            UpstreamProtocol.OpenAiDecisions => UpstreamProtocol.OpenAiDecisions,
            _ => UpstreamProtocol.SystemOne
        };

    public static string LabelFor(UpstreamProtocol protocol)
        => Labels.First(item => item.Protocol == protocol).Label;
}
