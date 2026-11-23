using LLMGateway.Core;
using LLMGateway.Server.OAuth;
using System.Text.Json;

namespace LLMGateway.Server;

/// <summary>Codex-native model discovery for Responses API custom providers.</summary>
public static class CodexModelCatalogEndpoint
{
    private static readonly HashSet<string> FirstPartyFastModelIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "gpt-5.5",
        "gpt-5.6-sol",
        "gpt-5.6-terra",
        "gpt-5.6-luna",
        "gpt-6-sol",
        "gpt-6.1-sol",
        "gpt-6-luna",
        "gpt-6-astra",
        "gpt-reserve",
        "codex-auto-review"
    };

    public static IEndpointRouteBuilder MapCodexModelCatalogEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/models/codex", GetModelsAsync);
        return endpoints;
    }

    private static async Task GetModelsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        GatewayCatalog catalog,
        GatewayRuntimeConfiguration runtimeConfiguration,
        CodexInternalModelRouteResolver internalRouteResolver)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        var contextWindowSettings = runtimeConfiguration.CodexContextWindowSettings;
        var models = catalog.GetEnabledModels()
            // Hidden first-party feature IDs are resolved internally and must not
            // become selectable merely because an old explicit mapping exists.
            .Where(static model => !CodexInternalModels.IsAutoReviewModel(model.PublicModelId))
            .Where(static model => model.IsRace || model.DirectMapping is { IsEnabled: true })
            .Select(model => CreateModelInfo(model, catalog))
            .Where(static model => model is not null)
            .Select(model => model! with { ContextWindowTokens = contextWindowSettings.Resolve(model.ContextWindowTokens) })
            .DistinctBy(static model => model!.PublicModelId, StringComparer.OrdinalIgnoreCase)
            .Select((model, priority) => (object)new
            {
                slug = CodexModelIdAlias.ToCatalogSlug(model!.PublicModelId, model.StableId),
                public_model_id = model.PublicModelId,
                // Codex renders display_name verbatim. Third-party Gateway IDs
                // carry the provider namespace, so keeping the full public ID
                // preserves the readable provider/model name. The slug is
                // ASCII-safe when the public ID cannot be sent in Codex's
                // x-codex-routing-hint header; GatewayCatalog maps it back.
                display_name = ResolveDisplayName(model),
                description = model.Description,
                base_instructions = model!.BaseInstructions,
                default_reasoning_level = ResolveDefaultReasoningLevel(model),
                supported_reasoning_levels = ResolveSupportedReasoningLevels(model),
                context_window = model.ContextWindowTokens,
                max_context_window = model.ContextWindowTokens,
                effective_context_window_percent = 95,
                auto_compact_token_limit = (int)((long)model.ContextWindowTokens * 9 / 10),
                shell_type = model.SupportsToolCalling ? "shell_command" : "disabled",
                node_repl_disabled = !model.SupportsToolCalling,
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
                input_modalities = model.InputModalities,
                service_tiers = model.SupportsFastTier
                    ? new object[] { new { id = "priority", name = "Fast", description = "Fast mode" } }
                    : Array.Empty<object>(),
                additional_speed_tiers = model.SupportsFastTier
                    ? new[] { "fast" }
                    : Array.Empty<string>()
            }).ToList();

        var internalRoute = await internalRouteResolver.ResolveAutoReviewAsync(
            catalog,
            CodexClientToken.GetAuthenticated(context),
            context.RequestAborted).ConfigureAwait(false);
        if (internalRoute.Status == CodexInternalRouteStatus.Available)
        {
            var internalModel = new Dictionary<string, object?>
            {
                ["slug"] = CodexInternalModels.AutoReview,
                ["display_name"] = CodexInternalModels.AutoReview,
                ["visibility"] = "hide",
                ["supported_in_api"] = true
            };
            if (contextWindowSettings.Enabled)
            {
                internalModel[CodexInternalModels.UnifiedContextWindowCapProperty] = contextWindowSettings.TokenCount;
            }
            models.Add(internalModel);
        }

        var catalogJson = JsonSerializer.Serialize(new { models });
        var orderedCatalogJson = CodexModelSelectorOrder.Apply(
            catalogJson,
            await runtimeConfiguration.GetCodexModelSelectorOrderAsync(context.RequestAborted).ConfigureAwait(false));
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(orderedCatalogJson, context.RequestAborted).ConfigureAwait(false);
    }

    private static CodexCatalogModel? CreateModelInfo(ExposedModel exposedModel, GatewayCatalog catalog)
    {
        if (exposedModel.RaceConfig is { } pool)
        {
            var members = pool.Members.Where(static member => member.IsEnabled)
                .Select(member => catalog.FindById(member.ProviderModelId))
                .Where(model => model is { IsEnabled: true } &&
                    catalog.FindProviderById(model.ProviderId) is { IsEnabled: true, Kind: not ProviderKind.AcpAgent })
                .Cast<ProviderModel>().ToArray();
            if (members.Length == 0) return null;
            var efforts = members.Select(model => ModelCapabilityEditorDefaults.ResolveReasoningEfforts(
                model.Capabilities.GetState(Capability.Reasoning), model.ReasoningEfforts)).ToArray();
            var sharedEfforts = efforts[0].Where(effort => efforts.All(values => values.Contains(effort))).ToArray();
            var modalities = new List<string> { "text" };
            if (members.All(model => ModelCapabilityEditorDefaults.IsEnabled(Capability.Vision, model.Capabilities.GetState(Capability.Vision))))
                modalities.Add("image");
            var allAntigravity = members.All(model =>
                catalog.FindProviderById(model.ProviderId)?.Kind == ProviderKind.AntigravityOAuth);
            return new CodexCatalogModel(exposedModel.PublicModelId, exposedModel.Name, exposedModel.Description,
                sharedEfforts, null, sharedEfforts.Length > 0,
                members.All(model => ModelCapabilityEditorDefaults.IsEnabled(Capability.ToolCalling, model.Capabilities.GetState(Capability.ToolCalling))),
                modalities, members.Min(static model => model.ContextWindowTokens),
                allAntigravity ? CodexInstructionTemplates.AntigravityCompact : string.Empty,
                exposedModel.StableId,
                SupportsFastTier: false);
        }
        if (exposedModel.DirectMapping is not { IsEnabled: true } mapping ||
            catalog.FindById(mapping.ProviderModelId) is not { IsEnabled: true } providerModel ||
            providerModel.Capabilities.GetState(Capability.TextGeneration) == CapabilityState.Unsupported ||
            catalog.FindProviderById(providerModel.ProviderId) is not { IsEnabled: true } provider ||
            provider.Kind == ProviderKind.AcpAgent)
        {
            return null;
        }

        var protocol = providerModel.ProtocolOverride ?? provider.Protocol;
        if (!Enum.IsDefined(protocol))
        {
            return null;
        }

        var reasoningEfforts = ModelCapabilityEditorDefaults.ResolveReasoningEfforts(
            providerModel.Capabilities.GetState(Capability.Reasoning),
            providerModel.ReasoningEfforts);
        var reasoningSupported = reasoningEfforts.Count > 0;
        var defaultReasoningEffort = reasoningSupported ? providerModel.DefaultReasoningEffort : null;
        var inputModalities = new List<string>(2);
        if (ModelCapabilityEditorDefaults.IsEnabled(
                Capability.TextGeneration,
                providerModel.Capabilities.GetState(Capability.TextGeneration)))
        {
            inputModalities.Add("text");
        }
        if (ModelCapabilityEditorDefaults.IsEnabled(
                Capability.Vision,
                providerModel.Capabilities.GetState(Capability.Vision)))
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
            ModelCapabilityEditorDefaults.IsEnabled(
                Capability.ToolCalling, providerModel.Capabilities.GetState(Capability.ToolCalling)),
            inputModalities,
            providerModel.ContextWindowTokens,
            provider.Kind == ProviderKind.AntigravityOAuth
                ? CodexInstructionTemplates.AntigravityCompact
                : string.Empty,
            exposedModel.StableId,
            SupportsFastTier: SupportsFastTier(provider.Kind, providerModel));
    }

    private static bool SupportsFastTier(ProviderKind providerKind, ProviderModel providerModel)
    {
        if (providerKind != ProviderKind.CodexOAuth || string.IsNullOrWhiteSpace(providerModel.ModelId))
        {
            return false;
        }

        if (providerModel.UseFastMode)
        {
            return true;
        }

        // This mirrors the Fast-capable rows from Codex's first-party catalog.
        // Unknown or newly introduced slugs stay off until the bundled catalog
        // or an explicit gateway fast-mode opt-in confirms the tier.
        return FirstPartyFastModelIds.Contains(providerModel.ModelId);
    }

    private static string ToWireEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.XHigh => "xhigh",
        _ => effort.ToString().ToLowerInvariant()
    };

    private static object[] ResolveSupportedReasoningLevels(CodexCatalogModel model)
    {
        if (!model.SupportsReasoning || model.ReasoningEfforts is not { Count: > 0 } efforts)
        {
            return [];
        }

        return efforts
            .Select(static effort => (object)new { effort = ToWireEffort(effort), description = ToWireEffort(effort) })
            .ToArray();
    }

    private static string? ResolveDefaultReasoningLevel(CodexCatalogModel model)
    {
        if (!model.SupportsReasoning)
        {
            return null;
        }

        return model.ReasoningEffort is { } effort &&
               Enum.IsDefined(effort) &&
               model.ReasoningEfforts?.Contains(effort) == true
            ? ToWireEffort(effort)
            : null;
    }

    private static string ResolveDisplayName(CodexCatalogModel model)
    {
        if (!string.IsNullOrWhiteSpace(model.Name) &&
            !model.PublicModelId.Contains('/') &&
            !string.Equals(model.Name, model.PublicModelId, StringComparison.OrdinalIgnoreCase))
        {
            return model.Name;
        }

        return model.PublicModelId;
    }

    private sealed record CodexCatalogModel(
        string PublicModelId,
        string Name,
        string? Description,
        IReadOnlyList<ReasoningEffort>? ReasoningEfforts,
        ReasoningEffort? ReasoningEffort,
        bool SupportsReasoning,
        bool SupportsToolCalling,
        IReadOnlyList<string> InputModalities,
        int ContextWindowTokens,
        string BaseInstructions,
        string? StableId = null,
        bool SupportsFastTier = false);
}
