using System.Text.Json;
using System.Text.Json.Serialization;
using LLMGateway.Core;
using LLMGateway.Core.Quota;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// Stable JSON representation for settings that belong to a persisted gateway
/// configuration. It serializes enum names, rather than numeric values, so a
/// future enum reordering cannot reinterpret a user's configuration.
/// </summary>
public static class GatewayConfigurationJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public static string SerializeModelTypes(IReadOnlyList<ModelType>? types)
    {
        if (types is null or { Count: 0 })
        {
            return JsonSerializer.Serialize(new[] { ModelType.TextGeneration.ToString() }, Options);
        }

        var names = types.Distinct().Select(static t => t.ToString()).ToArray();
        return JsonSerializer.Serialize(names, Options);
    }

    public static IReadOnlyList<ModelType> DeserializeModelTypes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new[] { ModelType.TextGeneration };
        }

        try
        {
            var names = JsonSerializer.Deserialize<string[]>(json, Options);
            if (names is null or { Length: 0 })
            {
                return new[] { ModelType.TextGeneration };
            }

            var list = new List<ModelType>();
            foreach (var name in names)
            {
                if (Enum.TryParse<ModelType>(name, ignoreCase: true, out var modelType))
                {
                    list.Add(modelType);
                }
            }

            if (list.Count == 0)
            {
                list.Add(ModelType.TextGeneration);
            }

            return list.Distinct().ToArray();
        }
        catch (JsonException)
        {
            return new[] { ModelType.TextGeneration };
        }
    }

    public static string SerializeCapabilities(CapabilityProfile capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var values = capabilities.States.ToDictionary(
            static pair => pair.Key.ToString(),
            static pair => pair.Value.ToString(),
            StringComparer.Ordinal);
        return JsonSerializer.Serialize(values, Options);
    }

    public static CapabilityProfile DeserializeCapabilities(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return CapabilityProfile.Empty;
        }

        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(json, Options);
            if (values is null)
            {
                return CapabilityProfile.Empty;
            }

            var states = new Dictionary<Capability, CapabilityState>();
            foreach (var (capabilityName, stateName) in values)
            {
                if (Enum.TryParse<Capability>(capabilityName, ignoreCase: true, out var capability) &&
                    Enum.TryParse<CapabilityState>(stateName, ignoreCase: true, out var state))
                {
                    states[capability] = state;
                }
            }

            return new CapabilityProfile(states);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The stored capability configuration is not valid JSON.");
        }
    }

    public static string SerializeRace(RaceModelConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var persisted = new PersistedRaceConfiguration(
            configuration.AllowUnknownCapabilities,
            configuration.FallbackMode.ToString(),
            configuration.EnableInternalReuse,
            configuration.CompetitionFirstOutputTimeoutSeconds,
            configuration.FallbackFirstOutputTimeoutSeconds,
            configuration.Members.Select(static member => new PersistedRaceMember(
                member.ProviderModelId,
                member.Priority,
                member.IsEnabled,
                member.Name,
                member.Stage.ToString())).ToArray(),
            configuration.DefaultReasoningEffort);
        return JsonSerializer.Serialize(persisted, Options);
    }

    public static RaceModelConfig DeserializeRace(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("A race model requires a configuration.");
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<PersistedRaceConfiguration>(json, Options)
                ?? throw new InvalidDataException("The stored race configuration is empty.");
            var members = persisted.Members?.Select(static member => new RaceModelMember(
                member.ProviderModelId,
                member.Priority,
                member.IsEnabled,
                member.Name,
                ParseRaceMemberStage(member.Stage)))
                ?? throw new InvalidDataException("The stored race configuration has no members.");
            var fallbackMode = ParseRaceFallbackMode(persisted.FallbackMode);
            return new RaceModelConfig(members, persisted.AllowUnknownCapabilities, fallbackMode,
                persisted.EnableInternalReuse, persisted.CompetitionFirstOutputTimeoutSeconds,
                persisted.FallbackFirstOutputTimeoutSeconds, persisted.DefaultReasoningEffort);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The stored race configuration is not valid JSON.");
        }
    }

    private static RaceMemberStage ParseRaceMemberStage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return RaceMemberStage.Competition;
        if (Enum.TryParse<RaceMemberStage>(value, true, out var stage) && Enum.IsDefined(stage)) return stage;
        throw new InvalidDataException("The stored race member stage is invalid.");
    }

    private static RaceFallbackMode ParseRaceFallbackMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return RaceFallbackMode.Serial;
        if (Enum.TryParse<RaceFallbackMode>(value, true, out var mode) && Enum.IsDefined(mode)) return mode;
        throw new InvalidDataException("The stored race fallback mode is invalid.");
    }

    public static string? SerializePricing(ProviderModelPricing? pricing)
    {
        if (pricing is null)
        {
            return null;
        }

        var persisted = new PersistedPricing(
            pricing.InputPerMillionTokens,
            pricing.CachedReadPerMillionTokens,
            pricing.CacheWritePerMillionTokens,
            pricing.OutputPerMillionTokens,
            pricing.Currency);
        return JsonSerializer.Serialize(persisted, Options);
    }

    public static ProviderModelPricing? DeserializePricing(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<PersistedPricing>(json, Options);
            if (persisted is null)
            {
                return null;
            }

            return new ProviderModelPricing(
                persisted.InputPerMillionTokens,
                persisted.CachedReadPerMillionTokens,
                persisted.CacheWritePerMillionTokens,
                persisted.OutputPerMillionTokens,
                string.IsNullOrWhiteSpace(persisted.Currency) ? null : persisted.Currency.Trim());
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The stored pricing configuration is not valid JSON.");
        }
    }

    private sealed record PersistedRaceConfiguration(bool AllowUnknownCapabilities, string? FallbackMode = null, bool EnableInternalReuse = false, int CompetitionFirstOutputTimeoutSeconds = 30, int FallbackFirstOutputTimeoutSeconds = 30, PersistedRaceMember[]? Members = null, ReasoningEffort? DefaultReasoningEffort = null);
    private sealed record PersistedRaceMember(string ProviderModelId, int Priority, bool IsEnabled, string? Name, string? Stage = null);
    private sealed record PersistedPricing(decimal? InputPerMillionTokens, decimal? CachedReadPerMillionTokens, decimal? CacheWritePerMillionTokens, decimal? OutputPerMillionTokens, string? Currency);
    private sealed record PersistedTestResult(string Status, string Detail, string Source, DateTimeOffset TestedAtUtc, long? DurationMilliseconds, string? MetricJson);
    private sealed record PersistedReasoningHandling(string Policy, string? DefaultEffort);

    // ---------- 供应商限额参考（v0.9.10；v0.9.11 移除滚动窗口；v0.9.12 校准起点兼任锚点；v0.9.14 调用启动） ----------

    private sealed record PersistedQuotaReference(
        int Version,
        bool Enabled,
        PersistedQuotaPlanSet? Plans,
        bool BalanceEnabled = false,
        string? CustomBalanceEndpointUrl = null);
    private sealed record PersistedQuotaPlanSet(PersistedQuotaPlan? FiveHour, PersistedQuotaPlan? Weekly, PersistedQuotaPlan? Monthly);
    // v0.9.11 起不序列化 mode；v0.9.12 起不序列化 cycleAnchorUtc（读取时映射为 Baseline）。
    // v0.9.16 新增 calibratedAtUtc：记录当前已用额度对应的校准时刻。
    // 旧 JSON 里的未知字段由反序列化自动忽略，天然兼容。
    private sealed record PersistedQuotaPlan(
        bool Enabled,
        decimal? LimitCny,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CycleAnchorUtc,
        PersistedQuotaBaseline? Baseline,
        PersistedQuotaCallActivation? CallActivation);
    private sealed record PersistedQuotaBaseline(
        DateTimeOffset StartedAtUtc,
        decimal InitialUsedCny,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CalibratedAtUtc);
    private sealed record PersistedQuotaCallActivation(bool Enabled, DateTimeOffset? ArmedAtUtc);

    public static string SerializeQuotaReference(ProviderQuotaReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var persisted = new PersistedQuotaReference(
            reference.Version,
            reference.Enabled,
            new PersistedQuotaPlanSet(
                ToPersisted(reference.Plans.FiveHour),
                ToPersisted(reference.Plans.Weekly),
                ToPersisted(reference.Plans.Monthly)),
            reference.BalanceEnabled,
            reference.CustomBalanceEndpointUrl);
        return JsonSerializer.Serialize(persisted, Options);
    }

    /// <summary>
    /// 反序列化限额参考配置。展示型配置读取失败时返回默认值（总开关关闭），
    /// 绝不让损坏的 JSON 打断供应商详情页。
    /// </summary>
    public static ProviderQuotaReference DeserializeQuotaReference(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ProviderQuotaReference.Default;
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<PersistedQuotaReference>(json, Options);
            if (persisted is null)
            {
                return ProviderQuotaReference.Default;
            }

            var plans = persisted.Plans ?? new PersistedQuotaPlanSet(null, null, null);
            return new ProviderQuotaReference(
                persisted.Version,
                persisted.Enabled,
                new ProviderQuotaPlanSet(
                    FromPersisted(plans.FiveHour),
                    FromPersisted(plans.Weekly),
                    FromPersisted(plans.Monthly)),
                persisted.BalanceEnabled,
                persisted.CustomBalanceEndpointUrl);
        }
        catch (JsonException)
        {
            return ProviderQuotaReference.Default;
        }
    }

    private static PersistedQuotaPlan ToPersisted(ProviderQuotaPlan plan)
        => new(
            plan.Enabled,
            plan.LimitCny,
            null,
            plan.Baseline is { } baseline ? new PersistedQuotaBaseline(baseline.StartedAtUtc, baseline.InitialUsedCny, baseline.CalibratedAtUtc) : null,
            plan.CallActivation is { } callActivation ? new PersistedQuotaCallActivation(callActivation.Enabled, callActivation.ArmedAtUtc) : null);

    private static ProviderQuotaPlan FromPersisted(PersistedQuotaPlan? persisted)
    {
        if (persisted is null)
        {
            return ProviderQuotaPlan.Disabled;
        }

        // v0.9.12 语义合并：校准起点兼任周期锚点。旧配置只有 cycleAnchorUtc（无 baseline）时
        // 映射为「起点 = 旧锚点、初始额度 0」，保持既有窗口边界与统计行为完全不变。
        var baseline = persisted.Baseline is { } savedBaseline
            ? new ProviderQuotaBaseline(savedBaseline.StartedAtUtc, savedBaseline.InitialUsedCny, savedBaseline.CalibratedAtUtc)
            : persisted.CycleAnchorUtc is { } legacyAnchor
                ? new ProviderQuotaBaseline(legacyAnchor, 0m)
                : null;
        // 调用启动仅 5 小时/周限额使用：月限额 UI 无开关、刷新流程也跳过月限额，
        // 即使旧 JSON 给月限额带了该字段也不会参与周期恢复。
        var callActivation = persisted.CallActivation is { } savedCallActivation
            ? new ProviderQuotaCallActivation(savedCallActivation.Enabled, savedCallActivation.ArmedAtUtc)
            : null;
        return new ProviderQuotaPlan(
            persisted.Enabled,
            persisted.LimitCny,
            baseline,
            callActivation);
    }

    public static string? SerializeReasoningHandling(ReasoningHandlingPolicy policy, ReasoningEffort? defaultEffort)
        => JsonSerializer.Serialize(new PersistedReasoningHandling(policy.ToString(), defaultEffort?.ToString()), Options);

    public static (ReasoningHandlingPolicy Policy, ReasoningEffort? DefaultEffort) DeserializeReasoningHandling(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (ReasoningHandlingPolicy.Passthrough, null);
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<PersistedReasoningHandling>(json, Options);
            if (persisted is null ||
                !Enum.TryParse<ReasoningHandlingPolicy>(persisted.Policy, ignoreCase: true, out var policy))
            {
                return (ReasoningHandlingPolicy.Passthrough, null);
            }

            var effort = Enum.TryParse<ReasoningEffort>(persisted.DefaultEffort, ignoreCase: true, out var parsed) ? parsed : (ReasoningEffort?)null;
            return (policy, effort);
        }
        catch (JsonException)
        {
            return (ReasoningHandlingPolicy.Passthrough, null);
        }
    }

    public static string? SerializeReasoningEfforts(IReadOnlyList<ReasoningEffort>? efforts)
    {
        if (efforts is null or { Count: 0 })
        {
            return null;
        }

        return JsonSerializer.Serialize(efforts.Select(static effort => effort.ToString()).ToArray(), Options);
    }

    public static IReadOnlyList<ReasoningEffort> DeserializeReasoningEfforts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<ReasoningEffort>();
        }

        try
        {
            var names = JsonSerializer.Deserialize<string[]>(json, Options);
            return names is null
                ? Array.Empty<ReasoningEffort>()
                : Array.AsReadOnly(names
                    .Select(static name => Enum.TryParse<ReasoningEffort>(name, ignoreCase: true, out var effort) ? effort : (ReasoningEffort?)null)
                    .Where(static effort => effort is not null)
                    .Select(static effort => effort!.Value)
                    .Distinct()
                    .ToArray());
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The stored reasoning effort configuration is not valid JSON.");
        }
    }

    /// <summary>Serializes the latest test result per capability (capability name → result).</summary>
    public static string? SerializeTestResults(IReadOnlyDictionary<string, ModelTestResult>? results)
    {
        if (results is null or { Count: 0 })
        {
            return null;
        }

        var persisted = results.ToDictionary(
            static pair => pair.Key,
            static pair => new PersistedTestResult(
                pair.Value.Status.ToString(),
                pair.Value.Detail,
                pair.Value.Source,
                pair.Value.TestedAtUtc,
                pair.Value.DurationMilliseconds,
                pair.Value.MetricJson),
            StringComparer.Ordinal);
        return JsonSerializer.Serialize(persisted, Options);
    }

    public static IReadOnlyDictionary<string, ModelTestResult> DeserializeTestResults(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<Dictionary<string, PersistedTestResult>>(json, Options);
            if (persisted is null)
            {
                return new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
            }

            return persisted
                .Where(static pair => Enum.TryParse<TestStatus>(pair.Value.Status, ignoreCase: true, out _))
                .ToDictionary(
                    static pair => pair.Key,
                    static pair => new ModelTestResult(
                        pair.Key,
                        Enum.Parse<TestStatus>(pair.Value.Status, ignoreCase: true),
                        pair.Value.Detail,
                        pair.Value.Source,
                        pair.Value.TestedAtUtc,
                        pair.Value.DurationMilliseconds,
                        pair.Value.MetricJson),
                    StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The stored test results are not valid JSON.");
        }
    }
}
