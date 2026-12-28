using LLMGateway.Core;

namespace LLMGateway.Server;

internal enum DirectRouteFailureReason
{
    None,
    ModelNotFound,
    RaceModel,
    RoutingFailed,
    ProviderModelUnavailable,
    CapabilityMismatch,
    ProviderUnavailable,
    SystemOneWrongEndpoint,
    DedicatedProtocolWrongEndpoint
}

internal sealed record DirectRouteResolution(
    DirectRouteFailureReason FailureReason,
    ExposedModel? ExposedModel = null,
    RoutingDecision? RoutingDecision = null,
    ProviderModel? ProviderModel = null,
    Provider? Provider = null,
    string? UpstreamModelId = null,
    UpstreamProtocol? EffectiveProtocol = null,
    CapabilityMatchResult? CapabilityMatch = null)
{
    public bool IsResolved => FailureReason == DirectRouteFailureReason.None &&
                              ProviderModel is not null &&
                              Provider is not null &&
                              UpstreamModelId is not null &&
                              EffectiveProtocol is not null;
}

/// <summary>
/// Shared catalog lookup, provider/model availability validation, SystemOne
/// endpoint guard, and effective protocol resolution without imposing a single
/// downstream error format.
/// </summary>
internal static class DirectRouteResolver
{
    public static DirectRouteResolution ResolveViaRouter(
        GatewayCatalog catalog,
        IModelRouter router,
        string publicModelId,
        CapabilityRequirements? requirements = null,
        bool checkCapabilities = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicModelId);

        var exposedModel = catalog.FindEnabledByPublicModelId(publicModelId);
        if (exposedModel is null)
        {
            return new DirectRouteResolution(DirectRouteFailureReason.ModelNotFound);
        }

        if (exposedModel.IsRace)
        {
            return new DirectRouteResolution(DirectRouteFailureReason.RaceModel, ExposedModel: exposedModel);
        }

        var route = router.Resolve(new RouteRequest(publicModelId, requirements));
        if (!route.IsResolved || route.Target is null)
        {
            return new DirectRouteResolution(
                DirectRouteFailureReason.RoutingFailed,
                ExposedModel: exposedModel,
                RoutingDecision: route);
        }

        var providerModel = catalog.FindById(route.Target.ProviderModelId);
        var upstreamModelId = providerModel is null ? null : route.Target.Mapping.ResolveModelId(providerModel);
        return ValidateProviderTarget(
            catalog,
            exposedModel,
            providerModel,
            provider: null,
            upstreamModelId,
            requirements,
            checkCapabilities);
    }

    public static DirectRouteResolution ValidateProviderTarget(
        GatewayCatalog catalog,
        ExposedModel? exposedModel,
        ProviderModel? providerModel,
        Provider? provider,
        string? upstreamModelId,
        CapabilityRequirements? requirements = null,
        bool checkCapabilities = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        if (providerModel is null || !providerModel.IsEnabled)
        {
            return new DirectRouteResolution(
                DirectRouteFailureReason.ProviderModelUnavailable,
                ExposedModel: exposedModel,
                ProviderModel: providerModel);
        }

        if (checkCapabilities && requirements is not null)
        {
            var capabilityMatch = CapabilityMatchResult.Evaluate(
                providerModel.Capabilities,
                requirements,
                allowUnknownCapabilities: true);
            if (!capabilityMatch.IsMatch)
            {
                return new DirectRouteResolution(
                    DirectRouteFailureReason.CapabilityMismatch,
                    ExposedModel: exposedModel,
                    ProviderModel: providerModel,
                    CapabilityMatch: capabilityMatch);
            }
        }

        var resolvedProvider = provider ?? catalog.FindProviderById(providerModel.ProviderId);
        if (resolvedProvider is null || !resolvedProvider.IsEnabled)
        {
            return new DirectRouteResolution(
                DirectRouteFailureReason.ProviderUnavailable,
                ExposedModel: exposedModel,
                ProviderModel: providerModel,
                Provider: resolvedProvider);
        }

        if (BailianSystemOneProtocol.IsRoute(resolvedProvider, providerModel))
        {
            return new DirectRouteResolution(
                DirectRouteFailureReason.SystemOneWrongEndpoint,
                ExposedModel: exposedModel,
                ProviderModel: providerModel,
                Provider: resolvedProvider);
        }

        if (CompatibleModelProtocolPolicy.IsDedicated(providerModel.ProtocolOverride ?? resolvedProvider.Protocol))
            return new DirectRouteResolution(DirectRouteFailureReason.DedicatedProtocolWrongEndpoint,
                ExposedModel: exposedModel, ProviderModel: providerModel, Provider: resolvedProvider);

        var effectiveProtocol = UpstreamProtocolResolver.Resolve(resolvedProvider, providerModel);
        var effectiveUpstreamModelId = string.IsNullOrWhiteSpace(upstreamModelId)
            ? providerModel.ModelId
            : upstreamModelId;
        return new DirectRouteResolution(
            DirectRouteFailureReason.None,
            ExposedModel: exposedModel,
            ProviderModel: providerModel,
            Provider: resolvedProvider,
            UpstreamModelId: effectiveUpstreamModelId,
            EffectiveProtocol: effectiveProtocol);
    }
}
