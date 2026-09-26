using LLMGateway.Core;

namespace LLMGateway.Server;

/// <summary>Codex-native model discovery for Responses API custom providers.</summary>
public static class CodexModelCatalogEndpoint
{
    public static IEndpointRouteBuilder MapCodexModelCatalogEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/models/codex", GetModelsAsync);
        return endpoints;
    }

    private static async Task GetModelsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        GatewayCatalog catalog)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        var models = catalog.GetEnabledModels()
            .Where(static model => model.DirectMapping is { IsEnabled: true })
            .Select(model => CreateModelInfo(model, catalog))
            .Where(static model => model is not null)
            .DistinctBy(static model => model!.PublicModelId, StringComparer.OrdinalIgnoreCase)
            .Select((model, priority) => new
            {
                slug = model!.PublicModelId,
                // Codex renders display_name verbatim. Third-party Gateway IDs
                // carry the provider namespace, so keeping the full public ID
                // shows "provider/model"; GPT rows stay on their native
                // bundled catalog entry, which the merge builder retains.
                display_name = model.PublicModelId,
                description = model.Description,
                base_instructions = string.Empty,
                default_reasoning_level = ResolveDefaultReasoningLevel(model),
                supported_reasoning_levels = ResolveSupportedReasoningLevels(model),
                shell_type = model.SupportsToolCalling ? "shell_command" : "disabled",
                visibility = "list",
                supported_in_api = true,
                priority,
                availability_nux = (object?)null,
                upgrade = (object?)null,
                support_verbosity = false,
                supports_reasoning_summary_parameter = false,
                default_verbosity = (string?)null,
                apply_patch_tool_type = (string?)null,
                truncation_policy = new { mode = "bytes", limit = 10_000 },
                experimental_supported_tools = Array.Empty<string>(),
                input_modalities = model.InputModalities
            });

        await Results.Json(new { models }).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static CodexCatalogModel? CreateModelInfo(ExposedModel exposedModel, GatewayCatalog catalog)
    {
        if (exposedModel.DirectMapping is not { IsEnabled: true } mapping ||
            catalog.FindById(mapping.ProviderModelId) is not { IsEnabled: true } providerModel ||
            providerModel.Capabilities.GetState(Capability.TextGeneration) == CapabilityState.Unsupported ||
            catalog.FindProviderById(providerModel.ProviderId) is not { IsEnabled: true } provider ||
            provider.Kind == ProviderKind.AntigravityOAuth)
        {
            return null;
        }

        var protocol = providerModel.ProtocolOverride ?? provider.Protocol;
        if (!Enum.IsDefined(protocol))
        {
            return null;
        }

        var reasoningSupported = providerModel.Capabilities.GetState(Capability.Reasoning) == CapabilityState.Supported;
        var reasoningEfforts = reasoningSupported
            ? providerModel.ReasoningEfforts
            : null;
        var defaultReasoningEffort = reasoningSupported ? providerModel.DefaultReasoningEffort : null;
        var inputModalities = new List<string>(2);
        if (providerModel.Capabilities.GetState(Capability.TextGeneration) == CapabilityState.Supported)
        {
            inputModalities.Add("text");
        }
        if (providerModel.Capabilities.GetState(Capability.Vision) == CapabilityState.Supported)
        {
            inputModalities.Add("image");
        }
        // The Responses-to-Chat adapter currently accepts text and images,
        // not audio input. Do not advertise audio to Codex until the Gateway
        // can route it end-to-end without an unsupported-field failure.

        var publicModelId = exposedModel.PublicModelId;
        if (provider.Kind == ProviderKind.CodexOAuth)
        {
            // Preserve Codex-native GPT slugs (for example, gpt-6-luna) when
            // Gateway's compatibility resolver maps that exact ID back to
            // this OAuth model. This keeps an existing root `model` setting
            // valid and lets the merged catalog retain the native entry.
            var nativeSlug = mapping.ResolveModelId(providerModel);
            if (catalog.FindEnabledByPublicModelId(nativeSlug)?.DirectMapping is { IsEnabled: true } nativeRoute &&
                string.Equals(nativeRoute.ProviderModelId, providerModel.Id, StringComparison.Ordinal))
            {
                publicModelId = nativeSlug;
            }
        }

        return new CodexCatalogModel(
            publicModelId,
            exposedModel.Name,
            exposedModel.Description,
            reasoningEfforts,
            defaultReasoningEffort,
            reasoningSupported,
            providerModel.Capabilities.GetState(Capability.ToolCalling) == CapabilityState.Supported,
            inputModalities);
    }

    private static string ToWireEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.XHigh => "xhigh",
        _ => effort.ToString().ToLowerInvariant()
    };

    /// <summary>
    /// Codex only offers a reasoning-effort picker for levels the catalog
    /// declares. When a reasoning-capable model has no explicit ladder, publish
    /// the tiers its own bundled catalog uses so the picker is available, and
    /// fall back to the full ladder for other reasoning upstreams.
    /// </summary>
    private static readonly ReasoningEffort[] DefaultReasoningLadder =
    [
        ReasoningEffort.Low,
        ReasoningEffort.Medium,
        ReasoningEffort.High,
        ReasoningEffort.XHigh,
    ];

    private static object[] ResolveSupportedReasoningLevels(CodexCatalogModel model)
    {
        if (!model.SupportsReasoning)
        {
            return [];
        }

        var efforts = model.ReasoningEfforts is { Count: > 0 }
            ? model.ReasoningEfforts
            : DefaultReasoningLadder;
        return efforts
            .Distinct()
            .OrderBy(static effort => (int)effort)
            .Select(static effort => (object)new { effort = ToWireEffort(effort), description = ToWireEffort(effort) })
            .ToArray();
    }

    private static string? ResolveDefaultReasoningLevel(CodexCatalogModel model)
    {
        if (!model.SupportsReasoning)
        {
            return null;
        }

        if (model.ReasoningEffort is { } effort && model.ReasoningEfforts is { Count: > 0 } efforts && efforts.Contains(effort))
        {
            return ToWireEffort(effort);
        }

        // An empty default level leaves Codex unable to render the in-composer
        // effort card. Prefer the balanced tier its own catalog uses, falling
        // back to the middle of whatever ladder the route declares.
        var ladder = model.ReasoningEfforts is { Count: > 0 } declared ? declared : DefaultReasoningLadder;
        if (ladder.Count == 0)
        {
            return null;
        }

        var preferred = ladder.Contains(ReasoningEffort.Medium);
        return ToWireEffort(preferred ? ReasoningEffort.Medium : ladder[ladder.Count / 2]);
    }

    private sealed record CodexCatalogModel(
        string PublicModelId,
        string Name,
        string? Description,
        IReadOnlyList<ReasoningEffort>? ReasoningEfforts,
        ReasoningEffort? ReasoningEffort,
        bool SupportsReasoning,
        bool SupportsToolCalling,
        IReadOnlyList<string> InputModalities);
}
