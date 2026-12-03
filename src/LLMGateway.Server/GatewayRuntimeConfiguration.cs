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
    GatewayCatalog catalog,
    ILocalApiKeyService localApiKeyService,
    IReversibleSecretProtector secretProtector,
    ILogger<GatewayRuntimeConfiguration> logger,
    JsonFileDevelopmentConfigurationStore legacyConfigurationStore,
    SearchExecutionService searchExecutionService,
    SearchQuotaManager searchQuotaManager,
    CodexOAuthRuntimeConfiguration codexOAuthConfiguration) : IProviderCredentialResolver
{
    public const string DiagnosticsSettingKey = "Diagnostics.Enabled";
    public const string ProjectMemoryEmbeddingModelSettingKey = "ProjectContext.EmbeddingModel";
    private bool _diagnosticsEnabled;
    public bool DiagnosticsEnabled { get { lock (_sync) return _diagnosticsEnabled; } }

    public const string PortableContextSettingKey = "Codex.PortableContextEnabled";
    public const string CodexModelSelectorOrderSettingKey = CodexModelSelectorOrder.SettingKey;
    public const string QuotaProtectionSettingKey = "Codex.QuotaProtectionEnabled";
    public const string QuotaProtectionFiveHourThresholdSettingKey = "Codex.QuotaProtection.FiveHourThresholdPercent";
    public const string QuotaProtectionWeeklyThresholdSettingKey = "Codex.QuotaProtection.WeeklyThresholdPercent";
    private readonly IStoredGatewayConfigurationRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly GatewayCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly ILocalApiKeyService _localApiKeyService = localApiKeyService ?? throw new ArgumentNullException(nameof(localApiKeyService));
    private readonly IReversibleSecretProtector _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
    private readonly ILogger<GatewayRuntimeConfiguration> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly JsonFileDevelopmentConfigurationStore _legacyConfigurationStore = legacyConfigurationStore ?? throw new ArgumentNullException(nameof(legacyConfigurationStore));
    private readonly SearchExecutionService _searchExecutionService = searchExecutionService ?? throw new ArgumentNullException(nameof(searchExecutionService));
    private readonly SearchQuotaManager _searchQuotaManager = searchQuotaManager ?? throw new ArgumentNullException(nameof(searchQuotaManager));
    private readonly CodexOAuthRuntimeConfiguration _codexOAuthConfiguration = codexOAuthConfiguration ?? throw new ArgumentNullException(nameof(codexOAuthConfiguration));
    private readonly object _sync = new();
    private Dictionary<string, StoredProvider> _storedProviders = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, StoredProviderCredential[]> _providerCredentials = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _credentialRoundRobin = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<StoredLocalApiKey> _localApiKeys = Array.Empty<StoredLocalApiKey>();
    private bool _detailedRequestLoggingEnabled;
    private bool _mcpEnabled = true;
    private string? _mcpVisionModelPublicId;
    private string? _projectMemoryEmbeddingModelPublicId;
    private VideoAnalysisSettings _videoAnalysisSettings = new();
    private string? _videoAnalysisSettingsError;
    public VideoAnalysisSettings VideoAnalysisSettings { get { lock (_sync) return _videoAnalysisSettings; } }
    public string? VideoAnalysisSettingsError { get { lock (_sync) return _videoAnalysisSettingsError; } }
    private bool _searchEnabled = true;
    private SearchRoutingStrategy _searchStrategy = SearchRoutingStrategy.PriorityFailover;
    private IReadOnlyList<string> _thinkingReplayHosts = Array.Empty<string>();
    private bool _acceptCodexClientToken;
    private bool _portableContextEnabled;
    private CodexContextWindowSettings _codexContextWindowSettings = new();
    private string? _codexModelSelectorOrder;
    private bool _codexModelSelectorOrderLoaded;
    private CodexQuotaProtectionSettings _quotaProtection = CodexQuotaProtectionSettings.Default;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await _repository.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Providers.Count == 0 && snapshot.LocalApiKeys.Count == 0)
        {
            await ImportLegacyDevelopmentConfigurationAsync(cancellationToken).ConfigureAwait(false);
            snapshot = await _repository.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        LoadInitialSearchQuotas(snapshot.SearchQuotas, DateOnly.FromDateTime(DateTime.UtcNow));
        await ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reloads settings atomically after an App-side save.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _codexOAuthConfiguration.ReloadAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await _repository.LoadAsync(cancellationToken).ConfigureAwait(false);
        var networkOptions = new Dictionary<string, ProviderNetworkOptions>(StringComparer.OrdinalIgnoreCase);
        foreach (var stored in snapshot.Providers.Where(static provider =>
                     CommandCodeProviderIdentity.IsCommandCode(provider.Kind, provider.BaseUrl)))
        {
            networkOptions[stored.Id] = ProviderNetworkSettings.Deserialize(
                await _repository.GetAppSettingAsync(ProviderNetworkSettings.Key(stored.Id), cancellationToken)
                    .ConfigureAwait(false));
        }
        var runtimeProviders = snapshot.Providers
            // Retire the two former built-in cards from routing as well as the UI.
            // Keep their stored records, credentials and usage history recoverable.
            .Where(static provider => !IsRetiredSenseNovaBuiltIn(provider.Id) &&
                !(provider.Protocol == UpstreamProtocol.SystemOne &&
                  provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
                  string.IsNullOrWhiteSpace(provider.BaseUrl)))
            .ToArray();
        var providers = runtimeProviders
            .Select(provider => new Provider(provider.Id, provider.Name, provider.BaseUrl, provider.Kind, provider.Enabled, provider.TestConcurrency, provider.TimeoutSeconds, provider.Protocol)
            {
                NetworkOptions = networkOptions.GetValueOrDefault(provider.Id, ProviderNetworkOptions.Direct)
            })
            .ToArray();
        var providerIds = providers.Select(static provider => provider.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var providerModels = new List<ProviderModel>();
        foreach (var stored in snapshot.ProviderModels)
        {
            if (!providerIds.Contains(stored.ProviderId))
            {
                _logger.LogWarning("Ignoring provider model {ProviderModelId} because provider {ProviderId} no longer exists.", stored.Id, stored.ProviderId);
                continue;
            }

            try
            {
                var (reasoningHandling, defaultEffort) = GatewayConfigurationJson.DeserializeReasoningHandling(stored.ReasoningHandlingJson);
                var providerKind = providers.First(p => string.Equals(p.Id, stored.ProviderId, StringComparison.OrdinalIgnoreCase)).Kind;
                var acp = providerKind == ProviderKind.AcpAgent;
                var capabilities = GatewayConfigurationJson.DeserializeCapabilities(stored.CapabilitiesJson);
                if (acp) capabilities = AcpAgentOptions.ConstrainCapabilities(capabilities);
                providerModels.Add(new ProviderModel(
                    stored.Id,
                    stored.ProviderId,
                    stored.UpstreamModelId,
                    capabilities,
                    stored.Enabled,
                    stored.DisplayName,
                    GatewayConfigurationJson.DeserializePricing(stored.PricingJson) ?? (acp ? null : ModelPricePresets.TryGet(stored.UpstreamModelId)),
                    stored.PublicModelId,
                    GatewayConfigurationJson.DeserializeReasoningEfforts(stored.ReasoningEffortsJson),
                    reasoningHandling,
                    defaultEffort,
                    stored.Protocol,
                    stored.UseFastMode,
                    ModelContextWindowTiers.ResolveStored(stored.ContextWindowTokens, providerKind),
                    GatewayConfigurationJson.DeserializeModelTypes(stored.ModelTypesJson),
                    stored.PrimaryModelType));
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
            {
                _logger.LogWarning(exception, "Ignoring invalid provider model configuration {ProviderModelId}.", stored.Id);
            }
        }

        var providerModelIds = providerModels.Select(static model => model.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 竞争池：把池成员展开成 RaceModelConfig，供 Race 公开模型引用。
        var poolConfigs = new Dictionary<string, RaceModelConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var pool in snapshot.RacePools)
        {
            try
            {
                var members = pool.Members
                    .Select(member => new RaceModelMember(
                        member.ProviderModelId,
                        member.Priority,
                        member.IsEnabled,
                        stage: member.Stage))
                    .ToArray();
                poolConfigs[pool.Id] = new RaceModelConfig(members, pool.AllowUnknownCapabilities,
                    pool.FallbackMode, pool.EnableInternalReuse, pool.CompetitionFirstOutputTimeoutSeconds,
                    pool.FallbackFirstOutputTimeoutSeconds);
            }
            catch (Exception exception) when (exception is ArgumentException)
            {
                _logger.LogWarning(exception, "Ignoring invalid race pool {RacePoolId}.", pool.Id);
            }
        }

        var exposedModels = new List<ExposedModel>();
        foreach (var stored in snapshot.ExposedModels)
        {
            try
            {
                if (string.Equals(stored.Kind, ExposedModelKind.Direct.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(stored.DirectProviderModelId) || !providerModelIds.Contains(stored.DirectProviderModelId))
                    {
                        _logger.LogWarning("Ignoring direct exposed model {PublicModelId} because its target is not configured.", stored.PublicModelId);
                        continue;
                    }

                    exposedModels.Add(ExposedModel.Direct(
                        stored.PublicModelId,
                        stored.DisplayName,
                        new DirectModelMapping(stored.DirectProviderModelId),
                        stored.Enabled,
                        stableId: stored.Id));
                }
                else if (string.Equals(stored.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    RaceModelConfig? config = null;
                    if (!string.IsNullOrWhiteSpace(stored.RacePoolId) && poolConfigs.TryGetValue(stored.RacePoolId, out var poolConfig))
                    {
                        config = poolConfig;
                    }
                    else if (!string.IsNullOrWhiteSpace(stored.RaceConfigJson))
                    {
                        config = GatewayConfigurationJson.DeserializeRace(stored.RaceConfigJson);
                    }

                    if (config is null)
                    {
                        _logger.LogWarning("Ignoring race exposed model {PublicModelId} because its pool is not configured.", stored.PublicModelId);
                        continue;
                    }

                    exposedModels.Add(ExposedModel.Race(stored.PublicModelId, stored.DisplayName, config, stored.Enabled, stableId: stored.Id));
                }
                else
                {
                    _logger.LogWarning("Ignoring exposed model {PublicModelId} with unknown kind {Kind}.", stored.PublicModelId, stored.Kind);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
            {
                _logger.LogWarning(exception, "Ignoring invalid exposed model configuration {PublicModelId}.", stored.PublicModelId);
            }
        }

        var diagnosticsEnabled = await _repository.GetAppSettingAsync(DiagnosticsSettingKey, cancellationToken).ConfigureAwait(false);
        var detailedLogging = await _repository.GetAppSettingAsync("DetailedRequestLogging", cancellationToken).ConfigureAwait(false);
        var mcpEnabled = await _repository.GetAppSettingAsync("Mcp.Enabled", cancellationToken).ConfigureAwait(false);
        var mcpVisionModel = await _repository.GetAppSettingAsync("Mcp.VisionModel", cancellationToken).ConfigureAwait(false);
        var projectMemoryEmbeddingModel = await _repository.GetAppSettingAsync(ProjectMemoryEmbeddingModelSettingKey, cancellationToken).ConfigureAwait(false);
        var videoValues = await _repository.GetAppSettingsAsync(VideoAnalysisSettings.SettingKeys, cancellationToken).ConfigureAwait(false);
        VideoAnalysisSettings? videoSettings = null;
        string? videoSettingsError = null;
        try { videoSettings = VideoAnalysisSettings.Parse(videoValues); }
        catch (ArgumentException)
        {
            videoSettingsError = "invalid_video_analysis_settings";
            _logger.LogWarning("Video analysis settings are invalid; video analysis requires settings repair.");
        }
        var searchEnabledSetting = await _repository.GetAppSettingAsync("Search.Enabled", cancellationToken).ConfigureAwait(false);
        var searchStrategySetting = await _repository.GetAppSettingAsync("Search.Strategy", cancellationToken).ConfigureAwait(false);
        // 额外的「需要 reasoning_content 回传」上游主机（逗号分隔）；默认只认 DeepSeek 官方 api.deepseek.com。
        var thinkingReplayHostsSetting = await _repository.GetAppSettingAsync("Upstream.ThinkingReplayHosts", cancellationToken).ConfigureAwait(false);
        var codexClientTokenSetting = await _repository.GetAppSettingAsync("Codex.AcceptClientToken", cancellationToken).ConfigureAwait(false);
        var portableContextSetting = await _repository.GetAppSettingAsync(PortableContextSettingKey, cancellationToken).ConfigureAwait(false);
        var contextWindowValues = await _repository.GetAppSettingsAsync(CodexContextWindowSettings.SettingKeys, cancellationToken).ConfigureAwait(false);
        var contextWindowSettings = CodexContextWindowSettings.FromSettings(contextWindowValues);
        var codexModelSelectorOrder = await _repository.GetAppSettingAsync(CodexModelSelectorOrderSettingKey, cancellationToken).ConfigureAwait(false);
        var quotaProtectionSetting = await _repository.GetAppSettingAsync(QuotaProtectionSettingKey, cancellationToken).ConfigureAwait(false);
        var quotaProtectionFiveHourThresholdSetting = await _repository.GetAppSettingAsync(QuotaProtectionFiveHourThresholdSettingKey, cancellationToken).ConfigureAwait(false);
        var quotaProtectionWeeklyThresholdSetting = await _repository.GetAppSettingAsync(QuotaProtectionWeeklyThresholdSettingKey, cancellationToken).ConfigureAwait(false);
        var quotaProtection = ParseQuotaProtection(
            quotaProtectionSetting,
            quotaProtectionFiveHourThresholdSetting,
            quotaProtectionWeeklyThresholdSetting);

        var searchStrategy = SearchRoutingStrategy.PriorityFailover;
        if (!string.IsNullOrWhiteSpace(searchStrategySetting) &&
            Enum.TryParse<SearchRoutingStrategy>(searchStrategySetting, ignoreCase: true, out var parsedStrategy))
        {
            searchStrategy = parsedStrategy;
        }

        var searchProviders = new List<SearchProviderConfig>();
        var searchApiKeys = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        if (snapshot.SearchProviders is { Count: > 0 } storedSearchProviders)
        {
            foreach (var stored in storedSearchProviders)
            {
                if (!Enum.TryParse<SearchProviderKind>(stored.Kind, ignoreCase: true, out var kind))
                {
                    kind = SearchProviderKind.CustomHttp;
                }

                string? decryptedKey = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(stored.ProtectedApiKey))
                    {
                        decryptedKey = _secretProtector.Unprotect(stored.ProtectedApiKey);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to decrypt API key for search provider {ProviderId}.", stored.Id);
                }

                searchApiKeys[stored.Id] = decryptedKey;

                var quota = (stored.DailyLimit.HasValue || stored.MonthlyLimit.HasValue || stored.TotalLimit.HasValue || stored.RequestsPerMinute.HasValue)
                    ? new SearchQuotaConfig(stored.DailyLimit, stored.MonthlyLimit, stored.TotalLimit, stored.RequestsPerMinute)
                    : null;

                searchProviders.Add(new SearchProviderConfig(
                    stored.Id,
                    stored.Name,
                    kind,
                    stored.EndpointUrl,
                    stored.Priority,
                    stored.Weight,
                    stored.CostPerSearch,
                    stored.Enabled,
                    quota,
                    stored.CustomJsonConfig));
            }
        }

        _searchExecutionService.UpdateConfiguration(searchProviders, searchApiKeys, searchStrategy);

        lock (_sync)
        {
            _catalog.ReplaceAll(providers, providerModels, exposedModels);
            _storedProviders = runtimeProviders.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
            _providerCredentials = (snapshot.ProviderCredentials ?? Array.Empty<StoredProviderCredential>())
                .GroupBy(static credential => credential.ProviderId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key, static group => group.OrderBy(static credential => credential.SortOrder).ToArray(), StringComparer.OrdinalIgnoreCase);
            foreach (var providerId in _credentialRoundRobin.Keys)
            {
                if (!_storedProviders.ContainsKey(providerId)) _credentialRoundRobin.TryRemove(providerId, out _);
            }
            _localApiKeys = snapshot.LocalApiKeys.ToArray();
            _diagnosticsEnabled = string.Equals(diagnosticsEnabled, "true", StringComparison.Ordinal);
            _detailedRequestLoggingEnabled = string.Equals(detailedLogging, "true", StringComparison.OrdinalIgnoreCase);
            // MCP 默认启用；显式 "false" 才关闭。
            _mcpEnabled = !string.Equals(mcpEnabled, "false", StringComparison.OrdinalIgnoreCase);
            _mcpVisionModelPublicId = string.IsNullOrWhiteSpace(mcpVisionModel) ? null : mcpVisionModel.Trim();
            _projectMemoryEmbeddingModelPublicId = string.IsNullOrWhiteSpace(projectMemoryEmbeddingModel) ? null : projectMemoryEmbeddingModel.Trim();
            if (videoSettings is not null) _videoAnalysisSettings = videoSettings;
            _videoAnalysisSettingsError = videoSettingsError;
            _searchEnabled = !string.Equals(searchEnabledSetting, "false", StringComparison.OrdinalIgnoreCase);
            _searchStrategy = searchStrategy;
            _thinkingReplayHosts = ParseHosts(thinkingReplayHostsSetting);
            // Opt-in: the built-in Codex provider sends the local ChatGPT token
            // instead of a Local API Key when openai_base_url points here.
            _acceptCodexClientToken = string.Equals(codexClientTokenSetting, "true", StringComparison.OrdinalIgnoreCase);
            _portableContextEnabled = string.Equals(portableContextSetting, "true", StringComparison.Ordinal);
            _codexContextWindowSettings = contextWindowSettings;
            _codexModelSelectorOrder = codexModelSelectorOrder;
            _codexModelSelectorOrderLoaded = true;
            _quotaProtection = quotaProtection;
        }
    }

    private void LoadInitialSearchQuotas(IReadOnlyList<StoredSearchQuota>? storedQuotas, DateOnly today)
    {
        if (storedQuotas is not { Count: > 0 })
        {
            return;
        }

        var quotaUsages = storedQuotas.Select(sq =>
        {
            var resetDate = DateOnly.TryParseExact(
                sq.LastResetDate,
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var parsedDate)
                    ? parsedDate
                    : today;
            return new SearchQuotaUsage(
                sq.ProviderId,
                sq.UsedToday,
                sq.UsedThisMonth,
                sq.TotalUsed,
                resetDate,
                sq.ConsecutiveFailures,
                sq.CircuitBreakerUntilUtc.HasValue ? new DateTimeOffset(sq.CircuitBreakerUntilUtc.Value, TimeSpan.Zero) : null);
        });
        _searchQuotaManager.LoadInitial(quotaUsages, today);
    }

    private CodexQuotaProtectionSettings ParseQuotaProtection(
        string? enabledSetting,
        string? fiveHourThresholdSetting,
        string? weeklyThresholdSetting)
    {
        var enabled = !string.Equals(enabledSetting, "false", StringComparison.OrdinalIgnoreCase);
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

        return new CodexQuotaProtectionSettings(enabled, fiveHourThreshold, weeklyThreshold);
    }

    private static bool IsRetiredSenseNovaBuiltIn(string providerId)
        => providerId.Equals("provider-builtin-sensenova", StringComparison.OrdinalIgnoreCase)
            || providerId.Equals("provider-builtin-sensenova-legacy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a local Codex client's own ChatGPT token can authenticate a
    /// request in place of a Local API Key（app_settings "Codex.AcceptClientToken"，默认关）。
    /// </summary>
    public bool AcceptCodexClientToken
    {
        get
        {
            lock (_sync)
            {
                return _acceptCodexClientToken;
            }
        }
    }

    /// <summary>Whether Responses conversations use the portable cross-model context policy.</summary>
    public bool PortableContextEnabled
    {
        get
        {
            lock (_sync)
            {
                return _portableContextEnabled;
            }
        }
    }

    /// <summary>Context declaration settings, captured atomically for each Codex catalog response.</summary>
    public CodexContextWindowSettings CodexContextWindowSettings
    {
        get
        {
            lock (_sync)
            {
                return _codexContextWindowSettings;
            }
        }
    }

    public async Task<string?> GetCodexModelSelectorOrderAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_codexModelSelectorOrderLoaded)
            {
                return _codexModelSelectorOrder;
            }
        }

        return await _repository.GetAppSettingAsync(CodexModelSelectorOrderSettingKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>OpenAI OAuth quota reserve settings, reloaded atomically from app settings.</summary>
    public CodexQuotaProtectionSettings QuotaProtection
    {
        get
        {
            lock (_sync)
            {
                return _quotaProtection;
            }
        }
    }

    /// <summary>Whether OpenAI OAuth quota protection is currently enabled.</summary>
    public bool QuotaProtectionEnabled
        => QuotaProtection.Enabled;

    /// <summary>Whether the gateway appends request/response bodies to request-bodies.log（默认关闭，临时排查用）。</summary>
    public bool DetailedRequestLoggingEnabled
    {
        get
        {
            lock (_sync)
            {
                return _detailedRequestLoggingEnabled;
            }
        }
    }

    /// <summary>Whether the MCP endpoint (/mcp) is enabled（app_settings "Mcp.Enabled"，默认开）。</summary>
    public bool McpEnabled
    {
        get
        {
            lock (_sync)
            {
                return _mcpEnabled;
            }
        }
    }

    /// <summary>Whether the search proxy (/v1/search and MCP web_search) is enabled（app_settings "Search.Enabled"，默认开）。</summary>
    public bool SearchEnabled
    {
        get
        {
            lock (_sync)
            {
                return _searchEnabled;
            }
        }
    }

    /// <summary>
    /// 额外的「需要 reasoning_content 回传」上游主机（app_settings "Upstream.ThinkingReplayHosts"，
    /// 逗号/分号分隔）。默认只认 DeepSeek 官方 <c>api.deepseek.com</c> 及其子域；
    /// 自建/镜像的 DeepSeek 兼容端点可在此追加。
    /// </summary>
    public IReadOnlyList<string> ThinkingReplayHosts
    {
        get
        {
            lock (_sync)
            {
                return _thinkingReplayHosts;
            }
        }
    }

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
    {
        get
        {
            lock (_sync)
            {
                return _searchStrategy;
            }
        }
    }

    /// <summary>
    /// MCP 识图模型 public model id（app_settings "Mcp.VisionModel"，空 = 自动选第一个
    /// 已启用的 Vision 模型）。UI 选择后热重载立即生效。
    /// </summary>
    public string? McpVisionModelPublicId
    {
        get
        {
            lock (_sync)
            {
                return _mcpVisionModelPublicId;
            }
        }
    }

    public string? ProjectMemoryEmbeddingModelPublicId
    {
        get
        {
            lock (_sync)
            {
                return _projectMemoryEmbeddingModelPublicId;
            }
        }
    }

    /// <summary>Persists the detailed body-logging switch and hot-reloads it.</summary>
    public async Task SetDetailedRequestLoggingAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _repository.SetAppSettingAsync("DetailedRequestLogging", enabled ? "true" : "false", cancellationToken).ConfigureAwait(false);
        await ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    public StoredLocalApiKey? VerifyLocalApiKey(string rawApiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawApiKey);
        IReadOnlyList<StoredLocalApiKey> localApiKeys;
        lock (_sync)
        {
            localApiKeys = _localApiKeys;
        }

        return localApiKeys.FirstOrDefault(key => key.Enabled && _localApiKeyService.VerifyKey(rawApiKey, key.KeyHash));
    }

    public bool HasEnabledLocalApiKey()
    {
        lock (_sync)
        {
            return _localApiKeys.Any(static key => key.Enabled);
        }
    }

    public Task RecordLocalApiKeyUseAsync(string localApiKeyId, CancellationToken cancellationToken = default)
        => _repository.RecordLocalApiKeyUseAsync(localApiKeyId, DateTime.UtcNow, cancellationToken);

    /// <summary>Decrypts a provider key only at the moment an upstream request is sent.</summary>
    public string GetProviderApiKey(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        lock (_sync)
        {
            return _storedProviders.TryGetValue(providerId, out var provider) && !string.IsNullOrWhiteSpace(provider.ProtectedApiKey)
                ? _secretProtector.Unprotect(provider.ProtectedApiKey)
                : throw new KeyNotFoundException("The requested provider is not configured.");
        }
    }

    public ProviderCredentialSelection SelectProviderCredential(
        string providerId, string? requiredCredentialId = null, Provider? expectedRoute = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        lock (_sync)
        {
            if (!_storedProviders.TryGetValue(providerId, out var provider))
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
                    AllowsAuthenticationFailover: false, IsManagedKeySet: false);
            }

            var enabled = _providerCredentials.GetValueOrDefault(providerId, [])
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
                AllowsAuthenticationFailover: requiredCredentialId is null, IsManagedKeySet: true);
        }
    }

    public bool TryGetProviderCredentialStrategy(string providerId, out ProviderCredentialStrategy strategy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        lock (_sync)
        {
            if (_storedProviders is not null && _storedProviders.TryGetValue(providerId, out var provider))
            {
                strategy = provider.CredentialStrategy;
                return true;
            }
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
        lock (_sync)
        {
            if (!_storedProviders.TryGetValue(expectedRoute.Id, out var provider) || !MatchesCredentialRoute(provider, expectedRoute) ||
                provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
                return null;
            var candidates = _providerCredentials.GetValueOrDefault(expectedRoute.Id, [])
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
