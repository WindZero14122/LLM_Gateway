using System.Collections.Immutable;
using LLMGateway.Core;
using LLMGateway.Core.Search;
using LLMGateway.Core.Video;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Server;

/// <summary>A complete, immutable runtime view of persisted gateway configuration.</summary>
public sealed class GatewayRuntimeSnapshot
{
    internal GatewayRuntimeSnapshot(
        long revision,
        long sourceConfigurationRevision,
        GatewayCatalogSnapshot catalog,
        IEnumerable<KeyValuePair<string, string?>> appSettings,
        IEnumerable<StoredProvider> providers,
        IEnumerable<KeyValuePair<string, IEnumerable<StoredProviderCredential>>> credentialsByProvider,
        IEnumerable<StoredLocalApiKey> localApiKeys,
        bool diagnosticsEnabled,
        bool detailedRequestLoggingEnabled,
        bool mcpEnabled,
        string? mcpVisionModelPublicId,
        string? projectMemoryEmbeddingModelPublicId,
        VideoAnalysisSettings videoAnalysisSettings,
        string? videoAnalysisSettingsError,
        bool searchEnabled,
        SearchRoutingStrategy searchStrategy,
        IEnumerable<SearchProviderConfig> searchProviders,
        IEnumerable<KeyValuePair<string, string?>> searchApiKeys,
        IEnumerable<string> thinkingReplayHosts,
        bool acceptCodexClientToken,
        bool portableContextEnabled,
        CodexContextWindowSettings codexContextWindowSettings,
        string? codexModelSelectorOrder,
        CodexQuotaProtectionSettings quotaProtection,
        IEnumerable<StoredSearchQuota> searchQuotas,
        CodexOAuthRuntimeState? codexOAuth = null,
        IEnumerable<StoredProviderModel>? nativeMediaModels = null)
    {
        Revision = revision;
        SourceConfigurationRevision = sourceConfigurationRevision;
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        AppSettings = appSettings.ToImmutableDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        Providers = providers.ToImmutableDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        NativeMediaModels = (nativeMediaModels ?? []).ToImmutableDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);
        ProviderCredentials = credentialsByProvider.ToImmutableDictionary(
            static pair => pair.Key,
            static pair => pair.Value.ToImmutableArray(),
            StringComparer.OrdinalIgnoreCase);
        LocalApiKeys = localApiKeys.ToImmutableArray();
        DiagnosticsEnabled = diagnosticsEnabled;
        DetailedRequestLoggingEnabled = detailedRequestLoggingEnabled;
        McpEnabled = mcpEnabled;
        McpVisionModelPublicId = mcpVisionModelPublicId;
        ProjectMemoryEmbeddingModelPublicId = projectMemoryEmbeddingModelPublicId;
        VideoAnalysisSettings = videoAnalysisSettings ?? throw new ArgumentNullException(nameof(videoAnalysisSettings));
        VideoAnalysisSettingsError = videoAnalysisSettingsError;
        SearchEnabled = searchEnabled;
        SearchStrategy = searchStrategy;
        SearchProviders = searchProviders.ToImmutableArray();
        SearchApiKeys = searchApiKeys.ToImmutableDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        ThinkingReplayHosts = thinkingReplayHosts.ToImmutableArray();
        AcceptCodexClientToken = acceptCodexClientToken;
        PortableContextEnabled = portableContextEnabled;
        CodexContextWindowSettings = codexContextWindowSettings ?? throw new ArgumentNullException(nameof(codexContextWindowSettings));
        CodexModelSelectorOrder = codexModelSelectorOrder;
        QuotaProtection = quotaProtection;
        SearchQuotas = searchQuotas.ToImmutableArray();
        CodexOAuth = codexOAuth ?? CodexOAuthRuntimeState.Unconfigured;
    }

    private GatewayRuntimeSnapshot(GatewayRuntimeSnapshot source, long revision, CodexOAuthRuntimeState codexOAuth)
    {
        Revision = revision;
        SourceConfigurationRevision = source.SourceConfigurationRevision;
        Catalog = source.Catalog;
        AppSettings = source.AppSettings;
        Providers = source.Providers;
        NativeMediaModels = source.NativeMediaModels;
        ProviderCredentials = source.ProviderCredentials;
        LocalApiKeys = source.LocalApiKeys;
        DiagnosticsEnabled = source.DiagnosticsEnabled;
        DetailedRequestLoggingEnabled = source.DetailedRequestLoggingEnabled;
        McpEnabled = source.McpEnabled;
        McpVisionModelPublicId = source.McpVisionModelPublicId;
        ProjectMemoryEmbeddingModelPublicId = source.ProjectMemoryEmbeddingModelPublicId;
        VideoAnalysisSettings = source.VideoAnalysisSettings;
        VideoAnalysisSettingsError = source.VideoAnalysisSettingsError;
        SearchEnabled = source.SearchEnabled;
        SearchStrategy = source.SearchStrategy;
        SearchProviders = source.SearchProviders;
        SearchApiKeys = source.SearchApiKeys;
        ThinkingReplayHosts = source.ThinkingReplayHosts;
        AcceptCodexClientToken = source.AcceptCodexClientToken;
        PortableContextEnabled = source.PortableContextEnabled;
        CodexContextWindowSettings = source.CodexContextWindowSettings;
        CodexModelSelectorOrder = source.CodexModelSelectorOrder;
        QuotaProtection = source.QuotaProtection;
        SearchQuotas = source.SearchQuotas;
        CodexOAuth = codexOAuth ?? throw new ArgumentNullException(nameof(codexOAuth));
    }

    public long Revision { get; }
    public long SourceConfigurationRevision { get; }
    internal GatewayCatalogSnapshot Catalog { get; }
    internal ImmutableDictionary<string, StoredProviderModel> NativeMediaModels { get; }
    internal ImmutableDictionary<string, string?> AppSettings { get; }
    internal ImmutableDictionary<string, StoredProvider> Providers { get; }
    internal ImmutableDictionary<string, ImmutableArray<StoredProviderCredential>> ProviderCredentials { get; }
    internal ImmutableArray<StoredLocalApiKey> LocalApiKeys { get; }
    public bool DiagnosticsEnabled { get; }
    public bool DetailedRequestLoggingEnabled { get; }
    public bool McpEnabled { get; }
    public string? McpVisionModelPublicId { get; }
    public string? ProjectMemoryEmbeddingModelPublicId { get; }
    public VideoAnalysisSettings VideoAnalysisSettings { get; }
    public string? VideoAnalysisSettingsError { get; }
    public bool SearchEnabled { get; }
    public SearchRoutingStrategy SearchStrategy { get; }
    public ImmutableArray<SearchProviderConfig> SearchProviders { get; }
    internal ImmutableDictionary<string, string?> SearchApiKeys { get; }
    public ImmutableArray<string> ThinkingReplayHosts { get; }
    public bool AcceptCodexClientToken { get; }
    public bool PortableContextEnabled { get; }
    public CodexContextWindowSettings CodexContextWindowSettings { get; }
    public string? CodexModelSelectorOrder { get; }
    public CodexQuotaProtectionSettings QuotaProtection { get; }
    internal ImmutableArray<StoredSearchQuota> SearchQuotas { get; }
    internal CodexOAuthRuntimeState CodexOAuth { get; }

    internal static GatewayRuntimeSnapshot CreateEmpty(long sourceConfigurationRevision = 1)
        => new(
            0,
            sourceConfigurationRevision,
            GatewayCatalogSnapshot.Empty,
            [],
            [],
            [],
            [],
            diagnosticsEnabled: false,
            detailedRequestLoggingEnabled: false,
            mcpEnabled: true,
            mcpVisionModelPublicId: null,
            projectMemoryEmbeddingModelPublicId: null,
            new VideoAnalysisSettings(),
            videoAnalysisSettingsError: null,
            searchEnabled: true,
            SearchRoutingStrategy.PriorityFailover,
            [],
            [],
            [],
            acceptCodexClientToken: false,
            portableContextEnabled: false,
            new CodexContextWindowSettings(),
            codexModelSelectorOrder: null,
            CodexQuotaProtectionSettings.Default,
            []);

    internal GatewayRuntimeSnapshot WithRevision(long revision)
        => new(
            revision, SourceConfigurationRevision, Catalog, AppSettings, Providers.Values,
            ProviderCredentials.Select(static pair => new KeyValuePair<string, IEnumerable<StoredProviderCredential>>(pair.Key, pair.Value)),
            LocalApiKeys, DiagnosticsEnabled, DetailedRequestLoggingEnabled, McpEnabled,
            McpVisionModelPublicId, ProjectMemoryEmbeddingModelPublicId, VideoAnalysisSettings,
            VideoAnalysisSettingsError, SearchEnabled, SearchStrategy, SearchProviders,
            SearchApiKeys, ThinkingReplayHosts, AcceptCodexClientToken, PortableContextEnabled,
            CodexContextWindowSettings, CodexModelSelectorOrder, QuotaProtection, SearchQuotas, CodexOAuth);

    internal GatewayRuntimeSnapshot WithCatalog(GatewayCatalogSnapshot catalog, long revision)
        => new(
            revision, SourceConfigurationRevision, catalog, AppSettings, Providers.Values,
            ProviderCredentials.Select(static pair => new KeyValuePair<string, IEnumerable<StoredProviderCredential>>(pair.Key, pair.Value)),
            LocalApiKeys, DiagnosticsEnabled, DetailedRequestLoggingEnabled, McpEnabled,
            McpVisionModelPublicId, ProjectMemoryEmbeddingModelPublicId, VideoAnalysisSettings,
            VideoAnalysisSettingsError, SearchEnabled, SearchStrategy, SearchProviders,
            SearchApiKeys, ThinkingReplayHosts, AcceptCodexClientToken, PortableContextEnabled,
            CodexContextWindowSettings, CodexModelSelectorOrder, QuotaProtection, SearchQuotas, CodexOAuth);

    internal GatewayRuntimeSnapshot WithCodexOAuth(CodexOAuthRuntimeState oauth, long revision)
        => new(this, revision, oauth);
}

/// <summary>Publishes one runtime snapshot reference and pins it for each HTTP request.</summary>
public sealed class GatewayRuntimeSnapshotStore(IHttpContextAccessor httpContextAccessor)
{
    private static readonly object RequestSnapshotItemKey = new();
    private readonly IHttpContextAccessor _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
    private readonly object _publishLock = new();
    private GatewayRuntimeSnapshot _published = GatewayRuntimeSnapshot.CreateEmpty();

    public GatewayRuntimeSnapshot Current
    {
        get
        {
            var context = _httpContextAccessor.HttpContext;
            return context is not null && context.Items.TryGetValue(RequestSnapshotItemKey, out var value) &&
                   value is GatewayRuntimeSnapshot requestSnapshot
                ? requestSnapshot
                : Volatile.Read(ref _published);
        }
    }

    internal GatewayRuntimeSnapshot Published => Volatile.Read(ref _published);

    internal GatewayRuntimeSnapshot Publish(GatewayRuntimeSnapshot candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (_publishLock)
        {
            if (candidate.SourceConfigurationRevision < _published.SourceConfigurationRevision)
                throw new InvalidOperationException("A stale runtime configuration snapshot cannot replace a newer database revision.");
            var published = candidate.WithRevision(checked(_published.Revision + 1));
            Volatile.Write(ref _published, published);
            return published;
        }
    }

    internal GatewayRuntimeSnapshot ReplaceCodexOAuth(CodexOAuthRuntimeState oauth)
    {
        ArgumentNullException.ThrowIfNull(oauth);
        lock (_publishLock)
        {
            var current = _published;
            var published = current.WithCodexOAuth(oauth, checked(current.Revision + 1));
            Volatile.Write(ref _published, published);
            return published;
        }
    }

    internal void ReplaceCatalog(GatewayCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        lock (_publishLock)
        {
            var current = _published;
            Volatile.Write(ref _published, current.WithCatalog(catalog, checked(current.Revision + 1)));
        }
    }

    internal GatewayRuntimeSnapshot CaptureForRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(RequestSnapshotItemKey, out var value) && value is GatewayRuntimeSnapshot existing)
        {
            return existing;
        }

        var snapshot = Volatile.Read(ref _published);
        context.Items[RequestSnapshotItemKey] = snapshot;
        return snapshot;
    }
}

public sealed class GatewayRuntimeSnapshotMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    public async Task InvokeAsync(HttpContext context, GatewayRuntimeSnapshotStore snapshots)
    {
        snapshots.CaptureForRequest(context);
        await _next(context).ConfigureAwait(false);
    }
}
