using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Core;

/// <summary>
/// Builds the Codex 0.153-compatible, static model catalog used by Codex's
/// <c>model_catalog_json</c> setting. Native identity/instructions are retained
/// for matching slugs, while gateway capability and context declarations are
/// authoritative; routed rows are derived from a stable bundled template.
/// </summary>
public static class CodexModelCatalogMergeBuilder
{
    public const string GatewayDisplayNameProperty = "gateway_display_name";
    public const string GatewayProviderNameProperty = "gateway_provider_name";
    private static readonly string[] RemovedTemplateFields =
    [
        "context_window",
        "max_context_window",
        "effective_context_window_percent",
        "auto_compact_token_limit",
        "comp_hash",
        "default_reasoning_summary",
        "web_search_tool_type",
        "node_repl_disabled",
        "tool_mode",
        "multi_agent_version",
        "multi_agent_reasoning_effort"
    ];

    private static readonly string[] RoutedMetadataFields =
    [
        "slug",
        "display_name",
        GatewayDisplayNameProperty,
        GatewayProviderNameProperty,
        "description",
        "default_reasoning_level",
        "supported_reasoning_levels",
        "context_window",
        "max_context_window",
        "effective_context_window_percent",
        "auto_compact_token_limit",
        "shell_type",
        "visibility",
        "supported_in_api",
        "priority",
        "availability_nux",
        "upgrade",
        "support_verbosity",
        "default_verbosity",
        "apply_patch_tool_type",
        "truncation_policy",
        "experimental_supported_tools",
        "input_modalities"
    ];

    /// <summary>
    /// Merges a Codex bundled catalog with the gateway's authenticated Codex
    /// catalog response. The returned JSON contains no model IDs that the
    /// gateway does not expose.
    /// </summary>
    public static string Build(string bundledCatalogJson, string gatewayCatalogJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundledCatalogJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayCatalogJson);

        var bundledRoot = ParseObject(bundledCatalogJson, nameof(bundledCatalogJson));
        var gatewayRoot = ParseObject(gatewayCatalogJson, nameof(gatewayCatalogJson));
        var bundledModels = ReadModels(bundledRoot, nameof(bundledCatalogJson));
        var gatewayModels = ReadModels(gatewayRoot, nameof(gatewayCatalogJson));
        if (gatewayModels.Count == 0)
        {
            throw new ArgumentException("The Gateway catalog has no selectable direct models.", nameof(gatewayCatalogJson));
        }

        var exposedBySlug = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var model in gatewayModels)
        {
            var slug = ReadRequiredString(model, "slug", nameof(gatewayCatalogJson));
            if (!exposedBySlug.TryAdd(slug, model))
            {
                throw new ArgumentException($"The gateway catalog contains duplicate model slug '{slug}'.", nameof(gatewayCatalogJson));
            }
        }

        var bundledBySlug = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var model in bundledModels)
        {
            var slug = ReadRequiredString(model, "slug", nameof(bundledCatalogJson));
            if (!bundledBySlug.TryAdd(slug, model))
            {
                throw new ArgumentException($"The bundled Codex catalog contains duplicate model slug '{slug}'.", nameof(bundledCatalogJson));
            }
        }

        if (ReadString(gatewayRoot, "connection_mode") == "statistics")
        {
            // The installed client owns these declarations in statistics mode,
            // except when the user explicitly enables the unified context cap.
            var unifiedContextCap = ReadPositiveInt(gatewayRoot[CodexInternalModels.UnifiedContextWindowCapProperty]);
            var nativeModels = new JsonArray();
            var selectableCount = 0;
            var reviewAvailable = gatewayRoot["native_auto_review_available"] is JsonValue review &&
                review.TryGetValue<bool>(out var available) && available;
            foreach (var native in bundledModels)
            {
                var slug = ReadRequiredString(native, "slug", nameof(bundledCatalogJson));
                if (CodexInternalModels.IsAutoReviewModel(slug))
                {
                    if (reviewAvailable && IsNativeHidden(native))
                    {
                        var clonedReview = (JsonObject)native.DeepClone();
                        if (unifiedContextCap is { } reviewCap) ApplyStatisticsUnifiedContextCap(clonedReview, reviewCap);
                        nativeModels.Add(clonedReview);
                    }
                    continue;
                }

                if (slug == "gpt-reserve" || !exposedBySlug.TryGetValue(slug, out var gatewayModel)) continue;
                var clonedNative = (JsonObject)native.DeepClone();
                CopyGatewayDisplayName(clonedNative, gatewayModel);
                CopyGatewayProviderName(clonedNative, gatewayModel);
                if (unifiedContextCap is { } nativeCap) ApplyStatisticsUnifiedContextCap(clonedNative, nativeCap);
                nativeModels.Add(clonedNative);
                if (ReadString(native, "visibility") == "list") selectableCount++;
            }
            // An alias may select another OAuth account for a known native
            // model. Keep that model's full native row (including visibility).
            // Only use the fallback template when the bundle truly lacks it.
            var sourceSlugs = gatewayRoot["native_model_slugs"] as JsonObject;
            JsonObject? nativeTemplate = null;
            var priority = bundledModels.Select(static model =>
                    model["priority"] is JsonValue value && value.TryGetValue<int>(out var order) ? order : 0)
                .DefaultIfEmpty(0).Max();
            foreach (var model in gatewayModels)
            {
                var slug = ReadRequiredString(model, "slug", nameof(gatewayCatalogJson));
                if (bundledBySlug.ContainsKey(slug) || ReadString(model, "visibility") != "list") continue;

                var sourceSlug = (sourceSlugs is null ? null : ReadString(sourceSlugs, slug)) ?? slug;
                if (sourceSlug == "gpt-reserve" || CodexInternalModels.IsAutoReviewModel(sourceSlug)) continue;

                JsonObject added;
                if (bundledBySlug.TryGetValue(sourceSlug, out var nativeModel))
                {
                    added = (JsonObject)nativeModel.DeepClone();
                    added["slug"] = slug;
                    added["display_name"] = ReadString(model, "display_name") ?? slug;
                    CopyGatewayDisplayName(added, model);
                    CopyGatewayProviderName(added, model);
                    if (added.ContainsKey("public_model_id")) added["public_model_id"] = slug;
                    if (unifiedContextCap is { } aliasCap) ApplyStatisticsUnifiedContextCap(added, aliasCap);
                }
                else
                {
                    added = CreateRoutedModel(nativeTemplate ??= SelectSafeTemplate(bundledModels), model);
                }

                if (priority < int.MaxValue) priority++;
                added["priority"] = priority;
                if (ReadString(added, "visibility") == "list") selectableCount++;
                nativeModels.Add(added);
            }

            if (selectableCount == 0)
                throw new ArgumentException("No locally installed Codex model matches the usable GPT OAuth inventory.", nameof(gatewayCatalogJson));

            var nativeResult = (JsonObject)bundledRoot.DeepClone();
            nativeResult.Remove(CodexInternalModels.UnifiedContextWindowCapProperty);
            nativeResult["models"] = nativeModels;
            return nativeResult.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }

        var needsTemplate = gatewayModels.Any(model => !bundledBySlug.ContainsKey(
            ReadRequiredString(model, "slug", nameof(gatewayCatalogJson))));
        var template = needsTemplate ? SelectSafeTemplate(bundledModels) : null;
        var merged = new JsonArray();
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        // Keep the native catalog's ordering and full entries, changing only
        // membership: an unexposed native model must not be selectable.
        foreach (var native in bundledModels)
        {
            var slug = ReadRequiredString(native, "slug", nameof(bundledCatalogJson));
            if (exposedBySlug.TryGetValue(slug, out var gatewayModel) &&
                (!CodexInternalModels.IsAutoReviewModel(slug) || IsNativeHidden(native)))
            {
                var retained = (JsonObject)native.DeepClone();
                AdoptGatewayModelCapabilities(retained, gatewayModel);
                CopyGatewayDisplayName(retained, gatewayModel);
                CopyGatewayProviderName(retained, gatewayModel);
                merged.Add(retained);
                emitted.Add(slug);
            }
        }

        // Preserve the endpoint order for gateway-only IDs. Slugs are the
        // Codex-facing request IDs; unsafe public IDs use a Gateway-resolvable
        // ASCII alias, while display_name retains their readable original.
        foreach (var gatewayModel in gatewayModels)
        {
            var slug = ReadRequiredString(gatewayModel, "slug", nameof(gatewayCatalogJson));
            if (emitted.Contains(slug))
            {
                continue;
            }

            if (CodexInternalModels.IsAutoReviewModel(slug))
            {
                continue;
            }

            merged.Add(CreateRoutedModel(template!, gatewayModel));
            emitted.Add(slug);
        }

        var result = (JsonObject)bundledRoot.DeepClone();
        result["models"] = merged;
        return result.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static void CopyGatewayDisplayName(JsonObject destination, JsonObject gatewayModel)
    {
        if (ReadString(gatewayModel, GatewayDisplayNameProperty) is { Length: > 0 } name)
            destination[GatewayDisplayNameProperty] = name;
        else
            destination.Remove(GatewayDisplayNameProperty);
    }

    private static void CopyGatewayProviderName(JsonObject destination, JsonObject gatewayModel)
    {
        if (ReadString(gatewayModel, GatewayProviderNameProperty) is { Length: > 0 } name)
            destination[GatewayProviderNameProperty] = name;
        else
            destination.Remove(GatewayProviderNameProperty);
    }

    /// <summary>
    /// A matching bundled row keeps its native identity and instructions, but
    /// reasoning levels, context window and input modalities are authoritative
    /// from Gateway, matching the declarations in the model editor.
    /// </summary>
    private static void AdoptGatewayModelCapabilities(JsonObject native, JsonObject gatewayModel)
    {
        native.Remove("multi_agent_version");
        native.Remove("multi_agent_reasoning_effort");

        if (gatewayModel.ContainsKey("service_tiers") || gatewayModel.ContainsKey("additional_speed_tiers"))
        {
            ApplyFastTierMetadata(native, gatewayModel);
        }

        if (gatewayModel.TryGetPropertyValue("supported_reasoning_levels", out var gatewayLevelsNode))
        {
            native["supported_reasoning_levels"] = gatewayLevelsNode is JsonArray gatewayLevels
                ? gatewayLevels.DeepClone()
                : new JsonArray();
        }

        if (gatewayModel.TryGetPropertyValue("default_reasoning_level", out var defaultLevelNode))
        {
            if (defaultLevelNode is JsonNode defaultLevel)
                native["default_reasoning_level"] = defaultLevel.DeepClone();
            else
                native.Remove("default_reasoning_level");
        }

        if (gatewayModel.TryGetPropertyValue("input_modalities", out var modalitiesNode))
        {
            native["input_modalities"] = modalitiesNode is JsonArray modalities
                ? modalities.DeepClone()
                : new JsonArray();
        }

        var contextWindowOverridden = false;
        foreach (var field in new[] { "context_window", "max_context_window" })
        {
            if (gatewayModel.TryGetPropertyValue(field, out var contextWindowNode))
            {
                contextWindowOverridden = true;
                if (contextWindowNode is JsonNode contextWindow)
                {
                    native[field] = contextWindow.DeepClone();
                }
                else
                {
                    native.Remove(field);
                }
            }
        }

        if (contextWindowOverridden)
        {
            // Codex defaults auto-compaction to 90% of the resolved context
            // window. Set that limit explicitly so native fallback metadata
            // for the same slug cannot supply a smaller context-derived value.
            native["effective_context_window_percent"] = 95;
            var autoCompactLimit = ResolveAutoCompactTokenLimit(gatewayModel);
            if (autoCompactLimit is not null)
            {
                native["auto_compact_token_limit"] = autoCompactLimit;
            }
            else
            {
                native.Remove("auto_compact_token_limit");
            }
        }

        ApplyInternalContextWindowCap(native, gatewayModel);
    }

    private static void ApplyInternalContextWindowCap(JsonObject native, JsonObject gatewayModel)
    {
        if (!CodexInternalModels.IsAutoReviewModel(ReadString(native, "slug")) ||
            gatewayModel[CodexInternalModels.UnifiedContextWindowCapProperty] is not JsonValue capValue ||
            !capValue.TryGetValue<int>(out var cap) || cap <= 0)
        {
            return;
        }

        var nativeWindows = new[] { ReadPositiveInt(native["context_window"]), ReadPositiveInt(native["max_context_window"]) }
            .Where(static value => value is not null)
            .Select(static value => value!.Value)
            .ToArray();
        if (nativeWindows.Length == 0)
        {
            return;
        }

        var effectiveWindow = Math.Min(nativeWindows.Min(), cap);
        native["context_window"] = effectiveWindow;
        native["max_context_window"] = effectiveWindow;
        var autoCompactLimit = (long)effectiveWindow * 9 / 10;
        var existingCompactLimit = ReadPositiveInt(native["auto_compact_token_limit"]);
        native["auto_compact_token_limit"] = existingCompactLimit is { } existing
            ? Math.Min(autoCompactLimit, existing)
            : autoCompactLimit;
    }

    private static void ApplyStatisticsUnifiedContextCap(JsonObject model, int cap)
    {
        var originalContext = ReadPositiveInt(model["context_window"]);
        var ceiling = ReadPositiveInt(model["max_context_window"]) ?? originalContext;
        if (ceiling is null)
        {
            return;
        }

        var effectiveWindow = Math.Min(ceiling.Value, cap);
        model["context_window"] = effectiveWindow;
        model["max_context_window"] = effectiveWindow;
        if (ReadPositiveInt(model["effective_context_window_percent"]) is null)
        {
            model["effective_context_window_percent"] = 95;
        }

        var autoCompactLimit = (long)effectiveWindow * 9 / 10;
        var existingCompactLimit = ReadPositiveInt(model["auto_compact_token_limit"]);
        var expanded = originalContext is { } original && effectiveWindow > original;
        model["auto_compact_token_limit"] = !expanded && existingCompactLimit is { } existing
            ? Math.Min(autoCompactLimit, existing)
            : autoCompactLimit;
    }

    private static int? ReadPositiveInt(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<int>(out var integer) && integer > 0 ? integer : null;

    private static bool IsNativeHidden(JsonObject model)
        => string.Equals(ReadString(model, "visibility"), "hide", StringComparison.OrdinalIgnoreCase);

    private static JsonObject CreateRoutedModel(JsonObject template, JsonObject gatewayModel)    {
        var result = (JsonObject)template.DeepClone();

        foreach (var field in RemovedTemplateFields)
        {
            result.Remove(field);
        }

        // Fast tiers are opt-in gateway declarations. Native-only image/search
        // guarantees still stay disabled for routed models.
        ApplyFastTierMetadata(result, gatewayModel);
        result["supports_image_detail_original"] = JsonValue.Create(false);
        result["supports_search_tool"] = JsonValue.Create(false);
        result["use_responses_lite"] = JsonValue.Create(false);
        // A local REPL is a function-calling capability, independent of image
        // input. Old catalogs without an explicit declaration remain disabled.
        result["node_repl_disabled"] = gatewayModel["node_repl_disabled"] is not JsonValue disabled ||
            !disabled.TryGetValue<bool>(out var isDisabled) || isDisabled;

        foreach (var field in RoutedMetadataFields)
        {
            if (gatewayModel.TryGetPropertyValue(field, out var value))
            {
                result[field] = value?.DeepClone();
            }
            else
            {
                // Do not retain template metadata when the gateway omitted it.
                result.Remove(field);
            }
        }

        // A non-empty gateway override is a compatibility instruction set, not
        // merely caller metadata. It must replace the bundled native template
        // because Codex sends model_messages.instructions_template upstream.
        var compatibilityInstructions = ReadString(gatewayModel, "base_instructions");
        if (!string.IsNullOrWhiteSpace(compatibilityInstructions))
        {
            result["base_instructions"] = JsonValue.Create(compatibilityInstructions);
            if (result["model_messages"] is JsonObject modelMessages)
            {
                modelMessages["instructions_template"] = JsonValue.Create(compatibilityInstructions);
            }
        }

        // Codex uses this percentage when computing the usable context budget.
        // Routed models need an explicit value because inheriting the bundled
        // template's value (or omitting it) can suppress the context indicator
        // and make behavior depend on Codex's catalog normalization path.
        result["effective_context_window_percent"] = 95;
        var autoCompactLimit = ResolveAutoCompactTokenLimit(gatewayModel);
        if (autoCompactLimit is not null)
        {
            result["auto_compact_token_limit"] = autoCompactLimit;
        }

        return result;
    }

    private static void ApplyFastTierMetadata(JsonObject result, JsonObject gatewayModel)
    {
        var serviceTiers = NormalizeServiceTiers(gatewayModel["service_tiers"]);
        var speedTiers = NormalizeStringCollection(gatewayModel["additional_speed_tiers"]);
        result["service_tiers"] = serviceTiers;
        result["additional_speed_tiers"] = speedTiers;
    }

    private static JsonArray NormalizeServiceTiers(JsonNode? node)
    {
        var normalized = new JsonArray();
        if (node is not JsonArray items)
        {
            return normalized;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is JsonObject itemObject &&
                itemObject["id"] is JsonValue idValue &&
                idValue.TryGetValue<string>(out var id) &&
                !string.IsNullOrWhiteSpace(id) &&
                seen.Add(id))
            {
                normalized.Add(itemObject.DeepClone());
            }
        }

        return normalized;
    }

    private static JsonArray NormalizeStringCollection(JsonNode? node)
    {
        var normalized = new JsonArray();
        if (node is not JsonArray items)
        {
            return normalized;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is JsonValue itemValue &&
                itemValue.TryGetValue<string>(out var value) &&
                !string.IsNullOrWhiteSpace(value) &&
                seen.Add(value))
            {
                normalized.Add(JsonValue.Create(value));
            }
        }

        return normalized;
    }

    private static JsonNode? ResolveAutoCompactTokenLimit(JsonObject gatewayModel)
    {
        var contextWindow = ReadContextWindow(gatewayModel);
        if (contextWindow is not { } window)
        {
            return gatewayModel["auto_compact_token_limit"]?.DeepClone();
        }

        var defaultLimit = (long)window * 9 / 10;
        if (gatewayModel["auto_compact_token_limit"] is JsonValue explicitValue &&
            explicitValue.TryGetValue<long>(out var configuredLimit))
        {
            return JsonValue.Create(Math.Min(configuredLimit, defaultLimit));
        }

        return JsonValue.Create(defaultLimit);
    }

    private static int? ReadContextWindow(JsonObject gatewayModel)
    {
        foreach (var field in new[] { "context_window", "max_context_window" })
        {
            if (gatewayModel[field] is JsonValue value &&
                value.TryGetValue<int>(out var contextWindow) &&
                contextWindow > 0)
            {
                return contextWindow;
            }
        }

        return null;
    }

    private static JsonObject SelectSafeTemplate(IReadOnlyList<JsonObject> bundledModels)
    {
        // Prefer the general-purpose gpt-5.5 row when present. It carries the
        // complete Codex entry/instruction shape but not Astra's delegation
        // and tool-mode metadata. Fall back deterministically to another row
        // that has no advanced delegation contract.
        var safeModels = bundledModels
            .Where(static model => !HasNonNull(model, "tool_mode") &&
                                   !HasNonNull(model, "multi_agent_version") &&
                                   !HasNonNull(model, "multi_agent_reasoning_effort"))
            .OrderBy(static model => ReadString(model, "slug") == "gpt-5.5" ? 0 : 1)
            .ThenBy(static model => ReadString(model, "slug"), StringComparer.Ordinal)
            .ToArray();

        return safeModels.FirstOrDefault()
            ?? throw new ArgumentException("The bundled Codex catalog has no safe model template.", nameof(bundledModels));
    }

    private static bool HasNonNull(JsonObject model, string propertyName)
        => model.TryGetPropertyValue(propertyName, out var value) && value is not null;

    private static string? ReadString(JsonObject model, string propertyName)
        => model[propertyName] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string ReadRequiredString(JsonObject model, string propertyName, string parameterName)
    {
        var value = ReadString(model, propertyName);
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"Each model in {parameterName} must have a non-empty '{propertyName}'.", parameterName);
    }

    private static JsonObject ParseObject(string json, string parameterName)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject
                ?? throw new ArgumentException("The catalog root must be a JSON object.", parameterName);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The catalog is not valid JSON.", parameterName, exception);
        }
    }

    private static IReadOnlyList<JsonObject> ReadModels(JsonObject root, string parameterName)
    {
        if (root["models"] is not JsonArray models)
        {
            throw new ArgumentException("The catalog must contain a 'models' array.", parameterName);
        }

        var result = new List<JsonObject>(models.Count);
        foreach (var model in models)
        {
            if (model is not JsonObject modelObject)
            {
                throw new ArgumentException("Every catalog model must be a JSON object.", parameterName);
            }

            result.Add(modelObject);
        }

        return result;
    }
}
