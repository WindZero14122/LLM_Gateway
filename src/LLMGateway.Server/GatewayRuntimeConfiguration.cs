using LLMGateway.Core;
using System.Collections.Concurrent;
using LLMGateway.Core.Search;
using LLMGateway.Core.Video;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Search;

namespace LLMGateway.Server;

/// <summary>
/// Read-optimized runtime view of persisted gateway settings. Provider
/// credentials stay outside <see cref="GatewayCatalog"/>, whose only concern
/// is explicit route metadata.
/// </summary>
public sealed class GatewayRuntimeConfiguration(
    IStoredGatewayConfigurationRepository repository,
    ILocalApiKeyService localApiKeyService,
    IReversibleSecretProtector secretProtector,
    ILogger<GatewayRuntimeConfiguration> logger,
    JsonFileDevelopmentConfigurationStore legacyConfigurationStore,
    SearchQuotaManager searchQuotaManager,
    CodexOAuthRuntimeConfiguration codexOAuthConfiguration,
    GatewayRuntimeSnapshotStore snapshots) : IProviderCredentialResolver
{
    public const string DiagnosticsSettingKey = "Diagnostics.Enabled";
    public const string ProjectMemoryEmbeddingModelSettingKey = "ProjectContext.EmbeddingModel";
    public const string PortableContextSettingKey = "Codex.PortableContextEnabled";
    public const string CodexModelSelectorOrderSettingKey = CodexModelSelectorOrder.SettingKey;
    public const string QuotaProtectionSettingKey = "Codex.QuotaProtectionEnabled";
    public const string QuotaProtectionSmartEnabledSettingKey = "Codex.QuotaProtection.SmartEnabled";
    public const string QuotaProtectionFiveHourThresholdSettingKey = "Codex.QuotaProtection.FiveHourThresholdPercent";
    public const string QuotaProtectionWeeklyThresholdSettingKey = "Codex.QuotaProtection.WeeklyThresholdPercent";
    private static readonly string[] RuntimeAppSettingKeys =
    [
        DiagnosticsSettingKey,
        "DetailedRequestLogging",
        "Mcp.Enabled",
        "Mcp.VisionModel",
        ReasoningDefaults.VisionSettingKey,
        ProjectMemoryEmbeddingModelSettingKey,
        .. VideoAnalysisSettings.SettingKeys,
        "Search.Enabled",
        "Search.Strategy",
        "Upstream.ThinkingReplayHosts",
        "Codex.AcceptClientToken",
        PortableContextSettingKey,
        CodexConnectionModeSettings.SettingKey,
        .. CodexContextWindowSettings.SettingKeys,
        CodexModelSelectorOrderSettingKey,
        QuotaProtectionSettingKey,
        QuotaProtectionSmartEnabledSettingKey,
        QuotaProtectionFiveHourThresholdSettingKey,
        QuotaProtectionWeeklyThresholdSettingKey,
        .. CodexOAuthRuntimeConfiguration.SettingKeys
    ];
    private readonly IStoredGatewayConfigurationRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly ILocalApiKeyService _localApiKeyService = localApiKeyService ?? throw new ArgumentNullException(nameof(localApiKeyService));
    private readonly IReversibleSecretProtector _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
    private readonly ILogger<GatewayRuntimeConfiguration> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly JsonFileDevelopmentConfigurationStore _legacyConfigurationStore = legacyConfigurationStore ?? throw new ArgumentNullException(nameof(legacyConfigurationStore));
    private readonly SearchQuotaManager _searchQuotaManager = searchQuotaManager ?? throw new ArgumentNullException(nameof(searchQuotaManager));
    private readonly CodexOAuthRuntimeConfiguration _codexOAuthConfiguration = codexOAuthConfiguration ?? throw new ArgumentNullException(nameof(codexOAuthConfiguration));
    private readonly GatewayRuntimeSnapshotStore _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _credentialRoundRobin = new(StringComparer.OrdinalIgnoreCase);
    private bool _searchQuotaInitialized;
    public long Revision => _snapshots.Current.Revision;
    public GatewayRuntimeSnapshot CurrentSnapshot => _snapshots.Current;

    // Native routes can keep the original provider credential after a model is rebound.
    internal async Task<bool> IsCurrentForNativeMediaDispatchAsync(GatewayRuntimeSnapshot snapshot, StoredProvider provider,
        BailianNativeModel native, CancellationToken cancellationToken)
    {
        var id = native.GetProviderModelId(provider.Id);
        var bindings = await _repository.ReadProviderModelBindingsAsync(id, cancellationToken).ConfigureAwait(false);
        return bindings.Count switch
        {
            0 => native.AllowsImplicitLegacy && !snapshot.NativeMediaModels.ContainsKey(id),
            1 => Media.BailianNativeModelResolver.MatchesExplicitModel(bindings[0], provider, native),
            _ => false
        };
    }

    public bool DiagnosticsEnabled => CurrentSnapshot.DiagnosticsEnabled;
    public VideoAnalysisSettings VideoAnalysisSettings => CurrentSnapshot.VideoAnalysisSettings;
    public string? VideoAnalysisSettingsError => CurrentSnapshot.VideoAnalysisSettingsError;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => InitializeAsync(ReloadAsync, cancellationToken);

    internal async Task InitializeAsync(Func<CancellationToken, Task> initialReload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(initialReload);
        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await _repository.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Providers.Count == 0 && snapshot.LocalApiKeys.Count == 0)
        {
            await ImportLegacyDevelopmentConfigurationAsync(cancellationToken).ConfigureAwait(false);
        }

        await initialReload(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reloads settings atomically after an App-side save.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stored = await _repository.LoadRuntimeSnapshotAsync(RuntimeAppSettingKeys, cancellationToken).ConfigureAwait(false);
                var candidate = BuildRuntimeSnapshot(stored);
                GatewayRuntimeSnapshot? published = null;
                var didPublish = await _repository.TryPublishIfConfigurationRevisionMatchesAsync(
                    stored.ConfigurationRevision,
                    stored.ConfigurationFingerprint,
                    RuntimeAppSettingKeys,
                    () => published = _snapshots.Publish(candidate),
                    cancellationToken).ConfigureAwait(false);
                if (!didPublish)
                    continue;

                var publishedSnapshot = published ?? throw new InvalidOperationException("The runtime snapshot publication was not completed.");
                var knownProviderIds = publishedSnapshot.Providers.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var providerId in _credentialRoundRobin.Keys)
                    if (!knownProviderIds.Contains(providerId)) _credentialRoundRobin.TryRemove(providerId, out _);

                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                if (!_searchQuotaInitialized)
                {
                    if (publishedSnapshot.SearchQuotas.Length > 0)
                    {
                        _searchQuotaManager.LoadInitial(publishedSnapshot.SearchQuotas.Select(quota =>
                        {
                            DateOnly.TryParse(quota.LastResetDate, out var resetDate);
                            if (resetDate == default) resetDate = today;
                            return new SearchQuotaUsage(
                                quota.ProviderId, quota.UsedToday, quota.UsedThisMonth, quota.TotalUsed, resetDate,
                                quota.ConsecutiveFailures,
                                quota.CircuitBreakerUntilUtc.HasValue
                                    ? new DateTimeOffset(quota.CircuitBreakerUntilUtc.Value, TimeSpan.Zero)
                                    : null);
                        }), today);
                    }
                    _searchQuotaInitialized = true;
                }
                return;
            }

            throw new InvalidOperationException("Gateway configuration changed repeatedly while it was being reloaded; the previous runtime snapshot remains active.");
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private GatewayRuntimeSnapshot BuildRuntimeSnapshot(StoredGatewaySnapshot stored)
    {
        var settings = stored.AppSettings ?? throw new InvalidDataException("The repository did not provide a consistent app-settings snapshot.");
        string? Setting(string key) => settings.GetValueOrDefault(key);
        var networkOptions = stored.Providers
            .Where(static provider => CommandCodeProviderIdentity.IsCommandCode(provider.Kind, provider.BaseUrl))
            .ToDictionary(
                static provider => provider.Id,
                provider => ProviderNetworkSettings.Deserialize(Setting(ProviderNetworkSettings.Key(provider.Id))),
                StringComparer.OrdinalIgnoreCase);
        var runtimeProviders = stored.Providers
            .Where(static provider => !IsRetiredSenseNovaBuiltIn(provider.Id) &&
                !(provider.Protocol == UpstreamProtocol.SystemOne &&
                  provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
                  string.IsNullOrWhiteSpace(provider.BaseUrl)))
            .ToArray();
        var providers = runtimeProviders
            .Where(static provider => !BailianMediaProvider.IsNativeMedia(provider.Kind))
            .Where(static provider => !StoredCustomModelConnection.TryGetModelId(provider.Id, out _))
            .Select(provider => new Provider(provider.Id, provider.Name, provider.BaseUrl, provider.Kind, provider.Enabled,
                provider.TestConcurrency, provider.TimeoutSeconds, provider.Protocol)
            {
                NetworkOptions = networkOptions.GetValueOrDefault(provider.Id, ProviderNetworkOptions.Direct)
            })
            .ToList();
        var providersById = providers.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var nativeMediaProviderIds = runtimeProviders
            .Where(static provider => BailianMediaProvider.IsNativeMedia(provider.Kind))
            .Select(static provider => provider.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nativeMediaModelIds = stored.ProviderModels
            .Where(model => nativeMediaProviderIds.Contains(model.ProviderId))
            .Select(static model => model.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A reserved ID under a wrong owner must be rejected, not treated as an absent legacy row.
        var nativeReservedIds = runtimeProviders.Where(static provider => provider.Kind == ProviderKind.BailianTokenPlan)
            .SelectMany(static provider => BailianNativeModelCatalog.Models.Select(model => model.GetProviderModelId(provider.Id)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var providerModels = new List<ProviderModel>();
        var ownersById = runtimeProviders.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var customProviders = new List<StoredProvider>();
        var customNativeIds = new List<string>();
        foreach (var model in stored.ProviderModels)
        {
            var providerId = model.ProviderId;
            var modelProtocol = model.Protocol;
            if (model.CustomConnectionJson is { } configuration)
            {
                var custom = ownersById.TryGetValue(model.ProviderId, out var owner)
                    ? StoredCustomModelConnection.Read(configuration)?.Bind(model, owner) : null;
                if (custom is null || ownersById.ContainsKey(custom.Id)) continue;
                var route = new Provider(custom.Id, custom.Name, custom.BaseUrl, custom.Kind, custom.Enabled,
                    custom.TestConcurrency, custom.TimeoutSeconds, custom.Protocol);
                providers.Add(route);
                providersById.Add(route.Id, route);
                customProviders.Add(custom);
                if (nativeMediaModelIds.Remove(model.Id)) customNativeIds.Add(model.Id);
                providerId = custom.Id;
                modelProtocol = custom.Protocol;
            }
            else if (nativeMediaModelIds.Contains(model.Id)) continue;
            if (!providersById.TryGetValue(providerId, out var provider))
            {
                _logger.LogWarning("Ignoring provider model {ProviderModelId} because provider {ProviderId} is retired or missing.", model.Id, model.ProviderId);
                continue;
            }

            var (reasoningHandling, defaultEffort) = GatewayConfigurationJson.DeserializeReasoningHandling(model.ReasoningHandlingJson);
            var acp = provider.Kind == ProviderKind.AcpAgent;
            var capabilities = GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson);
            if (acp) capabilities = AcpAgentOptions.ConstrainCapabilities(capabilities);
            providerModels.Add(new ProviderModel(
                model.Id, providerId, model.UpstreamModelId, capabilities, model.Enabled, model.DisplayName,
                GatewayConfigurationJson.DeserializePricing(model.PricingJson) ?? (acp || provider.Kind == ProviderKind.Basalt ? null : ModelPricePresets.TryGet(model.UpstreamModelId, provider.Kind)),
                model.PublicModelId,
                GatewayConfigurationJson.DeserializeReasoningEfforts(model.ReasoningEffortsJson), reasoningHandling,
                defaultEffort, modelProtocol, model.UseFastMode,
                ModelContextWindowTiers.ResolveStored(model.ContextWindowTokens, provider.Kind),
                GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson), model.PrimaryModelType,
                preserveContextWindow: provider.Kind == ProviderKind.Basalt,
                defaultParameters: VendorProtocolDefaultParameters.Read(model.DefaultParametersJson))
            {
                CatalogOwnerId = providerId == model.ProviderId ? null : model.ProviderId
            });
        }

        var providerModelIds = providerModels.Select(static model => model.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exposedModels = GatewayExplicitModelCatalog.Build(stored, providerModelIds, nativeMediaModelIds, _logger).ToList();
        var reservedPublicIds = stored.ExposedModels.Select(static model => model.PublicModelId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in customNativeIds)
        {
            if (stored.ExposedModels.Any(model => string.Equals(model.DirectProviderModelId, id, StringComparison.OrdinalIgnoreCase)) ||
                !reservedPublicIds.Add(id)) continue;
            var model = providerModels.Single(model => model.Id == id);
            exposedModels.Add(ExposedModel.Direct(id, model.DisplayName, new DirectModelMapping(id), model.IsEnabled));
        }

        var catalogSnapshot = new GatewayCatalogSnapshot(providers, providerModels, exposedModels);
        ValidateSnapshotIntegrity(catalogSnapshot);
        var videoSettingsError = (string?)null;
        VideoAnalysisSettings videoSettings;
        try
        {
            videoSettings = VideoAnalysisSettings.Parse(settings);
        }
        catch (ArgumentException)
        {
            videoSettings = _snapshots.Published.VideoAnalysisSettings;
            videoSettingsError = "invalid_video_analysis_settings";
            _logger.LogWarning("Video analysis settings are invalid; video analysis requires settings repair.");
        }

        var contextWindowSettings = CodexContextWindowSettings.FromSettings(settings);
        var quotaProtection = ParseQuotaProtection(
            Setting(QuotaProtectionSettingKey),
            Setting(QuotaProtectionSmartEnabledSettingKey),
            Setting(QuotaProtectionFiveHourThresholdSettingKey),
            Setting(QuotaProtectionWeeklyThresholdSettingKey));
        var searchStrategy = SearchRoutingStrategy.PriorityFailover;
        if (!string.IsNullOrWhiteSpace(Setting("Search.Strategy")) &&
            Enum.TryParse(Setting("Search.Strategy"), ignoreCase: true, out SearchRoutingStrategy parsedStrategy) &&
            Enum.IsDefined(parsedStrategy))
            searchStrategy = parsedStrategy;

        var searchProviders = new List<SearchProviderConfig>();
        var searchApiKeys = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in stored.SearchProviders ?? Array.Empty<StoredSearchProvider>())
        {
            var kind = Enum.TryParse<SearchProviderKind>(provider.Kind, ignoreCase: true, out var parsedKind) && Enum.IsDefined(parsedKind)
                ? parsedKind : SearchProviderKind.CustomHttp;
            string? decryptedKey = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(provider.ProtectedApiKey)) decryptedKey = _secretProtector.Unprotect(provider.ProtectedApiKey);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to decrypt API key for search provider {ProviderId}.", provider.Id);
            }
            searchApiKeys.Add(provider.Id, decryptedKey);
            var quota = provider.DailyLimit.HasValue || provider.MonthlyLimit.HasValue || provider.TotalLimit.HasValue || provider.RequestsPerMinute.HasValue
                ? new SearchQuotaConfig(provider.DailyLimit, provider.MonthlyLimit, provider.TotalLimit, provider.RequestsPerMinute)
                : null;
            searchProviders.Add(new SearchProviderConfig(provider.Id, provider.Name, kind, provider.EndpointUrl,
                provider.Priority, provider.Weight, provider.CostPerSearch, provider.Enabled, quota, provider.CustomJsonConfig));
        }

        var credentials = (stored.ProviderCredentials ?? Array.Empty<StoredProviderCredential>())
            .Where(credential => providersById.ContainsKey(credential.ProviderId))
            .GroupBy(static credential => credential.ProviderId, StringComparer.OrdinalIgnoreCase)
            .Select(static group => new KeyValuePair<string, IEnumerable<StoredProviderCredential>>(
                group.Key, group.OrderBy(static credential => credential.SortOrder)));
        return new GatewayRuntimeSnapshot(
            revision: 0,
            sourceConfigurationRevision: stored.ConfigurationRevision,
            catalog: catalogSnapshot,
            appSettings: settings,
            providers: runtimeProviders.Where(static provider => !StoredCustomModelConnection.TryGetModelId(provider.Id, out _)).Concat(customProviders),
            credentialsByProvider: credentials,
            localApiKeys: stored.LocalApiKeys,
            diagnosticsEnabled: string.Equals(Setting(DiagnosticsSettingKey), "true", StringComparison.Ordinal),
            detailedRequestLoggingEnabled: string.Equals(Setting("DetailedRequestLogging"), "true", StringComparison.OrdinalIgnoreCase),
            mcpEnabled: !string.Equals(Setting("Mcp.Enabled"), "false", StringComparison.OrdinalIgnoreCase),
            mcpVisionModelPublicId: NormalizeSetting(Setting("Mcp.VisionModel")),
            projectMemoryEmbeddingModelPublicId: NormalizeSetting(Setting(ProjectMemoryEmbeddingModelSettingKey)),
            videoAnalysisSettings: videoSettings,
            videoAnalysisSettingsError: videoSettingsError,
            searchEnabled: !string.Equals(Setting("Search.Enabled"), "false", StringComparison.OrdinalIgnoreCase),
            searchStrategy: searchStrategy,
            searchProviders: searchProviders,
            searchApiKeys: searchApiKeys,
            thinkingReplayHosts: ParseHosts(Setting("Upstream.ThinkingReplayHosts")),
            acceptCodexClientToken: string.Equals(Setting("Codex.AcceptClientToken"), "true", StringComparison.OrdinalIgnoreCase),
            portableContextEnabled: string.Equals(Setting(PortableContextSettingKey), "true", StringComparison.Ordinal),
            codexContextWindowSettings: contextWindowSettings,
            codexModelSelectorOrder: Setting(CodexModelSelectorOrderSettingKey),
            quotaProtection: quotaProtection,
            searchQuotas: stored.SearchQuotas ?? Array.Empty<StoredSearchQuota>(),
            codexOAuth: _codexOAuthConfiguration.Prepare(settings),
            nativeMediaModels: stored.ProviderModels.Where(model => nativeMediaModelIds.Contains(model.Id) || nativeReservedIds.Contains(model.Id)));
    }

    private static string? NormalizeSetting(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void ValidateSnapshotIntegrity(GatewayCatalogSnapshot catalog)
    {
        var providersById = catalog.Providers.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var modelsById = catalog.ProviderModels.ToDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var model in modelsById.Values)
            if (!providersById.ContainsKey(model.ProviderId))
                throw new InvalidDataException($"Provider model {model.Id} references an unavailable provider.");
        foreach (var exposed in catalog.ExposedModels)
        {
            if (exposed.DirectMapping is { } direct && !modelsById.ContainsKey(direct.ProviderModelId))
                throw new InvalidDataException($"Direct model {exposed.PublicModelId} references an unavailable provider model.");
            if (exposed.RaceConfig is { } race)
            {
                if (race.Members.Any(member => member.IsEnabled && !modelsById.ContainsKey(member.ProviderModelId)))
                    throw new InvalidDataException($"Race model {exposed.PublicModelId} references an unavailable provider model.");
            }
        }
    }

    private CodexQuotaProtectionSettings ParseQuotaProtection(
        string? enabledSetting,
        string? smartEnabledSetting,
        string? fiveHourThresholdSetting,
        string? weeklyThresholdSetting)
    {
        var enabled = !string.Equals(enabledSetting, "false", StringComparison.OrdinalIgnoreCase);
        var smartEnabled = !string.Equals(smartEnabledSetting, "false", StringComparison.OrdinalIgnoreCase);
        if (!CodexQuotaProtectionSettings.TryParseThreshold(fiveHourThresholdSetting, out var fiveHourThreshold))
        {
            _logger.LogWarning(
                "Ignoring invalid Codex five-hour quota protection threshold; using {DefaultThreshold}.",
                CodexQuotaProtectionSettings.DefaultThresholdPercent);
        }

        if (!CodexQuotaProtectionSettings.TryParseThreshold(weeklyThresholdSetting, out var weeklyThreshold))
        {
            _logger.LogWarning(
                "Ignoring invalid Codex weekly quota protection threshold; using {DefaultThreshold}.",
                CodexQuotaProtectionSettings.DefaultThresholdPercent);
        }

        return new CodexQuotaProtectionSettings(enabled, fiveHourThreshold, weeklyThreshold, smartEnabled);
    }

    private static bool IsRetiredSenseNovaBuiltIn(string providerId)
        => providerId.Equals("provider-builtin-sensenova", StringComparison.OrdinalIgnoreCase)
            || providerId.Equals("provider-builtin-sensenova-legacy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a local Codex client's own ChatGPT token can authenticate a
    /// request in place of a Local API Key（app_settings "Codex.AcceptClientToken"，默认关）。
    /// </summary>
    public bool AcceptCodexClientToken
        => CurrentSnapshot.AcceptCodexClientToken;

    public CodexConnectionMode CodexConnectionMode
        => CodexConnectionModeSettings.Parse(CurrentSnapshot.AppSettings.GetValueOrDefault(CodexConnectionModeSettings.SettingKey));

    /// <summary>Whether Responses conversations use the portable cross-model context policy.</summary>
    public bool PortableContextEnabled
        => CurrentSnapshot.PortableContextEnabled;

    /// <summary>Context declaration settings, captured atomically for each Codex catalog response.</summary>
    public CodexContextWindowSettings CodexContextWindowSettings
        => CurrentSnapshot.CodexContextWindowSettings;

    public Task<string?> GetCodexModelSelectorOrderAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(CurrentSnapshot.CodexModelSelectorOrder);

    /// <summary>OpenAI OAuth quota reserve settings, reloaded atomically from app settings.</summary>
    public CodexQuotaProtectionSettings QuotaProtection
        => CurrentSnapshot.QuotaProtection;

    /// <summary>Whether OpenAI OAuth quota protection is currently enabled.</summary>
    public bool QuotaProtectionEnabled
        => QuotaProtection.Enabled;

    /// <summary>Whether the gateway appends request/response bodies to request-bodies.log（默认关闭，临时排查用）。</summary>
    public bool DetailedRequestLoggingEnabled
        => CurrentSnapshot.DetailedRequestLoggingEnabled;

    /// <summary>Whether the MCP endpoint (/mcp) is enabled（app_settings "Mcp.Enabled"，默认开）。</summary>
    public bool McpEnabled
        => CurrentSnapshot.McpEnabled;

    /// <summary>Whether the search proxy (/v1/search and MCP web_search) is enabled（app_settings "Search.Enabled"，默认开）。</summary>
    public bool SearchEnabled
        => CurrentSnapshot.SearchEnabled;

    /// <summary>
    /// 额外的「需要 reasoning_content 回传」上游主机（app_settings "Upstream.ThinkingReplayHosts"，
    /// 逗号/分号分隔）。默认只认 DeepSeek 官方 <c>api.deepseek.com</c> 及其子域；
    /// 自建/镜像的 DeepSeek 兼容端点可在此追加。
    /// </summary>
    public IReadOnlyList<string> ThinkingReplayHosts
        => CurrentSnapshot.ThinkingReplayHosts;

    private static IReadOnlyList<string> ParseHosts(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }

        var hosts = new List<string>();
        foreach (var part in value.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Uri.TryCreate(part.Contains("://", StringComparison.Ordinal) ? part : "https://" + part, UriKind.Absolute, out var uri) &&
                !string.IsNullOrWhiteSpace(uri.Host) &&
                !hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            {
                hosts.Add(uri.Host);
            }
        }

        return hosts;
    }

    /// <summary>Current search routing and quota allocation strategy（app_settings "Search.Strategy"）。</summary>
    public SearchRoutingStrategy SearchStrategy
        => CurrentSnapshot.SearchStrategy;

    /// <summary>
    /// MCP 识图模型 public model id（app_settings "Mcp.VisionModel"，空 = 自动选第一个
    /// 已启用的 Vision 模型）。UI 选择后热重载立即生效。
    /// </summary>
    public string? McpVisionModelPublicId
        => CurrentSnapshot.McpVisionModelPublicId;

    public ReasoningEffort? McpVisionDefaultReasoningEffort
        => ReasoningDefaults.Parse(CurrentSnapshot.AppSettings.GetValueOrDefault(ReasoningDefaults.VisionSettingKey));

    public string? ProjectMemoryEmbeddingModelPublicId => CurrentSnapshot.ProjectMemoryEmbeddingModelPublicId;

    /// <summary>Persists the detailed body-logging switch and hot-reloads it.</summary>
    public async Task SetDetailedRequestLoggingAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _repository.SetAppSettingAsync("DetailedRequestLogging", enabled ? "true" : "false", cancellationToken).ConfigureAwait(false);
        await ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    public StoredLocalApiKey? VerifyLocalApiKey(string rawApiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawApiKey);
        return CurrentSnapshot.LocalApiKeys.FirstOrDefault(key => key.Enabled && _localApiKeyService.VerifyKey(rawApiKey, key.KeyHash));
    }

    public bool HasEnabledLocalApiKey()
        => CurrentSnapshot.LocalApiKeys.Any(static key => key.Enabled);

    public Task<bool> RecordLocalApiKeyUseAsync(string localApiKeyId, DateTime usedAtUtc, CancellationToken cancellationToken = default)
        => _repository.RecordLocalApiKeyUseAsync(localApiKeyId, usedAtUtc, cancellationToken);

    /// <summary>Decrypts a provider key only at the moment an upstream request is sent.</summary>
    public string GetProviderApiKey(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        return CurrentSnapshot.Providers.TryGetValue(providerId, out var provider) && !string.IsNullOrWhiteSpace(provider.ProtectedApiKey)
            ? _secretProtector.Unprotect(provider.ProtectedApiKey)
            : throw new KeyNotFoundException("The requested provider is not configured.");
    }

    public ProviderCredentialSelection SelectProviderCredential(
        string providerId, string? requiredCredentialId = null, Provider? expectedRoute = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var snapshot = CurrentSnapshot;
        if (!snapshot.Providers.TryGetValue(providerId, out var provider))
            throw new ProviderCredentialUnavailableException("provider_credential_unavailable");
        if (expectedRoute is not null && !MatchesCredentialRoute(provider, expectedRoute))
            throw new ProviderCredentialUnavailableException(requiredCredentialId is null
                ? "provider_credential_binding_mismatch" : "native_credential_unavailable");
        if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
        {
            if (requiredCredentialId is not null &&
                !string.Equals(requiredCredentialId, provider.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase))
                throw new ProviderCredentialUnavailableException("native_credential_unavailable");
            if (string.IsNullOrWhiteSpace(provider.ProtectedApiKey))
                throw new ProviderCredentialUnavailableException(requiredCredentialId is null
                    ? "provider_credential_unavailable" : "native_credential_unavailable");
            return new ProviderCredentialSelection(providerId, provider.PrimaryCredentialId,
                _secretProtector.Unprotect(provider.ProtectedApiKey), provider.BaseUrl,
                AllowsAuthenticationFailover: false, IsManagedKeySet: false, provider.CredentialRevision);
        }

        var enabled = snapshot.ProviderCredentials.GetValueOrDefault(providerId, [])
            .Where(credential => credential.Enabled &&
                ProviderCredentialEndpoint.Matches(credential.BaseUrlBinding, provider.BaseUrl) &&
                credential.ProtocolBinding == (provider.Protocol ?? UpstreamProtocol.ChatCompletions))
            .ToArray();
        if (enabled.Length == 0)
            throw new ProviderCredentialUnavailableException(requiredCredentialId is null
                ? "provider_credential_unavailable" : "native_credential_unavailable");

        StoredProviderCredential selected;
        if (requiredCredentialId is not null)
        {
            selected = enabled.FirstOrDefault(credential => string.Equals(credential.Id, requiredCredentialId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ProviderCredentialUnavailableException("native_credential_unavailable");
        }
        else
        {
            var primary = enabled.FirstOrDefault(credential => string.Equals(
                credential.Id, provider.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase));
            if (provider.CredentialStrategy == ProviderCredentialStrategy.PrimaryBackup || enabled.Length == 1)
            {
                selected = primary ?? enabled[0];
            }
            else
            {
                var cursor = _credentialRoundRobin.AddOrUpdate(providerId, 0, static (_, current) => current + 1);
                selected = enabled[(int)(cursor % enabled.Length)];
            }
        }

        return new ProviderCredentialSelection(providerId, selected.Id,
            _secretProtector.Unprotect(selected.ProtectedApiKey), selected.BaseUrlBinding,
            AllowsAuthenticationFailover: requiredCredentialId is null, IsManagedKeySet: true, provider.CredentialRevision);
    }

    public bool TryGetProviderCredentialStrategy(string providerId, out ProviderCredentialStrategy strategy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        if (CurrentSnapshot.Providers.TryGetValue(providerId, out var provider))
        {
            strategy = provider.CredentialStrategy;
            return true;
        }

        strategy = ProviderCredentialStrategy.LegacySingle;
        return false;
    }

    public UpstreamCredential? SelectAlternativeProviderCredential(
        Provider expectedRoute,
        IReadOnlySet<string> excludedCredentialIds,
        string? currentCredentialId)
    {
        ArgumentNullException.ThrowIfNull(expectedRoute);
        ArgumentNullException.ThrowIfNull(excludedCredentialIds);
        var snapshot = CurrentSnapshot;
        if (!snapshot.Providers.TryGetValue(expectedRoute.Id, out var provider) || !MatchesCredentialRoute(provider, expectedRoute) ||
            provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
            return null;
        var candidates = snapshot.ProviderCredentials.GetValueOrDefault(expectedRoute.Id, [])
            .Where(credential => credential.Enabled &&
                ProviderCredentialEndpoint.Matches(credential.BaseUrlBinding, provider.BaseUrl) &&
                credential.ProtocolBinding == (provider.Protocol ?? UpstreamProtocol.ChatCompletions) &&
                !excludedCredentialIds.Contains(credential.Id) &&
                !string.Equals(credential.Id, currentCredentialId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(credential => string.Equals(credential.Id, provider.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(static credential => credential.SortOrder)
            .FirstOrDefault();
        return candidates is null ? null : new UpstreamCredential(candidates.Id, _secretProtector.Unprotect(candidates.ProtectedApiKey));
    }

    private static bool MatchesCredentialRoute(StoredProvider provider, Provider expectedRoute)
        => provider.Kind == expectedRoute.Kind &&
           (provider.Protocol ?? (provider.Kind == ProviderKind.SenseNovaResponsesApiKey
               ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions)) == expectedRoute.Protocol &&
           ProviderCredentialEndpoint.Matches(provider.BaseUrl, expectedRoute.BaseUrl);

    private async Task ImportLegacyDevelopmentConfigurationAsync(CancellationToken cancellationToken)
    {
        var legacy = _legacyConfigurationStore.Load();
        if (legacy.Providers.Count == 0 && string.IsNullOrWhiteSpace(legacy.LocalApiKeyHash))
        {
            return;
        }

        var providerIndex = 0;
        var publicModelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var legacyProvider in legacy.Providers)
        {
            if (string.IsNullOrWhiteSpace(legacyProvider.ProviderId) ||
                string.IsNullOrWhiteSpace(legacyProvider.BaseUrl) ||
                string.IsNullOrWhiteSpace(legacyProvider.ProtectedApiKey))
            {
                continue;
            }

            var providerId = legacyProvider.ProviderId.Trim();
            await _repository.UpsertProviderAsync(
                new StoredProvider(providerId, providerId, legacyProvider.BaseUrl, legacyProvider.ProtectedApiKey, legacyProvider.Enabled, providerIndex++ * 10),
                cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(legacyProvider.DefaultModel))
            {
                continue;
            }

            var providerModelId = providerId + ":default";
            await _repository.UpsertProviderModelAsync(
                new StoredProviderModel(providerModelId, providerId, legacyProvider.DefaultModel, legacyProvider.DefaultModel, GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.Empty), legacyProvider.Enabled, 0),
                cancellationToken).ConfigureAwait(false);

            var publicModelId = legacyProvider.DefaultModel;
            if (!publicModelIds.Add(publicModelId))
            {
                publicModelId = legacyProvider.DefaultModel + "-" + providerId;
                publicModelIds.Add(publicModelId);
            }

            await _repository.UpsertExposedModelAsync(
                new StoredExposedModel(providerModelId, publicModelId, publicModelId, ExposedModelKind.Direct.ToString(), providerModelId, null, legacyProvider.Enabled, publicModelIds.Count * 10),
                cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(legacy.LocalApiKeyHash))
        {
            await _repository.UpsertLocalApiKeyAsync(
                new StoredLocalApiKey("legacy-default", "Imported Local API Key", legacy.LocalApiKeyHash, true, DateTime.UtcNow, null),
                cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Imported existing development settings into the SQLite gateway database.");
    }
}

/// <summary>Initializes the local database before the server accepts requests.</summary>
public sealed class GatewayRuntimeInitializer(GatewayRuntimeConfiguration configuration) : IHostedService
{
    private readonly GatewayRuntimeConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

    public Task StartAsync(CancellationToken cancellationToken) => _configuration.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
