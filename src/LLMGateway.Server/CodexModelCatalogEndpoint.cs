using LLMGateway.Core;
using LLMGateway.Server.OAuth;
using System.Text.Json;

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
        GatewayCatalog catalog,
        GatewayRuntimeConfiguration runtimeConfiguration,
        CodexInternalModelRouteResolver internalRouteResolver,
        CodexAccountResolver accounts)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        var runtimeSnapshot = runtimeConfiguration.CurrentSnapshot;
        var contextWindowSettings = runtimeSnapshot.CodexContextWindowSettings;
        var statistics = CodexConnectionModeSettings.Parse(
            runtimeSnapshot.AppSettings.GetValueOrDefault(CodexConnectionModeSettings.SettingKey)) == CodexConnectionMode.Statistics;
        var statisticsEntries = statistics
            ? await CodexStatisticsCatalog.BuildAsync(runtimeSnapshot.Catalog, accounts,
                CodexClientToken.GetAuthenticated(context), context.RequestAborted,
                context.RequestServices.GetService<ICodexStatisticsModelDiscovery>(),
                CodexStatisticsCatalog.ReadClientVersion(context)).ConfigureAwait(false)
            : null;
        var catalogModels = statisticsEntries is not null
            ? statisticsEntries.Select(entry => CreateDirectModelInfo(entry.Exposed, entry.Model, entry.Provider, entry.Exposed.PublicModelId))
            : catalog.GetEnabledModels()
                // Hidden first-party feature IDs are resolved internally and must not
                // become selectable merely because an old explicit mapping exists.
                .Where(static model => !CodexInternalModels.IsAutoReviewModel(model.PublicModelId))
                .Where(static model => model.IsRace || model.DirectMapping is { IsEnabled: true })
                .Select(model => CreateModelInfo(model, catalog))
                .OfType<CodexCatalogModel>();
        var models = catalogModels
            .Select(model => model with { ContextWindowTokens = contextWindowSettings.Resolve(model.ContextWindowTokens) })
            .DistinctBy(static model => model.PublicModelId, StringComparer.OrdinalIgnoreCase)
            .Select((model, priority) => (object)new
            {
                slug = CodexModelIdAlias.ToCatalogSlug(model.PublicModelId, model.StableId),
                public_model_id = model.PublicModelId,
                // Codex renders display_name verbatim. Third-party Gateway IDs
                // carry the provider namespace, so keeping the full public ID
                // preserves the readable provider/model name. The slug is
                // ASCII-safe when the public ID cannot be sent in Codex's
                // x-codex-routing-hint header; GatewayCatalog maps it back.
                display_name = ResolveDisplayName(model),
                description = model.Description,
                base_instructions = model.BaseInstructions,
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

        var token = CodexClientToken.GetAuthenticated(context);
        // The local app requests an inventory without a Codex client identity.
        // Preserve a bundled hidden row when there is a usable account; the
        // actual approval request must still bind to exactly one account.
        var nativeReviewAvailable = statisticsEntries is not null && token is null
            ? statisticsEntries.Count != 0
            : (statisticsEntries is not null
                ? await internalRouteResolver.ResolveStatisticsFeatureAsync(CodexInternalModels.AutoReview, catalog,
                    runtimeConfiguration.CurrentSnapshot.Catalog, token!, context.RequestAborted).ConfigureAwait(false)
                : await internalRouteResolver.ResolveAutoReviewAsync(catalog, token,
                    context.RequestAborted).ConfigureAwait(false)).Status == CodexInternalRouteStatus.Available;
        if (!statistics && nativeReviewAvailable)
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

        string orderedCatalogJson;
        if (statisticsEntries is not null)
        {
            var payload = new Dictionary<string, object?>
            {
                ["models"] = models,
                ["connection_mode"] = "statistics",
                ["native_auto_review_available"] = nativeReviewAvailable,
                ["native_model_slugs"] = statisticsEntries.ToDictionary(
                    entry => CodexModelIdAlias.ToCatalogSlug(entry.Exposed.PublicModelId, entry.Exposed.StableId),
                    entry => entry.Model.ModelId, StringComparer.Ordinal)
            };
            if (contextWindowSettings.Enabled)
            {
                payload[CodexInternalModels.UnifiedContextWindowCapProperty] = contextWindowSettings.TokenCount;
            }

            orderedCatalogJson = JsonSerializer.Serialize(payload);
        }
        else
        {
            orderedCatalogJson = CodexModelSelectorOrder.Apply(JsonSerializer.Serialize(new { models }),
                await runtimeConfiguration.GetCodexModelSelectorOrderAsync(context.RequestAborted).ConfigureAwait(false));
        }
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
                    catalog.FindProviderById(model.ProviderId) is { IsEnabled: true, Kind: not ProviderKind.AcpAgent } source &&
                    !BailianSystemOneProtocol.IsRoute(source, model) &&
                    !CompatibleModelProtocolPolicy.IsDedicated(model.ProtocolOverride ?? source.Protocol))
                .Cast<ProviderModel>().ToArray();
            if (members.Length == 0) return null;
            var efforts = members.Select(model => ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
                model.Capabilities.GetState(Capability.Reasoning),
                model.ReasoningEfforts,
                catalog.FindProviderById(model.ProviderId)?.Kind ?? default)).ToArray();
            var sharedEfforts = efforts[0].Where(effort => efforts.All(values => values.Contains(effort))).ToArray();
            var poolDefault = pool.DefaultReasoningEffort is { } requested && members.All(model =>
                RequestReasoningDefault.Resolve(requested, model, catalog.FindProviderById(model.ProviderId)?.Kind ?? default) is not null)
                ? pool.DefaultReasoningEffort : null;
            var modalities = new List<string> { "text" };
            if (members.All(model => ModelCapabilityEditorDefaults.IsEnabled(Capability.Vision, model.Capabilities.GetState(Capability.Vision))))
                modalities.Add("image");
            var allAntigravity = members.All(model =>
                catalog.FindProviderById(model.ProviderId)?.Kind == ProviderKind.AntigravityOAuth);
            return new CodexCatalogModel(exposedModel.PublicModelId, exposedModel.Name, exposedModel.Description,
                sharedEfforts, poolDefault, sharedEfforts.Length > 0,
                members.All(model => ModelCapabilityEditorDefaults.IsEnabled(Capability.ToolCalling, model.Capabilities.GetState(Capability.ToolCalling))),
                modalities, members.Min(static model => model.ContextWindowTokens),
                allAntigravity ? CodexInstructionTemplates.AntigravityCompact : string.Empty,
                exposedModel.StableId,
                SupportsFastTier: members.Any(model =>
                    model.UseFastMode &&
                    catalog.FindProviderById(model.ProviderId)?.Kind is
                        ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth));
        }
        if (exposedModel.DirectMapping is not { IsEnabled: true } mapping ||
            catalog.FindById(mapping.ProviderModelId) is not { IsEnabled: true } providerModel ||
            providerModel.Capabilities.GetState(Capability.TextGeneration) == CapabilityState.Unsupported ||
            catalog.FindProviderById(providerModel.ProviderId) is not { IsEnabled: true } provider ||
            provider.Kind == ProviderKind.AcpAgent || BailianSystemOneProtocol.IsRoute(provider, providerModel) ||
            CompatibleModelProtocolPolicy.IsDedicated(providerModel.ProtocolOverride ?? provider.Protocol))
        {
            return null;
        }

        var protocol = providerModel.ProtocolOverride ?? provider.Protocol;
        if (!Enum.IsDefined(protocol))
        {
            return null;
        }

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

        return CreateDirectModelInfo(exposedModel, providerModel, provider, publicModelId);
    }

    private static CodexCatalogModel CreateDirectModelInfo(
        ExposedModel exposedModel, ProviderModel providerModel, Provider provider, string publicModelId)
    {
        var reasoningEfforts = ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
            providerModel.Capabilities.GetState(Capability.Reasoning),
            providerModel.ReasoningEfforts,
            provider.Kind);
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
            SupportsFastTier: provider.Kind == ProviderKind.CodexOAuth ||
                              (provider.Kind == ProviderKind.AntigravityOAuth && providerModel.UseFastMode));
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
