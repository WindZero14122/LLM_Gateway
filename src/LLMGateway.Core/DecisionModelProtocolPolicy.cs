namespace LLMGateway.Core;

/// <summary>Protocol choices and validation shared by the decision-model editor and runtime routing.</summary>
public static class DecisionModelProtocolPolicy
{
    public static IReadOnlyList<(UpstreamProtocol Protocol, string Label)> Labels { get; } = Array.AsReadOnly(new[]
    {
        (UpstreamProtocol.SystemOne, "System One"),
        (UpstreamProtocol.CompatibleSystemOne, "System One"),
        (UpstreamProtocol.OpenAiDecisions, "OpenAI Decisions")
    });

    public static bool IsDecisionModel(IReadOnlyList<ModelType> modelTypes, ModelType? primaryModelType)
        => primaryModelType == ModelType.Decision || modelTypes.Contains(ModelType.Decision);

    public static bool IsSupported(UpstreamProtocol protocol)
        => protocol is UpstreamProtocol.SystemOne or UpstreamProtocol.CompatibleSystemOne or UpstreamProtocol.OpenAiDecisions;

    public static bool IsExplicitSystemOneEndpoint(string? value)
        => TryResolveSystemOneEndpoint(value, allowVersionBase: false, out _);

    public static bool TryResolveSystemOneEndpoint(string? value, bool allowVersionBase, out Uri? endpoint)
    {
        endpoint = null;
        if (!SpecialModelEndpointPolicy.TryReadBaseUrl(value, out var uri)) return false;
        var path = uri!.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1/systemone", StringComparison.Ordinal))
            endpoint = new UriBuilder(uri) { Path = path }.Uri;
        else if (allowVersionBase)
            endpoint = SpecialModelEndpointPolicy.ResolveOperation(uri,
                path.EndsWith("/compatible-mode/v1", StringComparison.Ordinal) ? "/compatible-mode/v1/systemone" : "/v1/systemone");
        return endpoint is not null;
    }

    public static UpstreamProtocol ResolveInitialProtocol(UpstreamProtocol? stored, UpstreamProtocol inherited)
        => stored is { } value && IsSupported(value) ? value : inherited switch
        {
            UpstreamProtocol.OpenAiDecisions => UpstreamProtocol.OpenAiDecisions,
            _ => UpstreamProtocol.SystemOne
        };

    public static string LabelFor(UpstreamProtocol protocol)
        => Labels.First(item => item.Protocol == protocol).Label;
}
