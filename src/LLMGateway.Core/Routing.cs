namespace LLMGateway.Core;

/// <summary>Input to fixed route resolution.</summary>
public sealed record RouteRequest
{
    public string PublicModelId { get; }

    public CapabilityRequirements CapabilityRequirements { get; }

    public bool AllowUnknownCapabilities { get; }

    public RouteRequest(
        string publicModelId,
        CapabilityRequirements? capabilityRequirements = null,
        bool allowUnknownCapabilities = false)
    {
        PublicModelId = DomainGuard.Required(publicModelId, nameof(publicModelId));
        CapabilityRequirements = capabilityRequirements ?? new CapabilityRequirements();
        AllowUnknownCapabilities = allowUnknownCapabilities;
    }

    public RouteRequest(LogicalRequest request)
        : this(
            request?.PublicModelId ?? throw new ArgumentNullException(nameof(request)),
            request.CapabilityRequirements,
            request.AllowUnknownCapabilities)
    {
    }
}

/// <summary>The concrete target selected by a direct route.</summary>
public sealed record DirectRouteTarget
{
    public ExposedModel ExposedModel { get; }

    public DirectModelMapping Mapping { get; }

    public string ProviderModelId => Mapping.ProviderModelId;

    public DirectRouteTarget(ExposedModel exposedModel, DirectModelMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(exposedModel);
        ArgumentNullException.ThrowIfNull(mapping);
        if (!exposedModel.IsDirect || exposedModel.DirectMapping is null)
        {
            throw new ArgumentException("The exposed model must be direct.", nameof(exposedModel));
        }

        ExposedModel = exposedModel;
        Mapping = mapping;
    }
}

/// <summary>Result of resolving a route without automatic fallback.</summary>
public sealed record RoutingDecision
{
    public RoutingDecisionStatus Status { get; }

    public bool IsResolved => Status == RoutingDecisionStatus.Resolved;

    public DirectRouteTarget? Target { get; }

    public ExposedModel? ExposedModel => Target?.ExposedModel;

    public DirectModelMapping? Mapping => Target?.Mapping;

    public string? ProviderModelId => Target?.ProviderModelId;

    public RoutingFailureReason FailureReason { get; }

    public string? Message { get; }

    private RoutingDecision(
        RoutingDecisionStatus status,
        DirectRouteTarget? target,
        RoutingFailureReason failureReason,
        string? message)
    {
        Status = status;
        Target = target;
        FailureReason = failureReason;
        Message = message;
    }

    public static RoutingDecision Resolved(DirectRouteTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new RoutingDecision(RoutingDecisionStatus.Resolved, target, RoutingFailureReason.None, null);
    }

    public static RoutingDecision Rejected(RoutingFailureReason reason, string message)
    {
        if (reason == RoutingFailureReason.None)
        {
            throw new ArgumentException("A rejected decision requires a failure reason.", nameof(reason));
        }

        return new RoutingDecision(
            RoutingDecisionStatus.Rejected,
            null,
            reason,
            DomainGuard.Required(message, nameof(message)));
    }
}

/// <summary>
/// Resolves only explicit direct mappings. It deliberately does not choose a
/// race member or silently fall back to another public model.
/// </summary>
public interface IModelRouter
{
    RoutingDecision Resolve(RouteRequest request);

    RoutingDecision Route(RouteRequest request) => Resolve(request);

    RoutingDecision Resolve(LogicalRequest request) => Resolve(new RouteRequest(request));
}

public sealed class FixedModelRouter : IModelRouter
{
    private readonly IExposedModelRegistry _registry;

    public FixedModelRouter(IExposedModelRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public RoutingDecision Resolve(RouteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = _registry.FindEnabledByPublicModelId(request.PublicModelId);
        if (model is null)
        {
            return RoutingDecision.Rejected(
                RoutingFailureReason.ModelNotFound,
                $"No enabled exposed model is registered for '{request.PublicModelId}'.");
        }

        if (!model.IsEnabled)
        {
            return RoutingDecision.Rejected(
                RoutingFailureReason.ModelDisabled,
                $"Exposed model '{request.PublicModelId}' is disabled.");
        }

        if (!model.IsDirect)
        {
            return RoutingDecision.Rejected(
                RoutingFailureReason.ModelIsNotDirect,
                $"Exposed model '{request.PublicModelId}' is a race model and requires race selection.");
        }

        var mapping = model.DirectMapping;
        if (mapping is null)
        {
            return RoutingDecision.Rejected(
                RoutingFailureReason.MappingMissing,
                $"Direct exposed model '{request.PublicModelId}' has no mapping.");
        }

        if (!mapping.IsEnabled)
        {
            return RoutingDecision.Rejected(
                RoutingFailureReason.MappingDisabled,
                $"Direct mapping for '{request.PublicModelId}' is disabled.");
        }

        return RoutingDecision.Resolved(new DirectRouteTarget(model, mapping));
    }
}
