using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.Search;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.Media;
using LLMGateway.Server.Media.Compatible;
using LLMGateway.Server.Logging;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.ProgressChecks;
using LLMGateway.Server.Search;

using LLMGateway.Server.BailianSpecial;

namespace LLMGateway.Server;

/// <summary>
/// Builds the Kestrel gateway host. Shared by the standalone server program and
/// the desktop app, which hosts the gateway in-process so a single exe serves
/// both the management UI and the OpenAI-compatible API.
/// </summary>
public static class GatewayHost
{
    public const string DefaultListenUrl = "http://127.0.0.1:8317";
    public const int DefaultPort = 8317;
    public const string PortSettingKey = "Gateway.Port";

    public static string BuildListenUrl(int port)
    {
        if (port is < 1 or > 65_535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Gateway port must be between 1 and 65535.");
        }

        return $"http://127.0.0.1:{port}";
    }
    public static string BuildApiBaseUrl(int port) => BuildListenUrl(port) + "/v1";

    public static string BuildMcpEndpointUrl(int port) => BuildListenUrl(port) + "/mcp";


    public static int ParsePort(string? value)
        => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65_535
            ? port
            : DefaultPort;


    public static WebApplication CreateHost(
        string? listenUrl = null,
        IDataDirectoryProvider? dataDirectories = null,
        ProgressCheckController? progressChecks = null,
        Action<int>? notifyCodexQuotaReset = null)
        => CreateHost(listenUrl, dataDirectories, progressChecks, configureServices: null, notifyCodexQuotaReset);

    internal static WebApplication CreateHost(
        string? listenUrl,
        IDataDirectoryProvider? dataDirectories,
        ProgressCheckController? progressChecks,
        Action<IServiceCollection>? configureServices,
        Action<int>? notifyCodexQuotaReset = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<GatewaySafeLogStore>();
        builder.Services.AddSingleton<ILoggerProvider, GatewaySafeLoggerProvider>();

        // 显式传入的地址（桌面 App 端口设置）优先于 appsettings，避免 UI 显示端口与实际监听端口不一致。
        var effectiveListenUrl = string.IsNullOrWhiteSpace(listenUrl)
            ? builder.Configuration["Gateway:ListenUrl"] ?? DefaultListenUrl
            : listenUrl;
        builder.WebHost.UseUrls(effectiveListenUrl);

        // Tests may inject an isolated data directory; desktop and server defaults
        // share the same install-local/legacy-compatible provider.
        builder.Services.AddSingleton<IDataDirectoryProvider>(_ => dataDirectories ?? GatewayDataDirectories.Default);
        builder.Services.AddSingleton<IReversibleSecretProtector, WindowsDpapiSecretProtector>();
        builder.Services.AddSingleton<JsonFileDevelopmentConfigurationStore>();
        builder.Services.AddSingleton<IDevelopmentConfigurationStore>(static services => services.GetRequiredService<JsonFileDevelopmentConfigurationStore>());
        builder.Services.AddSingleton<ILocalApiKeyService, LocalApiKeyService>();
        builder.Services.AddSingleton<IAuditSink, JsonFileAuditSink>();
        builder.Services.AddSingleton<SqliteGatewayConfigurationRepository>();
        builder.Services.AddSingleton<ProjectCatalogSynchronizer>();
        builder.Services.AddSingleton<SqliteInspirationRepository>();
        builder.Services.AddSingleton<LLMGateway.Core.Inspirations.IInspirationRepository>(static services => services.GetRequiredService<SqliteInspirationRepository>());
                builder.Services.AddSingleton<SqliteProjectContextRepository>();
        builder.Services.AddSingleton<IProjectContextRepository>(static services => services.GetRequiredService<SqliteProjectContextRepository>());
        builder.Services.AddSingleton<ProjectContextCredentialService>();
        builder.Services.AddSingleton<ProjectContext.ProjectContextEmbeddingService>();
        builder.Services.AddSingleton<ProjectContext.IProjectContextEmbedder>(static services => services.GetRequiredService<ProjectContext.ProjectContextEmbeddingService>());
        builder.Services.AddSingleton<ProjectContext.ProjectContextService>();
        builder.Services.AddSingleton<ProjectContext.ProjectMemoryManagementService>();
        builder.Services.AddSingleton<McpManagementCatalog>();
        builder.Services.AddSingleton<ProjectContextTools>();
        builder.Services.AddSingleton<SqliteInspirationProjectRepository>();
        builder.Services.AddSingleton<LLMGateway.Core.Inspirations.IInspirationProjectRepository>(static services => services.GetRequiredService<SqliteInspirationProjectRepository>());
        builder.Services.AddSingleton<SqliteCodexOAuthQuotaHistoryStore>();
        builder.Services.AddSingleton<ICodexOAuthQuotaHistoryStore>(static services => services.GetRequiredService<SqliteCodexOAuthQuotaHistoryStore>());
        if (notifyCodexQuotaReset is not null)
        {
            builder.Services.AddHostedService(services => new CodexQuotaResetMonitor(
                services.GetRequiredService<GatewayRuntimeConfiguration>(),
                services.GetRequiredService<IOAuthCredentialRepository>(),
                services.GetRequiredService<ICodexOAuthQuotaHistoryStore>(),
                services.GetRequiredService<ILogger<CodexQuotaResetMonitor>>(),
                notifyCodexQuotaReset));
        }
        builder.Services.AddSingleton<CodexLiveQuotaPreflightCache>();
        builder.Services.AddSingleton<SqliteAntigravityOAuthQuotaHistoryStore>();
        builder.Services.AddSingleton<IAntigravityOAuthQuotaHistoryStore>(static services => services.GetRequiredService<SqliteAntigravityOAuthQuotaHistoryStore>());
        builder.Services.AddSingleton<SqliteProviderQuotaUsageReader>();
        builder.Services.AddSingleton<IOAuthTokenProtector, OAuthSecretProtector>();
        builder.Services.AddSingleton<IOAuthCredentialRepository, SqliteOAuthCredentialRepository>();
        builder.Services.AddSingleton<IOAuthLoginTransactionStore, InMemoryOAuthLoginTransactionStore>();
        builder.Services.AddSingleton<IOAuthCallbackListenerFactory, LoopbackOAuthCallbackListenerFactory>();
        builder.Services.AddSingleton<AntigravityOAuthCallbackListenerFactory>();
        builder.Services.AddSingleton<IOAuthBrowserLauncher, SystemOAuthBrowserLauncher>();
        builder.Services.AddSingleton<CodexOAuthLoginService>();
        builder.Services.AddSingleton<AntigravityOAuthLoginService>();
        builder.Services.AddSingleton<CodexOAuthBrowserLoginSessionStore>();
        builder.Services.AddSingleton<CodexOAuthDeviceCodeSessionStore>();
        builder.Services.AddHttpClient("CodexSiwcCatalogClient", static client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: true, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddSingleton<CodexSiwcCatalogClient>(services => new CodexSiwcCatalogClient(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("CodexSiwcCatalogClient")));
        builder.Services.AddSingleton<CodexSiwcCatalogCredentialStore>();
        builder.Services.AddSingleton<CodexSiwcCatalogService>(services => new CodexSiwcCatalogService(
            services.GetRequiredService<CodexSiwcCatalogClient>(),
            services.GetRequiredService<CodexSiwcCatalogCredentialStore>(),
            services.GetRequiredService<IOAuthCredentialRepository>(),
            services.GetRequiredService<IOAuthBrowserLauncher>()));
        builder.Services.AddHttpClient("CodexOAuthClient", static client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: true, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddSingleton<CodexOAuthClient>(services => new CodexOAuthClient(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("CodexOAuthClient"),
            services.GetRequiredService<ICodexConfigurationAccessor>()));
        // The provider policy owns inference deadlines, including unlimited.
        // HttpClient's separate header timeout must not override that policy.
        builder.Services.AddHttpClient("CodexResponsesClient", static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: true, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddSingleton<CodexResponsesClient>(services => new CodexResponsesClient(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("CodexResponsesClient"),
            services.GetRequiredService<ICodexConfigurationAccessor>()));
        builder.Services.AddSingleton<CodexOAuthProvider>();
        builder.Services.AddSingleton<IOAuthProvider>(static services => services.GetRequiredService<CodexOAuthProvider>());
        builder.Services.AddSingleton(_ => AntigravityOAuthOptions.CreateDefault());
        builder.Services.AddSingleton(static services => new AntigravityClientVersionProvider(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("AntigravityCatalogVersion")));
        builder.Services.AddHttpClient("AntigravityCatalogVersion", static client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: true, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddHttpClient("AntigravityOAuthClient", static client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: true, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddSingleton<AntigravityOAuthClient>(services => new AntigravityOAuthClient(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("AntigravityOAuthClient"),
            services.GetRequiredService<AntigravityOAuthOptions>(),
            services.GetRequiredService<AntigravityClientVersionProvider>()));
        builder.Services.AddSingleton<AntigravityOAuthProvider>();
        builder.Services.AddSingleton<IOAuthProvider>(static services => services.GetRequiredService<AntigravityOAuthProvider>());
        builder.Services.AddSingleton<IOAuthTokenCoordinator, OAuthTokenCoordinator>();
        builder.Services.AddSingleton<CodexAccountModelCatalogService>();
        builder.Services.AddSingleton<CodexCatalogScopeWitness>();
        builder.Services.AddSingleton<CodexResponsesExecutor>(services => new CodexResponsesExecutor(
            services.GetRequiredService<IOAuthTokenCoordinator>(),
            services.GetRequiredService<CodexResponsesClient>(),
            services.GetRequiredService<ICodexOAuthQuotaHistoryStore>(),
            services.GetRequiredService<GatewayRuntimeConfiguration>(),
            logger: services.GetRequiredService<ILogger<CodexResponsesExecutor>>(),
            oauthProvider: services.GetRequiredService<CodexOAuthProvider>(),
            preflightCache: services.GetRequiredService<CodexLiveQuotaPreflightCache>()));
        builder.Services.AddSingleton<ICodexResponsesExecutor>(static services => services.GetRequiredService<CodexResponsesExecutor>());
        builder.Services.AddSingleton<CodexAccountResolver>();
        builder.Services.AddSingleton<ICodexStatisticsModelDiscovery, CodexStatisticsModelDiscovery>();
        builder.Services.AddSingleton<CodexInternalModelRouteResolver>();
        builder.Services.AddSingleton<CodexChatCompletionsAdapter>();
        builder.Services.AddSingleton<ResponsesChatCompletionsAdapter>();
        builder.Services.AddSingleton<ChatCompletionsResponsesAdapter>();
        builder.Services.AddSingleton<ChatCompletionsAnthropicMessagesAdapter>();
        builder.Services.AddSingleton<ResponsesAnthropicMessagesAdapter>();
        builder.Services.AddSingleton<AntigravityOAuthAccountResolver>();
        builder.Services.AddSingleton<WorkBuddyOAuthAccountResolver>();
        builder.Services.AddSingleton<AntigravityThoughtSignatureStore>();
        builder.Services.AddHttpClient("AntigravityApi", static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: true, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddSingleton<AntigravityChatCompletionsAdapter>();
        builder.Services.AddSingleton(_ => LLMGateway.Providers.WorkBuddy.WorkBuddyOAuthOptions.CreateDefault());
        builder.Services.AddHttpClient("WorkBuddyClient", static client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: true, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddSingleton<LLMGateway.Providers.WorkBuddy.WorkBuddyOAuthClient>(services => new(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("WorkBuddyClient"),
            services.GetRequiredService<LLMGateway.Providers.WorkBuddy.WorkBuddyOAuthOptions>()));
        builder.Services.AddSingleton<LLMGateway.Providers.WorkBuddy.WorkBuddyOAuthProvider>();
        builder.Services.AddSingleton<IOAuthProvider>(static services => services.GetRequiredService<LLMGateway.Providers.WorkBuddy.WorkBuddyOAuthProvider>());
        builder.Services.AddSingleton<WorkBuddyChatCompletionsAdapter>();
        builder.Services.AddSingleton<WorkBuddyOAuthModelTestService>();
        builder.Services.AddSingleton<WorkBuddyResponsesAdapter>();
        builder.Services.AddSingleton<AntigravityResponsesAdapter>();
        builder.Services.AddSingleton<AntigravityOAuthModelTestService>();
        builder.Services.AddSingleton<CodexOAuthModelTestService>();
        builder.Services.AddSingleton<CodexOAuthQuotaEstimateService>();
        builder.Services.AddHttpClient<AntigravityOAuthProbe>(static client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(useProxy: false));
        builder.Services.AddSingleton<IStoredGatewayConfigurationRepository>(static services => services.GetRequiredService<SqliteGatewayConfigurationRepository>());
        builder.Services.AddSingleton<AntigravityOAuthQuotaEstimateService>();
        builder.Services.AddSingleton<AntigravityOAuthQuotaService>();
        builder.Services.AddSingleton<CodexOAuthRuntimeConfiguration>();
        builder.Services.AddSingleton<ICodexConfigurationAccessor>(static services =>
            services.GetRequiredService<CodexOAuthRuntimeConfiguration>());
        // 搜索工具中转：上游客户端（60s 超时、禁用代理）。
        builder.Services.AddHttpClient("SearchUpstreamClient", static client => client.Timeout = TimeSpan.FromSeconds(60))
            // Search terms and credentials may be encoded in upstream query strings.
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(useProxy: false));
        builder.Services.AddHttpClient("InspirationPriorityDecisionClient", static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
                useProxy: false, automaticDecompression: System.Net.DecompressionMethods.All));
        builder.Services.AddSingleton<LLMGateway.Server.IInspirationPriorityDecisionService>(services =>
            new LLMGateway.Server.InspirationPriorityDecisionService(
                services.GetRequiredService<IHttpClientFactory>().CreateClient("InspirationPriorityDecisionClient"),
                services.GetRequiredService<IStoredGatewayConfigurationRepository>(),
                services.GetRequiredService<IReversibleSecretProtector>(),
                services.GetRequiredService<IUsageLedger>(),
                TimeSpan.FromSeconds(30),
                services.GetRequiredService<SystemOneDecisionService>(),
                services.GetRequiredService<GatewayCatalog>()));
        builder.Services.AddSingleton<SearchQuotaManager>();
        builder.Services.AddSingleton<SearchExecutionService>(services => new SearchExecutionService(
            services.GetRequiredService<SearchQuotaManager>(),
            services.GetRequiredService<IHttpClientFactory>(),
            services.GetRequiredService<ILogger<SearchExecutionService>>(),
            services.GetRequiredService<ISearchUsageStore>(),
            services.GetRequiredService<IStoredGatewayConfigurationRepository>(),
            services.GetRequiredService<GatewayRuntimeSnapshotStore>(),
            services.GetRequiredService<ISearchProviderCredentialDispatchValidator>()));
        builder.Services.AddSingleton<GatewayAuthenticator>();
        builder.Services.AddSingleton<CodexClientTokenValidator>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<GatewayRuntimeSnapshotStore>();
        builder.Services.AddSingleton<GatewayCatalog>();
        builder.Services.AddTransient<Diagnostics.DiagnosticDecompressionHandler>();
        builder.Services.AddSingleton<GatewayRuntimeConfiguration>();
        builder.Services.AddSingleton<LocalApiKeyUsageTelemetryService>();
        builder.Services.AddHostedService<LocalApiKeyUsageTelemetryService>(services =>
            services.GetRequiredService<LocalApiKeyUsageTelemetryService>());
        builder.Services.AddSingleton<ProviderCredentialSelector>();
        builder.Services.AddSingleton<BailianSpecialTextService>();
        builder.Services.AddSingleton<CompatibleMediaService>();
        builder.Services.AddSingleton<CompatibleMediaDispatch>();
        builder.Services.AddSingleton<CompatibleVideoService>();
        builder.Services.AddSingleton<BailianPayGoVideoEndpoints>();
        builder.Services.AddBailianNativeMediaProtocol();
        builder.Services.AddSingleton<SystemOneDecisionService>();
        builder.Services.AddSingleton<ResponsesReplayStores>();
        builder.Services.AddSingleton<AcpAgentConfigurationStore>();
        builder.Services.AddSingleton<Basalt.BasaltProcessManager>();
        builder.Services.AddSingleton<LLMGateway.Server.Acp.AcpPendingStore>();
        builder.Services.AddSingleton<LLMGateway.Server.Acp.AcpApiAdapter>();
        // DeepSeek 思考模式 reasoning_content 回传兼容层：直连与竞投路径共用同一份推理缓存。
        builder.Services.AddSingleton<DeepSeekReasoningCache>();
        builder.Services.AddHostedService<ReplayCacheCleanupService>();
        builder.Services.AddSingleton<IProviderCredentialResolver>(static services => services.GetRequiredService<GatewayRuntimeConfiguration>());
        builder.Services.AddSingleton<StoredProviderCredentialDispatchValidator>();
        builder.Services.AddSingleton<IProviderCredentialDispatchValidator>(static services => services.GetRequiredService<StoredProviderCredentialDispatchValidator>());
        builder.Services.AddSingleton<ISearchProviderCredentialDispatchValidator>(static services => services.GetRequiredService<StoredProviderCredentialDispatchValidator>());
        builder.Services.AddSingleton<IProviderHttpClientResolver, ProviderHttpClientResolver>();
        builder.Services.AddSingleton<CommandCodeConnectionProbe>();
        builder.Services.AddSingleton<GatewayConfigurationRevisionStore>();
        builder.Services.AddSingleton<GatewayReloadWatcher>();
        builder.Services.AddHostedService<GatewayReloadWatcher>(static services => services.GetRequiredService<GatewayReloadWatcher>());
        builder.Services.AddSingleton<IExposedModelRegistry>(static services => services.GetRequiredService<GatewayCatalog>());
        builder.Services.AddSingleton<IProviderModelRegistry>(static services => services.GetRequiredService<GatewayCatalog>());
        builder.Services.AddSingleton<IModelRouter, FixedModelRouter>();
        builder.Services.AddHttpClient<IUpstreamClient, OpenAiCompatibleUpstreamClient>(static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<Diagnostics.DiagnosticDecompressionHandler>()
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(useProxy: false));
        builder.Services.AddHttpClient<ProviderBalanceClient>(static client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(useProxy: false));
        // ResponsesEndpoint owns the provider deadline, including an explicit
        // unlimited timeout. A second header timeout would truncate thinking.
        builder.Services.AddHttpClient(BailianTranscriptionService.HttpClientName, static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });
        builder.Services.AddSingleton<BailianTranscriptionService>();
        builder.Services.AddSingleton(static services => new InternalVoiceTranscriptionService(
            services.GetRequiredService<GatewayRuntimeSnapshotStore>(),
            services.GetRequiredService<ProviderCredentialSelector>(),
            services.GetRequiredService<IProviderCredentialDispatchValidator>(),
            services.GetRequiredService<IProviderHttpClientResolver>(),
            services.GetRequiredService<Testing.TestConcurrencyGate>(),
            services.GetRequiredService<IUsageLedger>(),
            services.GetRequiredService<BailianTranscriptionService>()));
        builder.Services.AddHttpClient(BailianSynthesisService.HttpClientName, static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });
        builder.Services.AddSingleton<BailianSynthesisService>();
        builder.Services.AddHttpClient(BailianImageGenerationService.HttpClientName, static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });
        builder.Services.AddSingleton<BailianImageGenerationService>();
        builder.Services.AddHttpClient(BailianVideoGenerationService.HttpClientName, static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });
        builder.Services.AddSingleton<BailianVideoJobs>();
        builder.Services.AddSingleton<BailianVideoGenerationService>();
        builder.Services.AddHttpClient("ResponsesProxy", static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<Diagnostics.DiagnosticDecompressionHandler>()
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(useProxy: false));
        // MCP 识图：下载 http(s) 图片输入用（30s 超时、禁代理）。
        builder.Services.AddHttpClient("McpMediaDownload", static client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(static () => ProviderHttpTransportDefaults.CreateSocketsHttpHandler(useProxy: false));
        builder.Services.AddSingleton<IMeaningfulOutputDetector, MeaningfulOutputDetector>();
        builder.Services.AddSingleton<SqliteUsageLedger>();
        builder.Services.AddSingleton<QueuedUsageLedger>();
        builder.Services.AddSingleton<IUsageLedger>(static services => services.GetRequiredService<QueuedUsageLedger>());
        builder.Services.AddHostedService<QueuedUsageLedger>(static services => services.GetRequiredService<QueuedUsageLedger>());
        builder.Services.AddSingleton<ISearchUsageStore, SqliteSearchUsageStore>();
        builder.Services.AddSingleton<RaceExecutionService>();
        builder.Services.AddSingleton<RaceCandidateTransport>();
        builder.Services.AddSingleton<RaceResponsesRelay>();
        builder.Services.AddSingleton<AnthropicRaceMessagesRelay>();
        builder.Services.AddSingleton<InternalModelExecutionService>();
        builder.Services.AddSingleton<IVideoSourceLoader, VideoSourceLoader>();
        builder.Services.AddSingleton<VideoAnalysisService>();
        builder.Services.AddSingleton<ChatCompletionProxy>();
        builder.Services.AddSingleton<AnthropicMessagesProxy>();
        builder.Services.AddSingleton<LLMGateway.Server.Testing.TestConcurrencyGate>();
        builder.Services.AddSingleton<LLMGateway.Server.Testing.ModelTestService>();
        // MCP Server（Streamable HTTP，挂 /mcp）：识图工具 describe_image，搜索工具 web_search。
        // WithTools<T> 反射注册 [McpServerTool] 方法；工具类依赖已在上方注册。
        var mcp = builder.Services.AddMcpServer().WithHttpTransport()
            .WithTools<LLMGateway.Server.Mcp.ImageRecognitionTools>()
            .WithTools<LLMGateway.Server.Mcp.SearchTools>()
            .WithTools<LLMGateway.Server.Mcp.InspirationTools>()
            .WithTools<LLMGateway.Server.Mcp.ProjectContextTools>()
            .WithProjectContextAccessFilters();

        if (progressChecks is not null)
        {
            builder.Services.AddSingleton(progressChecks);
            mcp.WithTools<ProgressCheckTools>();
        }

        builder.Services.AddSingleton<LLMGateway.Core.Diagnostics.IDiagnosticStore>(services => new LLMGateway.Infrastructure.Diagnostics.FileDiagnosticStore(services.GetRequiredService<IDataDirectoryProvider>()));
        builder.Services.AddHostedService<LLMGateway.Server.Diagnostics.DiagnosticCleanupService>();
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        if (progressChecks is not null)
            app.Lifetime.ApplicationStopping.Register(() => _ = progressChecks.StopAsync());

        var safeLog = app.Services.GetRequiredService<GatewaySafeLogStore>();
        app.Use((HttpContext context, RequestDelegate next) => GatewayRequestLog.InvokeAsync(context, next, safeLog));
        app.UseMiddleware<GatewayRuntimeSnapshotMiddleware>();
        app.UseMiddleware<LLMGateway.Server.Diagnostics.DiagnosticMiddleware>();
        app.MapGatewayMetadataEndpoints();
        app.MapOpenAiGatewayEndpoints();
        app.MapSystemOneEndpoints();
        app.MapBailianSpecialTextEndpoints();
        app.MapCompatibleMediaEndpoints();
        app.MapCompatibleVideoEndpoints();
        BailianPayGoVideoEndpoints.Map(app);
        app.MapVendorNativeEndpoints();
        app.MapBailianNativeMediaProtocol();
        app.MapBailianTranscriptionEndpoints();
        app.MapBailianSynthesisEndpoints();
        app.MapBailianImageGenerationEndpoints();
        app.MapBailianVideoGenerationEndpoints();
        app.MapCodexModelCatalogEndpoint();
        app.MapResponsesEndpoint();
        app.MapAnthropicMessagesEndpoints();
        app.MapUsageEndpoints();
        app.MapProviderBalanceEndpoints();
        app.MapSearchEndpoints();
        app.MapCodexOAuthEndpoints();
        app.MapAntigravityOAuthEndpoints();
        app.MapWorkBuddyOAuthEndpoints();
        app.MapAntigravityQuotaEndpoints();
        app.MapMcpEndpoint();
        app.MapGeminiDeveloperToolsEndpoints();
        app.MapAcpToolCallbackEndpoint();
        return app;
    }
}
