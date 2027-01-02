using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Quota;
using LLMGateway.Core.Search;
using LLMGateway.Core.Usage;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.Video;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Usage;
using LLMGateway.Infrastructure.ToDo;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Providers.Codex;
using LLMGateway.App.Controls;
using LLMGateway.Server.Testing;
using LLMGateway.Server;
using LLMGateway.Server.Basalt;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.Acp;
using LLMGateway.Server.OAuth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Automation.Peers;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App;

/// <summary>
/// Local configuration UI. The raw provider and local API keys are deliberately
/// never copied into a card, list item, or diagnostic string.
/// </summary>
public sealed partial class MainPage : Page
{
    private readonly IDataDirectoryProvider _dataDirectories;
    private readonly bool _startGatewayOnLoad = true;
    private readonly IReversibleSecretProtector _secretProtector = new WindowsDpapiSecretProtector();
    private readonly ILocalApiKeyService _localApiKeyService = new LocalApiKeyService();
    private readonly SqliteGatewayConfigurationRepository _repository;
    private readonly RacePoolMutationCoordinator _racePoolMutations;
    private readonly SqliteOAuthCredentialRepository _oauthRepository;
    private readonly SqliteUsageLedger _usageLedger;
    private readonly SqliteSearchUsageStore _searchUsageStore;
    private readonly IUsagePageHost _usagePageHost;
    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private static readonly SenseNovaModelCatalogClient SenseNovaModelCatalogClient = new(SharedHttpClient);
    private static readonly CommandCodeModelCatalogClient CommandCodeModelCatalogClient = new(SharedHttpClient);
    private StoredGatewaySnapshot? _snapshot;
    private bool _providerAddDialogOpen;
    private readonly List<StoredProviderCredential> _providerCredentialDraft = [];
    public ObservableCollection<ProviderCredentialRow> ProviderCredentialRows { get; } = new();
    private StoredProviderCredential[] _providerCredentialBaseline = [];
    private string? _providerCredentialBaselinePrimaryId;
    private ProviderCredentialStrategy _providerCredentialBaselineStrategy;
    private ProviderCredentialStrategy _providerCredentialLastDraftStrategy;
    private bool _providerCredentialMigrationRequested;
    private bool _providerDetailsSavePending;
    private readonly DispatcherTimer _providerAutoSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private Task<bool>? _providerAutoSaveTask;
    private string? _providerAutoSaveError;
    private bool _providerAutoSaveBlocked;
    private ProviderNetworkOptions? _providerSavedNetworkOptions;
    private int _providerNetworkSettingsLoadVersion;
    private bool _providerCredentialSaveInProgress;
    private readonly HashSet<string> _providerCredentialTestsInProgress = new(StringComparer.OrdinalIgnoreCase);
    private bool _synchronizingProviderCredentialRows;
    private bool _loadingProviderCredentialEditor;
    private string? _providerCredentialLegacyMigrationId;
    private string? _providerCredentialFeedback;
    private bool _restoringProviderNavigationSelection;
    private bool _navigationResolutionInProgress;
    private bool _loadingProviderDetails;
    private ModelTestService? _testService;
    private bool _isLoaded;
    private bool _sectionsReady;
    private bool _providerReorderingInitialized;
    private bool _codexConnectionControlsInitialized;
    private bool _codexSubagentSettingsInitialized;
    private Task? _codexConnectionControlsInitializationTask;
    private bool _codexConnectionSectionSettingsInitialized;
    private bool _racePoolSectionInitialized;
    private bool _settingsSectionInitialized;
    private bool _aboutSectionInitialized;
    private string? _aboutFullVersion;
    private UsagePage? _usagePage;
    private int _sectionActivationVersion;
    private bool _mainWindowVisible = true;
    private bool _updatingDetailedLogging;
    private bool _updatingWindowSettings;
    private readonly SemaphoreSlim _sidebarQuotaVisibilityLock = new(1, 1);
    private bool _sidebarQuotaVisibilitySaveRunning;
    private bool _applyingSidebarQuotaVisibilityControls;
    private int _sidebarQuotaVisibilityRevision;
    private SidebarQuotaVisibilityEdits _pendingSidebarQuotaVisibility;
    private SidebarQuotaVisibilitySettings? _lastSavedSidebarQuotaVisibility;
    private bool _updatingVisionModel;
    private bool _updatingVoiceInputModel;
    private bool _updatingProjectMemoryEmbeddingModel;
    private bool _updatingInspirationReviewModel;
    private bool _clearOpenAiDecisionKeyRequested;
    private bool _clearTypeSafeDecisionKeyRequested;
    private bool _updatingMicrosoftToDoTaskList;
    private bool _hasMicrosoftToDoCredentials;
    private bool _microsoftToDoLoginInProgress;
    private readonly SemaphoreSlim _voiceInputModelLoadLock = new(1, 1);
    private readonly SemaphoreSlim _inspirationReviewModelLoadLock = new(1, 1);
    private readonly SemaphoreSlim _usagePerformanceLoadLock = new(1, 1);
    private const int ProviderPerformanceLookbackDays = 7;
    private UsagePerformanceSnapshot? _usagePerformanceSnapshot;
    private DateTimeOffset _usagePerformanceSnapshotLoadedAtUtc;
    private bool _updatingMcpEnabled;
    private bool _savingMcpEnabled;
    private int _mcpEnabledVersion;
    private string _currentProviderId = string.Empty;
    private StoredProvider? _currentProvider;
    private StoredProvider? _providerEditBaseline;
    private StoredProvider? ProviderEditBaseline => _currentProvider is null ? null : _providerEditBaseline ?? _currentProvider;
    private bool _modelTestRunning;
    private const string RequestLogsSubview = "logs";
    private string _statisticsSubview = "overview";
    private bool _synchronizingStatisticsTabs;
    private string _connectionsSubview = ConnectionsNavigationState.McpTab;
    private bool _synchronizingConnectionsTabs;
    private int _logsLoadVersion;
    private int _homeLoadVersion;
    private bool _homeRefreshRunning;
    private bool _homeRefreshRequestedWhileRunning;
    private readonly DispatcherTimer _homeRefreshTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _gatewayInfoBarHideTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _asyncEventErrorInfoBarHideTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    // 限额参考：OAuth 按账号额度调度，普通供应商每分钟局部刷新；离开详情立即停止。
    private readonly DispatcherTimer _quotaRefreshTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _codexPaceExpiryTimer = new();
    private DateTimeOffset? _codexShortPaceExpiresAt;
    private DateTimeOffset? _codexWeeklyPaceExpiresAt;
    private readonly SqliteProviderQuotaUsageReader _quotaUsageReader;
    private readonly SqliteAntigravityOAuthQuotaHistoryStore _antigravityOAuthQuotaHistoryStore;
    private int _quotaLoadVersion;
    private int _oauthQuotaLoadVersion;
    private readonly OAuthQuotaEstimateActivity _oauthQuotaEstimateActivity = new();
    private int _providerBalanceLoadVersion;
    private bool _oauthQuotaHasDisplayedSnapshot;
    private AntigravityQuotaSnapshot? _antigravityOAuthQuotaSnapshot;
    private string? _antigravityOAuthQuotaScopeKey;
    // 限额参考自动保存：任何编辑去抖 600ms 后定向写库；加载表单时抑制，避免回显触发保存。
    private readonly DispatcherTimer _quotaAutoSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _quotaEditorLoading;
    private bool _providerBalanceEditorLoading;
    private readonly QuotaReferenceAutoSave _quotaReferenceAutoSave = new();
    // 会话内缓存已解密的 Local API Key；持久化副本始终是当前 Windows
    // 用户 DPAPI 密文，不把明文写入数据库。
    private readonly Dictionary<string, string> _rawKeysById = new(StringComparer.Ordinal);
    private readonly IProviderHttpClientResolver _providerHttpClientResolver = new ProviderHttpClientResolver();
    private readonly CommandCodeConnectionProbe _commandCodeConnectionProbe;
    private int _providerNetworkCheckVersion;
    private CancellationTokenSource? _providerNetworkCheckCancellation;
    private bool _loadingProviderNetworkSettings;
    private string? _currentSectionTag;
    private int _sectionScrollResetVersion;
    private readonly ResettableObservableCollection<RequestLogEntry> _recentRequests = new();
    private readonly ResettableObservableCollection<RequestLogEntry> _logs = new();

    public DeferredSectionState ModelSelectorSectionState { get; } = new();
    public DeferredSectionState UsageSectionState { get; } = new();
    public DeferredSectionState KeysSectionState { get; } = new();
    public DeferredSectionState SearchSectionState { get; } = new();
    public DeferredSectionState ConnectionsSectionState { get; } = new();
    public DeferredSectionState SettingsSectionState { get; } = new();
    public DeferredSectionState AboutSectionState { get; } = new();
    public DeferredSectionState ProvidersSectionState { get; } = new();
    public DeferredSectionState LogsSectionState { get; } = new();
    public DeferredSectionState ProjectMemorySectionState { get; } = new();
    public DeferredSectionState SkillsSectionState { get; } = new();
    public ObservableCollection<ProviderCard> Providers { get; } = new();
    public ObservableCollection<ProviderModelCard> ProviderModels { get; } = new();
    public ObservableCollection<RacePoolCard> RacePools { get; } = new();
    public ObservableCollection<LocalApiKeyCard> LocalApiKeys { get; } = new();
    public ObservableCollection<RequestLogEntry> RecentRequests => _recentRequests;
    public ObservableCollection<RequestLogEntry> Logs => _logs;
    public ObservableCollection<SearchProviderCard> _searchProviderCards { get; } = new();
    private bool _updatingSearchProxySwitch;
    private bool _updatingSearchStrategy;

    private sealed record CodexOAuthSettingsForm(
        string? AuthorizationEndpoint,
        string? TokenEndpoint,
        string? ClientId,
        string? UserInfoEndpoint,
        string? DeviceAuthorizationEndpoint,
        string? Scope,
        string? ResponsesEndpoint,
        string? Originator,
        string? UserAgent,
        string? ProtocolRevision,
        string? ProtocolProfileId,
        bool UseBuiltInDefaults,
        bool HasClientSecret,
        bool ClientSecretUsable);


    private sealed record RacePoolPickerResult(IReadOnlyList<StoredProviderModel>? Selected, string? ImportProviderId);
    private enum ModelImportCloseReason
    {
        Completed,
        Canceled
    }

    private sealed record ModelImportSession(
        IReadOnlyCollection<string> SelectedUpstreamIds,
        IReadOnlyCollection<OAuthModelOption> EnteredModels,
        string SearchText,
        OAuthModelCatalogRecoveryAction RecoveryAction)
    {
        public static readonly ModelImportSession Empty = new(Array.Empty<string>(), Array.Empty<OAuthModelOption>(), string.Empty, OAuthModelCatalogRecoveryAction.None);

        public static ModelImportSession WithSelected(IReadOnlyCollection<string> selectedUpstreamIds)
            => new(selectedUpstreamIds, Array.Empty<OAuthModelOption>(), string.Empty, OAuthModelCatalogRecoveryAction.None);
    }

    private sealed record ModelImportOutcome(ModelImportCloseReason Reason, ModelImportSession? Session);

    private sealed record ProviderCredentialPreview(string KeyId, string Alias, string Fingerprint, bool IsEnabled, bool IsPrimary);
    private sealed record ProviderCredentialChoice(bool Accepted, string? CredentialId);
    private sealed record ProviderTestSuiteSelection(IReadOnlyCollection<string> TestKeys, string? CredentialId);

    public string DataDirectorySummary => $"数据目录：{_dataDirectories.DirectoryPath}";

    public MainPage() : this(GatewayDataDirectories.Default, startGatewayOnLoad: true)
    {
    }

    internal MainPage(IDataDirectoryProvider dataDirectories, bool startGatewayOnLoad)
    {
        _dataDirectories = dataDirectories;
        _startGatewayOnLoad = startGatewayOnLoad;
        _repository = new SqliteGatewayConfigurationRepository(_dataDirectories);
        // SQLite may wait synchronously for a lock even through its async APIs.
        LanguagePreference = new(
            () => Task.Run(() => _repository.GetAppSettingAsync(InterfaceLanguage.SettingKey)),
            id => Task.Run(() => _repository.SetAppSettingAsync(InterfaceLanguage.SettingKey, id)));
        _commandCodeConnectionProbe = new CommandCodeConnectionProbe(_providerHttpClientResolver);
        _racePoolMutations = new RacePoolMutationCoordinator(_repository);
        _oauthRepository = new SqliteOAuthCredentialRepository(_dataDirectories);
        _usageLedger = new SqliteUsageLedger(_dataDirectories);
        _searchUsageStore = new SqliteSearchUsageStore(_dataDirectories);
        _usagePageHost = new UsagePageHost(this);
        _quotaUsageReader = new SqliteProviderQuotaUsageReader(_dataDirectories);
        _antigravityOAuthQuotaHistoryStore = new SqliteAntigravityOAuthQuotaHistoryStore(_dataDirectories);
        InitializeComponent();
        ActualThemeChanged += (_, _) =>
        {
            if (_latestWindowAppearanceState is { } state) ApplyPageMaterials(state);
        };
        if (HomeFloatingActionShadow?.Shadow is ThemeShadow homeBarShadow && HomeScrollViewer is not null)
        {
            homeBarShadow.Receivers.Add(HomeScrollViewer);
        }
        _recentRequests.CollectionChanged += (_, _) => UpdateRecentRequestsVisibility();
        _defaultMainNavigationItems = RootNavView.MenuItems.OfType<NavigationViewItem>().ToArray();
        InitializeNavReorderMenus();
        _mainWindowVisible = (Application.Current as App)?.IsMainWindowVisible ?? true;
        _homeRefreshTimer.Tick += HomeRefreshTimer_Tick;
        _gatewayInfoBarHideTimer.Tick += GatewayInfoBarHideTimer_Tick;
        _asyncEventErrorInfoBarHideTimer.Tick += AsyncEventErrorInfoBarHideTimer_Tick;
        _quotaRefreshTimer.Tick += QuotaRefreshTimer_Tick;
        _codexPaceExpiryTimer.Tick += (_, _) => UpdateCodexPaceExpiry();
        _quotaAutoSaveTimer.Tick += QuotaAutoSaveTimer_Tick;
        _providerAutoSaveTimer.Tick += ProviderAutoSaveTimer_Tick;
        ApplySectionVisibility("home");
        _lastNavigationItem = NavItemHome;
        ApplyResponsiveLayout(ActualWidth);
    }

    private void UpdateRecentRequestsVisibility()
    {
        var isEmpty = _recentRequests.Count == 0;
        RecentRequestsEmptyHint.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        RecentRequestList.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MainPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    internal FrameworkElement? VisibleHomeActionBar
        => HomeSection?.Visibility == Visibility.Visible ? HomeFloatingActionBar : null;

    private void HomeSection_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateHomeFloatingActionBarLayout();

    private void HomeFloatingActionBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        HomeFloatingActionShadow.Width = e.NewSize.Width;
        HomeFloatingActionShadow.Height = e.NewSize.Height;
        UpdateHomeFloatingActionBarLayout();
    }

    private Visibility GatewayToastVisibility(bool open) => open ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateHomeFloatingActionBarLayout()
    {
        if (HomeSection is null || HomeContentStackPanel is null || HomeFloatingActionBar is null ||
            HomePrimaryActionGroup is null)
        {
            return;
        }

        var availableWidth = HomeSection.ActualWidth > 0 ? HomeSection.ActualWidth : ActualWidth;
        var compact = HomeFloatingBarLayoutRules.ShouldUseCompactFloatingBar(availableWidth);
        var ultraCompact = availableWidth > 0 && availableWidth < 260.0;

        var contentMargin = MainContentMargin(ActualWidth >= WidePageMarginThreshold);

        var barLeftMargin = ultraCompact ? 8.0 : 12.0;
        var barRightMargin = ultraCompact ? 12.0 : compact ? 18.0 : 24.0;
        var barBottomMargin = ultraCompact ? 12.0 : compact ? 14.0 : 20.0;
        HomeFloatingActionShadow.Margin = HomeFloatingActionBar.Margin = new Thickness(barLeftMargin, 0, barRightMargin, barBottomMargin);
        if (GatewayStatusToastSurface is { } toast)
            toast.Margin = new Thickness(barLeftMargin, 12, barRightMargin,
                barBottomMargin + HomeFloatingActionBar.ActualHeight + 8);
        HomeFloatingActionBar.Padding = ultraCompact ? new Thickness(4) : compact ? new Thickness(6) : new Thickness(8);
        if (availableWidth > 0)
        {
            HomeFloatingActionBar.MaxWidth = Math.Max(120.0, availableWidth - barLeftMargin - barRightMargin);
        }

        HomePrimaryActionGroup.Spacing = ultraCompact ? 6 : compact ? 8 : 10;
        var actionHeight = ultraCompact ? 42.0 : compact ? 48.0 : 56.0;
        if (OpenExternalSidebarButton is not null)
        {
            OpenExternalSidebarButton.Height = actionHeight;
            OpenExternalSidebarButton.Padding = ultraCompact ? new Thickness(10, 0, 10, 0) : new Thickness(14, 0, 14, 0);
        }
        if (GatewayStartStopButton is not null)
        {
            GatewayStartStopButton.Width = actionHeight;
            GatewayStartStopButton.Height = actionHeight;
            GatewayStartStopButton.MinWidth = actionHeight;
        }

        var clearanceBottom = HomeFloatingBarLayoutRules.ComputeBottomClearance(
            contentMargin.Bottom,
            HomeFloatingActionBar.ActualHeight,
            barBottomMargin);
        HomeContentStackPanel.Margin = new Thickness(contentMargin.Left, contentMargin.Top, contentMargin.Right, clearanceBottom);
    }

    // When a keyboard jump crosses a long virtualized catalog, ItemsStackPanel can
    // revise its extent and shift the focused field offscreen. Correct only that
    // focus jump once; subsequent wheel and touch scrolling must remain free.
    private WeakReference<FrameworkElement>? _providerKeyboardTarget;

    private void ProviderDetailContent_GotFocus(object sender, RoutedEventArgs e)
    {
        _providerKeyboardTarget = e.OriginalSource is FrameworkElement { FocusState: FocusState.Keyboard } target &&
            IsOutsideProviderViewport(target) ? new(target) : null;
    }

    private void ProviderDetail_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate || _providerKeyboardTarget is not { } pending) return;
        _providerKeyboardTarget = null;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (pending.TryGetTarget(out var target) && target.IsLoaded && target.FocusState == FocusState.Keyboard &&
                IsProviderDetailVisible() && IsOutsideProviderViewport(target))
                target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    private bool IsOutsideProviderViewport(FrameworkElement target)
    {
        var top = target.TransformToVisual(ProviderEditScrollViewer).TransformPoint(default).Y;
        return top < 0 || top + target.ActualHeight > ProviderEditScrollViewer.ViewportHeight;
    }

    private void ProviderDetailGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    // ---------- 供应商详情响应式布局 ----------
    // 阈值以详情内容区宽度（DIU）为准，而不是窗口总宽度：NavigationView 展开/收起
    // 会改变页面可用宽度。低于 720 改为上下布局，低于 480 再压缩 Key 表单与模型操作按钮。
    private const double StackedLayoutThreshold = 720;
    private const double CompactLayoutThreshold = 480;
    private const double WidePageMarginThreshold = 900;

    private bool _responsiveLayoutScheduled;
    private bool _responsiveNarrow;
    private bool _responsiveCompact;
    private bool _responsiveWideMargin;
    private bool? _responsiveAppliedNarrow;
    private bool _responsiveAppliedCompact;
    private bool _responsiveAppliedWideMargin;
    private NavigationViewItem? _lastNavigationItem;

    private bool _mainPageInsetsScheduled;

    // Unified horizontal margins (28 wide / 16 narrow) so every page fills ContentGrid
    // without an artificial 1120px cap or asymmetric side blank space.
    private static Thickness MainContentMargin(bool wide) => wide
        ? new Thickness(28, 28, 28, 48)
        : new Thickness(16, 20, 16, 32);

    private static double ResolveMainContentLeadingInset(double viewportWidth, Thickness margin)
        => margin.Left;

    private void RootContentHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_mainPageInsetsScheduled)
            _mainPageInsetsScheduled = DispatcherQueue.TryEnqueue(() =>
            {
                _mainPageInsetsScheduled = false;
                ApplyMainPageContentInsets();
            });
    }

    private void ApplyMainPageContentInsets()
    {
        if (MainContentStackPanel is not { } stack || RootContentHost is not { } host)
            return;

        var wide = ActualWidth >= WidePageMarginThreshold;
        var margin = MainContentMargin(wide);
        var leading = ResolveMainContentLeadingInset(host.ActualWidth, margin);
        if (!stack.Margin.Equals(margin))
            stack.Margin = margin;

        if (SkillsSectionState.IsLoaded && SkillsSection is { } skills)
        {
            var padding = new Thickness(leading, 0, margin.Right, 0);
            if (!skills.Padding.Equals(padding))
                skills.Padding = padding;
        }
        if (ProjectMemorySectionState.IsLoaded && ProjectMemorySection is { } projects)
        {
            var padding = new Thickness(leading, 0, margin.Right, 0);
            if (!projects.Padding.Equals(padding))
                projects.Padding = padding;
        }
    }

    // Resize events from the page and the native viewport can arrive in either
    // order. Read both actual widths after that layout pass, without using the
    // shared responsive flags that can also describe the provider detail grid.
    private bool _providerListViewportUpdateScheduled;

    private void ProviderViewportOwner_SizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleProviderListViewportUpdate();

    private void ProviderList_SizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleProviderListViewportUpdate();

    private void ScheduleProviderListViewportUpdate()
    {
        if (!ProvidersSectionState.IsLoaded || _providerListViewportUpdateScheduled) return;

        _providerListViewportUpdateScheduled = DispatcherQueue.TryEnqueue(() =>
        {
            _providerListViewportUpdateScheduled = false;
            if (ProvidersSectionState.SectionVisibility != Visibility.Visible ||
                ProviderListPanel is not { Visibility: Visibility.Visible } panel ||
                ProviderList is not { ActualWidth: > 0 } list || ActualWidth <= 0) return;

            var contentMargin = MainContentMargin(ActualWidth >= WidePageMarginThreshold);
            var viewportMargin = new Thickness(0);
            if (!panel.Margin.Equals(viewportMargin)) panel.Margin = viewportMargin;

            // The native ListView template applies Padding to ItemsPresenter, not
            // its ScrollViewer, so the native rail and thumb remain at the edge
            // and items scroll all the way to the top/bottom border.
            var leading = ResolveMainContentLeadingInset(list.ActualWidth, contentMargin);
            var trailing = ProviderListViewportLayout.ResolveContentInset(list.ActualWidth, contentMargin.Right);
            var padding = new Thickness(leading, contentMargin.Top, trailing, contentMargin.Bottom);
            if (!list.Padding.Equals(padding)) list.Padding = padding;
        });
    }

    private void ApplyResponsiveLayout(double width)
    {
        var detailWidth = width > 0
            ? width
            : ProvidersSectionState.IsLoaded ? ProviderDetailGrid.ActualWidth : 0;
        if (detailWidth <= 0)
        {
            return;
        }

        _responsiveNarrow = detailWidth < StackedLayoutThreshold;
        _responsiveCompact = detailWidth < CompactLayoutThreshold;
        _responsiveWideMargin = (ActualWidth > 0 ? ActualWidth : width) >= WidePageMarginThreshold;

        // 拖拽缩放会在一次布局遍历内高频触发 SizeChanged；此时直接改 Grid 的行列定义、
        // 并把子元素在行/列之间重新挂接，会让 Microsoft.UI.Xaml.dll 抛 0xc000027b
        // 直接崩溃（0.9.8 实测复现：详情页可见时连续缩放约 0.3 秒即崩）。
        // 因此把变更合并到布局遍历之外的一帧执行，并且只在模式真正变化时才动视觉树。
        if (_responsiveLayoutScheduled)
        {
            return;
        }

        _responsiveLayoutScheduled = true;
        if (!DispatcherQueue.TryEnqueue(CommitResponsiveLayout))
        {
            _responsiveLayoutScheduled = false;
        }
    }

    private void CommitResponsiveLayout()
    {
        _responsiveLayoutScheduled = false;
        if (_responsiveAppliedNarrow == _responsiveNarrow &&
            _responsiveAppliedCompact == _responsiveCompact &&
            _responsiveAppliedWideMargin == _responsiveWideMargin)
        {
            return;
        }

        try
        {
            var narrow = _responsiveNarrow;
            var compact = _responsiveCompact;

            ApplyMainPageContentInsets();
            UpdateHomeFloatingActionBarLayout();
            if (ProvidersSectionState.IsLoaded)
            {
                var margin = MainContentMargin(_responsiveWideMargin);
                ScheduleProviderListViewportUpdate();
                ProviderDetailContent.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 12);
                ProviderDetailGrid.ColumnSpacing = narrow ? 0 : 20;
                ProviderDetailGrid.RowSpacing = narrow ? 12 : 0;
                ProviderDetailGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                ProviderDetailGrid.ColumnDefinitions[1].Width = narrow
                    ? new GridLength(0)
                    : new GridLength(1, GridUnitType.Star);
                ProviderDetailGrid.RowDefinitions[1].Height = narrow ? GridLength.Auto : new GridLength(0);
                Grid.SetRow(ProviderDetailModelsPanel, narrow ? 1 : 0);
                Grid.SetColumn(ProviderDetailModelsPanel, narrow ? 0 : 1);

                ProviderModelsActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
                ProviderModelsActions.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                Grid.SetRow(ProviderModelsActions, compact ? 1 : 0);
                Grid.SetColumn(ProviderModelsActions, compact ? 0 : 1);
                ProviderModelsHeader.MinHeight = compact ? 0 : 44;
                ProviderCredentialImportActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
                ProviderCredentialBulkActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
            }

            _responsiveAppliedNarrow = narrow;
            _responsiveAppliedCompact = compact;
            _responsiveAppliedWideMargin = _responsiveWideMargin;
            if (ProvidersSectionState.IsLoaded &&
                _currentProvider?.Kind == ProviderKind.OpenAiCompatibleApiKey &&
                IsProviderDetailVisible())
                RefreshProviderCredentialRows();
        }
        catch (Exception exception)
        {
            // 布局调整失败不该拖垮整个进程；不记录已应用状态，下次尺寸变化会再试。
            Debug.WriteLine($"响应式布局调整失败: {exception.Message}");
        }
    }

    private SplitView? _inlinePane;
    private long _inlinePaneToken;
    private Storyboard? _inlineMotion;

    private void StabilizeInlineNavigation()
    {
        // Replace only inline transitions: WinUI translates an already resized page,
        // pushing its right edge offscreen. Animate the occupied width instead.
        if (FindVisualDescendantByName(RootNavView, "RootSplitView") is not SplitView split ||
            VisualTreeHelper.GetChildrenCount(split) == 0 ||
            VisualTreeHelper.GetChild(split, 0) is not Grid root || root.ColumnDefinitions.Count < 2)
            return;

        var states = VisualStateManager.GetVisualStateGroups(root)
            .FirstOrDefault(group => group.Name == "DisplayModeStates");
        if (states is null) return;
        for (var i = states.Transitions.Count - 1; i >= 0; i--)
        {
            var transition = states.Transitions[i];
            if ((transition.From, transition.To) is ("ClosedCompactLeft", "OpenInlineLeft")
                or ("OpenInlineLeft", "ClosedCompactLeft"))
                states.Transitions.RemoveAt(i);
        }

        _inlinePane = split;
        _inlinePaneToken = split.RegisterPropertyChangedCallback(SplitView.IsPaneOpenProperty,
            (_, _) => AnimateInlinePane(split, root, IsNavigationMotionEnabled()));
    }

    private static bool IsNavigationMotionEnabled()
    {
        try { return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled; }
        catch (System.Runtime.InteropServices.COMException) { return false; }
    }

    private void AnimateInlinePane(SplitView split, Grid root, bool animationsEnabled)
    {
        // Sample the laid-out width before stopping: a second click reverses from
        // the current frame, not from the previous animation's destination.
        var from = root.ColumnDefinitions[0].ActualWidth;
        _inlineMotion?.Stop();
        _inlineMotion = null;
        if (!animationsEnabled || split.DisplayMode != SplitViewDisplayMode.CompactInline || from <= 0)
            return;

        var target = split.IsPaneOpen ? split.OpenPaneLength : split.CompactPaneLength;
        var distance = Math.Abs(from - target);
        var span = split.OpenPaneLength - split.CompactPaneLength;
        if (distance < 0.5 || span <= 0) return;
        var duration = TimeSpan.FromMilliseconds(220 * Math.Clamp(distance / span, 0.45, 1));
        var storyboard = new Storyboard();
        void Animate(DependencyObject element, string property, double? start = null, double? end = null)
        {
            var motion = new DoubleAnimation
            {
                From = start ?? from,
                To = end ?? target,
                Duration = duration,
                EnableDependentAnimation = true,
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(motion, element);
            Storyboard.SetTargetProperty(motion, property);
            storyboard.Children.Add(motion);
        }
        if (split.IsPaneOpen)
        {
            Animate(split, nameof(SplitView.OpenPaneLength));
            if (FindVisualDescendantByName(RootNavView, "PaneToggleButtonGrid") is { } header)
                Animate(header, nameof(FrameworkElement.MaxWidth));
        }
        else
        {
            // CompactPaneLength also sets the icon column. Never animate it:
            // constrain the two widths instead and reveal the same area of the
            // native clip, whose right edge is already at the compact width.
            Animate(root.ColumnDefinitions[0], nameof(ColumnDefinition.MinWidth));
            if (split.Pane is FrameworkElement pane &&
                FindVisualDescendantByName(root, "PaneRoot")?.Clip?.Transform is CompositeTransform clip)
            {
                Animate(pane, nameof(FrameworkElement.MinWidth));
                Animate(clip, nameof(CompositeTransform.ScaleX), 1 + distance / split.OpenPaneLength, 1);
            }
        }

        _inlineMotion = storyboard;
        _inlineMotion.Begin();
    }

    private void Page_Loaded(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_isLoaded)
        {
            return;
        }

        _isLoaded = true;
        StabilizeInlineNavigation();
        ContentCard.RegisterHost(XamlRoot, TrackContentCard);
        if (_latestWindowAppearanceState is { } pendingAppearanceState)
        {
            ApplyWindowAppearanceState(pendingAppearanceState, _lensSource);
        }
        await LoadInterfaceLanguageAsync();
        if (!_startGatewayOnLoad)
        {
            await ReloadAsync();
            ApplySectionVisibility((RootNavView.SelectedItem as NavigationViewItem)?.Tag?.ToString());
            _sectionsReady = true;
            await EnsureSelectedSectionInitializedAsync(_currentSectionTag);
            ((App)Application.Current).PublishCodexConnectionState(this);
            return;
        }
        ((App)Application.Current).GatewayStatusChanged += OnGatewayStatusChanged;
        try
        {
            await ((App)Application.Current).InitialGatewayTransition;
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("网关启动失败", "内嵌网关未能启动。请关闭占用端口 8317 的程序或旧版网关后，重新打开本程序。", exception);
        }

        UpdateGatewayUrls();
        UpdateGatewayStatus();
        // 首次启动兜底：重新应用当前选中项的区块可见性，防止 NavigationView
        // 首帧渲染时内容区空白（用户切页再切回才恢复的历史问题）。
        ApplySectionVisibility((RootNavView.SelectedItem as NavigationViewItem)?.Tag?.ToString());
        await RestoreNavOrderAsync();
        await ReloadAsync();
        _sectionsReady = true;
        await EnsureSelectedSectionInitializedAsync(_currentSectionTag);
        if (IsMainWindowVisible)
        {
            if (HomeSection.Visibility == Visibility.Visible)
            {
                await RefreshHomeAsync(requestAfterCurrent: true);
            }
            else if (IsProviderDetailVisible())
            {
                await RefreshVisibleProviderQuotaAsync(restoreCachedOAuth: true);
            }
        }
        StartHomeRefreshTimerIfVisible();
        ((App)Application.Current).PublishCodexConnectionState(this);
        _ = UiAsyncEventGuard.RunSafeAsync(InitializeUpdateCheckAsync, nameof(InitializeUpdateCheckAsync));
    }, nameof(Page_Loaded), ShowAsyncEventFailure);

    private void Page_Unloaded(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _homeLoadVersion++;
        _homeRefreshRequestedWhileRunning = false;
        _inlinePane?.UnregisterPropertyChangedCallback(SplitView.IsPaneOpenProperty, _inlinePaneToken);
        _inlinePane = null;
        _inlineMotion?.Stop();
        _inlineMotion = null;
        CancelUpdate();
        if (XamlRoot is { } root) ContentCard.RemoveHost(root);
        DeactivateUsagePage();
        DetachStatisticsScrollViewers();
        CancelProviderReorder();
        _homeRefreshTimer.Stop();
        _gatewayInfoBarHideTimer.Stop();
        _asyncEventErrorInfoBarHideTimer.Stop();
        AsyncEventErrorInfoBar.IsOpen = false;
        if (_currentProvider is not null)
            NotifyOAuthQuotaDetailLeft(_currentProvider);
        StopQuotaPolling();
        _quotaAutoSaveTimer.Stop();
        _providerAutoSaveTimer.Stop();
        _subagentAutoSaveTimer.Stop();
        await WaitForCodexSubagentAutoSaveAsync();
        _codexQuotaProtectionSaveTimer.Stop();
        _oauthQuotaLoadVersion++;
        if (_startGatewayOnLoad)
            ((App)Application.Current).GatewayStatusChanged -= OnGatewayStatusChanged;
        _sectionsReady = false;
        _isLoaded = false;
    }, nameof(Page_Unloaded), ShowAsyncEventFailure);

    private void HomeRefreshTimer_Tick(object? sender, object e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (IsMainWindowVisible && HomeSection.Visibility == Visibility.Visible)
        {
            await RefreshHomeAsync();
        }
    }, nameof(HomeRefreshTimer_Tick), ShowAsyncEventFailure);

    private CancellationTokenSource? _quotaLifetime;
    private SidebarQuotaProvider? _displayQuotaProvider;

    private void StopQuotaPolling()
    {
        _quotaRefreshTimer.Stop();
        ClearCodexPaceExpiry();
        if (_quotaLifetime is not null)
        {
            _oauthQuotaLoadVersion++;
            if (_oauthQuotaEstimateActivity.Invalidate() &&
                QuotaOAuthEstimateText.Text == OAuthQuotaEstimateActivity.PendingText)
                QuotaOAuthEstimateText.Text = string.Empty;
            if (_currentProvider?.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth)
            {
                QuotaRefreshButton.IsEnabled = true;
                QuotaOAuthRefreshButton.IsEnabled = true;
                QuotaOAuthEstimateButton.IsEnabled = true;
            }
        }
        ClearCodexModelUsage();
        _quotaLifetime?.Cancel();
        _quotaLifetime?.Dispose();
        _quotaLifetime = null;
        _displayQuotaProvider = null;
    }

    private void ClearCodexPaceExpiry()
    {
        _codexPaceExpiryTimer.Stop();
        var now = DateTimeOffset.UtcNow;
        if (_codexShortPaceExpiresAt is not null)
            QuotaFiveHourRemainingText.Text = OAuthQuotaReferencePresentation.FormatCodexPace(null, null, null, now, true);
        if (_codexWeeklyPaceExpiresAt is not null)
            QuotaWeekRemainingText.Text = OAuthQuotaReferencePresentation.FormatCodexPace(null, null, null, now, true);
        _codexShortPaceExpiresAt = null;
        _codexWeeklyPaceExpiresAt = null;
    }

    private void UpdateCodexPaceExpiry()
    {
        _codexPaceExpiryTimer.Stop();
        var now = DateTimeOffset.UtcNow;
        if (_codexShortPaceExpiresAt is { } shortExpiry && shortExpiry <= now)
        {
            QuotaFiveHourRemainingText.Text = OAuthQuotaReferencePresentation.FormatCodexPace(null, null, null, now, true);
            _codexShortPaceExpiresAt = null;
        }
        if (_codexWeeklyPaceExpiresAt is { } weeklyExpiry && weeklyExpiry <= now)
        {
            QuotaWeekRemainingText.Text = OAuthQuotaReferencePresentation.FormatCodexPace(null, null, null, now, true);
            _codexWeeklyPaceExpiresAt = null;
        }

        var next = _codexShortPaceExpiresAt;
        if (_codexWeeklyPaceExpiresAt is { } weekly && (next is null || weekly < next.Value))
            next = weekly;
        if (next is { } expiry)
        {
            // Local expiry only; quota polling keeps its own cadence.
            _codexPaceExpiryTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, (expiry - now).TotalMilliseconds));
            _codexPaceExpiryTimer.Start();
        }
    }

    private void ArmQuotaTimer()
    {
        _quotaRefreshTimer.Stop();
        if (!_isLoaded || !IsMainWindowVisible || !IsProviderDetailVisible()) return;
        _quotaRefreshTimer.Interval = _displayQuotaProvider is { } identity
            ? ((App)Application.Current).QuotaSource.NextRefresh(identity)
            : TimeSpan.FromMinutes(1);
        _quotaRefreshTimer.Start();
    }

    private void QuotaRefreshTimer_Tick(object? sender, object e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (!IsMainWindowVisible)
        {
            StopQuotaPolling();
            return;
        }

        // 只在供应商详情可见时刷新；离开详情由 Back/Delete 停表，这里是兜底。
        if (IsProviderDetailVisible() &&
            _currentProvider is { Kind: not (ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth) } &&
            _lastQuotaFetchedAtUtc is { } lastFetched)
        {
            SetQuotaReferenceUpdatedTime(lastFetched, DateTimeOffset.UtcNow);
        }
        if (IsProviderDetailVisible() && _currentProvider is { } provider)
        {
            if (provider.Kind == ProviderKind.CodexOAuth)
            {
                await RefreshCodexOAuthQuotaAsync(provider);
            }
            else if (provider.Kind == ProviderKind.AntigravityOAuth)
            {
                await RefreshAntigravityOAuthQuotaAsync(provider);
            }
            else
            {
                await RefreshQuotaUsageAsync();
            }
        }
    }, nameof(QuotaRefreshTimer_Tick), ShowAsyncEventFailure);

    private void GatewayInfoBarHideTimer_Tick(object? sender, object e) => UiAsyncEventGuard.RunSafe(() =>
    {
        _gatewayInfoBarHideTimer.Stop();
        if (((App)Application.Current).GatewayRunning)
        {
            GatewayInfoBar.IsOpen = false;
        }
    }, nameof(GatewayInfoBarHideTimer_Tick));

    private void AsyncEventErrorInfoBarHideTimer_Tick(object? sender, object e) => UiAsyncEventGuard.RunSafe(() =>
    {
        _asyncEventErrorInfoBarHideTimer.Stop();
        AsyncEventErrorInfoBar.IsOpen = false;
    }, nameof(AsyncEventErrorInfoBarHideTimer_Tick));

    private void ShowAsyncEventFailure(Exception _)
    {
        AsyncEventErrorInfoBar.IsOpen = true;
        _asyncEventErrorInfoBarHideTimer.Stop();
        _asyncEventErrorInfoBarHideTimer.Start();
    }

    private void StartHomeRefreshTimerIfVisible()
    {
        if (!_isLoaded || !IsMainWindowVisible || HomeSection.Visibility != Visibility.Visible)
        {
            _homeRefreshTimer.Stop();
            return;
        }

        _homeRefreshTimer.Stop();
        _homeRefreshTimer.Start();
    }

    internal void OnMainWindowVisibilityChanged(bool isVisible)
    {
        if (_mainWindowVisible == isVisible)
        {
            return;
        }

        _mainWindowVisible = isVisible;
        UpdateAppearancePreviewHostVisibility();
        if (!isVisible)
        {
            if (IsProviderDetailVisible())
            {
                SetDetailKeyRevealed(false);
                NotifyOAuthQuotaDetailLeft(_currentProvider);
            }
            _homeLoadVersion++;
            _quotaLoadVersion++;
            _oauthQuotaLoadVersion++;
            _homeRefreshRequestedWhileRunning = false;
            _homeRefreshTimer.Stop();
            StopQuotaPolling();
            return;
        }

        if (!_isLoaded || !_sectionsReady)
        {
            return;
        }

        if (HomeSection.Visibility == Visibility.Visible)
        {
            StartHomeRefreshTimerIfVisible();
            _ = RefreshHomeAsync(requestAfterCurrent: true);
        }
        else
        {
            _homeRefreshTimer.Stop();
        }

        if (IsProviderDetailVisible())
        {
            NotifyOAuthQuotaDetailEntered(_currentProvider);
            _ = RefreshVisibleProviderQuotaAsync(restoreCachedOAuth: true);
        }
        else
        {
            StopQuotaPolling();
        }
    }

    private bool IsMainWindowVisible =>
        _mainWindowVisible && (Application.Current as App)?.IsMainWindowVisible != false;

private void UpdateGatewayStatus()
    {
        var app = (App)Application.Current;
        var running = app.GatewayRunning;
        UpdateAboutGatewayStatus(running);
        GatewayStartStopButton.Content = new SymbolIcon { Symbol = running ? Symbol.Stop : Symbol.Play };
        var gatewayAction = running ? "停止网关服务" : "启动网关服务";
        AutomationProperties.SetName(GatewayStartStopButton, gatewayAction);
        ToolTipService.SetToolTip(GatewayStartStopButton, gatewayAction);
        if (running)
        {
            GatewayInfoBar.Severity = InfoBarSeverity.Success;
            GatewayInfoBar.Title = "网关已启动";
            GatewayInfoBar.Message = "OpenAI Compatible API 已启动，配置保存后会自动生效。";
            GatewayInfoBar.IsOpen = true;
            _gatewayInfoBarHideTimer.Stop();
            _gatewayInfoBarHideTimer.Start();
        }
        else
        {
            _gatewayInfoBarHideTimer.Stop();
            GatewayInfoBar.Severity = InfoBarSeverity.Error;
            GatewayInfoBar.Title = "网关未启动";
            GatewayInfoBar.Message = $"网关服务已停止，可点击启动按钮重新启动。如端口 {app.GatewayPort} 被占用，请先关闭相关程序。";
            GatewayInfoBar.IsOpen = true;
        }
    }

    private void UpdateGatewayUrls()
    {
        var port = ((App)Application.Current).GatewayPort;
        var apiBaseUrl = GatewayHost.BuildApiBaseUrl(port);
        if (KeysSectionState.IsLoaded)
            UpdateLocalApiUsageHint();
        if (LogsSectionState.IsLoaded && LogsEmptyHint is { } logsHint)
            logsHint.Message = $"客户端向 {apiBaseUrl} 发起请求后，记录会显示在这里。";
        if (AboutSectionState.IsLoaded && AboutApiBaseText is { } aboutAddress)
        {
            aboutAddress.Text = $"本地 API 地址：{apiBaseUrl}";
            UpdateAboutGatewayStatus(((App)Application.Current).GatewayRunning);
        }
        if (SearchSectionState.IsLoaded)
            SearchProxyEndpointHintText.Text = $"POST  {GatewayHost.BuildListenUrl(port)}/v1/search";
    }

    private void UpdateAboutGatewayStatus(bool running)
    {
        if (AboutSectionState.IsLoaded && AboutGatewayStatusText is { } status)
            status.Text = running ? "网关运行中" : "网关未运行";
    }

    private static string ShortenGitVersionSuffix(string version)
    {
        var separator = version.IndexOf('+');
        if (separator <= 0)
            return version;

        var suffix = version.AsSpan(separator + 1);
        if (suffix.Length is not (40 or 64))
            return version;

        foreach (var c in suffix)
        {
            if (!char.IsAsciiHexDigit(c))
                return version;
        }

        return version[..(separator + 8)];
    }

    private void AboutCopyVersion_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_aboutFullVersion))
            return;

        try
        {
            var package = new DataPackage();
            package.SetText(_aboutFullVersion);
            Clipboard.SetContent(package);
            CopyApiBaseUrlButtonFeedback(sender as Button);
        }
        catch (Exception exception)
        {
            _ = ShowMessageAsync("复制失败", "完整版本暂时无法复制，请重试。", exception);
        }
    }

    private void UpdateLocalApiUsageHint()
    {
        var apiBaseUrl = GatewayHost.BuildApiBaseUrl(((App)Application.Current).GatewayPort);
        if (KeyApiEndpointText is { } endpoint) endpoint.Text = apiBaseUrl;
        RefreshKeyProtocolExampleDocuments(apiBaseUrl);
        if (LocalApiUsageHint is { } hint) hint.Text = "客户端填写上方地址和「Key 管理」中任意已启用的 Key。Key 已加密保存在本机。";
    }


    private void CopyApiBaseUrlButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(GatewayHost.BuildApiBaseUrl(((App)Application.Current).GatewayPort));
            Clipboard.SetContent(package);
            CopyApiBaseUrlButtonFeedback(sender as Button);
        }
        catch (Exception exception)
        {
            _ = ShowMessageAsync("复制失败", "API Base URL 暂时无法复制，请重试。", exception);
        }
    }

    private static void CopyApiBaseUrlButtonFeedback(Button? button)
    {
        if (button is null)
        {
            return;
        }

        var original = button.Content;
        button.Content = "已复制 ✓";
        _ = Task.Delay(1200).ContinueWith(_ => button.DispatcherQueue.TryEnqueue(() => button.Content = original));
    }

    private void ChangeGatewayPortButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var app = (App)Application.Current;
        var portBox = new NumberBox
        {
            Header = "本地监听端口（1-65535）",
            Value = app.GatewayPort,
            Minimum = 1,
            Maximum = 65_535,
            ValidationMode = NumberBoxValidationMode.Disabled,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            Description = "修改后会自动重启网关；如果端口被占用，将自动恢复原端口。"
        };
        var error = new InfoBar
        {
            IsClosable = false,
            Severity = InfoBarSeverity.Error,
            Message = "请输入 1 到 65535 之间的整数端口。"
        };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "修改网关端口",
            PrimaryButtonText = "保存并重启",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 8, Children = { portBox, error } }
        };

        var newPort = app.GatewayPort;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (int.TryParse(portBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                parsed is >= 1 and <= 65_535)
            {
                newPort = parsed;
                return;
            }

            args.Cancel = true;
            error.IsOpen = true;
            portBox.Focus(FocusState.Programmatic);
        };

        if (await GatewayDialog.ShowAsync(dialog) != ContentDialogResult.Primary) return;

        var oldPort = app.GatewayPort;
        if (newPort == oldPort)
        {
            return;
        }

        var wasRunning = app.GatewayRunning;
        try
        {
            await _repository.SetAppSettingAsync(GatewayHost.PortSettingKey, newPort.ToString(CultureInfo.InvariantCulture));
            app.SetGatewayPort(newPort);
            if (wasRunning)
            {
                await app.StopGatewayAsync();
                await app.StartGatewayAsync();
                if (!app.GatewayRunning)
                {
                    throw new InvalidOperationException("新端口无法使用，可能已被其他程序占用。");
                }
            }

            UpdateGatewayUrls();
            UpdateGatewayStatus();
        }
        catch (Exception exception)
        {
            app.SetGatewayPort(oldPort);
            await _repository.SetAppSettingAsync(GatewayHost.PortSettingKey, oldPort.ToString(CultureInfo.InvariantCulture));
            if (wasRunning && !app.GatewayRunning)
            {
                await app.StartGatewayAsync();
            }

            UpdateGatewayUrls();
            UpdateGatewayStatus();
            await ShowMessageAsync("端口修改失败", $"端口 {newPort} 无法使用，已恢复为 {oldPort}。", exception);
        }
    }, nameof(ChangeGatewayPortButton_Click), ShowAsyncEventFailure);

    private void OpenExternalSidebarButton_Click(object sender, RoutedEventArgs e) => OpenExternalSidebar();

    private void OpenExternalSidebar() => UiAsyncEventGuard.RunSafe(
        () => (Application.Current as App)?.ShowInspirationWindow(),
        nameof(OpenExternalSidebar), ShowAsyncEventFailure);

    private void GatewayStartStopButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_basaltEditorBusy) return;
        GatewayStartStopButton.IsEnabled = false;
        try
        {
            var app = (App)Application.Current;
            if (app.GatewayRunning)
            {
                await app.StopGatewayAsync();
            }
            else
            {
                await app.StartGatewayAsync();
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("网关操作失败", "网关切换状态失败，详见 %TEMP%\\LLMGateway-app.log。", exception);
        }
        finally
        {
            GatewayStartStopButton.IsEnabled = true;
            UpdateGatewayStatus();
        }
    }, nameof(GatewayStartStopButton_Click), ShowAsyncEventFailure);

    private void OnGatewayStatusChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateGatewayStatus();
            _basaltRefreshRuntimeState?.Invoke();
            if (_snapshot is not null && ModelSelectorSectionState.IsLoaded)
            {
                _ = RefreshVoiceInputModelComboAsync();
                _ = RefreshInspirationReviewModelComboAsync();
                _ = RefreshProjectMemoryEmbeddingModelComboAsync();
            }
            RequestMcpRefresh();
        });
    }

    private void NavigationView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_restoringProviderNavigationSelection) return;
        var selectedItem = args.SelectedItem as NavigationViewItem;
        var selectedTag = selectedItem?.Tag?.ToString();
        if (!_isLoaded || !_sectionsReady)
        {
            if (selectedItem is not null)
                _lastNavigationItem = selectedItem;
            ApplySectionVisibility(selectedTag);
            return;
        }
        if (_navigationResolutionInProgress)
        {
            _restoringProviderNavigationSelection = true;
            try { RootNavView.SelectedItem = _lastNavigationItem; }
            finally { _restoringProviderNavigationSelection = false; }
            return;
        }
        if (selectedTag != "providers" && IsProviderDetailVisible())
        {
            _navigationResolutionInProgress = true;
            try
            {
                if (!await ResolveProviderCredentialDraftAsync("离开供应商详情"))
                {
                    _restoringProviderNavigationSelection = true;
                    try { RootNavView.SelectedItem = _lastNavigationItem; }
                    finally { _restoringProviderNavigationSelection = false; }
                    return;
                }
                var quotaSaveResult = await SaveQuotaReferenceAsync();
                if (quotaSaveResult == QuotaReferenceSaveResult.Failed)
                {
                    _restoringProviderNavigationSelection = true;
                    try { RootNavView.SelectedItem = _lastNavigationItem; }
                    finally { _restoringProviderNavigationSelection = false; }
                    return;
                }
                if (!await ResolveBasaltDraftAsync())
                {
                    _restoringProviderNavigationSelection = true;
                    try { RootNavView.SelectedItem = _lastNavigationItem; }
                    finally { _restoringProviderNavigationSelection = false; }
                    return;
                }
                _quotaAutoSaveTimer.Stop();
            }
            finally
            {
                _navigationResolutionInProgress = false;
            }
        }
        if (_lastNavigationItem?.Tag?.ToString() == "skills" && selectedTag != "skills" &&
            SkillsFrame.Content is SkillsPage skillsPage)
        {
            _navigationResolutionInProgress = true;
            try
            {
                if (!await skillsPage.ConfirmLeaveEditorAsync())
                {
                    _restoringProviderNavigationSelection = true;
                    try { RootNavView.SelectedItem = _lastNavigationItem; }
                    finally { _restoringProviderNavigationSelection = false; }
                    return;
                }
            }
            finally
            {
                _navigationResolutionInProgress = false;
            }
        }
        if (selectedTag != "providers" && IsProviderDetailVisible())
        {
            SetDetailKeyRevealed(false);
            NotifyOAuthQuotaDetailLeft(_currentProvider);
        }
        if (selectedItem is not null)
            _lastNavigationItem = selectedItem;
        ApplySectionVisibility(selectedTag);
        var activationVersion = ++_sectionActivationVersion;
        await Task.Yield();
        if (activationVersion != _sectionActivationVersion)
            return;
        await EnsureSelectedSectionInitializedAsync(selectedTag);
        if (activationVersion != _sectionActivationVersion)
            return;
        if (selectedTag != "providers") InvalidateProviderNetworkSettingsLoad();
        // 进入页面自动刷新（v0.8.5：已移除手动刷新按钮）。
        var tag = selectedTag;
        if (tag == "home")
        {
            StartHomeRefreshTimerIfVisible();
            if (IsMainWindowVisible)
            {
                _ = RefreshHomeAsync(requestAfterCurrent: true);
            }
        }
        else if (tag == "providers")
        {
            if (IsMainWindowVisible && IsProviderDetailVisible())
            {
                NotifyOAuthQuotaDetailEntered(_currentProvider);
                _ = RefreshVisibleProviderQuotaAsync(restoreCachedOAuth: true);
            }
            else
            {
                StopQuotaPolling();
            }
        }
        else if (tag == "racepools")
        {
            _homeRefreshTimer.Stop();
            StopQuotaPolling();
        }
        else
        {
            _homeRefreshTimer.Stop();
            StopQuotaPolling();
        }
    }, nameof(NavigationView_SelectionChanged), ShowAsyncEventFailure);

    private void ApplySectionVisibility(string? tag)
    {
        // 菜单重排或首次加载时，NavigationView 可能短暂产生 SelectedItem=null；
        // 默认保持首页可见，避免所有区块被折叠后只能切页才能恢复。
        var selectedTag = string.IsNullOrWhiteSpace(tag) ? "home" : tag;
        if (selectedTag == RequestLogsSubview)
        {
            _statisticsSubview = RequestLogsSubview;
            selectedTag = "usage";
        }
        var sectionChanged = !string.Equals(_currentSectionTag, selectedTag, StringComparison.Ordinal);
        if (_currentSectionTag == "home" && selectedTag != "home")
        {
            _homeLoadVersion++;
            _homeRefreshRequestedWhileRunning = false;
        }
        _currentSectionTag = selectedTag;
        var isHome = selectedTag == "home";
        var isSkills = selectedTag == "skills";
        var isProjectMemory = selectedTag == "project-memory";
        var isProviders = selectedTag == "providers";
        if (!isProviders && _quotaLifetime is not null) StopQuotaPolling();
        var isStatistics = selectedTag == "usage";
        MainContentStackPanel.MaxWidth = double.PositiveInfinity;
        ApplyMainPageContentInsets();
        MainScrollViewer.Visibility = isHome || isSkills || isProjectMemory || isProviders || isStatistics ? Visibility.Collapsed : Visibility.Visible;
        ProvidersSectionState.SetVisible(isProviders);
        HomeSection.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;
        ModelSelectorSectionState.SetVisible(selectedTag == "racepools");
        ApplyStatisticsSubviewVisibility(isStatistics);
        KeysSectionState.SetVisible(selectedTag == "keys");
        SearchSectionState.SetVisible(selectedTag == "search");
        ConnectionsSectionState.SetVisible(selectedTag == "connections");
        ApplyConnectionsSubviewVisibility(selectedTag == "connections");
        SkillsSectionState.SetVisible(isSkills);
        ProjectMemorySectionState.SetVisible(isProjectMemory);
        SettingsSectionState.SetVisible(selectedTag == "settings");
        if (selectedTag == "settings" && SettingsSectionState.IsLoaded)
        {
            ApplySettingsCategoryVisibility();
        }
        UpdateAppearancePreviewHostVisibility();
        AboutSectionState.SetVisible(selectedTag == "about");

        if (sectionChanged)
        {
            var resetVersion = ++_sectionScrollResetVersion;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (resetVersion != _sectionScrollResetVersion)
                {
                    return;
                }

                MainScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
                if (isHome)
                {
                    HomeScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
                    UpdateHomeFloatingActionBarLayout();
                }
                else if (isProviders)
                {
                    ProviderEditScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
                    if (ProviderListPanel.Visibility == Visibility.Visible && Providers.Count > 0)
                    {
                        ProviderList.ScrollIntoView(Providers[0], ScrollIntoViewAlignment.Leading);
                    }
                }
                else if (isStatistics)
                {
                    var switchVersion = ++_statisticsTabSwitchVersion;
                    RestoreStatisticsTabScrollOffsetAsync(_statisticsSubview, switchVersion);
                }
            });
        }
    }

    private void UsageFrame_Navigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (e.Content is UsagePage page)
        {
            _usagePage = page;
            if (_currentSectionTag != "usage" || IsRequestLogsVisible)
                page.Deactivate();
        }
    }

    private void DeactivateUsagePage()
    {
        if (UsageSectionState.IsLoaded && UsageFrame?.Content is UsagePage page)
        {
            _usagePage = page;
            page.Deactivate();
        }
        else
        {
            _usagePage?.Deactivate();
        }
    }

    private bool IsRequestLogsVisible => _currentSectionTag == "usage" && _statisticsSubview == RequestLogsSubview;

    private void ApplyStatisticsSubviewVisibility(bool sectionVisible)
    {
        var showLogs = sectionVisible && _statisticsSubview == RequestLogsSubview;
        if (!showLogs && LogsSectionState.SectionVisibility == Visibility.Visible)
            _logsLoadVersion++;

        var wasSynchronizing = _synchronizingStatisticsTabs;
        _synchronizingStatisticsTabs = true;
        try
        {
            UsageSectionState.SetVisible(sectionVisible);
            LogsSectionState.SetVisible(showLogs);
            if (sectionVisible && StatisticsTabs is { } tabs && UsageFrame is { } usageFrame &&
                LogsSection is { } logsPanel && LogList is { } list)
            {
                ApplyStatisticsViewportInsets();
                usageFrame.Visibility = showLogs ? Visibility.Collapsed : Visibility.Visible;
                logsPanel.Visibility = showLogs ? Visibility.Visible : Visibility.Collapsed;
                list.ItemsSource = showLogs ? Logs : null;
                var selection = tabs.Items.FirstOrDefault(item => Equals(item.Tag, _statisticsSubview));
                if (selection is not null && !ReferenceEquals(tabs.SelectedItem, selection))
                    tabs.SelectedItem = selection;
            }
        }
        finally
        {
            _synchronizingStatisticsTabs = wasSynchronizing;
        }

        if (!sectionVisible || showLogs)
            DeactivateUsagePage();
    }

    private void StatisticsTabs_Loaded(object sender, RoutedEventArgs e)
        => ApplyStatisticsSubviewVisibility(_currentSectionTag == "usage");

    private void StatisticsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) =>
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (_synchronizingStatisticsTabs || !_sectionsReady || _currentSectionTag != "usage" ||
                sender.SelectedItem?.Tag is not string tab || tab == _statisticsSubview)
                return;

            SaveCurrentStatisticsTabScrollOffset(_statisticsSubview);
            var switchVersion = ++_statisticsTabSwitchVersion;
            _isStatisticsTabTransitioning = true;
            try
            {
                _statisticsSubview = tab;
                ApplyStatisticsSubviewVisibility(sectionVisible: true);
                await Task.Yield();
                if (_currentSectionTag == "usage" && _statisticsSubview == tab && switchVersion == _statisticsTabSwitchVersion)
                {
                    await ActivateStatisticsSubviewAsync(tabChanged: true);
                    if (_currentSectionTag == "usage" && _statisticsSubview == tab && switchVersion == _statisticsTabSwitchVersion)
                    {
                        RestoreStatisticsTabScrollOffsetAsync(tab, switchVersion);
                    }
                }
            }
            finally
            {
                if (switchVersion == _statisticsTabSwitchVersion)
                {
                    _isStatisticsTabTransitioning = false;
                }
            }
        }, nameof(StatisticsTabs_SelectionChanged), ShowAsyncEventFailure);

    internal void SelectConnectionsSubview(string tag)
    {
        _connectionsSubview = ConnectionsNavigationState.NormalizeTab(tag);
        ApplyConnectionsSubviewVisibility(_currentSectionTag == "connections");
    }

    private void ApplyConnectionsSubviewVisibility(bool sectionVisible)
    {
        if (!ConnectionsSectionState.IsLoaded || ConnectionsTabs is not { } tabs ||
            ConnectionsMcpGroup is null || ConnectionsCodexGroup is null ||
            ConnectionsDshGroup is null || ConnectionsGeminiGroup is null || ConnectionsTodoGroup is null)
        {
            return;
        }

        var wasSynchronizing = _synchronizingConnectionsTabs;
        _synchronizingConnectionsTabs = true;
        try
        {
            var normalized = ConnectionsNavigationState.NormalizeTab(_connectionsSubview);
            _connectionsSubview = normalized;
            ConnectionsMcpGroup.Visibility = ConnectionsNavigationState.IsGroupVisible(sectionVisible, normalized, ConnectionsNavigationState.McpTab)
                ? Visibility.Visible
                : Visibility.Collapsed;
            UpdateMcpManagementVisibility();
            ConnectionsCodexGroup.Visibility = ConnectionsNavigationState.IsGroupVisible(sectionVisible, normalized, ConnectionsNavigationState.CodexTab)
                ? Visibility.Visible
                : Visibility.Collapsed;
            ConnectionsDshGroup.Visibility = ConnectionsNavigationState.IsGroupVisible(sectionVisible, normalized, ConnectionsNavigationState.DshTab)
                ? Visibility.Visible
                : Visibility.Collapsed;
            ConnectionsGeminiGroup.Visibility = ConnectionsNavigationState.IsGroupVisible(sectionVisible, normalized, ConnectionsNavigationState.GeminiTab)
                ? Visibility.Visible
                : Visibility.Collapsed;
            ConnectionsTodoGroup.Visibility = ConnectionsNavigationState.IsGroupVisible(sectionVisible, normalized, ConnectionsNavigationState.TodoTab)
                ? Visibility.Visible
                : Visibility.Collapsed;

            var selection = tabs.Items.FirstOrDefault(item => Equals(item.Tag, normalized));
            if (selection is not null && !ReferenceEquals(tabs.SelectedItem, selection))
                tabs.SelectedItem = selection;
        }
        finally
        {
            _synchronizingConnectionsTabs = wasSynchronizing;
        }
    }

    private void ConnectionsTabs_Loaded(object sender, RoutedEventArgs e)
        => ApplyConnectionsSubviewVisibility(_currentSectionTag == "connections");

    private void ConnectionsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_synchronizingConnectionsTabs || !_sectionsReady || _currentSectionTag != "connections" ||
            sender.SelectedItem?.Tag is not string rawTag)
        {
            return;
        }

        var normalized = ConnectionsNavigationState.NormalizeTab(rawTag);
        if (string.Equals(normalized, _connectionsSubview, StringComparison.Ordinal))
            return;

        _connectionsSubview = normalized;
        ApplyConnectionsSubviewVisibility(sectionVisible: true);
    }

    private void OpenRequestLogs_Click(object sender, RoutedEventArgs e)
    {
        _statisticsSubview = RequestLogsSubview;
        RootNavView.SelectedItem = NavItemUsage;
    }

    private void StatisticsDiagnosticsExpander_Expanding(Expander sender, ExpanderExpandingEventArgs args) =>
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (IsRequestLogsVisible)
                await LoadDiagnosticsLookupAsync();
        }, nameof(StatisticsDiagnosticsExpander_Expanding), ShowAsyncEventFailure);

    private async Task ActivateStatisticsSubviewAsync(bool tabChanged)
    {
        if (_currentSectionTag != "usage" || !UsageSectionState.IsLoaded || UsageFrame is null)
            return;

        if (IsRequestLogsVisible)
        {
            if (LogsSection is null)
            {
                // The Statistics host and its request log child are both lazily loaded.
                ApplyStatisticsSubviewVisibility(sectionVisible: true);
                await Task.Yield();
            }
            if (!IsRequestLogsVisible || LogsSection is null)
                return;
            UpdateGatewayUrls();
            if (StatisticsDiagnosticsExpander.IsExpanded)
                await LoadDiagnosticsLookupAsync();
            if (IsRequestLogsVisible)
                await LoadLogsAsync();
            return;
        }

        var view = _statisticsSubview;
        if (UsageFrame.Content is not UsagePage usagePage)
        {
            UsageFrame.Navigate(typeof(UsagePage), _usagePageHost);
            _usagePage = UsageFrame.Content as UsagePage;
            if (_usagePage is { } openedPage && view != "overview")
                await openedPage.SelectSubviewAsync(view, reloadSummary: false);
            return;
        }

        _usagePage = usagePage;
        await usagePage.SelectSubviewAsync(view, reloadSummary: !tabChanged || !usagePage.IsActive);
    }

    private async Task EnsureSelectedSectionInitializedAsync(string? tag)
    {
        switch (tag)
        {
            case "usage":
            case RequestLogsSubview:
                await ActivateStatisticsSubviewAsync(tabChanged: false);
                break;
            case "providers":
                if (!_providerReorderingInitialized)
                {
                    InitializeProviderReordering();
                    _providerReorderingInitialized = true;
                    _responsiveAppliedNarrow = null;
                }
                ApplyResponsiveLayout(ActualWidth);
                ScheduleProviderListViewportUpdate();
                break;
            case "racepools":
                if (!_racePoolSectionInitialized)
                {
                    RacePoolViewControl.EditRequested += RacePoolView_EditRequested;
                    RacePoolViewControl.AddMembersRequested += RacePoolView_AddMembersRequested;
                    RacePoolViewControl.RemoveMemberRequested += RacePoolView_RemoveMemberRequested;
                    RacePoolViewControl.DeletePoolRequested += RacePoolView_DeletePoolRequested;
                    RacePoolViewControl.TogglePoolRequested += RacePoolView_TogglePoolRequested;
                    RacePoolViewControl.SettingToggledRequested += RacePoolView_SettingToggledRequested;
                    RacePoolViewControl.ReorderRequested += RacePoolView_ReorderRequested;
                    _racePoolSectionInitialized = true;
                }
                RacePoolViewControl.SetItems(RacePools);
                RacePoolEmptyHint.Visibility = RacePools.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                // A provider that cannot populate the model catalog must not hide the independent effort choices.
                _ = LoadDefaultEffortAsync(VisionEffortCombo, ReasoningDefaults.VisionSettingKey);
                _ = LoadDefaultEffortAsync(InspirationReviewEffortCombo, ReasoningDefaults.ReviewSettingKey);
                _ = UiAsyncEventGuard.RunSafeAsync(() => RefreshVisionModelComboAsync(), nameof(RefreshVisionModelComboAsync), ShowAsyncEventFailure);
                _ = UiAsyncEventGuard.RunSafeAsync(() => RefreshVoiceInputModelComboAsync(), nameof(RefreshVoiceInputModelComboAsync), ShowAsyncEventFailure);
                _ = UiAsyncEventGuard.RunSafeAsync(() => RefreshInspirationReviewModelComboAsync(), nameof(RefreshInspirationReviewModelComboAsync), ShowAsyncEventFailure);
                _ = UiAsyncEventGuard.RunSafeAsync(() => RefreshProjectMemoryEmbeddingModelComboAsync(), nameof(RefreshProjectMemoryEmbeddingModelComboAsync), ShowAsyncEventFailure);
                _ = LoadInspirationPrioritySettingsAsync();
                break;
            case "connections":
                await EnsureCodexConnectionControlsInitializedAsync();
                if (!_codexConnectionSectionSettingsInitialized)
                {
                    await InitializeDshIntegrationAsync();
                    await LoadCodexConnectionModeSettingAsync();
                    await LoadCodexQuotaProtectionSettingAsync();
                    await LoadMicrosoftToDoSettingsAsync();
                    _codexConnectionSectionSettingsInitialized = true;
                }
                await LoadCodexNativeContextAsync();
                UpdateGatewayUrls();
                RefreshCodexIntegrationStatus();
                RefreshDshIntegrationStatus();
                await RefreshCodexSubagentStatusAsync();
                await RefreshCodexOAuthStatusAsync();
                break;
            case "settings":
                if (!_settingsSectionInitialized)
                {
                    await LoadSettingsControlsAsync();
                    await LoadDiagnosticsAsync();
                    await LoadWebDavSyncAsync();
                    _settingsSectionInitialized = true;
                }
                await LoadSidebarQuotaVisibilityAsync();
                break;
            case "about":
                if (!_aboutSectionInitialized)
                {
                    var versionAttr = typeof(MainPage).Assembly
                        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
                        .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute;
                    _aboutFullVersion = versionAttr?.InformationalVersion;
                    if (!string.IsNullOrWhiteSpace(_aboutFullVersion))
                    {
                        AboutVersionText.Text = "版本 v" + ShortenGitVersionSuffix(_aboutFullVersion);
                        ToolTipService.SetToolTip(AboutVersionText, _aboutFullVersion);
                        AutomationProperties.SetName(AboutVersionText, "版本 v" + _aboutFullVersion);
                        AboutCopyVersionButton.IsEnabled = true;
                    }
                    _aboutSectionInitialized = true;
                    RenderUpdateState();
                }
                UpdateGatewayUrls();
                break;
            case "search":
                await LoadSearchControlsAsync();
                UpdateGatewayUrls();
                break;
            case "keys":
                UpdateLocalApiUsageHint();
                break;
            case "skills":
                ApplyMainPageContentInsets();
                if (SkillsFrame.Content is not SkillsPage)
                    SkillsFrame.Navigate(typeof(SkillsPage));
                else
                    _ = ((SkillsPage)SkillsFrame.Content).RefreshFromNavigationAsync();
                break;
            case "project-memory":
                ApplyMainPageContentInsets();
                if (ProjectMemoryFrame.Content is not ProjectMemoryPage)
                    ProjectMemoryFrame.Navigate(typeof(ProjectMemoryPage));
                else
                    _ = ((ProjectMemoryPage)ProjectMemoryFrame.Content).RefreshAsync();
                break;
        }
    }

    private async Task EnsureCodexConnectionControlsInitializedAsync()
    {
        if (_codexConnectionControlsInitializationTask is null)
            _codexConnectionControlsInitializationTask = InitializeCodexConnectionControlsAsync();

        try
        {
            await _codexConnectionControlsInitializationTask;
        }
        catch
        {
            _codexConnectionControlsInitializationTask = null;
            throw;
        }
    }

    private async Task InitializeCodexConnectionControlsAsync()
    {
        if (!_codexConnectionControlsInitialized)
        {
            // A sidebar action needs the controls without navigating to Connections.
            ConnectionsSectionState.EnsureLoaded();
            InitializeCodexConnectionControls();
            _codexQuotaProtectionSaveTimer.Tick += CodexQuotaProtectionSaveTimer_Tick;
            _codexConnectionControlsInitialized = true;
            await LoadCodexNativeContextAsync();
        }

        if (!_codexSubagentSettingsInitialized)
        {
            await InitializeCodexSubagentSettingsAsync();
            _codexSubagentSettingsInitialized = true;
        }
    }

    private async Task LoadSettingsControlsAsync()
    {
        _updatingDetailedLogging = true;
        _updatingWindowSettings = true;
        try
        {
            var detailedLogging = await _repository.GetAppSettingAsync("DetailedRequestLogging");
            DetailedLoggingSwitch.IsOn = string.Equals(detailedLogging, "true", StringComparison.OrdinalIgnoreCase);
            var closeToTray = await _repository.GetAppSettingAsync("CloseToTray");
            var closeToTrayEnabled = !string.Equals(closeToTray, "false", StringComparison.OrdinalIgnoreCase);
            CloseToTraySwitch.IsOn = closeToTrayEnabled;
            App.CloseToTrayEnabled = closeToTrayEnabled;
            var autoStart = await _repository.GetAppSettingAsync("AutoStart");
            var autoStartEnabled = string.Equals(autoStart, "true", StringComparison.OrdinalIgnoreCase);
            var autoStartSilent = await _repository.GetAppSettingAsync("AutoStartSilent");
            var autoStartSilentEnabled = string.Equals(autoStartSilent, "true", StringComparison.OrdinalIgnoreCase);
            AutoStartSwitch.IsOn = autoStartEnabled;
            AutoStartSilentSwitch.IsOn = autoStartSilentEnabled;
            AutoStartSilentSwitch.IsEnabled = autoStartEnabled;
            if (autoStartEnabled)
                App.SetAutoStart(true, autoStartSilentEnabled);

            await LoadSidebarMinimumWidthAsync();
            var boundsJson = await _repository.GetAppSettingAsync("Inspiration.WindowBounds");
            if (!string.IsNullOrWhiteSpace(boundsJson))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(boundsJson);
                    if (doc.RootElement.TryGetProperty("Width", out var width) && width.TryGetInt32(out var widthValue))
                        SidebarWidthBox.Value = Math.Clamp(widthValue, SidebarWindowLayout.MinimumWidthDip, SidebarWindowLayout.MaximumWidthDip);
                    if (doc.RootElement.TryGetProperty("Height", out var height) && height.TryGetInt32(out var heightValue))
                        SidebarHeightBox.Value = Math.Clamp(heightValue, SidebarWindowLayout.MinimumHeightDip, SidebarWindowLayout.MaximumHeightDip);
                }
                catch (System.Text.Json.JsonException) { }
            }
        }
        finally
        {
            _updatingDetailedLogging = false;
            _updatingWindowSettings = false;
        }
    }

    private void SearchTabs_Loaded(object sender, RoutedEventArgs e)
    {
        SearchTabs.SelectedItem ??= SearchTabs.Items[0];
        UpdateSearchSubview();
        RefreshSearchSummary();
    }

    private void SearchTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.IsLoaded && sender.SelectedItem is not null)
            UpdateSearchSubview();
    }

    private void UpdateSearchSubview()
    {
        var access = SearchTabs.SelectedItem?.Tag is "access";
        SearchSourcesPanel.Visibility = access ? Visibility.Collapsed : Visibility.Visible;
        SearchAccessPanel.Visibility = access ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshSearchSummary()
    {
        if (!SearchSectionState.IsLoaded) return;

        var count = _searchProviderCards.Count;
        var enabled = _searchProviderCards.Count(card => card.IsEnabled);
        SearchSourceCountText.Text = count == 0 ? "搜索源" : $"已启用 {enabled} / {count} 个搜索源";
        SearchEmptyCard.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchProvidersListView.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchStrategyHint.Text = (SearchStrategyComboBox.SelectedItem as ComboBoxItem)?.Tag switch
        {
            "QuotaRollover" => "按优先级使用搜索源，额度用完后换下一个。",
            "WeightedRandom" => "权重越大，搜索源被选中的机会越多。",
            "CostFirst" => "优先使用单次费用较低的搜索源，未填写费用按免费处理。",
            "RaceSpeed" => "同时请求多个搜索源，采用先成功的结果。一次搜索可能消耗多份额度。",
            _ => "优先级数字越小越先使用。请求失败时，尝试下一个搜索源。"
        };
    }

    private void SearchProviderRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid row || row.Children.Count < 2 || row.Children[1] is not Grid actions) return;
        var compact = e.NewSize.Width < 560;
        if (Grid.GetRow(actions) == (compact ? 1 : 0)) return;
        Grid.SetColumn(actions, compact ? 0 : 1);
        Grid.SetRow(actions, compact ? 1 : 0);
        actions.Margin = compact ? new Thickness(0, 10, 0, 0) : new Thickness(16, 0, 0, 0);
    }

    private async Task LoadSearchControlsAsync()
    {
        _updatingSearchProxySwitch = true;
        try
        {
            var enabled = await _repository.GetAppSettingAsync("Search.Enabled");
            SearchProxySwitch.IsOn = !string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            _updatingSearchProxySwitch = false;
        }

        _updatingSearchStrategy = true;
        try
        {
            var strategy = await _repository.GetAppSettingAsync("Search.Strategy");
            SearchStrategyComboBox.SelectedIndex = strategy switch
            {
                "QuotaRollover" => 1,
                "WeightedRandom" => 2,
                "CostFirst" => 3,
                "RaceSpeed" => 4,
                _ => 0
            };
        }
        finally
        {
            _updatingSearchStrategy = false;
            RefreshSearchSummary();
        }
    }

    // ---------- 侧边导航拖动排序（v0.8.9；v0.8.12 改编程式启动） ----------

    private const string NavOrderSettingKey = "Nav.ItemOrder";
    private readonly NavigationViewItem[] _defaultMainNavigationItems;
    private readonly SemaphoreSlim _navOrderWriteGate = new(1, 1);
    private bool _resettingMainNavigationOrder;
    private NavigationViewItem? _draggingNavItem;
    private NavigationViewItem? _navPressItem;
    private Windows.Foundation.Point _navPressPosition;
    private bool _navDragStarted;
    private int? _navPreviewIndex;
    private readonly ReorderPreviewAnimator _navPreview = new();

    // NavigationView 内部容器会吞掉 CanDrag 的拖拽手势（v0.8.9~0.8.11 实测拖不动），
    // 这里手动检测按下后的位移阈值，再通过 StartDragAsync 编程式启动 OLE 拖拽；
    // 后续 DragStarting/DragOver/Drop 逻辑保持不变。
    private void NavItem_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not NavigationViewItem item)
        {
            return;
        }

        var point = e.GetCurrentPoint(item);
        if (point.Properties.IsLeftButtonPressed)
        {
            _navPressItem = item;
            _navPressPosition = point.Position;
            _navDragStarted = false;
        }
    }

    private void NavItem_PointerMoved(object sender, PointerRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_navDragStarted ||
            sender is not NavigationViewItem item ||
            !ReferenceEquals(item, _navPressItem) ||
            !e.GetCurrentPoint(item).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var position = e.GetCurrentPoint(item).Position;
        var dx = position.X - _navPressPosition.X;
        var dy = position.Y - _navPressPosition.Y;
        if ((dx * dx) + (dy * dy) < 64) // 8px 拖动阈值，避免误触
        {
            return;
        }

        _navDragStarted = true;
        try
        {
            await item.StartDragAsync(e.GetCurrentPoint(item));
        }
        catch (Exception exception)
        {
            // 启动失败只影响本次拖拽，不干扰点击导航。
            System.Diagnostics.Debug.WriteLine($"导航拖拽启动失败: {exception.Message}");
        }
        finally
        {
            ClearNavDragPreview();
            _draggingNavItem = null;
            _navPressItem = null;
            _navDragStarted = false;
        }
    }, nameof(NavItem_PointerMoved), ShowAsyncEventFailure);

    private void NavItem_DragStarting(object sender, DragStartingEventArgs e)
    {
        if (sender is NavigationViewItem item)
        {
            _draggingNavItem = item;
            e.Data.SetText(item.Tag?.ToString() ?? string.Empty);
            e.AllowedOperations = DataPackageOperation.Move;
        }
    }

    private void NavItem_DragOver(object sender, DragEventArgs e)
    {
        if (_draggingNavItem is not { } dragged)
            return;
        var items = RootNavView.MenuItems;
        var from = items.IndexOf(dragged);
        var point = e.GetPosition(RootNavView);
        var insertion = 0;
        var found = false;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not NavigationViewItem item || item.ActualHeight <= 0) continue;
            var origin = item.TransformToVisual(RootNavView).TransformPoint(new Windows.Foundation.Point(0, 0));
            origin.Y -= _navPreview.CurrentOffset(item);
            if (point.X < origin.X || point.X > origin.X + item.ActualWidth) continue;
            if (point.Y >= origin.Y && point.Y <= origin.Y + item.ActualHeight) found = true;
            if (point.Y >= origin.Y + item.ActualHeight / 2) insertion = i + 1;
        }
        if (!found || from < 0)
        {
            ClearNavDragPreview();
            return;
        }
        var to = Math.Clamp(insertion > from ? insertion - 1 : insertion, 0, items.Count - 1);
        e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;
        _navPreviewIndex = to;
        dragged.Opacity = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not NavigationViewItem item || ReferenceEquals(item, dragged))
                continue;
            var offset = RacePoolDragRules.PreviewOffset(from, to, i, dragged.ActualHeight);
            _navPreview.SetOffset(item, offset);
        }
    }

    private void ClearNavDragPreview()
    {
        _navPreview.Restore();
        if (_draggingNavItem is { } dragged) dragged.Opacity = 1;
        _navPreviewIndex = null;
    }

    private void NavItem_Drop(object sender, DragEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_draggingNavItem is not { } dragged || _navPreviewIndex is not { } toIndex)
            return;
        var items = RootNavView.MenuItems;
        var fromIndex = items.IndexOf(dragged);
        if (fromIndex < 0 || toIndex < 0 || toIndex >= items.Count)
            return;
        e.Handled = true;
        ClearNavDragPreview();
        _draggingNavItem = null;
        await MoveNavItemAsync(dragged, toIndex, restoreKeyboardFocus: false);
    }, nameof(NavItem_Drop), ShowAsyncEventFailure);

    private void InitializeNavReorderMenus()
    {
        foreach (var item in RootNavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (!item.CanDrag || item.ContextFlyout is not null) continue;
            var moveUp = new MenuFlyoutItem { Text = "上移" };
            var moveDown = new MenuFlyoutItem { Text = "下移" };
            var menu = new MenuFlyout();
            menu.Items.Add(moveUp);
            menu.Items.Add(moveDown);
            menu.Opening += (_, _) =>
            {
                moveUp.Text = LanguagePreference.Text.Up;
                moveDown.Text = LanguagePreference.Text.Down;
                AutomationProperties.SetName(moveUp, $"{moveUp.Text} {item.Content}");
                AutomationProperties.SetName(moveDown, $"{moveDown.Text} {item.Content}");
                var index = RootNavView.MenuItems.IndexOf(item);
                moveUp.IsEnabled = index > 0;
                moveDown.IsEnabled = index >= 0 && index < RootNavView.MenuItems.Count - 1;
            };
            moveUp.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
                () => MoveNavItemAsync(item, RootNavView.MenuItems.IndexOf(item) - 1, restoreKeyboardFocus: true),
                "NavigationMoveUp", ShowAsyncEventFailure);
            moveDown.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(
                () => MoveNavItemAsync(item, RootNavView.MenuItems.IndexOf(item) + 1, restoreKeyboardFocus: true),
                "NavigationMoveDown", ShowAsyncEventFailure);
            item.ContextFlyout = menu;
        }
    }

    private async Task MoveNavItemAsync(NavigationViewItem item, int toIndex, bool restoreKeyboardFocus)
    {
        if (_resettingMainNavigationOrder) return;
        var items = RootNavView.MenuItems;
        var fromIndex = items.IndexOf(item);
        if (fromIndex < 0 || toIndex < 0 || toIndex >= items.Count || fromIndex == toIndex)
            return;
        var selected = RootNavView.SelectedItem;
        items.RemoveAt(fromIndex);
        items.Insert(toIndex, item);
        if (selected is not null && items.Contains(selected)) RootNavView.SelectedItem = selected;
        if (restoreKeyboardFocus) item.Focus(FocusState.Keyboard);
        try
        {
            await SaveNavOrderAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("导航排序未保存", "排序已生效但保存失败，重启后会恢复原顺序。", exception);
        }
    }

    private async Task SaveNavOrderAsync()
    {
        var tags = RootNavView.MenuItems
            .OfType<NavigationViewItem>()
            .Select(static item => item.Tag?.ToString() ?? string.Empty);
        await PersistMainNavigationOrderAsync(string.Join("|", tags));
    }

    private async Task PersistMainNavigationOrderAsync(string order)
    {
        await _navOrderWriteGate.WaitAsync();
        try { await _repository.SetAppSettingAsync(NavOrderSettingKey, order); }
        finally { _navOrderWriteGate.Release(); }
    }

    private void ResetMainNavigationOrder_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Button button || _resettingMainNavigationOrder) return;
        var items = RootNavView.MenuItems;
        var restored = _defaultMainNavigationItems.Where(items.Contains)
            .Cast<object>().Concat(items.Except(_defaultMainNavigationItems.Cast<object>())).ToArray();
        _resettingMainNavigationOrder = true;
        button.IsEnabled = false;
        if (ResetMainNavigationOrderStatus is { } existingStatus) existingStatus.Visibility = Visibility.Collapsed;
        try
        {
            // An empty setting follows the application's default even after a future upgrade.
            await PersistMainNavigationOrderAsync(string.Empty);
            if (!items.SequenceEqual(restored))
            {
                var selected = RootNavView.SelectedItem;
                var wasRestoring = _restoringProviderNavigationSelection;
                _restoringProviderNavigationSelection = true;
                try
                {
                    items.Clear();
                    foreach (var item in restored) items.Add(item);
                    if (selected is not null && items.Contains(selected)) RootNavView.SelectedItem = selected;
                }
                finally { _restoringProviderNavigationSelection = wasRestoring; }
            }

            ResetMainNavigationOrderStatus.Text = "已恢复默认顺序";
            ResetMainNavigationOrderStatus.Visibility = Visibility.Visible;
        }
        finally
        {
            button.IsEnabled = true;
            _resettingMainNavigationOrder = false;
        }
    }, nameof(ResetMainNavigationOrder_Click), ShowAsyncEventFailure);

    private async Task RestoreNavOrderAsync()
    {
        try
        {
            var saved = await _repository.GetAppSettingAsync(NavOrderSettingKey);
            if (string.IsNullOrWhiteSpace(saved))
            {
                return;
            }

            var items = RootNavView.MenuItems;
            var byTag = items.OfType<NavigationViewItem>()
                .GroupBy(static item => item.Tag?.ToString() ?? string.Empty)
                .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
            if (byTag.Count != items.Count || byTag.ContainsKey(string.Empty))
                return;

            var defaultTags = _defaultMainNavigationItems
                .Select(static item => item.Tag!.ToString()!)
                .ToArray();
            var restoredTags = MainNavigationOrder.Resolve(saved, defaultTags);
            if (!restoredTags.SequenceEqual(defaultTags, StringComparer.Ordinal))
            {
                var selected = RootNavView.SelectedItem as NavigationViewItem;
                items.Clear();
                foreach (var tag in restoredTags)
                    items.Add(byTag[tag]);

                if (selected is not null && items.Contains(selected))
                    RootNavView.SelectedItem = selected;
            }

            var persistedOrder = string.Join("|", restoredTags);
            if (!string.Equals(saved, persistedOrder, StringComparison.Ordinal))
                await PersistMainNavigationOrderAsync(persistedOrder);
        }
        catch (Exception)
        {
            // 首次启动/DB 未就绪时保持默认顺序即可，不打断页面加载。
        }
    }

    private void RefreshLogsButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await LoadLogsAsync();
    }, nameof(RefreshLogsButton_Click), ShowAsyncEventFailure);

    private async Task ReloadAsync()
    {
        var component = "Configuration.ReadSnapshot";
        try
        {
            await _repository.InitializeAsync();
            var snapshot = await _repository.LoadAsync();
            component = "Configuration.RefreshProviderCards";
            _snapshot = snapshot;
            ((App)Application.Current).AgentProgressOAuthCatalog.RetainOnly(snapshot.Providers
                .Where(static provider => provider is { Enabled: true, Kind: ProviderKind.CodexOAuth })
                .Select(static provider => provider.Id));
            var namesByProviderId = snapshot.Providers.ToDictionary(
                static provider => provider.Id,
                static provider => provider.Name,
                StringComparer.OrdinalIgnoreCase);
            var modelNamesById = snapshot.ProviderModels.ToDictionary(
                static model => model.Id,
                static model => model.DisplayName,
                StringComparer.OrdinalIgnoreCase);
            Providers.Clear();
            foreach (var provider in snapshot.Providers.Where(static provider => !IsRetiredSenseNovaBuiltIn(provider)))
            {
                var providerCredentials = snapshot.ProviderCredentials?.Where(credential =>
                    string.Equals(credential.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
                Providers.Add(new ProviderCard(
                    provider,
                    hasConfiguredApiKey: HasConfiguredApiKey(provider),
                    providerCredentialCount: providerCredentials.Length,
                    enabledProviderCredentialCount: providerCredentials.Count(static credential => credential.Enabled)));
            }

            ApplyProviderCardOrder(await _repository.GetAppSettingAsync(SqliteGatewayConfigurationRepository.ProviderCardOrderSettingKey));
            _modelNameBeautificationEnabled = ModelNameBeautificationSettings.Parse(
                await _repository.GetAppSettingAsync(ModelNameBeautificationSettings.SettingKey));
            _modelNameBeautificationLoaded = true;

            // 若当前停留在供应商详情页，同步刷新编辑表单与模型列表。
            if (_currentProvider is not null)
            {
                _currentProvider = snapshot.Providers.FirstOrDefault(candidate => candidate.Id == _currentProvider.Id);
                if (_currentProvider is null) ClearProviderEditSelection();
            }

            ReloadModelCards(snapshot, namesByProviderId, modelNamesById);
            component = "Configuration.RefreshCodexSubagents";
            await RefreshCodexSubagentModelListIfLoadedAsync();

            component = "Configuration.RefreshRoutesAndKeys";
            RacePools.Clear();
            foreach (var exposedModel in snapshot.ExposedModels.OrderBy(static model => model.SortOrder))
            {
                if (!string.Equals(exposedModel.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    continue; // 旧版 Direct 映射不再展示（供应商模型天然公开）。
                }

                if (GetPool(snapshot, exposedModel.RacePoolId) is { } pool)
                    RacePools.Add(new RacePoolCard(exposedModel, pool, snapshot));
            }

            // The collection is prepared at startup; the controls are created on first navigation.
            if (_racePoolSectionInitialized)
            {
                RacePoolEmptyHint.Visibility = RacePools.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                RacePoolViewControl.SetItems(RacePools);
            }

            LocalApiKeys.Clear();
            foreach (var key in snapshot.LocalApiKeys)
            {
                LocalApiKeys.Add(new LocalApiKeyCard(key));
            }

            if (SettingsSectionState.IsLoaded)
            {
                component = "Configuration.RefreshSettings";
                _updatingDetailedLogging = true;
                try
                {
                    var detailedLogging = await _repository.GetAppSettingAsync("DetailedRequestLogging");
                    DetailedLoggingSwitch.IsOn = string.Equals(detailedLogging, "true", StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    _updatingDetailedLogging = false;
                }
                await LoadDiagnosticsAsync();
                await LoadWebDavSyncAsync();
            }

            if (ConnectionsSectionState.IsLoaded)
            {
                component = "Configuration.RefreshConnections";
                await LoadCodexConnectionModeSettingAsync();
                await LoadCodexQuotaProtectionSettingAsync();
            }

            // 设置：关闭最小化到托盘 + 开机自启动。
            component = "Configuration.RefreshWindowSettings";
            _updatingWindowSettings = true;
            try
            {
                var closeToTray = await _repository.GetAppSettingAsync("CloseToTray");
                var closeToTrayEnabled = !string.Equals(closeToTray, "false", StringComparison.OrdinalIgnoreCase);
                App.CloseToTrayEnabled = closeToTrayEnabled;
                var autoStart = await _repository.GetAppSettingAsync("AutoStart");
                var autoStartEnabled = string.Equals(autoStart, "true", StringComparison.OrdinalIgnoreCase);
                var autoStartSilent = await _repository.GetAppSettingAsync("AutoStartSilent");
                var autoStartSilentEnabled = string.Equals(autoStartSilent, "true", StringComparison.OrdinalIgnoreCase);
                if (SettingsSectionState.IsLoaded)
                {
                    CloseToTraySwitch.IsOn = closeToTrayEnabled;
                    AutoStartSwitch.IsOn = autoStartEnabled;
                    AutoStartSilentSwitch.IsOn = autoStartSilentEnabled;
                    AutoStartSilentSwitch.IsEnabled = autoStartEnabled;
                }
                if (autoStartEnabled)
                {
                    // 自愈迁移：v0.8.8 起 exe 改名为 LLMGateway.exe，旧 Run 键值仍指向
                    // LLMGateway.App.exe（已随发布清理删除）。重写为当前 exe 路径与静默参数，
                    // 失败仅记录不阻断启动（用户下次切换开关时可再修复）。
                    App.SetAutoStart(true, autoStartSilentEnabled);
                }

                if (SettingsSectionState.IsLoaded)
                {
                    await LoadSidebarMinimumWidthAsync();
                    var boundsJson = await _repository.GetAppSettingAsync("Inspiration.WindowBounds");
                    if (!string.IsNullOrWhiteSpace(boundsJson))
                    {
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(boundsJson);
                            if (doc.RootElement.TryGetProperty("Width", out var wProp) && wProp.TryGetInt32(out var wVal))
                                SidebarWidthBox.Value = Math.Clamp(wVal, SidebarWindowLayout.MinimumWidthDip, SidebarWindowLayout.MaximumWidthDip);
                            if (doc.RootElement.TryGetProperty("Height", out var hProp) && hProp.TryGetInt32(out var hVal))
                                SidebarHeightBox.Value = Math.Clamp(hVal, SidebarWindowLayout.MinimumHeightDip, SidebarWindowLayout.MaximumHeightDip);
                        }
                        catch { }
                    }
                }
            }
            finally
            {
                _updatingWindowSettings = false;
            }

            await LoadSidebarQuotaVisibilityAsync();

            if (ConnectionsSectionState.IsLoaded)
            {
                component = "Configuration.RefreshMicrosoftToDo";
                await LoadMicrosoftToDoSettingsAsync();
            }

            // 连接页“MCP管理”：MCP 总开关回填（默认开，显式 false 才关）。
            if (ConnectionsSectionState.IsLoaded)
            {
                component = "Configuration.RefreshMcp";
                await LoadMcpEnabledAsync();
            }

            // 搜索中转：加载已配置上游搜索源与配额
            component = "Configuration.RefreshSearch";
            _searchProviderCards.Clear();
            var quotaMap = (snapshot.SearchQuotas ?? []).ToDictionary(static q => q.ProviderId, StringComparer.OrdinalIgnoreCase);
            if (snapshot.SearchProviders is { Count: > 0 } searchProviders)
            {
                foreach (var sp in searchProviders)
                {
                    quotaMap.TryGetValue(sp.Id, out var sq);
                    _searchProviderCards.Add(new SearchProviderCard(sp, sq));
                }
            }

            if (SearchSectionState.IsLoaded)
                await LoadSearchControlsAsync();
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception, component);
            if (exception is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 })
                await ShowMessageAsync("暂时无法读取配置", "配置数据库正忙，请稍后重试。", null);
            else if (component == "Configuration.ReadSnapshot")
                await ShowMessageAsync("无法加载配置", "读取配置失败，请检查数据目录权限后重试。错误已记录到应用日志。", null);
            else
                await ShowMessageAsync("配置页面未能刷新", "已读取配置，但页面未能完整更新。请重新打开该页面。错误已记录到应用日志。", null);
        }
    }

    private async Task<SidebarQuotaVisibilitySettings> ReadSidebarQuotaVisibilityAsync()
    {
        var values = await _repository.GetAppSettingsAsync(
            [SidebarQuotaVisibilitySettings.OpenAiOAuthSettingKey, SidebarQuotaVisibilitySettings.GoogleOAuthSettingKey]);
        return SidebarQuotaVisibilitySettings.FromStoredValues(
            values[SidebarQuotaVisibilitySettings.OpenAiOAuthSettingKey],
            values[SidebarQuotaVisibilitySettings.GoogleOAuthSettingKey]);
    }

    private void ApplySidebarQuotaVisibilityControls(SidebarQuotaVisibilitySettings visibility)
    {
        if (!SettingsSectionState.IsLoaded) return;
        _applyingSidebarQuotaVisibilityControls = true;
        try
        {
            SidebarOpenAiQuotaVisibilitySwitch.IsOn = visibility.ShowOpenAiOAuth;
            SidebarGoogleQuotaVisibilitySwitch.IsOn = visibility.ShowGoogleOAuth;
        }
        finally { _applyingSidebarQuotaVisibilityControls = false; }
    }

    private void RefreshOpenSidebarQuotaVisibility(SidebarQuotaVisibilitySettings visibility)
    {
        if (Application.Current is not App app) return;
        // Rendering must not hold the settings lock or prevent subsequent writes.
        _ = UiAsyncEventGuard.RunSafeAsync(
            () => app.ApplySidebarQuotaVisibilityIfOpenAsync(visibility),
            nameof(RefreshOpenSidebarQuotaVisibility), ShowAsyncEventFailure);
    }

    private async Task LoadSidebarQuotaVisibilityAsync()
    {
        var revision = _sidebarQuotaVisibilityRevision;
        await _sidebarQuotaVisibilityLock.WaitAsync();
        try
        {
            var visibility = await ReadSidebarQuotaVisibilityAsync();
            if (!SidebarQuotaRefreshRules.ShouldApplyLoadedVisibility(
                    revision, _sidebarQuotaVisibilityRevision, _sidebarQuotaVisibilitySaveRunning))
                return;

            var changed = _lastSavedSidebarQuotaVisibility != visibility;
            _lastSavedSidebarQuotaVisibility = visibility;
            ApplySidebarQuotaVisibilityControls(visibility);
            if (changed) RefreshOpenSidebarQuotaVisibility(visibility);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
        finally { _sidebarQuotaVisibilityLock.Release(); }
    }

    private static void PopulateDefaultEffort(ComboBox combo, ReasoningEffort? selected)
    {
        if (combo.Items.Count == 0)
        {
            combo.Items.Add(new ComboBoxItem { Content = "不指定" });
            foreach (var (effort, label) in ReasoningEffortLabels)
                combo.Items.Add(new ComboBoxItem { Content = label, Tag = effort.ToString() });
        }
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
            item.Tag is string tag && ReasoningDefaults.Parse(tag) == selected) ?? combo.Items[0];
    }

    private Task LoadDefaultEffortAsync(ComboBox combo, string key) => UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        // A pending read or save already owns this control. Don't overwrite its selection on re-entry.
        if (!combo.IsEnabled) return;
        combo.IsEnabled = false;
        try
        {
            if (combo.Items.Count == 0) PopulateDefaultEffort(combo, null);
            PopulateDefaultEffort(combo, ReasoningDefaults.Parse(await _repository.GetAppSettingAsync(key)));
        }
        finally
        {
            combo.IsEnabled = true;
        }
    }, nameof(LoadDefaultEffortAsync), ShowAsyncEventFailure);

    private static ReasoningEffort? ReadDefaultEffort(ComboBox combo)
        => ReasoningDefaults.Parse((combo.SelectedItem as ComboBoxItem)?.Tag as string);

    private void DefaultEffortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not ComboBox { IsEnabled: true, SelectedItem: ComboBoxItem } combo) return;
        var vision = combo == VisionEffortCombo;
        var key = vision ? ReasoningDefaults.VisionSettingKey : ReasoningDefaults.ReviewSettingKey;
        combo.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync(key, ReadDefaultEffort(combo)?.ToString() ?? string.Empty);
        }
        catch (Exception exception)
        {
            combo.SelectedItem = e.RemovedItems.OfType<ComboBoxItem>().FirstOrDefault() ?? combo.Items[0];
            await ShowMessageAsync("未能保存设置", "默认推理等级未保存，请重试。", exception);
            return;
        }
        finally
        {
            combo.IsEnabled = true;
        }
        if (vision) await AfterSaveAsync();
    }, nameof(DefaultEffortCombo_SelectionChanged), ShowAsyncEventFailure);

    /// <summary>刷新识图候选；不可用的已保存值保留显示，不自动替换。</summary>
    private async Task RefreshVisionModelComboAsync()
    {
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            return;
        }

        _updatingVisionModel = true;
        try
        {
            VisionModelCombo.Items.Clear();
            VisionModelCombo.Items.Add(new VisionModelOption(string.Empty, "自动（第一个已启用的 Vision 模型）"));
            var catalog = BuildInternalModelCatalog(snapshot);
            var options = catalog.GetInternalModels()
                .Where(model => InternalModelPickerCatalog.CanSelectForVision(model, catalog))
                .Select(static model => new VisionModelOption(model.PublicModelId, model.PublicModelId))
                .OrderBy(static option => option.PublicModelId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var option in options)
                VisionModelCombo.Items.Add(option);

            var configured = await _repository.GetAppSettingAsync("Mcp.VisionModel");
            var resolvedId = string.IsNullOrWhiteSpace(configured)
                ? string.Empty
                : catalog.FindEnabledByPublicModelId(configured)?.PublicModelId ?? configured;
            var selected = VisionModelCombo.Items
                .OfType<VisionModelOption>()
                .FirstOrDefault(option => string.Equals(option.PublicModelId, resolvedId, StringComparison.OrdinalIgnoreCase));
            if (selected is null && !string.IsNullOrWhiteSpace(configured))
            {
                selected = new VisionModelOption(configured, configured + "（当前不可用）", false);
                VisionModelCombo.Items.Add(selected);
            }

            VisionModelCombo.SelectedItem = selected ?? VisionModelCombo.Items[0];

            if (options.Length == 0)
            {
                VisionModelHint.Text = "没有可用的识图模型。";
                VisionModelCombo.IsEnabled = !string.IsNullOrWhiteSpace(configured);
            }
            else
            {
                VisionModelHint.Text = selected is { IsAvailable: false } ? "当前设置的识图模型不可用，已保留原设置。" : $"可用识图模型：{options.Length} 个";
                VisionModelCombo.IsEnabled = true;
            }
        }
        finally
        {
            _updatingVisionModel = false;
        }
    }

    /// <summary>刷新语音输入 ASR 模型候选；仅允许选择已启用的 ASR 模型，不可用的已保存值保留显示。</summary>
    private async Task RefreshVoiceInputModelComboAsync()
    {
        await _voiceInputModelLoadLock.WaitAsync();
        _updatingVoiceInputModel = true;
        VoiceInputModelCombo.IsEnabled = false;
        try
        {
            var snapshot = _snapshot ?? await _repository.LoadAsync();
            var catalog = BuildInternalModelCatalog(snapshot);
            var options = InternalModelPickerCatalog.ListSpeechRecognitionOptions(snapshot, catalog);
            var configured = await _repository.GetAppSettingAsync(InternalModelPickerCatalog.VoiceInputModelSettingKey);
            var resolvedValue = string.IsNullOrWhiteSpace(configured)
                ? string.Empty
                : catalog.FindEnabledByPublicModelId(configured)?.PublicModelId ?? configured.Trim();

            VoiceInputModelCombo.Items.Clear();
            VoiceInputModelCombo.Items.Add(new AsrModelOption(string.Empty, "未选择"));
            foreach (var option in options)
                VoiceInputModelCombo.Items.Add(option);

            var selected = VoiceInputModelCombo.Items
                .OfType<AsrModelOption>()
                .FirstOrDefault(option => string.Equals(option.SettingValue, resolvedValue, StringComparison.OrdinalIgnoreCase));
            if (selected is null && !string.IsNullOrWhiteSpace(configured))
            {
                selected = new AsrModelOption(configured.Trim(), configured.Trim() + "（当前不可用）", IsAvailable: false);
                VoiceInputModelCombo.Items.Add(selected);
            }

            VoiceInputModelCombo.SelectedItem = selected ?? VoiceInputModelCombo.Items[0];

            if (options.Count == 0)
            {
                VoiceInputModelHint.Text = selected is { IsAvailable: false }
                    ? "当前设置的 ASR 模型不可用，已保留原设置。"
                    : "暂无可用的 ASR 模型。请在“供应商”添加并启用类型为“语音识别 (ASR)”的模型。";
                VoiceInputModelCombo.IsEnabled = !string.IsNullOrWhiteSpace(configured);
            }
            else
            {
                VoiceInputModelHint.Text = selected is { IsAvailable: false }
                    ? "当前设置的 ASR 模型不可用，已保留原设置。"
                    : $"可用 ASR 模型：{options.Count} 个";
                VoiceInputModelCombo.IsEnabled = true;
            }
        }
        finally
        {
            _updatingVoiceInputModel = false;
            _voiceInputModelLoadLock.Release();
        }
    }

    private void VoiceInputModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingVoiceInputModel || VoiceInputModelCombo.SelectedItem is not AsrModelOption option || !option.IsAvailable)
            return;

        await _voiceInputModelLoadLock.WaitAsync();
        _updatingVoiceInputModel = true;
        try
        {
            await _repository.SetAppSettingAsync(InternalModelPickerCatalog.VoiceInputModelSettingKey, option.SettingValue);
            VoiceInputModelHint.Text = string.IsNullOrWhiteSpace(option.SettingValue)
                ? "尚未选择语音输入 ASR 模型，请先选择后再使用语音输入。"
                : $"当前语音输入 ASR 模型：{option.DisplayText}";
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存设置", "语音输入模型选择未保存，请重试。", exception);
            try
            {
                var previous = await _repository.GetAppSettingAsync(InternalModelPickerCatalog.VoiceInputModelSettingKey) ?? string.Empty;
                VoiceInputModelCombo.SelectedItem = VoiceInputModelCombo.Items
                    .OfType<AsrModelOption>()
                    .FirstOrDefault(item => string.Equals(item.SettingValue, previous, StringComparison.OrdinalIgnoreCase))
                    ?? VoiceInputModelCombo.Items[0];
            }
            catch
            {
                // UI rollback best effort
            }
        }
        finally
        {
            _updatingVoiceInputModel = false;
            _voiceInputModelLoadLock.Release();
        }
    }, nameof(VoiceInputModelCombo_SelectionChanged), ShowAsyncEventFailure);

    private void VideoAnalysisSettingsButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            var originalValues = await _repository.GetAppSettingsAsync(VideoAnalysisSettings.SettingKeys);
            VideoAnalysisSettings settings;
            try { settings = VideoAnalysisSettings.Parse(originalValues); }
            catch (ArgumentException)
            {
                await ShowMessageAsync("视频配置损坏", "视频设置格式无效，无法读取，原设置未被修改。", null);
                return;
            }
            if (_snapshot is null) return;
            var catalog = BuildInternalModelCatalog(_snapshot);
            var editor = new VideoAnalysisSettingsDialog(settings, catalog, XamlRoot);
            var updated = await editor.ShowAsync();
            if (updated is null) return;
            if (!await _repository.TrySetAppSettingsAsync(originalValues, updated.ToAppSettings()))
            {
                await ShowMessageAsync("视频设置已变化", "视频设置已被其他操作修改，请重新打开后再保存。", null);
                return;
            }
            await AfterSaveAsync();
        }
        catch (Exception exception) { await ShowMessageAsync("未能保存视频设置", "请检查参数后重试。", exception); }
    }, nameof(VideoAnalysisSettingsButton_Click), ShowAsyncEventFailure);

    private async Task RefreshProjectMemoryEmbeddingModelComboAsync()
    {
        var snapshot = _snapshot;
        if (snapshot is null || ProjectMemoryEmbeddingModelCombo is null || ProjectMemoryEmbeddingModelHint is null)
            return;

        _updatingProjectMemoryEmbeddingModel = true;
        try
        {
            ProjectMemoryEmbeddingModelCombo.Items.Clear();
            ProjectMemoryEmbeddingModelCombo.Items.Add(new VisionModelOption(string.Empty, "自动（第一个可用的 Embedding 模型）"));

            var catalog = BuildInternalModelCatalog(snapshot);
            var options = catalog.GetInternalModels()
                .Where(model => !IsDecisionInternalModel(model, snapshot))
                .Where(model => IsAvailableInternalModel(model, snapshot))
                .Where(model => model.DirectMapping is { } mapping &&
                    catalog.FindById(mapping.ProviderModelId) is { } providerModel &&
                    catalog.FindProviderById(providerModel.ProviderId) is { } provider &&
                    ProjectContextPolicies.CanGenerateEmbeddings(model, providerModel, provider))
                .Select(static model => new VisionModelOption(model.PublicModelId, model.PublicModelId))
                .OrderBy(static option => option.PublicModelId, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var option in options)
                ProjectMemoryEmbeddingModelCombo.Items.Add(option);

            var configured = await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.ProjectMemoryEmbeddingModelSettingKey);
            var selected = ProjectMemoryEmbeddingModelCombo.Items
                .OfType<VisionModelOption>()
                .FirstOrDefault(option => string.Equals(option.PublicModelId, configured, StringComparison.OrdinalIgnoreCase));
            if (selected is null && !string.IsNullOrWhiteSpace(configured))
            {
                selected = new VisionModelOption(configured, configured + "（当前不可用）", false);
                ProjectMemoryEmbeddingModelCombo.Items.Add(selected);
            }

            ProjectMemoryEmbeddingModelCombo.SelectedItem = selected ?? ProjectMemoryEmbeddingModelCombo.Items[0];
            ProjectMemoryEmbeddingModelHint.Text = options.Length == 0
                ? "暂无可用向量模型。请在“供应商”添加支持 OpenAI Embeddings API 的模型，并将类型设为“向量”。"
                : selected is { IsAvailable: false }
                    ? "当前模型不可用。请重新选择；现有记忆仍支持关键词搜索。"
                    : $"共 {options.Length} 个可用模型；选择“自动”时使用首个。";
        }
        finally
        {
            _updatingProjectMemoryEmbeddingModel = false;
        }
    }

    private void VisionModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingVisionModel)
        {
            return;
        }

        try
        {
            var option = VisionModelCombo.SelectedItem as VisionModelOption;
            await _repository.SetAppSettingAsync("Mcp.VisionModel", option?.PublicModelId ?? string.Empty);
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存设置", "识图模型选择未保存，请重试。", exception);
        }
    }, nameof(VisionModelCombo_SelectionChanged), ShowAsyncEventFailure);

    private void ProjectMemoryEmbeddingModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingProjectMemoryEmbeddingModel)
            return;

        try
        {
            var option = ProjectMemoryEmbeddingModelCombo.SelectedItem as VisionModelOption;
            await _repository.SetAppSettingAsync(
                GatewayRuntimeConfiguration.ProjectMemoryEmbeddingModelSettingKey,
                option?.PublicModelId ?? string.Empty);
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("保存失败", "无法保存长期记忆的向量模型设置，请重试。", exception);
        }
    }, nameof(ProjectMemoryEmbeddingModelCombo_SelectionChanged), ShowAsyncEventFailure);

    private void ProjectMemoryManageButton_Click(object sender, RoutedEventArgs e)
    {
        RootNavView.SelectedItem = NavItemProjectMemory;
    }

    private async Task LoadMcpEnabledAsync()
    {
        if (_savingMcpEnabled) return;
        var version = ++_mcpEnabledVersion;
        var enabled = await _repository.GetAppSettingAsync("Mcp.Enabled");
        if (version != _mcpEnabledVersion || McpEnabledSwitch is null) return;
        SetMcpEnabledControl(!string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase));
    }

    private void SetMcpEnabledControl(bool enabled)
    {
        _updatingMcpEnabled = true;
        try { McpEnabledSwitch.IsOn = enabled; }
        finally { _updatingMcpEnabled = false; }
    }

    private void McpEnabledSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingMcpEnabled || _savingMcpEnabled) return;

        // Keep focus on the switch. Disabling it while saving scrolls the card to the next control.
        _savingMcpEnabled = true;
        _mcpEnabledVersion++;
        var saved = !McpEnabledSwitch.IsOn;
        try
        {
            while (saved != McpEnabledSwitch.IsOn)
            {
                var enabled = McpEnabledSwitch.IsOn;
                await _repository.SetAppSettingAsync("Mcp.Enabled", enabled ? "true" : "false");
                saved = enabled;
                RequestMcpRefresh(notify: true);
                if (!enabled && Application.Current is App app)
                    await app.StopProgressChecksForMcpUnavailableAsync();
            }
        }
        catch (Exception exception)
        {
            SetMcpEnabledControl(saved);
            await ShowMessageAsync("未能保存设置", "MCP Server 开关未保存，请重试。", exception);
        }
        finally
        {
            _savingMcpEnabled = false;
            SchedulePendingMcpRefresh();
        }
    }, nameof(McpEnabledSwitch_Toggled), ShowAsyncEventFailure);

    private void VisionModelCard_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not DependencyObject root || IsInsideInteractiveControl(e.OriginalSource as DependencyObject, root))
        {
            return;
        }
        // 点击「识图模型」卡片：先选一个 Local API Key，再用它生成 MCP 客户端配置（v0.8.3）。
        // 注意：点击内部控件（开关/下拉）不会冒泡 Tapped 到 Border（控件自身处理事件）。
        var selectedKey = await PickLocalApiKeyAsync();
        if (selectedKey is null)
        {
            // 取消或没有可用 Key（已提示）。
            return;
        }

        var json = BuildMcpConfigJson(selectedKey);
        // 用 TextBlock 展示（ContentDialog 内只读 TextBox 存在 Text 渲染 bug：只显示首字符）。
        var textBlock = new TextBlock
        {
            Text = json,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            LineHeight = 18
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "MCP 客户端配置（服务名：Image-Recognition）",
            PrimaryButtonText = "复制",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { MaxHeight = 420, Content = textBlock }
        };

        if (await GatewayDialog.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            var package = new DataPackage();
            package.SetText(json);
            Clipboard.SetContent(package);
        }
    }, nameof(VisionModelCard_Tapped), ShowAsyncEventFailure);

    /// <summary>弹出 Key 选择对话框（仅已启用 Key），返回选中 Key 的明文；取消或无 Key 返回 null。</summary>
    private async Task<string?> PickLocalApiKeyAsync()
    {
        var snapshot = _snapshot;
        var enabledKeys = snapshot?.LocalApiKeys.Where(static item => item.Enabled).ToArray() ?? [];
        if (enabledKeys.Length == 0)
        {
            await ShowMessageAsync("没有可用的 Local API Key", "请先在「API Key」页创建并启用一个 Local API Key，MCP 客户端才能连接。", null);
            return null;
        }

        // 逐个解析明文（缓存优先，DPAPI 密文可恢复；无法恢复的 Key 不提供选择）。
        var options = new List<(StoredLocalApiKey Key, string Raw)>();
        foreach (var key in enabledKeys)
        {
            if (TryGetRawLocalApiKey(key, out var raw))
            {
                options.Add((key, raw));
            }
        }

        if (options.Count == 0)
        {
            await ShowMessageAsync("没有可用的 Local API Key",
                "已启用的 Key 均无法读取（可能是旧版创建或加密失效）。请重新生成一个 Key。", null);
            return null;
        }

        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 320 };
        foreach (var (key, _) in options)
        {
            // 只显示 Key 名称（v0.8.5：不展示 Key 本身，避免截图/误读泄露）。
            combo.Items.Add(key.Name);
        }

        combo.SelectedIndex = 0;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "选择 MCP 客户端使用的 Local API Key",
            PrimaryButtonText = "下一步",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "该 Key 将写入下方生成的 MCP 配置中，用于客户端身份验证。", TextWrapping = TextWrapping.Wrap, Opacity = 0.68 },
                    combo
                }
            }
        };

        return await GatewayDialog.ShowAsync(dialog) == ContentDialogResult.Primary && combo.SelectedIndex >= 0
            ? options[combo.SelectedIndex].Raw
            : null;
    }

    /// <summary>用指定 Key 明文生成 MCP 客户端配置 JSON（服务名含连字符，用 Dictionary 构造）。</summary>
    private string BuildMcpConfigJson(string apiKey)
    {
        var port = ((App)Application.Current).GatewayPort;
        return ResolveMcpCatalog().GenerateConnectionJson(port, McpCredentialKind.LocalApiKey, apiKey);
    }

    /// <summary>取第一个已启用的 Local API Key 明文：会话缓存优先，否则解密 DPAPI 密文。</summary>
    private string? ResolveLocalApiKeyForDisplay()
    {
        foreach (var key in _snapshot?.LocalApiKeys.Where(static item => item.Enabled) ?? [])
        {
            if (TryGetRawLocalApiKey(key, out var rawKey))
            {
                return rawKey;
            }
        }

        return null;
    }

    private sealed class VisionModelOption(string publicModelId, string displayText, bool isAvailable = true)
    {
        public string PublicModelId { get; } = publicModelId;
        public bool IsAvailable { get; } = isAvailable;

        public override string ToString() => displayText;
    }

    private void ReloadModelCards(StoredGatewaySnapshot snapshot, IReadOnlyDictionary<string, string> namesByProviderId, IReadOnlyDictionary<string, string> modelNamesById)
    {
        ProviderModels.Clear();
        foreach (var providerModel in snapshot.ProviderModels)
        {
            if (_currentProviderId.Length > 0 && !string.Equals(providerModel.ProviderId, _currentProviderId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var providerKind = snapshot.Providers.FirstOrDefault(provider => provider.Id == providerModel.ProviderId)?.Kind
                ?? ProviderKind.OpenAiCompatibleApiKey;
            ProviderModels.Add(new ProviderModelCard(
                providerModel,
                namesByProviderId.GetValueOrDefault(providerModel.ProviderId, "已删除的供应商"),
                providerKind,
                ModelContextWindowTiers.ResolveStored(providerModel.ContextWindowTokens, providerKind)));
        }
        _basaltRefreshPendingCards?.Invoke();
    }

    private ModelTestService GetTestService()
    {
        if (_testService is null)
        {
            // 注入 usage ledger：测试请求计入统计（v0.8.3）。
            _testService = new ModelTestService(GetGatewayTestConcurrencyGate(), new SnapshotCredentialResolver(this),
                _usageLedger, _providerHttpClientResolver,
                credentialDispatchValidator: GetGatewayCredentialDispatchValidator());
        }

        return _testService;
    }

    private ModelTestService GetTestService(string? providerCredentialId)
    {
        if (string.IsNullOrWhiteSpace(providerCredentialId)) return GetTestService();
        return new ModelTestService(GetGatewayTestConcurrencyGate(),
            new SnapshotCredentialResolver(this, providerCredentialId), _usageLedger, _providerHttpClientResolver,
            providerCredentialId, GetGatewayCredentialDispatchValidator());
    }

    private static TestConcurrencyGate GetGatewayTestConcurrencyGate()
        => (Application.Current as App)?.GetEmbeddedGatewayServices()?.GetService<TestConcurrencyGate>()
           ?? new TestConcurrencyGate();

    private IProviderCredentialDispatchValidator GetGatewayCredentialDispatchValidator()
        => (Application.Current as App)?.GetEmbeddedGatewayServices()?.GetService<IProviderCredentialDispatchValidator>()
           ?? new StoredProviderCredentialDispatchValidator(_repository, _secretProtector);

    private async Task RefreshInspirationReviewModelComboAsync()
    {
        await _inspirationReviewModelLoadLock.WaitAsync();
        _updatingInspirationReviewModel = true;
        InspirationReviewModelCombo.IsEnabled = false;
        try
        {
            var configured = await _repository.GetAppSettingAsync("Inspiration.ReviewModel");
            var app = Application.Current as App;
            var snapshot = _snapshot ?? await _repository.LoadAsync();
            var modelIds = BuildInternalModelCatalog(snapshot)
                .GetInternalModels()
                .Where(model => !IsDecisionInternalModel(model, snapshot))
                .Where(model => IsAvailableInternalModel(model, snapshot))
                .Select(static model => model.PublicModelId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            InspirationReviewModelCombo.Items.Clear();
            foreach (var modelId in modelIds)
                InspirationReviewModelCombo.Items.Add(new ComboBoxItem { Content = modelId, Tag = modelId });
            var isAvailable = !string.IsNullOrWhiteSpace(configured) && modelIds.Contains(configured, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(configured) && !isAvailable)
                InspirationReviewModelCombo.Items.Insert(0, new ComboBoxItem { Content = configured + "（当前不可用）", Tag = configured, IsEnabled = false });

            if (string.IsNullOrWhiteSpace(configured))
                InspirationReviewModelCombo.Items.Insert(0, new ComboBoxItem { Content = "选择评审模型", IsEnabled = false });
            else
                InspirationReviewModelCombo.SelectedItem = InspirationReviewModelCombo.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), configured, StringComparison.OrdinalIgnoreCase));

            InspirationReviewModelCombo.IsEnabled = modelIds.Length > 0;
            InspirationReviewModelHint.Text = modelIds.Length == 0 ? "没有可用的模型。" : isAvailable ? $"可用模型：{modelIds.Length} 个" : "当前设置的模型不可用，已保留原设置。";
            app?.SetInspirationReviewModelState(configured, isAvailable);
        }
        finally
        {
            _updatingInspirationReviewModel = false;
            _inspirationReviewModelLoadLock.Release();
        }
    }

    private void InspirationReviewModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingInspirationReviewModel || InspirationReviewModelCombo.SelectedItem is not ComboBoxItem { Tag: string modelId })
            return;

        await _inspirationReviewModelLoadLock.WaitAsync();
        _updatingInspirationReviewModel = true;
        try
        {
            await _repository.SetAppSettingAsync("Inspiration.ReviewModel", modelId);
            InspirationReviewModelHint.Text = $"当前评审模型：{modelId}";
            (Application.Current as App)?.SetInspirationReviewModelState(modelId, isAvailable: true);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存设置", "灵感评审模型选择未保存，请重试。", exception);
            try
            {
                var previous = await _repository.GetAppSettingAsync("Inspiration.ReviewModel");
                InspirationReviewModelCombo.SelectedItem = InspirationReviewModelCombo.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), previous, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                // UI rollback best effort
            }
        }
        finally
        {
            _updatingInspirationReviewModel = false;
            _inspirationReviewModelLoadLock.Release();
        }
    }, nameof(InspirationReviewModelCombo_SelectionChanged), ShowAsyncEventFailure);

    private void PopulateInspirationPriorityEngineCombo(InspirationPriorityDecisionEngine selectedEngine)
    {
        InspirationPriorityEngineCombo.Items.Clear();
        InspirationPriorityEngineCombo.Items.Add(new ComboBoxItem { Content = "网关内部模型", Tag = "InternalModel" });
        InspirationPriorityEngineCombo.Items.Add(new ComboBoxItem { Content = "OpenAI Decisions", Tag = "OpenAiDecisions" });
        InspirationPriorityEngineCombo.Items.Add(new ComboBoxItem { Content = "TypeSafe System One / Jev", Tag = "TypeSafeSystemOne" });
        InspirationPriorityEngineCombo.Items.Add(new ComboBoxItem { Content = "System One 供应商模型", Tag = "BailianSystemOne" });

        var matched = InspirationPriorityEngineCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), selectedEngine.ToString(), StringComparison.Ordinal));
        InspirationPriorityEngineCombo.SelectedItem = matched ?? InspirationPriorityEngineCombo.Items[0];
        UpdateInspirationPriorityPanelsVisibility(selectedEngine);
    }

    private void UpdateInspirationPriorityPanelsVisibility(InspirationPriorityDecisionEngine engine)
    {
        var isInternal = engine == InspirationPriorityDecisionEngine.InternalModel;
        var isOpenAi = engine == InspirationPriorityDecisionEngine.OpenAiDecisions;
        var isTypeSafe = engine == InspirationPriorityDecisionEngine.TypeSafeSystemOne;
        var isBailian = engine == InspirationPriorityDecisionEngine.BailianSystemOne;

        InspirationPriorityInternalPanel.Visibility = isInternal ? Visibility.Visible : Visibility.Collapsed;
        InspirationPriorityOpenAiPanel.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        InspirationPriorityTypeSafePanel.Visibility = isTypeSafe ? Visibility.Visible : Visibility.Collapsed;
        InspirationPriorityBailianPanel.Visibility = isBailian ? Visibility.Visible : Visibility.Collapsed;
        InspirationPriorityNativePolicyPanel.Visibility = (isOpenAi || isTypeSafe || isBailian) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InspirationPriorityEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InspirationPriorityEngineCombo.SelectedItem is ComboBoxItem { Tag: string engineName } &&
            Enum.TryParse<InspirationPriorityDecisionEngine>(engineName, ignoreCase: false, out var engine))
        {
            UpdateInspirationPriorityPanelsVisibility(engine);
        }
    }

    private void ClearOpenAiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        _clearOpenAiDecisionKeyRequested = true;
        OpenAiDecisionKeyBox.Password = string.Empty;
        OpenAiKeyStatusText.Text = "将在保存时清除已保存的 OpenAI API Key。";
    }

    private void ClearTypeSafeKeyButton_Click(object sender, RoutedEventArgs e)
    {
        _clearTypeSafeDecisionKeyRequested = true;
        TypeSafeDecisionKeyBox.Password = string.Empty;
        TypeSafeKeyStatusText.Text = "将在保存时清除已保存的 TypeSafe API Key。";
    }

    private void PopulateInspirationPriorityInternalModelCombo(string? selectedModelId)
    {
        InspirationPriorityInternalModelCombo.Items.Clear();
        InspirationPriorityInternalModelCombo.Items.Add(new ComboBoxItem
        {
            Content = "跟随上方评审模型（默认）",
            Tag = string.Empty
        });

        var snapshot = _snapshot;
        if (snapshot is not null)
        {
            string[] modelIds = [];
            UiAsyncEventGuard.RunSafe(() => modelIds = BuildInternalModelCatalog(snapshot)
                .GetInternalModels()
                .Where(model => !IsDecisionInternalModel(model, snapshot))
                .Where(model => IsAvailableInternalModel(model, snapshot))
                .Select(static model => model.PublicModelId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray(), nameof(PopulateInspirationPriorityInternalModelCombo), ShowAsyncEventFailure);

            foreach (var id in modelIds)
            {
                InspirationPriorityInternalModelCombo.Items.Add(new ComboBoxItem
                {
                    Content = id,
                    Tag = id
                });
            }

            var isAvailable = !string.IsNullOrWhiteSpace(selectedModelId) &&
                              modelIds.Contains(selectedModelId, StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(selectedModelId) && !isAvailable)
            {
                InspirationPriorityInternalModelCombo.Items.Add(new ComboBoxItem
                {
                    Content = selectedModelId + "（当前不可用）",
                    Tag = selectedModelId,
                    IsEnabled = false
                });
            }
        }

        if (string.IsNullOrWhiteSpace(selectedModelId))
        {
            InspirationPriorityInternalModelCombo.SelectedIndex = 0;
        }
        else
        {
            var matched = InspirationPriorityInternalModelCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), selectedModelId, StringComparison.OrdinalIgnoreCase));
            InspirationPriorityInternalModelCombo.SelectedItem = matched ?? InspirationPriorityInternalModelCombo.Items[0];
        }
    }

    private void PopulateInspirationPriorityBailianModelCombo(string? selectedModelId)
    {
        InspirationPriorityBailianModelCombo.Items.Clear();
        var snapshot = _snapshot;
        var models = snapshot is null ? [] : GetConfiguredBailianModels(snapshot);
        foreach (var model in models)
        {
            var providerName = snapshot!.Providers.First(provider =>
                string.Equals(provider.Id, model.ProviderId, StringComparison.OrdinalIgnoreCase)).Name;
            InspirationPriorityBailianModelCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{providerName} · {model.DisplayName} ({model.UpstreamModelId})",
                Tag = model.Id
            });
        }

        if (!string.IsNullOrWhiteSpace(selectedModelId) &&
            !models.Any(model => string.Equals(model.Id, selectedModelId, StringComparison.OrdinalIgnoreCase)))
        {
            var stale = snapshot?.ProviderModels.FirstOrDefault(model =>
                string.Equals(model.Id, selectedModelId, StringComparison.OrdinalIgnoreCase));
            var staleProvider = stale is null ? null : snapshot?.Providers.FirstOrDefault(provider =>
                string.Equals(provider.Id, stale.ProviderId, StringComparison.OrdinalIgnoreCase));
            InspirationPriorityBailianModelCombo.Items.Add(new ComboBoxItem
            {
                Content = stale is null
                ? "之前选择的 System One 模型（当前不可用）"
                    : $"{staleProvider?.Name ?? "System One 供应商"} · {stale.DisplayName}（当前不可用）",
                Tag = selectedModelId,
                IsEnabled = false
            });
        }

        if (InspirationPriorityBailianModelCombo.Items.Count == 0)
        {
            InspirationPriorityBailianModelCombo.Items.Add(new ComboBoxItem
            {
                Content = "没有可用模型，请先在供应商中添加 System One 模型",
                IsEnabled = false
            });
        }

        if (string.IsNullOrWhiteSpace(selectedModelId))
        {
            InspirationPriorityBailianModelCombo.SelectedIndex = models.Length == 0 ? 0 : -1;
        }
        else
        {
            InspirationPriorityBailianModelCombo.SelectedItem = InspirationPriorityBailianModelCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), selectedModelId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static StoredProviderModel[] GetConfiguredBailianModels(StoredGatewaySnapshot snapshot)
    {
        var providers = snapshot.Providers.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        return snapshot.ProviderModels
            .Where(model => model.Enabled && providers.TryGetValue(model.ProviderId, out var provider) &&
                provider.Enabled && provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
                ((model.Protocol ?? provider.Protocol) switch
                {
                    UpstreamProtocol.SystemOne => DecisionModelProtocolPolicy.IsExplicitSystemOneEndpoint(provider.BaseUrl),
                    UpstreamProtocol.CompatibleSystemOne => DecisionModelProtocolPolicy.TryResolveSystemOneEndpoint(provider.BaseUrl, allowVersionBase: true, out _),
                    _ => false
                }))
            .OrderBy(model => providers[model.ProviderId].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static model => model.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsDecisionInternalModel(ExposedModel exposed, StoredGatewaySnapshot snapshot)
    {
        bool IsDecision(string modelId) => snapshot.ProviderModels.FirstOrDefault(candidate => candidate.Id == modelId) is { } model &&
            (DecisionModelProtocolPolicy.IsDecisionModel(
                 GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson), model.PrimaryModelType) ||
             DecisionModelProtocolPolicy.IsSupported(model.Protocol ??
                 snapshot.Providers.FirstOrDefault(provider => provider.Id == model.ProviderId)?.Protocol ??
                 UpstreamProtocol.ChatCompletions));

        if (exposed.DirectMapping is { } direct)
            return IsDecision(direct.ProviderModelId);
        var members = exposed.RaceConfig?.Members.Where(static member => member.IsEnabled).ToArray();
        return members is { Length: > 0 } && members.All(member => IsDecision(member.ProviderModelId));
    }

    private async Task LoadInspirationPrioritySettingsAsync()
    {
        try
        {
            var json = await _repository.GetAppSettingAsync(InspirationPriorityDecisionSettings.SettingKey);
            InspirationPriorityDecisionSettings settings;
            try
            {
                settings = string.IsNullOrWhiteSpace(json)
                    ? InspirationPriorityDecisionSettings.Default
                    : JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(json)
                      ?? InspirationPriorityDecisionSettings.Default;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("保存的优先级设置 JSON 已损坏。", exception);
            }
            if (!Enum.IsDefined(settings.Engine))
                throw new InvalidDataException("保存的优先级引擎无效。");
            settings = settings.Normalize();

            PopulateDefaultEffort(InspirationPriorityEffortCombo, settings.InternalDefaultReasoningEffort);
            PopulateInspirationPriorityEngineCombo(settings.Engine);
            PopulateInspirationPriorityInternalModelCombo(settings.InternalModelId);
            PopulateInspirationPriorityBailianModelCombo(settings.BailianModelId);

            OpenAiDecisionModelTextBox.Text = settings.OpenAiModel;
            TypeSafeDecisionModelTextBox.Text = settings.TypeSafeModel;
            OpenAiDecisionKeyBox.Password = string.Empty;
            TypeSafeDecisionKeyBox.Password = string.Empty;
            _clearOpenAiDecisionKeyRequested = false;
            _clearTypeSafeDecisionKeyRequested = false;

            OpenAiKeyStatusText.Text = string.IsNullOrWhiteSpace(settings.OpenAiApiKeyProtected)
                ? "当前状态：未配置 API Key"
                : "当前状态：● 已配置（留空保留）";
            TypeSafeKeyStatusText.Text = string.IsNullOrWhiteSpace(settings.TypeSafeApiKeyProtected)
                ? "当前状态：未配置 API Key"
                : "当前状态：● 已配置（留空保留）";

            InspirationPriorityAutoApplySwitch.IsOn = settings.AutoApply;
            InspirationPriorityConfidenceThresholdNumberBox.Value = settings.MinimumConfidence;
            InspirationPrioritySettingsHint.Text = settings.Engine == InspirationPriorityDecisionEngine.InternalModel
                ? (string.IsNullOrWhiteSpace(settings.InternalModelId)
                    ? "将由上方的评审模型判断优先级。"
                    : $"将由模型「{settings.InternalModelId}」判断优先级。")
                : "已保存优先级设置。为保证安全，密钥不会显示在页面上。";
        }
        catch (Exception exception)
        {
            if (InspirationPriorityEffortCombo.Items.Count == 0) PopulateDefaultEffort(InspirationPriorityEffortCombo, null);
            PopulateInspirationPriorityEngineCombo(InspirationPriorityDecisionEngine.InternalModel);
            PopulateInspirationPriorityInternalModelCombo(null);
            PopulateInspirationPriorityBailianModelCombo(null);
            OpenAiDecisionModelTextBox.Text = InspirationPriorityDecisionSettings.DefaultOpenAiModel;
            TypeSafeDecisionModelTextBox.Text = InspirationPriorityDecisionSettings.DefaultTypeSafeModel;
            OpenAiDecisionKeyBox.Password = string.Empty;
            TypeSafeDecisionKeyBox.Password = string.Empty;
            _clearOpenAiDecisionKeyRequested = false;
            _clearTypeSafeDecisionKeyRequested = false;
            OpenAiKeyStatusText.Text = "当前状态：未配置 API Key";
            TypeSafeKeyStatusText.Text = "当前状态：未配置 API Key";
            InspirationPriorityAutoApplySwitch.IsOn = false;
            InspirationPriorityConfidenceThresholdNumberBox.Value = InspirationPriorityDecisionSettings.Default.MinimumConfidence;
            InspirationPrioritySettingsHint.Text = exception is InvalidDataException { InnerException: JsonException }
                ? "优先级设置格式损坏。请重新输入 OpenAI 和 TypeSafe 密钥（或点击“清除”）后再保存，以免旧密钥丢失。"
                : "无法读取优先级设置。请关闭可能占用数据库的程序后重试。";
            Debug.WriteLine($"读取灵感优先级设置失败：{exception}");
        }
    }

    private void SaveInspirationPrioritySettingsButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (InspirationPriorityEngineCombo.SelectedItem is not ComboBoxItem { Tag: string engineName } ||
            !Enum.TryParse<InspirationPriorityDecisionEngine>(engineName, ignoreCase: false, out var engine) ||
            !Enum.IsDefined(engine))
        {
            InspirationPrioritySettingsHint.Text = "请选择有效的优先级引擎。";
            return;
        }

        try
        {
            var existingJson = await _repository.GetAppSettingAsync(InspirationPriorityDecisionSettings.SettingKey);
            InspirationPriorityDecisionSettings existing;
            if (string.IsNullOrWhiteSpace(existingJson))
            {
                existing = InspirationPriorityDecisionSettings.Default;
            }
            else
            {
                try
                {
                    existing = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(existingJson)
                               ?? InspirationPriorityDecisionSettings.Default;
                }
                catch (JsonException)
                {
                    if (!InspirationPriorityDecisionSettingsRecoveryPolicy.CanReplaceMalformedSettings(
                            OpenAiDecisionKeyBox.Password,
                            _clearOpenAiDecisionKeyRequested,
                            TypeSafeDecisionKeyBox.Password,
                            _clearTypeSafeDecisionKeyRequested))
                    {
                        InspirationPrioritySettingsHint.Text =
                            "原设置已损坏。请重新输入 OpenAI 和 TypeSafe 密钥（或点击“清除”）后再保存，以免旧密钥丢失。";
                        return;
                    }
                    existing = InspirationPriorityDecisionSettings.Default;
                }
            }
            var openAiKey = _clearOpenAiDecisionKeyRequested
                ? null
                : string.IsNullOrWhiteSpace(OpenAiDecisionKeyBox.Password)
                    ? existing.OpenAiApiKeyProtected
                    : _secretProtector.Protect(OpenAiDecisionKeyBox.Password.Trim());
            var typeSafeKey = _clearTypeSafeDecisionKeyRequested
                ? null
                : string.IsNullOrWhiteSpace(TypeSafeDecisionKeyBox.Password)
                    ? existing.TypeSafeApiKeyProtected
                    : _secretProtector.Protect(TypeSafeDecisionKeyBox.Password.Trim());
            var selectedInternalModelTag = (InspirationPriorityInternalModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var internalModelId = string.IsNullOrWhiteSpace(selectedInternalModelTag) ? null : selectedInternalModelTag.Trim();
            var bailianModelId = (InspirationPriorityBailianModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            bailianModelId = string.IsNullOrWhiteSpace(bailianModelId) ? null : bailianModelId.Trim();
            if (engine == InspirationPriorityDecisionEngine.BailianSystemOne &&
                !GetConfiguredBailianModels(_snapshot ?? await _repository.LoadAsync())
                    .Any(model => string.Equals(model.Id, bailianModelId, StringComparison.OrdinalIgnoreCase)))
            {
                InspirationPrioritySettingsHint.Text = "请选择一个已启用的 System One 模型，或先在供应商中添加模型。";
                return;
            }

            var settings = new InspirationPriorityDecisionSettings(
                engine,
                openAiKey,
                OpenAiDecisionModelTextBox.Text,
                typeSafeKey,
                TypeSafeDecisionModelTextBox.Text,
                InspirationPriorityAutoApplySwitch.IsOn,
                InspirationPriorityConfidenceThresholdNumberBox.Value,
                internalModelId,
                BailianModelId: bailianModelId,
                InternalDefaultReasoningEffort: ReadDefaultEffort(InspirationPriorityEffortCombo)).Normalize();
            await _repository.SetAppSettingAsync(
                InspirationPriorityDecisionSettings.SettingKey,
                JsonSerializer.Serialize(settings));

            OpenAiDecisionKeyBox.Password = string.Empty;
            TypeSafeDecisionKeyBox.Password = string.Empty;
            _clearOpenAiDecisionKeyRequested = false;
            _clearTypeSafeDecisionKeyRequested = false;

            OpenAiKeyStatusText.Text = string.IsNullOrWhiteSpace(settings.OpenAiApiKeyProtected)
                ? "当前状态：未配置 API Key"
                : "当前状态：● 已配置（留空保留）";
            TypeSafeKeyStatusText.Text = string.IsNullOrWhiteSpace(settings.TypeSafeApiKeyProtected)
                ? "当前状态：未配置 API Key"
                : "当前状态：● 已配置（留空保留）";

            InspirationPrioritySettingsHint.Text = engine == InspirationPriorityDecisionEngine.InternalModel
                ? (string.IsNullOrWhiteSpace(internalModelId)
                    ? "已保存。将由上方的评审模型判断优先级。"
                    : $"已保存。将由模型「{internalModelId}」判断优先级。")
                : engine == InspirationPriorityDecisionEngine.BailianSystemOne
                    ? "已保存。System One 判断使用所选模型。未开启“自动应用”时，仅保存优先级建议。"
                    : "已保存。密钥已加密保存在本机。未开启“自动应用”时，仅保存优先级建议。";
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存设置", "灵感优先级设置未保存，请检查模型名称和输入后重试。", exception);
        }
    }, nameof(SaveInspirationPrioritySettingsButton_Click), ShowAsyncEventFailure);

    private async Task<IReadOnlyDictionary<string, ModelTestResult>> RunModelTestsAsync(
        Provider provider,
        ProviderModel model,
        IReadOnlyCollection<string> testKeys,
        string? providerCredentialId, int expectedCredentialRevision)
    {
        if (BailianMediaProvider.IsNativeMedia(provider.Kind))
            throw new InvalidOperationException("百炼转写不使用通用聊天模型测试。");
        var results = provider.Kind == ProviderKind.AcpAgent
            ? await RunAcpModelTestsAsync(provider, model, testKeys)
            : IsOAuthProviderKind(provider.Kind)
                ? await RunOAuthModelTestsAsync(provider, model, testKeys)
                : await GetTestService(providerCredentialId).RunAsync(provider, model, testKeys, CancellationToken.None, expectedCredentialRevision);
        if (providerCredentialId is not null)
        {
            var succeeded = results.Count > 0 && results.Values.All(static result => result.Status == TestStatus.Passed);
            await PersistProviderCredentialTestResultAsync(provider.Id, providerCredentialId, succeeded,
                succeeded ? "model_test_passed" : "model_test_failed");
        }
        return results;
    }

    private async Task PersistProviderCredentialTestResultAsync(string providerId, string credentialId, bool succeeded, string resultCode)
    {
        try
        {
            var testedAtUtc = DateTime.UtcNow;
            await _repository.UpdateProviderCredentialTestResultAsync(providerId, credentialId, succeeded, resultCode, testedAtUtc);
            var hasOtherDraftChanges = HasProviderCredentialDraftChangesOutsideTestResults(providerId);
            StoredProviderCredential UpdateTestResult(StoredProviderCredential credential)
                => string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase)
                    ? credential with { LastTestedAtUtc = testedAtUtc, LastTestSucceeded = succeeded, LastTestCode = resultCode }
                    : credential;

            if (_snapshot?.ProviderCredentials is { } credentials)
            {
                _snapshot = _snapshot with
                {
                    ProviderCredentials = credentials.Select(UpdateTestResult).ToArray()
                };
            }

            var draftIndex = _providerCredentialDraft.FindIndex(credential =>
                string.Equals(credential.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase));
            if (draftIndex >= 0)
                _providerCredentialDraft[draftIndex] = UpdateTestResult(_providerCredentialDraft[draftIndex]);

            if (!hasOtherDraftChanges)
                _providerCredentialBaseline = _providerCredentialBaseline.Select(UpdateTestResult).ToArray();

            if (_currentProvider is { } current && string.Equals(current.Id, providerId, StringComparison.OrdinalIgnoreCase))
            {
                var alias = _providerCredentialDraft.FirstOrDefault(credential =>
                    string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase))?.Alias ?? "API Key";
                SetProviderCredentialFeedback(
                    $"{alias}：{(succeeded ? "模型列表可读取" : "模型列表读取失败")}。",
                    announce: true);
                RefreshProviderCredentialRows(_providerCredentialPrimaryId);
                UpdateProviderCredentialDraftStatus();
            }
        }
        catch (Exception)
        {
            SetProviderCredentialFeedback("测试已完成，但未能保存测试状态。请刷新供应商详情后重试。");
        }
    }

    private bool HasProviderCredentialDraftChangesOutsideTestResults(string providerId)
        => _currentProvider is null ||
           _currentProvider.Kind != ProviderKind.OpenAiCompatibleApiKey ||
           !string.Equals(_currentProvider.Id, providerId, StringComparison.OrdinalIgnoreCase) ||
           IsProviderCredentialListDraftDirty();

    private async Task<string?> ChooseProviderCredentialForTestAsync(StoredProvider provider, string operation = "测试")
    {
        if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle) return null;
        var credentials = (_snapshot?.ProviderCredentials ?? [])
            .Where(credential => string.Equals(credential.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static credential => credential.SortOrder)
            .ToArray();
        if (credentials.Length == 0)
        {
            await ShowMessageAsync($"没有可用于{operation}的 API Key", "请先在供应商详情中导入并保存 API Key。", null);
            return null;
        }
        var disabledUse = operation == "测试" ? "已停用，仅测试使用" : "已停用，仅本次操作使用";
        var choices = new ComboBox { Header = operation + "使用的 API Key", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var credential in credentials)
            choices.Items.Add(new ComboBoxItem
            {
                Content = $"{credential.Alias} · {GetProviderCredentialMask(credential.ProtectedApiKey)}{(credential.Enabled ? string.Empty : " · " + disabledUse)}",
                Tag = credential.Id
            });
        choices.SelectedIndex = Array.FindIndex(credentials, credential =>
            string.Equals(credential.Id, provider.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase));
        if (choices.SelectedIndex < 0) choices.SelectedIndex = 0;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "选择" + operation + " API Key",
            Content = choices,
            PrimaryButtonText = "开始" + operation,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
            return null;
        return (choices.SelectedItem as ComboBoxItem)?.Tag as string;
    }

    private async Task<IReadOnlyDictionary<string, ModelTestResult>> RunOAuthModelTestsAsync(
        Provider provider,
        ProviderModel model,
        IReadOnlyCollection<string> testKeys)
    {
        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            throw new InvalidOperationException("网关未运行，请先启动网关。");
        }

        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            throw new InvalidOperationException("没有可用的 Local API Key，请先在「API Key」页创建并启用一个。");
        }

        var oauthRoute = provider.Kind switch
        {
            ProviderKind.AntigravityOAuth => "antigravity",
            ProviderKind.WorkBuddyOAuth => "workbuddy",
            _ => "codex"
        };
        var url = GatewayHost.BuildListenUrl(app.GatewayPort) + $"/admin/oauth/{oauthRoute}/test";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    providerId = provider.Id,
                    providerModelId = model.Id,
                    testKeys = testKeys.ToArray()
                }),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
        using var response = await SharedHttpClient.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}";
            throw new InvalidOperationException(DescribeOAuthModelTestError(code, provider));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("results", out var resultsElement) ||
                resultsElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("模型测试结果格式无法识别，请重试。");
            }

            var results = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
            foreach (var property in resultsElement.EnumerateObject())
            {
                results[property.Name] = ParseOAuthModelTestResult(property.Name, property.Value);
            }

            return results;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("模型测试结果格式无法识别，请重试。", exception);
        }
    }

    private static ModelTestResult ParseOAuthModelTestResult(string fallbackKey, JsonElement element)
    {
        var capabilityName = element.TryGetProperty("capabilityName", out var capability) && capability.ValueKind == JsonValueKind.String
            ? capability.GetString() ?? fallbackKey
            : fallbackKey;
        var status = ParseOAuthTestStatus(element.TryGetProperty("status", out var statusElement) ? statusElement : default);
        var detail = element.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
            ? detailElement.GetString() ?? string.Empty
            : string.Empty;
        var source = element.TryGetProperty("source", out var sourceElement) && sourceElement.ValueKind == JsonValueKind.String
            ? sourceElement.GetString() ?? TestSource.AutoTest
            : TestSource.AutoTest;
        var testedAtUtc = element.TryGetProperty("testedAtUtc", out var testedAtElement) &&
                          testedAtElement.ValueKind == JsonValueKind.String &&
                          DateTimeOffset.TryParse(testedAtElement.GetString(), out var parsedTestedAt)
            ? parsedTestedAt
            : DateTimeOffset.UtcNow;
        long? duration = element.TryGetProperty("durationMilliseconds", out var durationElement) &&
                         durationElement.ValueKind == JsonValueKind.Number &&
                         durationElement.TryGetInt64(out var parsedDuration)
            ? parsedDuration
            : null;
        var metricJson = element.TryGetProperty("metricJson", out var metricElement) && metricElement.ValueKind == JsonValueKind.String
            ? metricElement.GetString()
            : null;
        var rawRequest = element.TryGetProperty("rawRequest", out var rawRequestElement) && rawRequestElement.ValueKind == JsonValueKind.String
            ? rawRequestElement.GetString()
            : null;
        var rawResponse = element.TryGetProperty("rawResponse", out var rawResponseElement) && rawResponseElement.ValueKind == JsonValueKind.String
            ? rawResponseElement.GetString()
            : null;
        return new ModelTestResult(capabilityName, status, detail, source, testedAtUtc, duration, metricJson, rawRequest, rawResponse);
    }

    private static TestStatus ParseOAuthTestStatus(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String &&
            Enum.TryParse<TestStatus>(element.GetString(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number) &&
            Enum.IsDefined(typeof(TestStatus), number))
        {
            return (TestStatus)number;
        }

        return TestStatus.Inconclusive;
    }

    private static string DescribeOAuthModelTestError(string code, Provider provider)
    {
        var providerName = provider.Kind == ProviderKind.AntigravityOAuth ? "Google OAuth" : "OpenAI OAuth";
        return code switch
        {
            "oauth_account_missing" or "oauth_login_required" => providerName + " 尚未登录，请先登录。",
            "oauth_account_disabled" => providerName + " 账号已停用，请先启用。",
            "oauth_provider_missing" => providerName + " 供应商不存在或已停用。",
            "oauth_provider_disabled" => providerName + " 供应商已停用，请先启用。",
            "oauth_model_missing" => "该模型不存在，请先重新获取模型列表。",
            "oauth_test_keys_invalid" or "oauth_test_request_invalid" => "测试请求无效，请重试。",
            "gateway_not_initialized" or "local_api_key_required" or "invalid_local_api_key" => "请先在「API Key」页创建并启用一个 Local API Key。",
            _ => "模型测试失败（" + code + "）。"
        };
    }

    private sealed class SnapshotCredentialResolver(MainPage owner, string? selectedCredentialId = null) : IProviderCredentialResolver
    {
        private readonly string? _selectedCredentialId = selectedCredentialId;

        public string GetProviderApiKey(string providerId)
        {
            var snapshot = owner._snapshot ?? throw new KeyNotFoundException($"Provider {providerId} 不存在。");
            return ResolveProviderApiKey(snapshot, providerId);
        }

        public async Task<string> GetProviderApiKeyAsync(string providerId, CancellationToken cancellationToken = default)
        {
            var snapshot = await owner._repository.LoadAsync(cancellationToken).ConfigureAwait(false);
            return ResolveProviderApiKey(snapshot, providerId);
        }

        private string ResolveProviderApiKey(StoredGatewaySnapshot snapshot, string providerId)
        {
            var provider = snapshot.Providers.FirstOrDefault(candidate => string.Equals(candidate.Id, providerId, StringComparison.OrdinalIgnoreCase));
            if (provider is null)
            {
                throw new KeyNotFoundException($"Provider {providerId} 不存在。");
            }
            if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
            {
                var credentialId = _selectedCredentialId ?? provider.PrimaryCredentialId;
                var credential = snapshot.ProviderCredentials?.FirstOrDefault(candidate =>
                    string.Equals(candidate.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.Id, credentialId, StringComparison.OrdinalIgnoreCase));
                if (credential is null)
                    throw new ProviderCredentialUnavailableException("provider_credential_unavailable");
                if (!ProviderCredentialEndpoint.Matches(credential.BaseUrlBinding, provider.BaseUrl) ||
                    credential.ProtocolBinding != (provider.Protocol ?? UpstreamProtocol.ChatCompletions))
                    throw new ProviderCredentialUnavailableException("provider_credential_binding_mismatch");
                return owner._secretProtector.Unprotect(credential.ProtectedApiKey);
            }

            return owner._secretProtector.Unprotect(provider.ProtectedApiKey);
        }
    }

    // ---------- 首页、统计与日志 ----------

    private async Task RefreshHomeAsync(bool requestAfterCurrent = false)
    {
        if (_homeRefreshRunning)
        {
            if (requestAfterCurrent && _isLoaded && IsMainWindowVisible &&
                HomeSection.Visibility == Visibility.Visible)
            {
                _homeRefreshRequestedWhileRunning = true;
            }

            return;
        }

        _homeRefreshRunning = true;
        var version = ++_homeLoadVersion;
        try
        {
            var (snapshot, homeUsage, recent) = await Task.Run(async () =>
            {
                await _repository.InitializeAsync().ConfigureAwait(false);
                var configuration = await _repository.LoadAsync().ConfigureAwait(false);
                var lookbackFrom = DateTimeOffset.UtcNow.AddHours(-24);
                var usage = await _usageLedger.GetHomeSnapshotAsync(lookbackFrom).ConfigureAwait(false);
                var requests = await _usageLedger.GetRecentAsync(20).ConfigureAwait(false);
                return (configuration, usage, requests);
            });
            var summary = homeUsage.Summary;
            var performance = homeUsage.Performance;
            if (version != _homeLoadVersion || !_isLoaded || !IsMainWindowVisible ||
                HomeSection.Visibility != Visibility.Visible)
            {
                return;
            }

            TodayTotalTokenText.Text = summary.InputTokens is { } inputTokens && summary.OutputTokens is { } outputTokens
                ? DisplayFormatters.FormatTokens(inputTokens + outputTokens, 1, unit: "")
                : "未知";
            TodayInputTokenText.Text = DisplayFormatters.FormatTokens(summary.InputTokens, 1, unit: "");
            TodayCachedInputTokenText.Text = DisplayFormatters.FormatTokens(summary.CachedReadTokens, 1, unit: "");
            TodayOutputTokenText.Text = DisplayFormatters.FormatTokens(summary.OutputTokens, 1, unit: "");
            TodayCostText.Text = summary.EstimatedCost is { } cost
                ? DisplayFormatters.FormatCost(cost, 1)
                : "未知";
            TodayCacheHitRateText.Text = summary.CacheHitRate is { } hit ? $"{hit:P1}" : "未知";
            ToolTipService.SetToolTip(TodayCacheHitRateText, SidebarCostPresentation.CacheRateExplanation(summary));
            TodaySuccessRateText.Text = summary.RequestCount > 0 ? $"{(double)summary.SuccessfulRequestCount / summary.RequestCount:P1}" : "未知";
            TodayAverageTtftText.Text = DisplayFormatters.FormatDurationMilliseconds(performance.Overall?.AverageTimeToFirstTokenMilliseconds, 1);
            TodayAverageOutputSpeedText.Text = performance.Overall?.AverageOutputTokensPerSecond is { } speed
                ? $"{speed.ToString("N1", CultureInfo.CurrentCulture)} Token/s"
                : "未知";

            _recentRequests.ReplaceAll(recent.Select(record => new RequestLogEntry(record, snapshot)));
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"首页自动刷新失败: {exception.Message}");
        }
        finally
        {
            _homeRefreshRunning = false;
            var refreshAgain = _homeRefreshRequestedWhileRunning;
            _homeRefreshRequestedWhileRunning = false;
            if (refreshAgain && _isLoaded && IsMainWindowVisible &&
                HomeSection.Visibility == Visibility.Visible)
            {
                _ = RefreshHomeAsync();
            }
        }
    }

    private async Task LoadLogsAsync()
    {
        var version = ++_logsLoadVersion;
        try
        {
            var recent = await _usageLedger.GetRecentAsync(200);
            if (version != _logsLoadVersion || !IsRequestLogsVisible)
            {
                return;
            }

            var entries = recent.Select(record => new RequestLogEntry(record, _snapshot)).ToArray();
            _logs.ReplaceAll(entries);
            _recentRequests.ReplaceAll(entries.Take(20));
            LogsEmptyHint.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception exception)
        {
            if (version == _logsLoadVersion && IsRequestLogsVisible)
                await ShowMessageAsync("无法加载请求日志", "无法读取请求日志，请重试。", exception);
        }
    }

    private void AddProviderButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await ShowAddProviderDialogAsync();
    }, nameof(AddProviderButton_Click), ShowAsyncEventFailure);

    private enum ProviderAddType { OpenAiCompatible, Bailian, Basalt, GoogleGemini, Template }

    private async Task ShowAddProviderDialogAsync()
    {
        if (_providerAddDialogOpen) return;
        var nameBox = new TextBox { Header = "供应商名称", PlaceholderText = "例如：OpenAI Official" };
        var urlBox = new TextBox
        {
            Header = "API Base URL",
            PlaceholderText = "https://api.example.com/v1"
        };
        var keyBox = new PasswordBox { Header = "API Key", PlaceholderText = "仅加密保存到本机" };
        var kindBox = new ComboBox { Header = "供应商类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        kindBox.Items.Add(new ComboBoxItem { Content = "OpenAI 兼容 API", Tag = ProviderAddType.OpenAiCompatible });
        kindBox.Items.Add(new ComboBoxItem { Content = "Google Gemini（原生 API）", Tag = ProviderAddType.GoogleGemini });
        kindBox.Items.Add(new ComboBoxItem { Content = "阿里云百炼", Tag = ProviderAddType.Bailian });
        kindBox.Items.Add(new ComboBoxItem { Content = "Basalt（网关托管）", Tag = ProviderAddType.Basalt });
        foreach (var template in BuiltInProviderCatalog.AddTemplates)
            kindBox.Items.Add(new ComboBoxItem { Content = template.DisplayName, Tag = template });
        kindBox.SelectedIndex = 0;
        var modeBox = new ComboBox { Header = "百炼计费模式", HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        modeBox.Items.Add("Token Plan（套餐 Credits）");
        modeBox.Items.Add("普通百炼（按量）");
        modeBox.SelectedIndex = 0;
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(kindBox, "ProviderAddType");
        AutomationProperties.SetAutomationId(modeBox, "ProviderAddBailianMode");
        ProviderAddType SelectedType() => (kindBox.SelectedItem as ComboBoxItem)?.Tag is ProviderAddType type
            ? type : SelectedTemplate() is null ? ProviderAddType.OpenAiCompatible : ProviderAddType.Template;
        ProviderAddTemplate? SelectedTemplate() => (kindBox.SelectedItem as ComboBoxItem)?.Tag as ProviderAddTemplate;
        ProviderKind BailianKind() => modeBox.SelectedIndex == 1
            ? ProviderKind.BailianPayAsYouGo : ProviderKind.BailianTokenPlan;
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(status, "ProviderAddStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(nameBox, "ProviderAddNameBox");
        AutomationProperties.SetAutomationId(urlBox, "ProviderAddUrlBox");
        AutomationProperties.SetAutomationId(keyBox, "ProviderAddApiKeyBox");

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "添加供应商",
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Disabled,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children = { kindBox, modeBox, nameBox, urlBox, hint, keyBox, status }
                }
            }
        };

        void UpdateProviderAddFields()
        {
            keyBox.Password = string.Empty;
            status.Text = string.Empty;
            var type = SelectedType();
            var bailian = type == ProviderAddType.Bailian;
            var basalt = type == ProviderAddType.Basalt;
            var template = SelectedTemplate();
            var acp = template?.IsAntigravityAcp == true;
            modeBox.Visibility = bailian ? Visibility.Visible : Visibility.Collapsed;
            nameBox.Visibility = acp ? Visibility.Collapsed : Visibility.Visible;
            urlBox.Visibility = bailian || template is not null || type == ProviderAddType.GoogleGemini ? Visibility.Collapsed : Visibility.Visible;
            keyBox.Visibility = basalt || template is { RequiresApiKey: false } ? Visibility.Collapsed : Visibility.Visible;
            hint.Visibility = type == ProviderAddType.OpenAiCompatible ? Visibility.Collapsed : Visibility.Visible;
            dialog.PrimaryButtonText = acp ? "继续" : "保存";
            urlBox.Header = basalt ? "托管端口（仅本机）" : "API Base URL";
            urlBox.PlaceholderText = basalt ? BasaltProvider.DefaultPort.ToString(CultureInfo.InvariantCulture) : "https://api.example.com/v1";
            nameBox.PlaceholderText = template?.DisplayName ?? (bailian ? "例如：阿里云百炼 · 我的账号" : "例如：OpenAI Official");
            hint.Text = type switch
            {
                ProviderAddType.Template when acp => "下一步配置本地 ACP 可执行文件和登录方式，无需填写 API URL 和密钥。",
                ProviderAddType.Template when template is { RequiresApiKey: true } => $"使用固定端点：{template.BaseUrl}。请填写此供应商的 API Key。",
                ProviderAddType.Template => "添加后可在供应商详情中主动登录；添加本身不会连接账号。",
                ProviderAddType.Basalt => "添加后在供应商详情选择 basalt.exe 和模型文件；不连接其他 Basalt 实例。",
                ProviderAddType.GoogleGemini => "使用 Google AI Studio 的 Gemini API Key。接入原生文本生成，不使用 Vertex AI。",
                ProviderAddType.Bailian => (BailianKind() == ProviderKind.BailianTokenPlan
                    ? "使用套餐 Credits，不回退到按量。填入 sk-sp- 密钥或留空保存停用配置。"
                    : "当前仅保存普通百炼配置，不发送按量请求。") + "\n端点：" + BailianMediaProvider.BaseUrl(BailianKind()),
                _ => string.Empty
            };
        }
        kindBox.SelectionChanged += (_, _) => UpdateProviderAddFields();
        modeBox.SelectionChanged += (_, _) => UpdateProviderAddFields();
        UpdateProviderAddFields();

        StoredProvider? saved = null;
        var saving = false;
        var openAcpSetup = false;
        var openTemplateDetails = false;
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            Action? completeDeferral = null;
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
            if (saving || saved is not null)
            {
                args.Cancel = true;
                return;
            }

            var type = SelectedType();
            var template = SelectedTemplate();
            if (template?.IsAntigravityAcp == true)
            {
                openAcpSetup = true;
                return;
            }

            var name = nameBox.Text.Trim();
            if (name.Length == 0 && template is not null) name = template.DisplayName;
            var bailian = type == ProviderAddType.Bailian;
            var basalt = type == ProviderAddType.Basalt;
            var port = BasaltProvider.DefaultPort;
            if (basalt && urlBox.Text.Trim().Length != 0 &&
                !BasaltProvider.TryParsePort(urlBox.Text.Trim(), out port))
            {
                args.Cancel = true;
                ReportProviderAddStatus(status, "请输入 1024 到 65535 之间的托管端口。");
                return;
            }
            var baseUrl = basalt ? BasaltProvider.BaseUrl(port) : bailian ? BailianMediaProvider.BaseUrl(BailianKind()) :
                type == ProviderAddType.GoogleGemini ? "https://generativelanguage.googleapis.com/v1beta" : urlBox.Text.Trim();
            var key = keyBox.Password.Trim();
            var isSystemOne = !bailian && !basalt && DecisionModelProtocolPolicy.IsExplicitSystemOneEndpoint(baseUrl);
            if (bailian && key.Length > 0 && !BailianMediaProvider.AcceptsApiKey(BailianKind(), key))
            {
                args.Cancel = true;
                ReportProviderAddStatus(status, "密钥与计费模式不匹配：Token Plan 需用 sk-sp- 专属密钥，普通百炼不能使用套餐密钥。");
                return;
            }
            if (template is { RequiresApiKey: true } && key.Length == 0)
            {
                args.Cancel = true;
                ReportProviderAddStatus(status, "请填写此供应商的 API Key。");
                return;
            }
            if (template is not null && !template.AcceptsApiKey(key))
            {
                args.Cancel = true;
                ReportProviderAddStatus(status, "请填写单个 OpenCode API Key，不能包含空格或换行。");
                return;
            }
            if (template is null &&
                (name.Length == 0 || (!bailian && !basalt && key.Length == 0) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out _)))
            {
                args.Cancel = true;
                ReportProviderAddStatus(status, basalt ? "请填写 Basalt 供应商名称。" : "名称、有效的 URL 和 API Key 都是必填项。");
                return;
            }

            var deferral = args.GetDeferral();
            var deferralCompleted = false;
            completeDeferral = () =>
            {
                if (deferralCompleted) return;
                deferralCompleted = true;
                deferral.Complete();
            };
            saving = true;
            dialog.IsPrimaryButtonEnabled = false;
            ReportProviderAddStatus(status, "正在保存…");
            try
            {
                var snapshot = await _repository.LoadAsync();
                if (basalt && snapshot.Providers.Any(p => p.Kind == ProviderKind.Basalt && BasaltProvider.TryGetPort(p.BaseUrl, out var used) && used == port))
                {
                    args.Cancel = true;
                    ReportProviderAddStatus(status, "已有托管供应商使用此端口，请改用其他端口。");
                    return;
                }
                var effectiveKind = basalt ? ProviderKind.Basalt : bailian ? BailianKind() : CommandCodeProviderIdentity.IsCanonicalEndpoint(baseUrl)
                    ? ProviderKind.CommandCodeApiKey : ProviderKind.OpenAiCompatibleApiKey;
                if (template is not null)
                {
                    var templateKey = template.RequiresApiKey ? _secretProtector.Protect(key) : string.Empty;
                    var fromTemplate = template.CreateUnlinked("provider-" + Guid.NewGuid().ToString("N"),
                        snapshot.Providers.Count * 10, templateKey) with { Name = name };
                    await _repository.UpsertProviderAsync(fromTemplate);
                    saved = fromTemplate;
                    openTemplateDetails = true;
                    return;
                }
                if (basalt) key = "basalt-managed-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var protectedKey = _secretProtector.Protect(key.Length == 0 ? UnconfiguredProviderApiKeyMarker : key);
                var provider = new StoredProvider(
                    "provider-" + Guid.NewGuid().ToString("N"), name, baseUrl, protectedKey, key.Length != 0,
                    snapshot.Providers.Count * 10, basalt ? 1 : 20, basalt ? 600 : bailian ? 120 : 30, effectiveKind,
                    Protocol: isSystemOne ? UpstreamProtocol.SystemOne :
                        type == ProviderAddType.GoogleGemini ? UpstreamProtocol.GoogleGemini : null);
                await _repository.UpsertProviderAsync(provider);
                saved = provider;
            }
            catch (Exception)
            {
                args.Cancel = true;
                ReportProviderAddStatus(status, "配置未保存。请检查本机数据目录后重试。");
            }
            finally
            {
                saving = false;
                dialog.IsPrimaryButtonEnabled = saved is null;
                completeDeferral();
            }
            }, "MainPage.ProviderEditDialogClosing", exception =>
            {
                args.Cancel = true;
                completeDeferral?.Invoke();
                ShowAsyncEventFailure(exception);
            });
        };
        dialog.Closing += (_, args) => args.Cancel = saving;

        _providerAddDialogOpen = true;
        try
        {
            var result = await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
            if (saved is null)
            {
                if (result == ContentDialogResult.Primary && openAcpSetup)
                {
                    var snapshot = await _repository.LoadAsync();
                    var reservedId = BuiltInProviderCatalog.AntigravityAcpProviderId;
                    if (snapshot.Providers.Any(provider => string.Equals(provider.Id, reservedId, StringComparison.OrdinalIgnoreCase)))
                    {
                        await ShowMessageAsync("Antigravity ACP 已添加", "请在现有供应商的详情中配置，不需要再添加。", null);
                        return;
                    }
                    await ShowAcpConfigurationAsync(null, reservedId);
                }
                return;
            }
            await AfterSaveAsync();
            if (openTemplateDetails)
            {
                var persistedProvider = _snapshot?.Providers.SingleOrDefault(provider => provider.Id == saved.Id)
                    ?? throw new InvalidOperationException("The newly saved provider could not be reloaded.");
                await ShowProviderDetailAsync(persistedProvider);
            }
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            await ShowMessageAsync("无法打开供应商配置", saved is null ? "未保存配置，请重试。" : "配置已保存，请重新打开供应商详情。", null);
        }
        finally { _providerAddDialogOpen = false; }
    }

    private static void ReportProviderAddStatus(TextBlock status, string message)
    {
        status.Text = message;
        RaiseLiveRegionChanged(status);
    }

    private const string UnconfiguredProviderApiKeyMarker = ProviderApiKeyConstants.UnconfiguredMarker;

    private static bool IsOAuthProviderKind(ProviderKind providerKind)
        => providerKind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth;

    private static UpstreamProtocol ResolveCommandCodeProtocol(
        CommandCodeModelCatalogEntry entry,
        UpstreamProtocol? fallbackProtocol)
    {
        var endpoints = entry.SupportedEndpoints;
        if (endpoints.Count == 0)
        {
            return fallbackProtocol ?? UpstreamProtocol.ChatCompletions;
        }

        var hasChat = endpoints.Any(static ep => ep.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase));
        var hasResponses = endpoints.Any(static ep => ep.Contains("/responses", StringComparison.OrdinalIgnoreCase));
        var hasMessages = endpoints.Any(static ep => ep.Contains("/messages", StringComparison.OrdinalIgnoreCase));

        if (hasMessages && !hasChat && !hasResponses)
        {
            return UpstreamProtocol.AnthropicMessages;
        }

        if (entry.Id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) && hasResponses)
        {
            return UpstreamProtocol.Responses;
        }

        if (hasChat)
        {
            return UpstreamProtocol.ChatCompletions;
        }

        if (hasResponses)
        {
            return UpstreamProtocol.Responses;
        }

        if (hasMessages)
        {
            return UpstreamProtocol.AnthropicMessages;
        }

        return fallbackProtocol ?? UpstreamProtocol.ChatCompletions;
    }

    // Retire the two former built-in cards without deleting their stored keys,
    // models or usage. Non-built-in providers of the same legacy kinds remain visible.
    private static bool IsRetiredSenseNovaBuiltIn(StoredProvider provider)
        => provider.Id is "provider-builtin-sensenova" or "provider-builtin-sensenova-legacy";

    private bool HasConfiguredApiKey(StoredProvider provider)
    {
        if (provider.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent)
        {
            return true;
        }

        if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
        {
            return _snapshot?.ProviderCredentials?.Any(credential =>
                string.Equals(credential.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(credential.ProtectedApiKey)) == true;
        }

        try
        {
            return !string.Equals(_secretProtector.Unprotect(provider.ProtectedApiKey), UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private async Task<UsagePerformanceSnapshot> GetRecentUsagePerformanceSnapshotAsync()
    {
        var now = DateTimeOffset.UtcNow;
        if (_usagePerformanceSnapshot is not null && now - _usagePerformanceSnapshotLoadedAtUtc < TimeSpan.FromMinutes(2))
        {
            return _usagePerformanceSnapshot;
        }

        await _usagePerformanceLoadLock.WaitAsync();
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_usagePerformanceSnapshot is not null && now - _usagePerformanceSnapshotLoadedAtUtc < TimeSpan.FromMinutes(2))
            {
                return _usagePerformanceSnapshot;
            }

            var snapshot = await _usageLedger.GetPerformanceSnapshotAsync(now.AddDays(-ProviderPerformanceLookbackDays));
            _usagePerformanceSnapshot = snapshot;
            _usagePerformanceSnapshotLoadedAtUtc = DateTimeOffset.UtcNow;
            return snapshot;
        }
        finally
        {
            _usagePerformanceLoadLock.Release();
        }
    }

    private async Task LoadProviderPerformanceAsync(string providerId)
    {
        try
        {
            var snapshot = await GetRecentUsagePerformanceSnapshotAsync();
            if (_currentProvider?.Id != providerId)
            {
                return;
            }

            snapshot.ByProviderId.TryGetValue(providerId, out var metrics);
            ApplyPerformanceMetrics(
                metrics,
                ProviderPerformanceRequestText,
                ProviderPerformanceTtftText,
                ProviderPerformanceSpeedText,
                ProviderPerformanceSamplesText);
        }
        catch
        {
            if (_currentProvider?.Id != providerId)
            {
                return;
            }

            ProviderPerformanceRequestText.Text = "成功率：统计暂不可用";
            ProviderPerformanceTtftText.Text = "首字延迟：统计暂不可用";
            ProviderPerformanceSpeedText.Text = "生成速度：统计暂不可用";
            ProviderPerformanceSamplesText.Text = string.Empty;
        }
    }

    private static void ApplyPerformanceMetrics(
        UsagePerformanceMetrics? metrics,
        TextBlock requestText,
        TextBlock ttftText,
        TextBlock speedText,
        TextBlock samplesText)
    {
        if (metrics is null || metrics.RequestCount == 0)
        {
            requestText.Text = "成功率：暂无请求";
            ttftText.Text = "首字延迟：暂无样本";
            speedText.Text = "生成速度：暂无样本";
            samplesText.Text = "首字延迟样本 0 · 速度样本 0";
            return;
        }

        var successRate = metrics.SuccessRate is { } rate
            ? rate.ToString("P1", CultureInfo.CurrentCulture)
            : "未知";
        requestText.Text = $"成功率 {successRate}（{metrics.SuccessfulRequestCount}/{metrics.RequestCount}）";
        ttftText.Text = metrics.AverageTimeToFirstTokenMilliseconds is { } ttft
            ? $"首字延迟 {ttft.ToString("N0", CultureInfo.CurrentCulture)} ms"
            : "首字延迟：暂无样本";
        speedText.Text = metrics.AverageOutputTokensPerSecond is { } speed
            ? $"生成速度 {speed.ToString("N1", CultureInfo.CurrentCulture)} Token/s"
            : "生成速度：暂无样本";
        samplesText.Text = $"首字延迟样本 {metrics.TimeToFirstTokenSampleCount} · 速度样本 {metrics.OutputTokenSpeedSampleCount}";
    }

    private static Border BuildPerformanceMetricsPanel(string title, UsagePerformanceMetrics? metrics, bool unavailable)
    {
        var requestText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var ttftText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var speedText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (unavailable)
        {
            requestText.Text = "成功率：统计暂不可用";
            ttftText.Text = "平均首字延迟：统计暂不可用";
            speedText.Text = "输出速度：统计暂不可用";
        }
        else if (metrics is null || metrics.RequestCount == 0)
        {
            requestText.Text = "成功率：暂无请求";
            ttftText.Text = "平均首字延迟：暂无样本";
            speedText.Text = "输出速度：暂无样本";
        }
        else
        {
            var successRate = metrics.SuccessRate is { } rate
                ? rate.ToString("P1", CultureInfo.CurrentCulture)
                : "未知";
            requestText.Text = $"成功率 {successRate}（{metrics.SuccessfulRequestCount}/{metrics.RequestCount}）";
            ttftText.Text = metrics.AverageTimeToFirstTokenMilliseconds is { } ttft
                ? $"平均首字延迟 {(ttft / 1000d).ToString("N2", CultureInfo.CurrentCulture)} s（n={metrics.TimeToFirstTokenSampleCount}）"
                : "平均首字延迟：暂无样本";
            speedText.Text = metrics.AverageOutputTokensPerSecond is { } speed
                ? $"输出速度 {speed.ToString("N1", CultureInfo.CurrentCulture)} Token/s（n={metrics.OutputTokenSpeedSampleCount}）"
                : "输出速度：暂无样本";
        }

        var panel = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    requestText,
                    ttftText,
                    speedText
                }
            }
        };
        ContentCard.SetIsSurface(panel, true);
        return panel;
    }

    private void ProviderList_ItemClick(object sender, ItemClickEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await ActivateProviderCardAsync(e.ClickedItem);
    }, nameof(ProviderList_ItemClick), ShowAsyncEventFailure);

    private void ProviderList_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (e.Handled || AddProviderButton.FocusState != FocusState.Unfocused) return;
        if (e.Key != Windows.System.VirtualKey.Enter && e.Key != Windows.System.VirtualKey.Space) return;
        if (sender is not ListView { SelectedItem: not null } list) return;
        e.Handled = true;
        await ActivateProviderCardAsync(list.SelectedItem);
    }, nameof(ProviderList_KeyDown), ShowAsyncEventFailure);

    private async Task ActivateProviderCardAsync(object item)
    {
        if (item is not ProviderCard card) return;
        var provider = card.Source;
        try
        {
            await ShowProviderDetailAsync(provider);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
    }

    private async Task RefreshProviderOAuthActionButtonsAsync(StoredProvider provider)
    {
        if (!IsOAuthProviderKind(provider.Kind))
        {
            ProviderOAuthLoginButton.Visibility = Visibility.Collapsed;
            ProviderOAuthManageButton.Visibility = Visibility.Collapsed;
            return;
        }

        OAuthAccount? account;
        OAuthCredential? credential;
        try
        {
            account = await _oauthRepository.FindAccountAsync(provider.Id);
            credential = account is null
                ? null
                : await _oauthRepository.GetCredentialAsync(account.Id);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            if (_currentProvider?.Id == provider.Id && IsProviderDetailVisible())
            {
                ProviderOAuthLoginButton.Visibility = Visibility.Collapsed;
                ProviderOAuthManageButton.Visibility = Visibility.Collapsed;
            }

            return;
        }

        if (_currentProvider?.Id != provider.Id || !IsProviderDetailVisible())
        {
            return;
        }

        var loginRequired = account is null || credential is null || account.State is
            OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid;
        ProviderOAuthLoginButton.Visibility = loginRequired ? Visibility.Visible : Visibility.Collapsed;
        ProviderOAuthManageButton.Visibility = loginRequired ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FormatOAuthAccountText(OAuthAccount? account, StoredProvider provider)
    {
        var providerName = GetOAuthProviderDisplayName(provider);
        if (account is null)
        {
            return "尚未登录 " + providerName + " 账号";
        }

        return string.IsNullOrWhiteSpace(account.Email)
            ? "账号：" + account.EffectiveDisplayName
            : $"账号：{account.EffectiveDisplayName} · {account.Email}";
    }

    private static string FormatOAuthStateText(OAuthAccount? account, bool providerEnabled)
    {
        if (!providerEnabled)
        {
            return "状态：已停用（不会接收请求）";
        }

        return account?.State switch
        {
            null => "授权状态：尚未登录",
            OAuthAccountState.Ready => "授权状态：正常（会自动刷新登录）",
            OAuthAccountState.Expiring => "授权状态：即将过期（会自动尝试刷新）",
            OAuthAccountState.LoginRequired => "授权状态：需要重新登录",
            OAuthAccountState.TemporarilyUnavailable => "授权状态：暂时不可用，稍后重试",
            OAuthAccountState.Revoked => "授权状态：已失效，需要重新登录",
            OAuthAccountState.Invalid => "授权状态：登录信息无效，需要重新登录",
            OAuthAccountState.Disabled => "授权状态：账号已停用",
            OAuthAccountState.Refreshing => "授权状态：正在刷新登录",
            _ => "授权状态：未知"
        };
    }

    private static string GetOAuthProviderDisplayName(StoredProvider provider)
        => provider.Kind switch
        {
            ProviderKind.AntigravityOAuth => "Google OAuth",
            ProviderKind.WorkBuddyOAuth => "WorkBuddy",
            _ => "OpenAI OAuth"
        };

    private void ProviderOAuthManage_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var provider = (sender as Button)?.Tag as StoredProvider ?? _currentProvider;
        if (provider is not null)
        {
            await ShowOAuthManagementAsync(provider);
            if (_currentProvider?.Id == provider.Id)
            {
                await RefreshProviderOAuthActionButtonsAsync(provider);
            }
        }
    }, nameof(ProviderOAuthManage_Click), ShowAsyncEventFailure);

    private async Task ShowOAuthManagementAsync(StoredProvider provider)
    {
        var providerName = GetOAuthProviderDisplayName(provider);
        OAuthAccount? account = null;
        try
        {
            account = await _oauthRepository.FindAccountAsync(provider.Id);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("无法读取 " + providerName + " 状态", "无法读取该账号状态，请重试。", exception);
            return;
        }

        var accountText = new TextBlock
        {
            Text = FormatOAuthAccountText(account, provider),
            TextWrapping = TextWrapping.Wrap
        };
        var statusText = new TextBlock
        {
            Text = FormatOAuthStateText(account, provider.Enabled),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78
        };
        var panel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "本机账号供应商", Opacity = 0.72 },
                accountText,
                statusText,
                new TextBlock
                {
                    Text = "登录信息已加密保存在本机，无需填写 Base URL 或 API Key。",
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.68
                }
            }
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = providerName + " · 本地账号",
            PrimaryButtonText = account is null ? "登录 " + providerName : "重新登录",
            SecondaryButtonText = provider.Enabled ? "停用本机账号" : "启用本机账号",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            Content = panel
        };

        var result = await GatewayDialog.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            if (provider.Enabled)
            {
                if (provider.Kind == ProviderKind.WorkBuddyOAuth)
        {
            await StartWorkBuddyLoginAsync(provider);
            return;
        }

        await StartOAuthBrowserLoginAsync(provider);
            }
            else
            {
                await ShowMessageAsync(providerName + " 已停用", "请先启用本机账号，再开始登录。", null);
            }

            return;
        }

        if (result == ContentDialogResult.Secondary)
        {
            try
            {
                var enabled = !provider.Enabled;
                await _repository.UpsertProviderAsync(provider with { Enabled = enabled });
                await AfterSaveAsync();
            }
            catch (Exception exception)
            {
                await ShowMessageAsync("未能更新 " + providerName + " 状态", "本机账号状态未保存，请重试。", exception);
            }
        }
    }


    private async Task StartWorkBuddyLoginAsync(StoredProvider provider)
    {
        var app = (App)Application.Current;
        if (app.DefaultLocalKeyInitializationFailed)
        {
            await ShowMessageAsync("本地 Key 初始化失败", "无法创建或读取默认 Local API Key。请检查应用数据目录权限后重启程序。", null);
            return;
        }
        if (!app.GatewayRunning)
        {
            await ShowMessageAsync("网关未运行", "请先启动网关服务，再登录 WorkBuddy。", null);
            return;
        }

        // The first gateway startup may have created the default key after the
        // page loaded its initial snapshot.
        await ReloadAsync();
        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            await ShowMessageAsync("没有可用的 Local API Key", "请先在「API Key」页生成并启用一个 Local API Key。", null);
            return;
        }

        var dialog = new Controls.WorkBuddyLoginDialog
        {
            XamlRoot = Content.XamlRoot
        };

        await GatewayDialog.ShowAsync(dialog);

        if (!string.IsNullOrWhiteSpace(dialog.CapturedRefreshToken))
        {
            try
            {
                var url = GatewayHost.BuildListenUrl(app.GatewayPort) + "/admin/oauth/workbuddy/credential";
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            providerId = provider.Id,
                            refreshToken = dialog.CapturedRefreshToken,
                            accessToken = dialog.CapturedAccessToken,
                            uid = dialog.CapturedUid,
                            domain = dialog.CapturedDomain
                        }),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
                using var response = await SharedHttpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    await RefreshProviderOAuthActionButtonsAsync(provider);
                    await ShowMessageAsync("登录成功", "已保存 WorkBuddy 登录信息，后续会自动刷新。", null);
                }
                else
                {
                    var err = await response.Content.ReadAsStringAsync();
                    await ShowMessageAsync("保存失败", "保存 WorkBuddy 登录信息失败：" + err, null);
                }
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("保存失败", "无法连接网关保存登录信息：" + ex.Message, null);
            }
        }
    }
    private void ProviderOAuthLogin_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var provider = (sender as Button)?.Tag as StoredProvider ?? _currentProvider;
        if (provider is null)
        {
            return;
        }

        if (!IsOAuthProviderKind(provider.Kind))
        {
            return;
        }

        if (!provider.Enabled)
        {
            await ShowMessageAsync(GetOAuthProviderDisplayName(provider) + " 已停用", "请先启用本机账号，再开始登录。", null);
            return;
        }

        if (provider.Kind == ProviderKind.WorkBuddyOAuth)
        {
            await StartWorkBuddyLoginAsync(provider);
            return;
        }

        await StartOAuthBrowserLoginAsync(provider);
    }, nameof(ProviderOAuthLogin_Click), ShowAsyncEventFailure);

    /// <summary>Starts the provider-specific browser OAuth flow through the embedded gateway.</summary>
    private async Task StartOAuthBrowserLoginAsync(StoredProvider provider, bool modelCatalogOnly = false)
    {
        var providerName = modelCatalogOnly ? "OpenAI 模型列表" : GetOAuthProviderDisplayName(provider);
        var route = modelCatalogOnly ? "codex/catalog" : provider.Kind == ProviderKind.AntigravityOAuth ? "antigravity" : "codex";
        var supportsDeviceCodeFallback = !modelCatalogOnly && provider.Kind == ProviderKind.CodexOAuth;
        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            await ShowMessageAsync("网关未运行", "请先启动网关服务，再开始 " + providerName + " 登录。", null);
            return;
        }

        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            await ShowMessageAsync("没有可用的 Local API Key", "请先在「API Key」页创建并启用一个 Local API Key，再进行登录。", null);
            return;
        }

        if (provider.Kind == ProviderKind.AntigravityOAuth)
        {
            var notice = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Google OAuth 登录说明",
                Content = new TextBlock
                {
                    Text = "如果你的 Google 账号还没有 Cloud Code Assist 项目，登录后会自动创建一个，这可能占用 Antigravity 配额。",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "继续登录",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await GatewayDialog.ShowAsync(notice) != ContentDialogResult.Primary)
            {
                return;
            }
        }

        var listenUrl = GatewayHost.BuildListenUrl(app.GatewayPort);
        var startPath = modelCatalogOnly
            ? "/admin/oauth/codex/catalog/browser/start"
            : $"/admin/oauth/{route}/browser/start";
        var statusPath = modelCatalogOnly
            ? "/admin/oauth/codex/catalog/browser/"
            : $"/admin/oauth/{route}/browser/";
        var startUrl = listenUrl + startPath + "?providerId=" + Uri.EscapeDataString(provider.Id)
                       + (supportsDeviceCodeFallback ? "&timeoutSeconds=600" : string.Empty);
        try
        {
            using var startRequest = new HttpRequestMessage(HttpMethod.Post, startUrl);
            startRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var startResponse = await SharedHttpClient.SendAsync(startRequest);
            var startBody = await startResponse.Content.ReadAsStringAsync();
            if (!startResponse.IsSuccessStatusCode)
            {
                await ShowOAuthManagementErrorAsync(startResponse, startBody, "无法开始 " + providerName + " 登录");
                return;
            }

            if (!TryParseBrowserLoginStart(startBody, out var start, out var parseError))
            {
                await ShowMessageAsync("登录响应无效", parseError, null);
                return;
            }

            var statusUrl = listenUrl + statusPath + Uri.EscapeDataString(start.TransactionId);
            var statusText = new TextBlock
            {
                Text = $"已打开 {providerName} 登录页面，等待完成登录…",
                TextWrapping = TextWrapping.Wrap
            };
            var accountText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };
            var authorizationText = new TextBlock
            {
                Text = start.AuthorizationUri.ToString(),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Opacity = 0.72
            };
            var openButton = new Button { Content = $"重新打开 {providerName} 登录页面", HorizontalAlignment = HorizontalAlignment.Left };
            openButton.Click += (_, _) => OpenExternalUri(start.AuthorizationUri, statusText);

            var panel = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = $"请在浏览器中完成 {providerName} 登录和授权。登录成功后可返回此窗口。", TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "登录链接：", Opacity = 0.72 },
                    authorizationText,
                    openButton,
                    statusText,
                    accountText
                }
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "登录 " + providerName + "（浏览器 OAuth）",
                PrimaryButtonText = "完成",
                SecondaryButtonText = supportsDeviceCodeFallback ? "使用设备码" : string.Empty,
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false,
                Content = panel
            };

            using var pollingCancellation = new CancellationTokenSource();
            var pollingTask = PollOAuthBrowserLoginAsync(
                statusUrl,
                localApiKey,
                providerName,
                statusText,
                accountText,
                dialog,
                modelCatalogOnly,
                pollingCancellation.Token);
            var dialogResult = await GatewayDialog.ShowAsync(dialog);

            if (!pollingTask.IsCompleted)
            {
                pollingCancellation.Cancel();
                await CancelOAuthBrowserLoginAsync(statusUrl, localApiKey);
                try
                {
                    await pollingTask;
                }
                catch (OperationCanceledException)
                {
                    // 用户主动取消或切换设备码是正常流程。
                }
                catch (InvalidOperationException)
                {
                    // 对话框关闭后不再重复弹出轮询错误。
                }
            }

            if (supportsDeviceCodeFallback && dialogResult == ContentDialogResult.Secondary)
            {
                await StartCodexDeviceLoginAsync(provider);
                return;
            }

            CodexBrowserLoginStatus result;
            try
            {
                result = await pollingTask;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (InvalidOperationException exception)
            {
                await ShowMessageAsync(providerName + " 登录失败", "登录失败，错误代码：" + exception.Message, null);
                return;
            }

            if (result.Status == "succeeded")
            {
                if (provider.Kind == ProviderKind.CodexOAuth) app.AgentProgressOAuthCatalog.Forget(provider.Id);
                await ReloadAsync();
                await RefreshProviderOAuthActionButtonsAsync(provider);
            }
            else if (dialogResult == ContentDialogResult.Primary)
            {
                await ShowMessageAsync(providerName + " 尚未登录", "登录尚未完成，已取消本次登录。", null);
            }
        }
        catch (HttpRequestException exception)
        {
            await ShowMessageAsync("无法连接网关", "无法连接网关，请确认网关正在运行。", exception);
        }
        catch (TaskCanceledException)
        {
            await ShowMessageAsync("登录超时", "浏览器 OAuth 登录请求已超时，请重新开始。", null);
        }
        catch (InvalidOperationException exception)
        {
            await ShowMessageAsync(providerName + " 登录失败", "登录失败，错误代码：" + exception.Message, null);
        }
    }

    private async Task<CodexBrowserLoginStatus> PollOAuthBrowserLoginAsync(
        string statusUrl,
        string localApiKey,
        string providerName,
        TextBlock statusText,
        TextBlock accountText,
        ContentDialog dialog,
        bool modelCatalogOnly,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, statusUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var code = ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}";
                throw new InvalidOperationException(code);
            }

            if (!TryParseBrowserLoginStatus(body, out var result))
            {
                throw new InvalidOperationException("oauth_status_invalid");
            }

            if (result.Status == "pending")
            {
                statusText.DispatcherQueue.TryEnqueue(() => statusText.Text = $"已打开 {providerName} 登录页面，等待完成登录…");
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }

            statusText.DispatcherQueue.TryEnqueue(() =>
            {
                if (result.Status == "succeeded")
                {
                    statusText.Text = modelCatalogOnly
                        ? "授权成功，模型列表权限已加密保存在本机（仅用于获取列表）。"
                        : "登录成功，登录信息已加密保存在本机。";
                    accountText.Text = string.IsNullOrWhiteSpace(result.Email)
                        ? $"账号：{result.DisplayName ?? providerName + " 账号"}"
                        : $"账号：{result.DisplayName ?? providerName + " 账号"} · {result.Email}";
                }
                else
                {
                    statusText.Text = "登录未完成：" + (result.ErrorCode ?? "oauth_login_failed");
                }

                dialog.PrimaryButtonText = "关闭";
                dialog.IsPrimaryButtonEnabled = true;
            });
            return result;
        }
    }

    private async Task CancelOAuthBrowserLoginAsync(string statusUrl, string localApiKey)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, statusUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request);
        }
        catch (HttpRequestException exception)
        {
            Debug.WriteLine($"取消浏览器 OAuth 事务失败: {exception.Message}");
        }
    }

    /// <summary>Starts the loopback-only device-code management flow through the embedded gateway.</summary>
    private async Task StartCodexDeviceLoginAsync(StoredProvider provider)
    {
        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            await ShowMessageAsync("网关未运行", "请先启动网关服务，再开始 OpenAI 账号登录。", null);
            return;
        }

        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            await ShowMessageAsync("没有可用的 Local API Key", "请先在「API Key」页创建并启用一个 Local API Key，再进行登录。", null);
            return;
        }

        var listenUrl = GatewayHost.BuildListenUrl(app.GatewayPort);
        var startUrl = listenUrl + "/admin/oauth/codex/device/start?providerId=" + Uri.EscapeDataString(provider.Id) + "&timeoutSeconds=600";
        try
        {
            using var startRequest = new HttpRequestMessage(HttpMethod.Post, startUrl);
            startRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var startResponse = await SharedHttpClient.SendAsync(startRequest);
            var startBody = await startResponse.Content.ReadAsStringAsync();
            if (!startResponse.IsSuccessStatusCode)
            {
                await ShowOAuthManagementErrorAsync(startResponse, startBody, "无法开始 OpenAI 账号登录");
                return;
            }

            if (!TryParseDeviceLoginStart(startBody, out var start, out var parseError))
            {
                await ShowMessageAsync("登录响应无效", parseError, null);
                return;
            }

            var statusUrl = listenUrl + "/admin/oauth/codex/device/" + Uri.EscapeDataString(start.TransactionId);
            var statusText = new TextBlock
            {
                Text = "等待浏览器中的 OpenAI 登录完成…",
                TextWrapping = TextWrapping.Wrap
            };
            var accountText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };
            var codeText = new TextBlock
            {
                Text = start.UserCode,
                FontSize = 28,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                IsTextSelectionEnabled = true,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var verificationText = new TextBlock
            {
                Text = start.VerificationUri.ToString(),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Opacity = 0.72
            };
            var openButton = new Button { Content = "重新打开验证页面", HorizontalAlignment = HorizontalAlignment.Left };
            openButton.Click += (_, _) => OpenExternalUri(start.VerificationUri, statusText);

            var panel = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "请在浏览器完成 OpenAI 登录；如果页面要求输入设备码，请输入：", TextWrapping = TextWrapping.Wrap },
                    codeText,
                    new TextBlock { Text = "验证地址：", Opacity = 0.72 },
                    verificationText,
                    openButton,
                    statusText,
                    accountText
                }
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "登录 OpenAI 账号（Codex）",
                PrimaryButtonText = "完成",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false,
                Content = panel
            };

            using var pollingCancellation = new CancellationTokenSource();
            var pollingTask = PollCodexDeviceLoginAsync(
                statusUrl,
                localApiKey,
                statusText,
                accountText,
                dialog,
                pollingCancellation.Token);
            var dialogResult = await GatewayDialog.ShowAsync(dialog);

            if (!pollingTask.IsCompleted)
            {
                pollingCancellation.Cancel();
                await CancelCodexDeviceLoginAsync(statusUrl, localApiKey);
                try
                {
                    await pollingTask;
                }
                catch (OperationCanceledException)
                {
                    // 用户主动取消是正常流程。
                }
                return;
            }

            CodexDeviceLoginStatus result;
            try
            {
                result = await pollingTask;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (result.Status == "succeeded")
            {
                if (provider.Kind == ProviderKind.CodexOAuth) app.AgentProgressOAuthCatalog.Forget(provider.Id);
                await ReloadAsync();
                await RefreshProviderOAuthActionButtonsAsync(provider);
                return;
            }

            if (dialogResult == ContentDialogResult.Primary)
            {
                await ShowMessageAsync("OpenAI 账号尚未登录", "设备码登录尚未完成，已取消本次登录。", null);
            }
        }
        catch (HttpRequestException exception)
        {
            await ShowMessageAsync("无法连接网关", "无法连接网关，请确认网关正在运行。", exception);
        }
        catch (TaskCanceledException)
        {
            await ShowMessageAsync("登录超时", "设备码登录请求已超时，请重新开始。", null);
        }
        catch (InvalidOperationException exception)
        {
            await ShowMessageAsync("OpenAI 账号登录失败", "登录失败，错误代码：" + exception.Message, null);
        }
    }

    private async Task<CodexDeviceLoginStatus> PollCodexDeviceLoginAsync(
        string statusUrl,
        string localApiKey,
        TextBlock statusText,
        TextBlock accountText,
        ContentDialog dialog,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, statusUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var code = ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}";
                throw new InvalidOperationException(code);
            }

            if (!TryParseDeviceLoginStatus(body, out var result))
            {
                throw new InvalidOperationException("oauth_status_invalid");
            }

            if (result.Status == "pending")
            {
                statusText.DispatcherQueue.TryEnqueue(() => statusText.Text = "等待浏览器中的 OpenAI 登录完成…");
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }

            statusText.DispatcherQueue.TryEnqueue(() =>
            {
                if (result.Status == "succeeded")
                {
                    statusText.Text = "登录成功，登录信息已加密保存在本机。";
                    accountText.Text = string.IsNullOrWhiteSpace(result.Email)
                        ? $"账号：{result.DisplayName ?? "OpenAI 账号"}"
                        : $"账号：{result.DisplayName ?? "OpenAI 账号"} · {result.Email}";
                }
                else
                {
                    statusText.Text = "登录未完成：" + (result.ErrorCode ?? "oauth_login_failed");
                }

                dialog.PrimaryButtonText = "关闭";
                dialog.IsPrimaryButtonEnabled = true;
            });
            return result;
        }
    }

    private async Task CancelCodexDeviceLoginAsync(string statusUrl, string localApiKey)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, statusUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request);
        }
        catch (HttpRequestException exception)
        {
            Debug.WriteLine($"取消 OAuth 设备码事务失败: {exception.Message}");
        }
    }

    private static void OpenExternalUri(Uri uri, TextBlock statusText)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri.ToString(), UseShellExecute = true });
        }
        catch (Exception exception)
        {
            statusText.Text = "无法打开浏览器：" + exception.Message;
        }
    }

    private async Task ShowOAuthManagementErrorAsync(HttpResponseMessage response, string body, string title)
    {
        var code = ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}";
        var detail = code switch
        {
            "oauth_provider_missing" => "请先保存并启用一个 OpenAI OAuth 供应商。",
            "codex_oauth_not_configured" or "oauth_not_configured" => "OAuth 登录参数尚未加载，请重启网关后重试。",
            "oauth_provider_unreachable" => "OpenAI 登录服务暂时无法连接，请检查当前网络和代理。",
            "oauth_browser_unavailable" => "系统浏览器无法打开，请手动复制登录链接，或改用设备码登录。",
            "gateway_not_initialized" or "local_api_key_required" or "invalid_local_api_key" => "请先在「API Key」页创建并启用一个 Local API Key。",
            _ => "操作失败，错误代码：" + code
        };
        await ShowMessageAsync(title, detail, null);
    }

    private static string? ReadOAuthErrorCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out var error) &&
                   error.TryGetProperty("code", out var code) &&
                   code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryParseDeviceLoginStart(string body, out CodexDeviceLoginStart result, out string error)
    {
        result = default!;
        error = "登录信息不完整，请重试。";
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var transactionId = root.TryGetProperty("transactionId", out var transaction) ? transaction.GetString() : null;
            var verification = root.TryGetProperty("verificationUri", out var uri) ? uri.GetString() : null;
            var userCode = root.TryGetProperty("userCode", out var code) ? code.GetString() : null;
            var expiresAt = root.TryGetProperty("expiresAtUtc", out var expires) && expires.TryGetDateTimeOffset(out var parsedExpires)
                ? parsedExpires
                : DateTimeOffset.MinValue;
            if (string.IsNullOrWhiteSpace(transactionId) || string.IsNullOrWhiteSpace(userCode) ||
                !Uri.TryCreate(verification, UriKind.Absolute, out var verificationUri) ||
                expiresAt == DateTimeOffset.MinValue)
            {
                return false;
            }

            result = new CodexDeviceLoginStart(transactionId, verificationUri, userCode, expiresAt);
            error = string.Empty;
            return true;
        }
        catch (JsonException)
        {
            error = "登录返回格式异常，请重试。";
            return false;
        }
    }

    private static bool TryParseBrowserLoginStart(string body, out CodexBrowserLoginStart result, out string error)
    {
        result = default!;
        error = "登录信息不完整，请重试。";
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var transactionId = root.TryGetProperty("transactionId", out var transaction) ? transaction.GetString() : null;
            var authorization = root.TryGetProperty("authorizationUri", out var uri) ? uri.GetString() : null;
            var expiresAt = root.TryGetProperty("expiresAtUtc", out var expires) && expires.TryGetDateTimeOffset(out var parsedExpires)
                ? parsedExpires
                : DateTimeOffset.MinValue;
            if (string.IsNullOrWhiteSpace(transactionId) ||
                !Uri.TryCreate(authorization, UriKind.Absolute, out var authorizationUri) ||
                expiresAt == DateTimeOffset.MinValue)
            {
                return false;
            }

            result = new CodexBrowserLoginStart(transactionId, authorizationUri, expiresAt);
            error = string.Empty;
            return true;
        }
        catch (JsonException)
        {
            error = "登录返回格式异常，请重试。";
            return false;
        }
    }

    private static bool TryParseDeviceLoginStatus(string body, out CodexDeviceLoginStatus result)
    {
        result = default!;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusValue) ? statusValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(status))
            {
                return false;
            }

            result = new CodexDeviceLoginStatus(
                status,
                root.TryGetProperty("displayName", out var displayName) ? displayName.GetString() : null,
                root.TryGetProperty("email", out var email) ? email.GetString() : null,
                root.TryGetProperty("errorCode", out var errorCode) ? errorCode.GetString() : null);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseBrowserLoginStatus(string body, out CodexBrowserLoginStatus result)
    {
        result = default!;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusValue) ? statusValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(status))
            {
                return false;
            }

            result = new CodexBrowserLoginStatus(
                status,
                root.TryGetProperty("displayName", out var displayName) ? displayName.GetString() : null,
                root.TryGetProperty("email", out var email) ? email.GetString() : null,
                root.TryGetProperty("errorCode", out var errorCode) ? errorCode.GetString() : null);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record CodexDeviceLoginStart(string TransactionId, Uri VerificationUri, string UserCode, DateTimeOffset ExpiresAtUtc);

    private sealed record CodexDeviceLoginStatus(string Status, string? DisplayName, string? Email, string? ErrorCode);

    private sealed record CodexBrowserLoginStart(string TransactionId, Uri AuthorizationUri, DateTimeOffset ExpiresAtUtc);

    private sealed record CodexBrowserLoginStatus(string Status, string? DisplayName, string? Email, string? ErrorCode);

    private void ProviderDetailBack_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_providerAddDialogOpen) return;
        if (!await ResolveProviderCredentialDraftAsync("返回供应商列表")) return;
        // 离开详情前冲刷尚未落库的自动保存（有待保存才写，无则直接返回）。
        if (await SaveQuotaReferenceAsync() == QuotaReferenceSaveResult.Failed) return;
        if (!await ResolveBasaltDraftAsync()) return;
        ResetBasaltEditor();
        _quotaAutoSaveTimer.Stop();
        StopQuotaPolling();
        NotifyOAuthQuotaDetailLeft(_currentProvider);
        _quotaLoadVersion++; // 使在途的限额用量加载结果失效。
        _oauthQuotaLoadVersion++;
        _providerBalanceLoadVersion++;
        InvalidateProviderNetworkSettingsLoad();
        ClearProviderEditSelection();
        AddProviderButton.Visibility = Visibility.Visible;
        ProviderDetailBackTopButton.Visibility = Visibility.Collapsed;
        ProviderListPanel.Visibility = Visibility.Visible;
        ProviderDetailPanel.Visibility = Visibility.Collapsed;
        SetDetailKeyRevealed(false);
        if (_snapshot is not null)
        {
            ReloadModelCards(_snapshot,
                _snapshot.Providers.ToDictionary(static provider => provider.Id, static provider => provider.Name, StringComparer.OrdinalIgnoreCase),
                _snapshot.ProviderModels.ToDictionary(static model => model.Id, static model => model.DisplayName, StringComparer.OrdinalIgnoreCase));
        }
    }, nameof(ProviderDetailBack_Click), ShowAsyncEventFailure);

    private void ClearProviderEditSelection()
    {
        _providerAutoSaveTimer.Stop();
        _providerAutoSaveBlocked = false;
        _providerAutoSaveError = null;
        _currentProvider = null;
        _providerEditBaseline = null;
        _currentProviderId = string.Empty;
    }

    private async Task ShowProviderDetailAsync(StoredProvider provider)
    {
        InvalidateProviderNetworkSettingsLoad();
        _providerAutoSaveTimer.Stop();
        _providerAutoSaveError = null;
        _providerAutoSaveBlocked = false;
        StopQuotaPolling();
        _oauthQuotaLoadVersion++;
        _oauthQuotaEstimateActivity.Invalidate();
        _oauthQuotaHasDisplayedSnapshot = false;
        _antigravityOAuthQuotaSnapshot = null;
        _antigravityOAuthQuotaScopeKey = null;
        await CancelProviderNetworkCheckAsync();
        _currentProvider = provider;
        _providerEditBaseline = provider;
        _currentProviderId = provider.Id;
        var isOAuth = IsOAuthProviderKind(provider.Kind) || provider.Kind == ProviderKind.AcpAgent;
        var isCodexOAuth = provider.Kind == ProviderKind.CodexOAuth;
        var isWorkBuddy = provider.Kind == ProviderKind.WorkBuddyOAuth;
        _loadingProviderDetails = true;
        SetDetailKeyRevealed(false);
        DetailNameBox.Text = provider.Name;
        ConfigureAcpButton.Visibility = provider.Kind == ProviderKind.AcpAgent ? Visibility.Visible : Visibility.Collapsed;
        var isBasalt = provider.Kind == ProviderKind.Basalt;
        BasaltManagedSettingsPanel.Visibility = isBasalt ? Visibility.Visible : Visibility.Collapsed;
        BasaltHeaderControlsPanel.Visibility = isBasalt ? Visibility.Visible : Visibility.Collapsed;
        BasaltAddModelButton.Visibility = isBasalt ? Visibility.Visible : Visibility.Collapsed;
        DetailUrlBox.Text = provider.BaseUrl;
        var isBailianMedia = BailianMediaProvider.IsNativeMedia(provider.Kind);
        BailianProviderModeHint.Visibility = isBailianMedia ? Visibility.Visible : Visibility.Collapsed;
        BailianProviderModeHint.Text = provider.Kind == ProviderKind.BailianTokenPlan
            ? "阿里云百炼 · Token Plan（套餐 Credits）\n已接入转写；账号需另行实测。不会回退到按量。\n本地转写入口：POST /v1/media/transcriptions\n供应商 ID：" + provider.Id
            : isBailianMedia ? "阿里云百炼 · 普通百炼（按量）\n仅保存配置，暂不调用。换计费模式请新建独立实例。" : string.Empty;
        DetailUrlBox.Header = isBasalt ? "托管端点（只读）" : isBailianMedia ? "百炼官方端点（固定）" : provider.Kind == ProviderKind.AcpAgent ? "ACP 本机程序（在配置中管理）" : isCodexOAuth
            ? "Codex 服务地址（可留空，默认使用内置配置）"
            : provider.Kind == ProviderKind.AntigravityOAuth
                ? "Google 服务地址（自动管理）"
            : isWorkBuddy
                ? "WorkBuddy 服务地址（https://copilot.tencent.com）"
            : provider.Protocol == UpstreamProtocol.SystemOne ? "System One URL"
            : provider.Protocol == UpstreamProtocol.GoogleGemini ? "Gemini API 地址" : "OpenAI Compatible Base URL";
        DetailUrlBox.IsEnabled = !isOAuth && !isBailianMedia && !isBasalt;
        var isFixedResponses = provider.Kind == ProviderKind.SenseNovaResponsesApiKey;
        SelectProviderDetailProtocol(provider);
        DetailSystemOneProtocol.Visibility = provider.Protocol == UpstreamProtocol.SystemOne ? Visibility.Visible : Visibility.Collapsed;
        DetailProtocolBox.Visibility = isBailianMedia || isBasalt || provider.Protocol == UpstreamProtocol.SystemOne
            ? Visibility.Collapsed : Visibility.Visible;
        DetailProtocolBox.IsEnabled = !isOAuth && !isBailianMedia && !isFixedResponses && provider.Protocol != UpstreamProtocol.SystemOne;
        SystemOneModelCatalogHint.Visibility = provider.Protocol == UpstreamProtocol.SystemOne ? Visibility.Visible : Visibility.Collapsed;
        ProviderTestAllModelsButton.Visibility = isBailianMedia || provider.Protocol == UpstreamProtocol.SystemOne ? Visibility.Collapsed : Visibility.Visible;
        ProviderTestAllModelsButton.IsEnabled = !isBasalt;
        BasaltTestUnavailableHint.Visibility = isBasalt ? Visibility.Visible : Visibility.Collapsed;
        var canConfigureNative = CanConfigureBailianNativeModels(provider);
        AddProviderModelButton.Visibility = isBasalt || (isBailianMedia && !canConfigureNative) ? Visibility.Collapsed : Visibility.Visible;
        AddProviderModelButton.Content = canConfigureNative ? "添加原生模型" : "添加模型";
        var supportsMultipleProviderKeys = provider.Kind == ProviderKind.OpenAiCompatibleApiKey;
        ProviderCredentialPanel.Visibility = supportsMultipleProviderKeys && provider.Protocol != UpstreamProtocol.SystemOne
            ? Visibility.Visible : Visibility.Collapsed;
        ProviderKeyRow.Visibility = isOAuth || isBasalt ? Visibility.Collapsed : Visibility.Visible;
        DetailKeyToggleButton.Visibility = Visibility.Visible;
        DetailKeyBox.IsEnabled = !isOAuth;
        DetailKeyToggleButton.IsEnabled = !isOAuth;
        await LoadProviderNetworkSettingsAsync(provider);
        ProviderOAuthLoginButton.Visibility = Visibility.Collapsed;
        ProviderOAuthManageButton.Visibility = Visibility.Collapsed;
        try
        {
            // 解密当前 Key 填入 PasswordBox：默认密文（掩码）显示，点眼睛可看明文。
            var decryptedKey = isOAuth || isBasalt ? string.Empty : _secretProtector.Unprotect(provider.ProtectedApiKey);
            DetailKeyBox.Password = string.Equals(decryptedKey, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal)
                ? string.Empty
                : decryptedKey;
        }
        catch
        {
            DetailKeyBox.Password = string.Empty;
        }

        DetailEnabledBox.IsOn = provider.Enabled;
        DetailConcurrencyBox.Value = provider.TestConcurrency;
        DetailTimeoutBox.Value = provider.TimeoutSeconds is { } timeoutSeconds ? timeoutSeconds : double.NaN;
        LoadProviderCredentialDraft(provider);
        _loadingProviderDetails = false;
        AddProviderButton.Visibility = Visibility.Collapsed;
        ProviderDetailBackTopButton.Visibility = Visibility.Visible;
        ProviderListPanel.Visibility = Visibility.Collapsed;
        ProviderDetailPanel.Visibility = Visibility.Visible;
        UpdateProviderAutoSaveFeedback();
        _ = UiAsyncEventGuard.RunSafeAsync(() => LoadBasaltEditorAsync(provider), nameof(LoadBasaltEditorAsync), ShowAsyncEventFailure);
        // 详情页原先处于 Collapsed，首次布局时 ActualWidth 可能为 0；
        // 可见后一帧重新测量，确保宽窗口恢复双栏。
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyResponsiveLayout(ProviderDetailGrid.ActualWidth);
            ProviderEditScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        });
        if (_snapshot is not null)
        {
            ReloadModelCards(_snapshot,
                _snapshot.Providers.ToDictionary(static p => p.Id, static p => p.Name, StringComparer.OrdinalIgnoreCase),
                _snapshot.ProviderModels.ToDictionary(static model => model.Id, static model => model.DisplayName, StringComparer.OrdinalIgnoreCase));
        }

        // 限额参考：填充编辑器、先恢复 OAuth 缓存后立即刷新，并在详情页停留期间每分钟刷新。
        LoadQuotaEditor(provider);
        NotifyOAuthQuotaDetailEntered(provider);
        ProviderPerformanceRequestText.Text = "成功率：读取中…";
        ProviderPerformanceTtftText.Text = "首字延迟：读取中…";
        ProviderPerformanceSpeedText.Text = "生成速度：读取中…";
        ProviderPerformanceSamplesText.Text = string.Empty;
        _ = LoadProviderPerformanceAsync(provider.Id);
        if (isOAuth)
        {
            // Show and lay out the detail page before the async account lookup mutates its controls.
            await RefreshProviderOAuthActionButtonsAsync(provider);
        }

        if (_currentProvider?.Id != provider.Id || !IsProviderDetailVisible())
        {
            return;
        }

        await RefreshVisibleProviderQuotaAsync(restoreCachedOAuth: true);
        if (provider.Kind == ProviderKind.CodexOAuth &&
            _currentProvider?.Id == provider.Id &&
            IsProviderDetailVisible())
        {
            await LoadCodexModelUsageAsync(provider);
        }
    }

    private bool IsProviderDetailVisible()
        => ProvidersSectionState.IsLoaded &&
           ProvidersSection.Visibility == Visibility.Visible &&
           ProviderDetailPanel.Visibility == Visibility.Visible &&
           _currentProvider is not null;

    private DateTimeOffset? _lastQuotaFetchedAtUtc;
    private string? _displayedOAuthQuotaIdentity;
    private int _codexModelUsageVersion;
    private static readonly JsonSerializerOptions CodexModelUsageJson = new(JsonSerializerDefaults.Web);
    private sealed record CodexModelUsageResponse(string ProviderId, CodexModelUsageSlice Observations);
    private (string? Limit, int? Primary, int? Secondary)? _displayedCodexQuotaPeriods;
    private readonly OAuthQuotaRolloverTracker _codexOAuthRolloverTracker = new();
    private readonly Dictionary<string, OAuthQuotaFreshnessState> _oauthQuotaFreshnessByProvider = new(StringComparer.Ordinal);

    private OAuthQuotaFreshnessState GetOAuthQuotaFreshness(string providerId)
    {
        if (!_oauthQuotaFreshnessByProvider.TryGetValue(providerId, out var state))
        {
            state = new OAuthQuotaFreshnessState();
            _oauthQuotaFreshnessByProvider.Add(providerId, state);
        }
        return state;
    }

    private void NotifyOAuthQuotaDetailEntered(StoredProvider? provider)
    {
        if (provider is null || provider.Kind is not (ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        GetOAuthQuotaFreshness(provider.Id).OnEntered(now);
        if (provider.Kind == ProviderKind.AntigravityOAuth)
        {
            AntigravityQuotaReferenceView.NotifyPageEntered(now);
        }

        UpdateOAuthQuotaReferenceHeader(provider.Id, now);
    }

    private void NotifyOAuthQuotaDetailLeft(StoredProvider? provider)
    {
        if (provider is null || provider.Kind is not (ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        GetOAuthQuotaFreshness(provider.Id).OnLeft(now);
        QuotaFiveHourRing.StopAnimation();
        QuotaWeekRing.StopAnimation();
        if (provider.Kind == ProviderKind.AntigravityOAuth)
        {
            AntigravityQuotaReferenceView.NotifyPageLeft(now);
        }
    }

    private void UpdateOAuthQuotaReferenceHeader(string providerId, DateTimeOffset now)
    {
        var freshness = GetOAuthQuotaFreshness(providerId);
        QuotaReferenceUpdatedRun.Text = freshness.FormatHeaderSuffix(now);
        ToolTipService.SetToolTip(QuotaReferenceHeaderTextBlock, freshness.FormatHeaderTooltip());
    }

    private void SetQuotaReferenceUpdatedTime(DateTimeOffset? fetchedAt, DateTimeOffset now)
    {
        _lastQuotaFetchedAtUtc = fetchedAt;
        if (fetchedAt is { } timestamp)
        {
            QuotaReferenceUpdatedRun.Text = ProviderQuotaText.UpdatedAtRelative(timestamp, now);
            ToolTipService.SetToolTip(QuotaReferenceHeaderTextBlock, ProviderQuotaText.UpdatedAt(timestamp));
        }
        else
        {
            QuotaReferenceUpdatedRun.Text = string.Empty;
            ToolTipService.SetToolTip(QuotaReferenceHeaderTextBlock, null);
        }
    }

    private async Task RefreshVisibleProviderQuotaAsync(bool restoreCachedOAuth)
    {
        var provider = _currentProvider;
        if (!_isLoaded || !IsMainWindowVisible || provider is null || !IsProviderDetailVisible())
        {
            return;
        }

        StopQuotaPolling();
        _quotaLifetime = new CancellationTokenSource();
        var lifetime = _quotaLifetime;
        if (restoreCachedOAuth && provider.Kind == ProviderKind.CodexOAuth)
        {
            await RestoreCachedCodexOAuthQuotaAsync(provider);
        }
        else if (restoreCachedOAuth && provider.Kind == ProviderKind.AntigravityOAuth)
        {
            await RestoreCachedAntigravityOAuthQuotaAsync(provider);
        }

        if (lifetime != _quotaLifetime || !_isLoaded || !IsMainWindowVisible ||
            !IsProviderDetailVisible() || _currentProvider?.Id != provider.Id)
        {
            return;
        }

        if (provider.Kind == ProviderKind.CodexOAuth)
        {
            await RefreshCodexOAuthQuotaAsync(provider);
        }
        else if (provider.Kind == ProviderKind.AntigravityOAuth)
        {
            await RefreshAntigravityOAuthQuotaAsync(provider);
        }
        else
        {
            await RefreshQuotaUsageAsync();
        }

        if (_isLoaded && IsMainWindowVisible &&
            IsProviderDetailVisible() && _currentProvider?.Id == provider.Id)
        {
            if (lifetime == _quotaLifetime) ArmQuotaTimer();
        }
    }

    private void DetailKeyToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SetDetailKeyRevealed(DetailKeyToggleButton.IsChecked == true &&
            ProviderKeyRow.Visibility == Visibility.Visible && DetailKeyToggleButton.IsEnabled);
    }

    private void SetDetailKeyRevealed(bool reveal)
    {
        if (reveal)
        {
            DetailRevealedKeyBox.Text = DetailKeyBox.Password;
            DetailRevealedKeyBox.Visibility = Visibility.Visible;
            DetailKeyBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            DetailRevealedKeyBox.Visibility = Visibility.Collapsed;
            DetailRevealedKeyBox.Text = string.Empty;
            DetailRevealedKeyBox.ClearUndoRedoHistory();
            DetailKeyBox.Visibility = Visibility.Visible;
        }

        DetailKeyToggleButton.IsChecked = reveal;
        var action = reveal ? "隐藏 API Key" : "显示 API Key";
        AutomationProperties.SetName(DetailKeyToggleButton, action);
        ToolTipService.SetToolTip(DetailKeyToggleButton, action);
    }

    private void DetailRevealedKeyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DetailRevealedKeyBox.Visibility == Visibility.Visible &&
            DetailKeyBox.Password != DetailRevealedKeyBox.Text)
        {
            DetailKeyBox.Password = DetailRevealedKeyBox.Text;
        }
    }

    private static void CopySelectedProviderKey(TextBox box)
    {
        var selection = box.SelectedText;
        if (box.Visibility != Visibility.Visible || selection.Length == 0) return;
        try
        {
            var data = new DataPackage();
            data.SetText(selection);
            Clipboard.SetContentWithOptions(data, new ClipboardContentOptions
            {
                IsAllowedInHistory = false,
                IsRoamable = false
            });
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // Do not fall back to a clipboard copy that could be synced to another device.
        }
    }

    private void DetailRevealedKeyBox_CopyingToClipboard(object sender, TextControlCopyingToClipboardEventArgs e)
    {
        e.Handled = true;
        CopySelectedProviderKey(DetailRevealedKeyBox);
    }

    private void DetailRevealedKeyBox_CuttingToClipboard(object sender, TextControlCuttingToClipboardEventArgs e)
    {
        e.Handled = true;
    }

    private void DetailTimeoutBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (sender.Value <= 0)
        {
            sender.Value = double.NaN;
        }
        QueueProviderAutoSave();
    }

    private void DetailUrlBox_TextChanged(object sender, TextChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is not { } provider) return;

        if (!_loadingProviderDetails && provider.Kind == ProviderKind.OpenAiCompatibleApiKey)
            UpdateProviderCredentialDraftStatus();
        else QueueProviderAutoSave();

        var wasCommandCodePanelVisible = ProviderNetworkSettingsPanel.Visibility == Visibility.Visible;
        var hadCommandCodeSettings = _providerSavedNetworkOptions is not null ||
            ProviderNetworkSettingsPanel.Visibility == Visibility.Visible ||
            ProviderNetworkModeRadio.SelectedIndex != 0 ||
            !string.IsNullOrWhiteSpace(ProviderNetworkProxyBox.Text);
        var isCommandCode = CommandCodeProviderIdentity.IsCommandCode(provider.Kind, DetailUrlBox.Text.Trim());
        var loadTargetChanged = _loadingProviderNetworkSettings && wasCommandCodePanelVisible != isCommandCode;
        ProviderNetworkSettingsPanel.Visibility = isCommandCode ? Visibility.Visible : Visibility.Collapsed;
        ProviderNetworkCheckButton.IsEnabled = isCommandCode;
        ProviderNetworkCheckBar.IsOpen = false;
        if (!_loadingProviderDetails)
        {
            if ((isCommandCode && _providerSavedNetworkOptions is null && !_loadingProviderNetworkSettings) || loadTargetChanged)
                await LoadProviderNetworkSettingsAsync(provider, isCommandCodeOverride: isCommandCode);
            else if (!isCommandCode && hadCommandCodeSettings && !_loadingProviderNetworkSettings)
                await LoadProviderNetworkSettingsAsync(provider, isCommandCodeOverride: false);
        }
        await CancelProviderNetworkCheckAsync();
        UpdateProviderCredentialDraftStatus(scheduleSave: false);
    }, nameof(DetailUrlBox_TextChanged), ShowAsyncEventFailure);

    private async Task LoadProviderNetworkSettingsAsync(StoredProvider provider, bool? isCommandCodeOverride = null)
    {
        var loadVersion = ++_providerNetworkSettingsLoadVersion;
        _providerSavedNetworkOptions = null;
        _loadingProviderNetworkSettings = true;
        try
        {
            var isCommandCode = isCommandCodeOverride ?? (provider.Kind == ProviderKind.CommandCodeApiKey ||
                CommandCodeProviderIdentity.IsCommandCode(provider.Kind, provider.BaseUrl));
            ProviderNetworkSettingsPanel.Visibility = isCommandCode ? Visibility.Visible : Visibility.Collapsed;
            ProviderNetworkCheckBar.IsOpen = false;
            ProviderNetworkCheckButton.IsEnabled = isCommandCode;
            if (!isCommandCode)
            {
                if (!IsCurrentProviderNetworkSettingsLoad(loadVersion, provider, isCommandCode: false)) return;
                ApplyNetworkOptions(ProviderNetworkOptions.Direct);
                return;
            }

            ApplyNetworkOptions(ProviderNetworkOptions.Direct);
            var stored = await _repository.GetAppSettingAsync(ProviderNetworkSettings.Key(provider.Id));
            if (!IsCurrentProviderNetworkSettingsLoad(loadVersion, provider, isCommandCode: true)) return;
            var options = ProviderNetworkSettings.Deserialize(stored);
            _providerSavedNetworkOptions = options;
            ApplyNetworkOptions(options);
        }
        catch (Exception exception)
        {
            if (!IsCurrentProviderNetworkSettingsLoad(loadVersion, provider, isCommandCode: false)) return;
            ApplyNetworkOptions(ProviderNetworkOptions.Direct);
            ShowProviderNetworkStatus(InfoBarSeverity.Error, "无法读取网络设置，当前显示为直连。请重新打开页面后再保存。", exception);
        }
        finally
        {
            if (loadVersion == _providerNetworkSettingsLoadVersion)
                _loadingProviderNetworkSettings = false;
        }
    }

    private bool IsCurrentProviderNetworkSettingsLoad(int loadVersion, StoredProvider provider, bool isCommandCode)
        => loadVersion == _providerNetworkSettingsLoadVersion &&
           _currentProvider?.Id == provider.Id &&
           ProvidersSection.Visibility == Visibility.Visible &&
           (!isCommandCode || CommandCodeProviderIdentity.IsCommandCode(provider.Kind, DetailUrlBox.Text.Trim()));

    private void InvalidateProviderNetworkSettingsLoad()
    {
        _providerNetworkSettingsLoadVersion++;
        _loadingProviderNetworkSettings = false;
    }

    private async Task<ProviderNetworkOptions> ReadProviderNetworkOptionsAsync(StoredProvider provider)
    {
        var stored = await _repository.GetAppSettingAsync(ProviderNetworkSettings.Key(provider.Id));
        return ProviderNetworkSettings.Deserialize(stored);
    }

    private void ApplyNetworkOptions(ProviderNetworkOptions options)
    {
        ProviderNetworkModeRadio.SelectedIndex = options.Mode switch
        {
            ProviderProxyMode.System => 1,
            ProviderProxyMode.Explicit => 2,
            _ => 0
        };
        ProviderNetworkProxyBox.Text = options.ProxyUri ?? string.Empty;
        ProviderNetworkProxyBox.Visibility = options.Mode == ProviderProxyMode.Explicit ? Visibility.Visible : Visibility.Collapsed;
    }

    private ProviderNetworkOptions ReadProviderNetworkOptions()
    {
        var mode = ProviderNetworkModeRadio.SelectedIndex switch
        {
            1 => ProviderProxyMode.System,
            2 => ProviderProxyMode.Explicit,
            _ => ProviderProxyMode.Direct
        };
        var options = new ProviderNetworkOptions(mode,
            mode == ProviderProxyMode.Explicit ? ProviderNetworkProxyBox.Text.Trim() : null);
        options.Validate();
        return options.Normalize();
    }

    private void ProviderNetworkModeRadio_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_loadingProviderNetworkSettings)
        {
            return;
        }
        ProviderNetworkProxyBox.Visibility = ProviderNetworkModeRadio.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        ProviderNetworkCheckBar.IsOpen = false;
        QueueProviderAutoSave();
        await CancelProviderNetworkCheckAsync();
    }, nameof(ProviderNetworkModeRadio_SelectionChanged), ShowAsyncEventFailure);

    private void ProviderNetworkProxyBox_TextChanged(object sender, TextChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_loadingProviderNetworkSettings || ProviderNetworkCheckBar is null) return;
        ProviderNetworkCheckBar.IsOpen = false;
        QueueProviderAutoSave();
        await CancelProviderNetworkCheckAsync();
    }, nameof(ProviderNetworkProxyBox_TextChanged), ShowAsyncEventFailure);

    private async Task CancelProviderNetworkCheckAsync()
    {
        _providerNetworkCheckVersion++;
        if (ProviderNetworkCheckButton is not null)
            ProviderNetworkCheckButton.IsEnabled = _currentProvider is not null &&
                CommandCodeProviderIdentity.IsCommandCode(_currentProvider.Kind, DetailUrlBox.Text.Trim());
        var cancellation = Interlocked.Exchange(ref _providerNetworkCheckCancellation, null);
        if (cancellation is not null)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
        await Task.CompletedTask;
    }

    private void ProviderNetworkCheckButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is null || !Uri.TryCreate(DetailUrlBox.Text.Trim(), UriKind.Absolute, out var baseUri))
        {
            ShowProviderNetworkStatus(InfoBarSeverity.Error, "请先填写有效的供应商 Base URL。");
            return;
        }

        ProviderNetworkOptions network;
        try
        {
            network = ReadProviderNetworkOptions();
        }
        catch (Exception exception) when (exception is ArgumentException or UriFormatException)
        {
            ShowProviderNetworkStatus(InfoBarSeverity.Error, "代理地址格式无效。请填写有效的 HTTP / HTTPS / SOCKS5 地址（不要包含用户名、密码、路径或参数）。");
            return;
        }

        await CancelProviderNetworkCheckAsync();
        var version = _providerNetworkCheckVersion;
        var cancellation = new CancellationTokenSource();
        _providerNetworkCheckCancellation = cancellation;
        ProviderNetworkCheckButton.IsEnabled = false;
        ShowProviderNetworkStatus(InfoBarSeverity.Informational, "正在检测供应商连接…");
        try
        {
            var result = await _commandCodeConnectionProbe.CheckAsync(baseUri, network, cancellation.Token);
            if (version != _providerNetworkCheckVersion || _currentProvider is null)
            {
                return;
            }

            if (result.HttpStatus is >= 200 and < 300 && result.HasValidCatalog)
            {
                ShowProviderNetworkStatus(InfoBarSeverity.Success,
                    $"连接正常，获取到 {result.ModelCount ?? 0} 个模型（不代表 API Key 一定可用）。");
            }
            else if (result.HttpStatus is int status)
            {
                ShowProviderNetworkStatus(InfoBarSeverity.Error, $"连接已建立，但收到 HTTP {status}。");
            }
            else
            {
                ShowProviderNetworkStatus(InfoBarSeverity.Error, result.Detail);
            }
        }
        catch (OperationCanceledException)
        {
            // 页面切换或设置修改取消了旧检查。
        }
        catch (Exception exception)
        {
            if (version == _providerNetworkCheckVersion)
            {
                ShowProviderNetworkStatus(InfoBarSeverity.Error, ProviderTransportFailureClassifier.Classify(exception).Detail);
            }
        }
        finally
        {
            if (version == _providerNetworkCheckVersion)
            {
                ProviderNetworkCheckButton.IsEnabled = true;
                _providerNetworkCheckCancellation = null;
            }
            cancellation.Dispose();
        }
    }, nameof(ProviderNetworkCheckButton_Click), ShowAsyncEventFailure);

    private void ShowProviderNetworkStatus(InfoBarSeverity severity, string message, Exception? exception = null)
    {
        ProviderNetworkCheckBar.Severity = severity;
        ProviderNetworkCheckBar.Message = message;
        ProviderNetworkCheckBar.IsOpen = true;
        if (exception is not null) ProviderNetworkCheckText.Text = message;
    }

    private void LoadProviderCredentialDraft(StoredProvider provider)
    {
        _loadingProviderCredentialEditor = true;
        try
        {
            _providerCredentialDraft.Clear();
            _providerCredentialLegacyMigrationId = null;
            _providerCredentialMigrationRequested = false;
            _providerCredentialFeedback = null;
            foreach (var credential in (_snapshot?.ProviderCredentials ?? [])
                         .Where(credential => string.Equals(credential.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(static credential => credential.SortOrder))
            {
                try
                {
                    if (string.Equals(_secretProtector.Unprotect(credential.ProtectedApiKey), UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal))
                        continue;
                }
                catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
                {
                }
                _providerCredentialDraft.Add(credential);
            }

            if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle &&
                TryGetConfiguredLegacyProviderKey(provider, out var protectedLegacyKey))
            {
                _providerCredentialLegacyMigrationId = string.IsNullOrWhiteSpace(provider.PrimaryCredentialId)
                    ? Guid.NewGuid().ToString("N")
                    : provider.PrimaryCredentialId;
            }
            var normalizedDraft = ProviderCredentialInputParser.NormalizeDraft(
                provider,
                _providerCredentialDraft,
                _providerCredentialLegacyMigrationId,
                provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle &&
                TryGetConfiguredLegacyProviderKey(provider, out var legacyKey)
                    ? legacyKey
                    : null);
            _providerCredentialDraft.Clear();
            _providerCredentialDraft.AddRange(normalizedDraft);

            _providerCredentialPrimaryId = _providerCredentialLegacyMigrationId ??
                (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle
                    ? null
                    : _providerCredentialDraft.FirstOrDefault(credential =>
                        string.Equals(credential.Id, provider.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase))?.Id ??
                      _providerCredentialDraft.FirstOrDefault()?.Id);
            ProviderCredentialStrategyBox.SelectedIndex = provider.CredentialStrategy switch
            {
                ProviderCredentialStrategy.LegacySingle => 0,
                ProviderCredentialStrategy.PrimaryBackup => 1,
                ProviderCredentialStrategy.RoundRobin => 2,
                _ => 0
            };
            RefreshProviderCredentialRows(_providerCredentialPrimaryId);
            _providerCredentialBaseline = _providerCredentialDraft.ToArray();
            _providerCredentialBaselinePrimaryId = _providerCredentialPrimaryId;
            _providerCredentialBaselineStrategy = provider.CredentialStrategy;
            _providerCredentialLastDraftStrategy = provider.CredentialStrategy;
            if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
            {
                try
                {
                    var key = _secretProtector.Unprotect(provider.ProtectedApiKey);
                    DetailKeyBox.Password = string.Equals(key, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal)
                        ? string.Empty
                        : key;
                }
                catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
                {
                    DetailKeyBox.Password = string.Empty;
                }
            }
            else
            {
                DetailKeyBox.Password = string.Empty;
            }
            UpdateProviderCredentialDraftStatus();
            UpdateProviderCredentialFeedback();
        }
        finally
        {
            _loadingProviderCredentialEditor = false;
            ApplyProviderCredentialMode();
        }
    }

    private ProviderCredentialStrategy GetProviderCredentialDraftStrategy()
        => ProviderCredentialStrategyBox.SelectedIndex switch
        {
            1 => ProviderCredentialStrategy.PrimaryBackup,
            2 => ProviderCredentialStrategy.RoundRobin,
            _ => ProviderCredentialStrategy.LegacySingle
        };

    private bool IsProviderCredentialDraftDirty()
    {
        if (_currentProvider is null || _currentProvider.Kind != ProviderKind.OpenAiCompatibleApiKey) return false;
        return IsProviderCredentialListDraftDirty() || HasEditedLegacyProviderKey(_currentProvider);
    }

    private bool HasEditedLegacyProviderKey(StoredProvider provider)
    {
        var entered = DetailKeyBox.Password.Trim();
        if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle || entered.Length == 0) return false;
        try { return !string.Equals(entered, _secretProtector.Unprotect(provider.ProtectedApiKey), StringComparison.Ordinal); }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException) { return true; }
    }

    private bool IsProviderCredentialListDraftDirty()
    {
        var primaryChanged = !string.Equals(_providerCredentialPrimaryId, _providerCredentialBaselinePrimaryId, StringComparison.OrdinalIgnoreCase);
        var valuesChanged = _providerCredentialDraft.Count != _providerCredentialBaseline.Length;
        if (!valuesChanged)
        {
            foreach (var draft in _providerCredentialDraft)
            {
                var baseline = _providerCredentialBaseline.FirstOrDefault(credential =>
                    string.Equals(credential.Id, draft.Id, StringComparison.OrdinalIgnoreCase));
                if (baseline is null ||
                    !string.Equals(draft.ProviderId, baseline.ProviderId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(draft.Alias, baseline.Alias, StringComparison.Ordinal) ||
                    !string.Equals(draft.ProtectedApiKey, baseline.ProtectedApiKey, StringComparison.Ordinal) ||
                    !string.Equals(draft.BaseUrlBinding, baseline.BaseUrlBinding, StringComparison.Ordinal) ||
                    draft.ProtocolBinding != baseline.ProtocolBinding ||
                    draft.Enabled != baseline.Enabled ||
                    draft.SortOrder != baseline.SortOrder)
                {
                    valuesChanged = true;
                    break;
                }
            }
        }

        return ProviderCredentialOrderRules.HasPendingSave(_providerCredentialBaselineStrategy,
            GetProviderCredentialDraftStrategy(), _providerCredentialDraft.Count,
            _providerCredentialMigrationRequested, primaryChanged, valuesChanged);
    }

    private bool TryGetConfiguredLegacyProviderKey(StoredProvider provider, out string protectedKey)
    {
        protectedKey = provider.ProtectedApiKey;
        if (string.IsNullOrWhiteSpace(protectedKey)) return false;

        try
        {
            var key = _secretProtector.Unprotect(protectedKey);
            return !string.IsNullOrWhiteSpace(key) &&
                   !string.Equals(key, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private bool IsLegacyProviderKeyUnconfigured(StoredProvider provider)
    {
        if (string.IsNullOrWhiteSpace(provider.ProtectedApiKey)) return true;
        try
        {
            var key = _secretProtector.Unprotect(provider.ProtectedApiKey);
            return string.IsNullOrWhiteSpace(key) ||
                   string.Equals(key, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private void SelectProviderDetailProtocol(StoredProvider provider)
    {
        var protocol = provider.Protocol ?? (provider.Kind is ProviderKind.CodexOAuth or ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions);
        DetailProtocolBox.SelectedIndex = protocol switch
        {
            UpstreamProtocol.SystemOne => -1,
            UpstreamProtocol.Responses => 1,
            UpstreamProtocol.AnthropicMessages => 2,
            UpstreamProtocol.GoogleGemini => 3,
            _ => 0
        };
    }

    private UpstreamProtocol GetProviderCredentialEditorProtocol()
        => ProviderEditBaseline?.Protocol == UpstreamProtocol.SystemOne ? UpstreamProtocol.SystemOne
            : DetailProtocolBox.SelectedIndex switch
            {
                1 => UpstreamProtocol.Responses,
                2 => UpstreamProtocol.AnthropicMessages,
                3 => UpstreamProtocol.GoogleGemini,
                _ => UpstreamProtocol.ChatCompletions
            };

    private (string BaseUrl, UpstreamProtocol Protocol, string? Error) ReadProviderEndpointDraft(StoredProvider provider)
    {
        var isOAuth = IsOAuthProviderKind(provider.Kind) || provider.Kind == ProviderKind.AcpAgent;
        var isBailianMedia = BailianMediaProvider.IsNativeMedia(provider.Kind);
        var baseUrl = isBailianMedia ? BailianMediaProvider.BaseUrl(provider.Kind)
            : provider.Kind == ProviderKind.Basalt ? provider.BaseUrl : DetailUrlBox.Text.Trim();
        var protocol = provider.Kind is ProviderKind.CodexOAuth or ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses
            : isOAuth || isBailianMedia || provider.Kind == ProviderKind.Basalt
                ? provider.Protocol ?? UpstreamProtocol.ChatCompletions
                : GetProviderCredentialEditorProtocol();
        var error = !isOAuth && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpoint)
                       || endpoint.Scheme is not ("http" or "https") || string.IsNullOrEmpty(endpoint.Host))
            ? "请填写完整的 HTTP 或 HTTPS 地址。"
            : !isOAuth && protocol == UpstreamProtocol.GoogleGemini &&
                (!GeminiTextProtocolAdapter.IsOfficialEndpoint(baseUrl) || provider.Kind != ProviderKind.OpenAiCompatibleApiKey)
                ? "Gemini 原生协议须使用 Google 官方 Developer API 地址。"
                : DecisionModelProtocolPolicy.IsExplicitSystemOneEndpoint(baseUrl) != (protocol == UpstreamProtocol.SystemOne) ||
                    protocol == UpstreamProtocol.SystemOne && provider.Kind != ProviderKind.OpenAiCompatibleApiKey
                    ? "System One 协议须使用专用端点地址。"
                    : null;
        return (baseUrl, protocol, error);
    }

    private bool HasUnsavedProviderEndpointOrProtocolChange()
    {
        if (ProviderEditBaseline is not { } provider) return false;
        var draft = ReadProviderEndpointDraft(provider);
        return !ProviderCredentialEndpoint.Matches(draft.BaseUrl, provider.BaseUrl) ||
               draft.Protocol != (provider.Protocol ?? UpstreamProtocol.ChatCompletions);
    }

    private void UpdateProviderCredentialDraftStatus(bool scheduleSave = true)
    {
        var enabledCount = _providerCredentialDraft.Count(static credential => credential.Enabled);
        var strategy = GetProviderCredentialDraftStrategy();
        var saveStatus = _providerAutoSaveError is { } saveError
            ? saveError.StartsWith("设置已保存，", StringComparison.Ordinal)
                ? "设置已保存，界面同步未完成"
                : "保存未完成"
            : _providerDetailsSavePending
                ? "正在保存"
                : HasPendingProviderDetails()
                    ? "有未保存改动"
                    : "配置已保存";
        var parts = new List<string>
        {
            $"已启用 {enabledCount} / 共 {_providerCredentialDraft.Count} 把 Key",
            saveStatus
        };

        ProviderCredentialMigrationButton.IsEnabled = !_providerDetailsSavePending;

        if (HasUnsavedProviderEndpointOrProtocolChange())
            parts.Add("Base URL 或协议尚未保存");

        if (strategy == ProviderCredentialStrategy.RoundRobin)
            parts.Add("轮询模式下主 Key 仅用于默认测试与兜底");

        if (_providerCredentialDraft.Count > 0 && enabledCount == 0)
            parts.Add("目前没有启用的 Key；保存后该供应商将无法处理新请求");

        ProviderCredentialStatusText.Text = string.Join(" · ", parts.Distinct(StringComparer.Ordinal));
        var targetChanged = HasUnsavedProviderEndpointOrProtocolChange();
        var persistedIds = (_snapshot?.ProviderCredentials ?? []).Select(static credential => credential.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in ProviderCredentialRows)
        {
            row.CheckBlockedReason = targetChanged || !persistedIds.Contains(row.CredentialId) ? "保存后可检查模型列表" : null;
        }
        if (scheduleSave) QueueProviderAutoSave();
        else UpdateProviderAutoSaveFeedback();
    }

    private void UpdateProviderAutoSaveFeedback()
    {
        var provider = ProviderEditBaseline;
        var endpoint = provider is not null ? ReadProviderEndpointDraft(provider) : default;
        var validation = endpoint.Error is null ? null : string.IsNullOrWhiteSpace(endpoint.BaseUrl)
            ? string.IsNullOrWhiteSpace(provider?.BaseUrl)
                ? "尚未填写供应商地址。填写有效地址后才能使用该端点。"
                : "地址不能为空。仍保留上次保存的端点。"
            : $"{endpoint.Error} 未应用此地址，仍保留上次保存的端点。";
        var validationChanged = !string.Equals(DetailUrlValidationText.Text, validation ?? string.Empty, StringComparison.Ordinal);
        DetailUrlValidationText.Text = validation ?? string.Empty;
        DetailUrlValidationText.Visibility = validation is not null && DetailUrlBox.IsEnabled
            ? Visibility.Visible : Visibility.Collapsed;
        if (validationChanged && DetailUrlValidationText.Visibility == Visibility.Visible)
            RaiseLiveRegionChanged(DetailUrlValidationText);

        var message = _providerAutoSaveError ??
            (_providerDetailsSavePending
                ? "正在保存…"
                : HasPendingProviderDetails()
                    ? "有未保存改动"
                    : "配置已保存");
        var changed = !string.Equals(ProviderAutoSaveFeedback.Text, message, StringComparison.Ordinal);
        ProviderAutoSaveFeedback.Text = message;
        ProviderAutoSaveFeedback.Visibility = IsProviderDetailVisible() ? Visibility.Visible : Visibility.Collapsed;
        if (changed && ProviderAutoSaveFeedback.Visibility == Visibility.Visible)
            RaiseLiveRegionChanged(ProviderAutoSaveFeedback);
    }

    private bool HasPendingProviderDetails()
        => ProviderEditBaseline is { } provider && (HasUnsavedProviderBasicChanges() || IsProviderCredentialListDraftDirtyFor(provider) ||
            (ProviderKeyRow.Visibility == Visibility.Visible && HasEditedLegacyProviderKey(provider)) || HasUnsavedProviderNetworkChanges());

    private bool IsProviderCredentialListDraftDirtyFor(StoredProvider provider)
        => provider.Kind == ProviderKind.OpenAiCompatibleApiKey && IsProviderCredentialListDraftDirty();

    private bool HasUnsavedProviderNetworkChanges()
    {
        if (ProviderNetworkSettingsPanel.Visibility != Visibility.Visible) return false;
        try { return ReadProviderNetworkOptions() != (_providerSavedNetworkOptions ?? ProviderNetworkOptions.Direct); }
        catch (Exception exception) when (exception is ArgumentException or UriFormatException) { return true; }
    }

    private void QueueProviderAutoSave()
    {
        if (ProviderEditBaseline is null || _loadingProviderDetails || _loadingProviderCredentialEditor || _loadingProviderNetworkSettings ||
            _providerDetailsSavePending || !IsProviderDetailVisible()) return;
        _providerAutoSaveTimer.Stop();
        _providerAutoSaveError = null;
        _providerAutoSaveBlocked = false;
        if (HasPendingProviderDetails()) _providerAutoSaveTimer.Start();
        UpdateProviderCredentialDraftStatus(scheduleSave: false);
    }

    private void ProviderAutoSaveTimer_Tick(object? sender, object e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _providerAutoSaveTimer.Stop();
        switch (GetProviderAutoSaveAction())
        {
            case ProviderAutoSaveAction.Retry:
                _providerAutoSaveTimer.Start();
                return;
            case ProviderAutoSaveAction.Save:
                await SaveCurrentProviderDetailsAsync();
                return;
            default:
                return;
        }
    }, nameof(ProviderAutoSaveTimer_Tick), ShowAsyncEventFailure);

    private void ProviderDetailBasicChanged(object sender, RoutedEventArgs e) => QueueProviderAutoSave();

    private void ProviderDetailEditCommitted(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_providerAutoSaveBlocked) return;
        QueueProviderAutoSave();
        await FlushProviderAutoSaveAsync();
    }, nameof(ProviderDetailEditCommitted), ShowAsyncEventFailure);

    private void ProviderDetailInput_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        if (_providerAutoSaveBlocked) return;
        await FlushProviderAutoSaveAsync();
    }, nameof(ProviderDetailInput_KeyDown), ShowAsyncEventFailure);

    private ProviderAutoSaveAction GetProviderAutoSaveAction()
    {
        var hasOpenPopup = XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count != 0;
        var hasTransientBlocker = _loadingProviderDetails || _loadingProviderCredentialEditor ||
            _loadingProviderNetworkSettings || _providerDetailsSavePending || _providerCredentialSaveInProgress ||
            (_providerAutoSaveTask is { IsCompleted: false }) || _providerSort is not null ||
            _providerCredentialTestsInProgress.Count != 0 || hasOpenPopup;
        return ProviderAutoSaveStateMachine.OnDebounceElapsed(new(
            IsVisible: IsProviderDetailVisible(),
            HasPendingChanges: HasPendingProviderDetails(),
            IsBlocked: _providerAutoSaveBlocked,
            HasTransientBlocker: hasTransientBlocker));
    }

    private async Task FlushProviderAutoSaveAsync()
    {
        _providerAutoSaveTimer.Stop();
        if (_providerAutoSaveTask is { IsCompleted: false } saving)
            await saving;

        switch (GetProviderAutoSaveAction())
        {
            case ProviderAutoSaveAction.Retry:
                _providerAutoSaveTimer.Start();
                break;
            case ProviderAutoSaveAction.Save:
                await SaveCurrentProviderDetailsAsync();
                break;
        }
    }

    private void ProviderDetailConcurrencyChanged(NumberBox sender, NumberBoxValueChangedEventArgs e) => QueueProviderAutoSave();

    private void SetProviderCredentialFeedback(string? message, bool announce = false)
    {
        var changed = !string.Equals(_providerCredentialFeedback, message, StringComparison.Ordinal);
        _providerCredentialFeedback = message;
        UpdateProviderCredentialFeedback();
        if ((changed || announce) && !string.IsNullOrWhiteSpace(message))
            RaiseLiveRegionChanged(ProviderCredentialFeedbackText);
    }

    private static void RaiseLiveRegionChanged(UIElement element)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(element)
                   ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void UpdateProviderCredentialFeedback()
    {
        ProviderCredentialFeedbackText.Text = _providerCredentialFeedback ?? string.Empty;
        ProviderCredentialFeedbackText.Visibility = string.IsNullOrWhiteSpace(_providerCredentialFeedback)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private bool IsProviderCredentialMigrationLocked()
        => _currentProvider?.CredentialStrategy == ProviderCredentialStrategy.LegacySingle &&
           _providerCredentialBaselineStrategy == ProviderCredentialStrategy.LegacySingle &&
           _providerCredentialLegacyMigrationId is not null;

    private ProviderEditableMetadata ReadProviderMetadata(StoredProvider provider)
        => new(DetailNameBox.Text.Trim(), DetailEnabledBox.IsOn,
            double.IsNaN(DetailConcurrencyBox.Value) ? provider.TestConcurrency
                : (int)Math.Clamp(Math.Round(DetailConcurrencyBox.Value), 1, 128),
            double.IsNaN(DetailTimeoutBox.Value) ? null : (int)Math.Clamp(Math.Round(DetailTimeoutBox.Value), 1, 600));

    private static ProviderEditableMetadata SavedProviderMetadata(StoredProvider provider)
        => new(provider.Name, provider.Enabled, provider.TestConcurrency, provider.TimeoutSeconds);

    private bool HasUnsavedProviderBasicChanges()
        => ProviderEditBaseline is { } provider &&
           (ReadProviderMetadata(provider) != SavedProviderMetadata(provider) ||
            ReadProviderEndpointDraft(provider).Error is null && HasUnsavedProviderEndpointOrProtocolChange());

    private async Task SaveProviderMetadataOnlyAsync(StoredProvider expected, ProviderEditableMetadata metadata)
    {
        // A blank name is not a usable edit, but it need not keep a changed timeout or concurrency from being saved.
        if (string.IsNullOrWhiteSpace(metadata.Name)) metadata = metadata with { Name = expected.Name };
        if (metadata == SavedProviderMetadata(expected)) return;
        _providerEditBaseline = _currentProvider = await _repository.SaveProviderMetadataAsync(expected, metadata);
        // Refresh cards/runtime without rebuilding the editor; unresolved endpoint/key text remains available.
        await AfterSaveAsync();
    }

    private string GetProviderCredentialTestStatusText(StoredProviderCredential credential)
        => GetProviderCredentialMask(credential.ProtectedApiKey) +
           (credential.LastTestSucceeded is { } passed
               ? (credential.LastTestCode is "connection_test_passed" or "connection_test_failed"
                   ? passed ? " · 模型列表可读取" : " · 模型列表读取失败"
                   : passed ? " · 模型测试通过" : " · 模型测试失败") +
                 (credential.LastTestedAtUtc is { } tested ? $" · {tested.ToLocalTime():g}" : string.Empty)
               : " · 未检查");

    private bool EnsureLegacyProviderKeyUnchangedBeforeUpgrade()
    {
        if (_currentProvider?.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
            return true;

        if (!string.IsNullOrWhiteSpace(_currentProvider.ProtectedApiKey))
        {
            try
            {
                var savedKey = _secretProtector.Unprotect(_currentProvider.ProtectedApiKey);
                if (string.IsNullOrWhiteSpace(DetailKeyBox.Password) ||
                    string.Equals(DetailKeyBox.Password.Trim(), savedKey, StringComparison.Ordinal)) return true;
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
            {
                SetProviderCredentialFeedback("旧 Key 无法读取；为避免覆盖，请先检查并保存供应商基本信息。");
            }
        }
        else if (string.IsNullOrWhiteSpace(DetailKeyBox.Password))
        {
            return true;
        }

        ProviderCredentialStrategyBox.SelectedIndex = 0;
        SetProviderCredentialFeedback("旧 Key 有未保存改动；请等待自动保存成功，再导入或添加 Key。");
        ApplyProviderCredentialMode();
        UpdateProviderCredentialDraftStatus();
        return false;
    }

    private bool EnsureDraftSingleKeyUnchangedBeforeUpgrade()
    {
        SetProviderCredentialFeedback(null);
        if (_currentProvider?.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
            return EnsureLegacyProviderKeyUnchangedBeforeUpgrade();

        var singleCredential = ProviderCredentialOrderRules.SelectSingleKeyCredential(
            _providerCredentialDraft, _providerCredentialPrimaryId);
        if (singleCredential is not null)
        {
            try
            {
                var savedDraftKey = _secretProtector.Unprotect(singleCredential.ProtectedApiKey);
                if (string.Equals(DetailKeyBox.Password.Trim(), savedDraftKey, StringComparison.Ordinal)) return true;
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
            {
                SetProviderCredentialFeedback("单 Key 草稿中的凭据无法读取；已取消切换以防止覆盖。");
            }
        }
        else if (_providerCredentialDraft.Count == 0 && string.IsNullOrWhiteSpace(DetailKeyBox.Password)) return true;

        ProviderCredentialStrategyBox.SelectedIndex = 0;
        if (_providerCredentialFeedback is null)
            SetProviderCredentialFeedback(_currentProvider?.CredentialStrategy == ProviderCredentialStrategy.LegacySingle
                ? "旧 Key 输入有未保存修改；请等待自动保存成功，再切换为主备或轮询。"
                : "单 Key 输入有未保存修改；请等待自动保存成功，再切换策略。");
        ApplyProviderCredentialMode();
        UpdateProviderCredentialDraftStatus();
        return false;
    }

    private bool EnsureDraftSingleKeyUnchangedBeforeAddingCredential()
    {
        if (GetProviderCredentialDraftStrategy() != ProviderCredentialStrategy.LegacySingle) return true;

        string expectedKey;
        try
        {
            if (_providerCredentialDraft.Count == 1)
                expectedKey = _secretProtector.Unprotect(_providerCredentialDraft[0].ProtectedApiKey);
            else if (_providerCredentialDraft.Count == 0 && _currentProvider?.CredentialStrategy == ProviderCredentialStrategy.LegacySingle &&
                     !string.IsNullOrWhiteSpace(_currentProvider.ProtectedApiKey))
                expectedKey = _secretProtector.Unprotect(_currentProvider.ProtectedApiKey);
            else
                expectedKey = string.Empty;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            SetProviderCredentialFeedback("当前单 Key 无法读取；请先检查并保存，再添加其他凭据。");
            return false;
        }

        if (string.Equals(expectedKey, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal)) expectedKey = string.Empty;
        if (string.Equals(DetailKeyBox.Password.Trim(), expectedKey, StringComparison.Ordinal)) return true;

        SetProviderCredentialFeedback(_currentProvider?.CredentialStrategy == ProviderCredentialStrategy.LegacySingle
            ? "旧 Key 有未保存改动；请等待自动保存成功，再添加其他 Key。"
            : "单 Key 有未保存改动；请等待自动保存成功，再添加其他 Key。");
        return false;
    }

    private void ApplyProviderCredentialMode()
    {
        if (_currentProvider is null || _currentProvider.Kind != ProviderKind.OpenAiCompatibleApiKey) return;
        var showManagedEditor = ProviderCredentialOrderRules.ShowsManagedEditor(_currentProvider.CredentialStrategy);
        ProviderManagedCredentialPanel.Visibility = showManagedEditor ? Visibility.Visible : Visibility.Collapsed;
        ProviderCredentialMigrationPanel.Visibility = showManagedEditor ? Visibility.Collapsed : Visibility.Visible;
        if (!showManagedEditor)
        {
            var legacy = _providerCredentialDraft.FirstOrDefault();
            ProviderSingleKeyStatus.Text = legacy is null
                ? "单 Key 模式 · 未配置 API Key"
                : $"单 Key 模式 · {GetProviderCredentialMask(legacy.ProtectedApiKey)}";
        }
        if (showManagedEditor) SetDetailKeyRevealed(false);
        ProviderKeyRow.Visibility = showManagedEditor ? Visibility.Collapsed : Visibility.Visible;
        DetailKeyBox.IsEnabled = !showManagedEditor && !_providerDetailsSavePending;
        DetailKeyToggleButton.IsEnabled = DetailKeyBox.IsEnabled;
        ProviderCredentialList.Visibility = Visibility.Visible;
        ProviderCredentialEmptyState.Visibility = _providerCredentialDraft.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProviderCredentialBulkActions.Visibility = _providerCredentialDraft.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var enabled = !_providerDetailsSavePending && !_providerCredentialSaveInProgress && _providerCredentialTestsInProgress.Count == 0;
        if (!enabled && _providerSort?.Item is ProviderCredentialRow) CancelProviderReorder();
        ProviderCredentialPanel.IsHitTestVisible = enabled;
        ProviderCredentialPanel.Opacity = enabled ? 1 : 0.65;
        ProviderCredentialStrategyBox.IsEnabled = enabled;
        ProviderCredentialList.IsEnabled = enabled;
        ProviderCredentialPasteButton.IsEnabled = enabled;
        ProviderCredentialAddSingleButton.IsEnabled = enabled;
        ProviderCredentialEnableAllButton.IsEnabled = enabled && _providerCredentialTestsInProgress.Count == 0;
        ProviderCredentialDisableAllButton.IsEnabled = enabled && _providerCredentialTestsInProgress.Count == 0;
    }

    private void RefreshProviderCredentialRows(string? primaryCredentialId = null)
    {
        if (_providerSort?.Item is ProviderCredentialRow) CancelProviderReorder();
        if (primaryCredentialId is not null)
        {
            _providerCredentialPrimaryId = primaryCredentialId;
        }
        else
        {
            primaryCredentialId = _providerCredentialPrimaryId;
        }
        var migrationLocked = IsProviderCredentialMigrationLocked();
        var ordered = _providerCredentialDraft.OrderBy(static item => item.SortOrder).ToArray();
        _synchronizingProviderCredentialRows = true;
        try
        {
            var expectedIds = ordered.Select(static credential => credential.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var retainedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var existingIndex = ProviderCredentialRows.Count - 1; existingIndex >= 0; existingIndex--)
            {
                var row = ProviderCredentialRows[existingIndex];
                if (expectedIds.Contains(row.CredentialId) && retainedIds.Add(row.CredentialId)) continue;
                row.PropertyChanged -= ProviderCredentialRow_PropertyChanged;
                ProviderCredentialRows.RemoveAt(existingIndex);
            }

            for (var index = 0; index < ordered.Length; index++)
            {
                var credential = ordered[index];
                var row = ProviderCredentialRows.FirstOrDefault(item =>
                    string.Equals(item.CredentialId, credential.Id, StringComparison.OrdinalIgnoreCase));
                if (row is null)
                {
                    row = new ProviderCredentialRow(
                        credential,
                        string.Empty,
                        isPrimary: false,
                        hasMultipleRows: ordered.Length > 1,
                        migrationLocked,
                        _providerCredentialTestsInProgress.Contains(credential.Id));
                    row.PropertyChanged += ProviderCredentialRow_PropertyChanged;
                    ProviderCredentialRows.Insert(Math.Min(index, ProviderCredentialRows.Count), row);
                }

                var currentIndex = ProviderCredentialRows.IndexOf(row);
                if (currentIndex != index) ProviderCredentialRows.Move(currentIndex, index);
                row.Update(
                    credential,
                    GetProviderCredentialTestStatusText(credential) + (migrationLocked ? " · 迁移锁定" : string.Empty),
                    string.Equals(credential.Id, primaryCredentialId, StringComparison.OrdinalIgnoreCase),
                    ordered.Length > 1,
                    migrationLocked,
                    _providerCredentialTestsInProgress.Contains(credential.Id));
            }
        }
        finally
        {
            _synchronizingProviderCredentialRows = false;
        }
        UpdateProviderCredentialDraftStatus();
        ApplyProviderCredentialMode();
    }

    private void ProviderCredentialRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_synchronizingProviderCredentialRows || _loadingProviderCredentialEditor ||
            sender is not ProviderCredentialRow row) return;
        if (e.PropertyName == nameof(ProviderCredentialRow.Alias))
        {
            UpdateProviderCredential(row.CredentialId, credential => credential with { Alias = row.Alias.Trim() });
            SetProviderCredentialFeedback(null);
        }
        else if (e.PropertyName == nameof(ProviderCredentialRow.IsEnabled))
        {
            UpdateProviderCredential(row.CredentialId, credential => credential with { Enabled = row.IsEnabled });
            SetProviderCredentialFeedback(null);
        }
    }

    private void ProviderCredentialStrategy_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_loadingProviderCredentialEditor || _currentProvider is null) return;
        var strategy = GetProviderCredentialDraftStrategy();
        var previousStrategy = _providerCredentialLastDraftStrategy;
        if (previousStrategy != ProviderCredentialStrategy.LegacySingle && strategy == ProviderCredentialStrategy.LegacySingle)
        {
            var selected = ProviderCredentialOrderRules.SelectSingleKeyCredential(
                _providerCredentialDraft, _providerCredentialPrimaryId);
            if (!ProviderCredentialOrderRules.CanReturnToSingle(selected))
            {
                RestoreProviderCredentialStrategySelection(previousStrategy);
                SetProviderCredentialFeedback(selected is null
                    ? "请先选择一把主 Key，再切回单 Key 模式。"
                    : "当前主 Key 已停用。请先启用它，才能切回没有独立启停开关的单 Key 模式。");
                return;
            }

            var selectedCredential = selected!;
            string selectedKey;
            try { selectedKey = _secretProtector.Unprotect(selectedCredential.ProtectedApiKey); }
            catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
            {
                RestoreProviderCredentialStrategySelection(previousStrategy);
                SetProviderCredentialFeedback("API Key 无法读取；已取消切换到单 Key 模式。");
                return;
            }

            if (_providerCredentialDraft.Count > 1)
            {
                var discardedCount = _providerCredentialDraft.Count - 1;
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "切换为单 Key？",
                    Content = $"将保留主 Key“{selectedCredential.Alias}”，并从本机配置中删除其他 {discardedCount} 把 Key。确认后将自动保存，无法通过多 Key 列表恢复。",
                    PrimaryButtonText = "仅保留主 Key",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await GatewayDialog.ShowWorkAsync(confirm, XamlRoot) != ContentDialogResult.Primary ||
                    _currentProvider is null || previousStrategy != _providerCredentialLastDraftStrategy ||
                    !_providerCredentialDraft.Any(item => string.Equals(item.Id, selectedCredential.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    RestoreProviderCredentialStrategySelection(previousStrategy);
                    return;
                }
            }

            _providerCredentialDraft.Clear();
            _providerCredentialDraft.Add(selectedCredential);
            _providerCredentialPrimaryId = selectedCredential.Id;
            DetailKeyBox.Password = string.Equals(selectedKey, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal)
                ? string.Empty
                : selectedKey;
        }
        if (_providerCredentialLastDraftStrategy == ProviderCredentialStrategy.LegacySingle &&
            strategy != ProviderCredentialStrategy.LegacySingle && !EnsureDraftSingleKeyUnchangedBeforeUpgrade())
        {
            UpdateProviderCredentialDraftStatus();
            return;
        }
        if (_providerCredentialLastDraftStrategy == ProviderCredentialStrategy.LegacySingle &&
            strategy != ProviderCredentialStrategy.LegacySingle)
            DetailKeyBox.Password = string.Empty;
        if (strategy == ProviderCredentialStrategy.LegacySingle &&
            _providerCredentialDraft.Count > 1)
        {
            RestoreProviderCredentialStrategySelection(_providerCredentialLastDraftStrategy);
            SetProviderCredentialFeedback("单 Key 模式只能保留一把 Key。请先切回主备或轮询模式，再删除多余 Keys。");
            return;
        }
        _providerCredentialLastDraftStrategy = strategy;
        SetProviderCredentialFeedback(null);
        ApplyProviderCredentialMode();
        UpdateProviderCredentialDraftStatus();
    }, nameof(ProviderCredentialStrategy_SelectionChanged), ShowAsyncEventFailure);

    private void DetailProtocolBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingProviderDetails && _currentProvider?.Kind == ProviderKind.OpenAiCompatibleApiKey)
            UpdateProviderCredentialDraftStatus();
        else QueueProviderAutoSave();
    }

    private void DetailKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DetailRevealedKeyBox is { Visibility: Visibility.Visible } &&
            DetailRevealedKeyBox.Text != DetailKeyBox.Password)
        {
            DetailRevealedKeyBox.Text = DetailKeyBox.Password;
        }
        if (_currentProvider?.Kind == ProviderKind.OpenAiCompatibleApiKey)
            UpdateProviderCredentialDraftStatus();
        else QueueProviderAutoSave();
    }

    private void ProviderCredentialEnableAll_Click(object sender, RoutedEventArgs e)
        => SetProviderCredentialsEnabled(true);

    private void ProviderCredentialDisableAll_Click(object sender, RoutedEventArgs e)
        => SetProviderCredentialsEnabled(false);

    private void SetProviderCredentialsEnabled(bool enabled)
    {
        if (_providerCredentialSaveInProgress || _providerCredentialTestsInProgress.Count > 0) return;
        for (var index = 0; index < _providerCredentialDraft.Count; index++)
        {
            _providerCredentialDraft[index] = _providerCredentialDraft[index] with { Enabled = enabled };
        }
        RefreshProviderCredentialRows();
        UpdateProviderCredentialDraftStatus();
        SetProviderCredentialFeedback(null);
    }

    private void ProviderCredentialTest_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Button { Tag: string credentialId } || _currentProvider is not { } current ||
            _providerDetailsSavePending || _providerCredentialSaveInProgress || !_providerCredentialTestsInProgress.Add(credentialId)) return;

        if (HasUnsavedProviderEndpointOrProtocolChange())
        {
            _providerCredentialTestsInProgress.Remove(credentialId);
            SetProviderCredentialFeedback("Base URL 或协议尚未保存；请等待自动保存成功，再检查该 Key。");
            RefreshProviderCredentialRows();
            return;
        }

        var credentialIsPersisted = _snapshot?.ProviderCredentials?.Any(credential =>
            string.Equals(credential.ProviderId, current.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase)) == true;
        if (!credentialIsPersisted)
        {
            _providerCredentialTestsInProgress.Remove(credentialId);
            SetProviderCredentialFeedback("新 Key 尚未保存；请等待自动保存成功，再检查。");
            RefreshProviderCredentialRows();
            return;
        }

        RefreshProviderCredentialRows();
        ApplyProviderCredentialMode();
        try
        {
            await TestProviderConnectionAsync(current, credentialId, showDialog: false);
        }
        finally
        {
            _providerCredentialTestsInProgress.Remove(credentialId);
            RefreshProviderCredentialRows();
            ApplyProviderCredentialMode();
        }
    }, nameof(ProviderCredentialTest_Click), ShowAsyncEventFailure);

    private void ProviderCredentialAddSingle_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is not { } provider ||
            !EnsureLegacyProviderKeyUnchangedBeforeUpgrade() ||
            !EnsureDraftSingleKeyUnchangedBeforeAddingCredential()) return;

        var firstKey = _providerCredentialDraft.Count == 0;
        var aliasBox = new TextBox { Header = "Key 别名（可选）", PlaceholderText = "例如：生产 Key", MaxLength = 128 };
        aliasBox.Text = string.Empty;
        var keyBox = new PasswordBox { Header = "API Key", PasswordRevealMode = PasswordRevealMode.Hidden };
        var enableBox = new CheckBox { Content = "添加后启用", IsChecked = firstKey };
        AutomationProperties.SetName(aliasBox, "API Key 别名，可选");
        AutomationProperties.SetAutomationId(aliasBox, "ProviderCredentialSingleAliasBox");
        AutomationProperties.SetName(keyBox, "API Key");
        AutomationProperties.SetAutomationId(keyBox, "ProviderCredentialSingleKeyBox");
        AutomationProperties.SetAutomationId(enableBox, "ProviderCredentialSingleEnableBox");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "添加单个 API Key",
            Content = new StackPanel { Spacing = 8, Children = { aliasBox, keyBox, enableBox } },
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        var value = keyBox.Password.Trim();
        var alias = aliasBox.Text.Trim();
        keyBox.Password = string.Empty;
        if (result != ContentDialogResult.Primary || _currentProvider?.Id != provider.Id) return;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || value.Any(char.IsControl))
        {
            SetProviderCredentialFeedback("API Key 不能为空、不能超过 8192 个字符，也不能包含控制字符；未添加。");
            return;
        }
        if (_providerCredentialDraft.Count >= 100)
        {
            SetProviderCredentialFeedback("每个供应商最多保存 100 把 Key；未添加。");
            return;
        }

        var hash = HashCredential(value);
        try
        {
            foreach (var credential in _providerCredentialDraft)
            {
                if (HashCredential(_secretProtector.Unprotect(credential.ProtectedApiKey)) == hash)
                {
                    SetProviderCredentialFeedback("该 API Key 已存在；未添加重复凭据。");
                    return;
                }
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            SetProviderCredentialFeedback("已有凭据无法解密，已停止添加以防止重复保存。");
            return;
        }

        if (alias.Length == 0) alias = GetNextProviderCredentialAlias();
        if (alias.Length > 128)
        {
            SetProviderCredentialFeedback("Key 别名不能超过 128 个字符；未添加。");
            return;
        }
        if (_providerCredentialDraft.Any(credential => string.Equals(credential.Alias.Trim(), alias, StringComparison.OrdinalIgnoreCase)))
        {
            SetProviderCredentialFeedback("Key 别名已存在，请换一个别名。");
            return;
        }

        var credentialId = Guid.NewGuid().ToString("N");
        string protectedKey;
        try
        {
            protectedKey = _secretProtector.Protect(value);
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidOperationException or PlatformNotSupportedException)
        {
            SetProviderCredentialFeedback("API Key 加密失败，未添加；请检查本机数据保护服务后重试。");
            return;
        }
        _providerCredentialDraft.Add(new StoredProviderCredential(
            credentialId,
            provider.Id,
            alias,
            protectedKey,
            provider.BaseUrl,
            provider.Protocol ?? UpstreamProtocol.ChatCompletions,
            Enabled: enableBox.IsChecked == true,
            SortOrder: _providerCredentialDraft.Count * 10));
        RestoreManagedProviderCredentialStrategyAfterAddingKey();
        _providerCredentialPrimaryId ??= credentialId;
        RefreshProviderCredentialRows();
        SetProviderCredentialFeedback(enableBox.IsChecked == true
            ? "已添加并启用 Key，等待自动保存。"
            : "已添加 Key（停用），等待自动保存。");
    }, nameof(ProviderCredentialAddSingle_Click), ShowAsyncEventFailure);

    private string GetNextProviderCredentialAlias()
    {
        var usedAliases = _providerCredentialDraft.Select(static credential => credential.Alias)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var index = 1;
        var candidate = $"Key {index}";
        while (!usedAliases.Add(candidate)) candidate = $"Key {++index}";
        return candidate;
    }

    private void ProviderCredentialPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string credentialId }) return;
        if (IsProviderCredentialMigrationLocked())
        {
            SetProviderCredentialFeedback("旧 Key 尚未完成迁移；首次保存后它会成为主 Key，随后才能切换主 Key。");
            return;
        }
        _providerCredentialPrimaryId = credentialId;
        if (GetProviderCredentialDraftStrategy() == ProviderCredentialStrategy.PrimaryBackup)
            MoveProviderCredentialToFront(credentialId);
        SetProviderCredentialFeedback(null);
        RefreshProviderCredentialRows(credentialId);
        UpdateProviderCredentialDraftStatus();
    }

    private void RestoreProviderCredentialStrategySelection(ProviderCredentialStrategy strategy)
    {
        ProviderCredentialStrategyBox.SelectedIndex = strategy switch
        {
            ProviderCredentialStrategy.LegacySingle => 0,
            ProviderCredentialStrategy.PrimaryBackup => 1,
            ProviderCredentialStrategy.RoundRobin => 2,
            _ => 0
        };
        ApplyProviderCredentialMode();
    }

    private void RestoreManagedProviderCredentialStrategyAfterAddingKey()
    {
        if (_providerCredentialDraft.Count < 2) return;
        var strategy = ProviderCredentialOrderRules.GetManagedStrategyAfterAddingKey(
            _providerCredentialBaselineStrategy, GetProviderCredentialDraftStrategy());
        RestoreProviderCredentialStrategySelection(strategy);
    }

    private string? _providerCredentialPrimaryId;

    private void MoveProviderCredentialToFront(string credentialId)
    {
        var index = _providerCredentialDraft.FindIndex(credential =>
            string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase));
        if (index <= 0) return;
        var credential = _providerCredentialDraft[index];
        _providerCredentialDraft.RemoveAt(index);
        _providerCredentialDraft.Insert(0, credential);
        for (var order = 0; order < _providerCredentialDraft.Count; order++)
            _providerCredentialDraft[order] = _providerCredentialDraft[order] with { SortOrder = order * 10 };
    }

    private bool CanReorderProviderCredential(ProviderCredentialRow row)
        => row.CanReorder && IsProviderDetailVisible() &&
           string.Equals(_currentProvider?.Id, row.Credential.ProviderId, StringComparison.OrdinalIgnoreCase) &&
           !_providerCredentialSaveInProgress && _providerCredentialTestsInProgress.Count == 0 &&
           !IsProviderCredentialMigrationLocked();

    private bool MoveProviderCredential(ProviderCredentialRow row, int targetIndex)
    {
        if (!CanReorderProviderCredential(row) ||
            !ProviderCredentialOrderRules.TryMove(_providerCredentialDraft, row.CredentialId, targetIndex,
                GetProviderCredentialDraftStrategy(), ref _providerCredentialPrimaryId)) return false;
        RefreshProviderCredentialRows();
        SetProviderCredentialFeedback(null);
        return true;
    }

    private void ProviderCredentialRename_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not MenuFlyoutItem { Tag: string credentialId } || _currentProvider is not { } provider) return;
        var row = ProviderCredentialRows.FirstOrDefault(item => item.CredentialId == credentialId);
        if (row is null) return;
        var input = new TextBox { Header = "Key 别名", Text = row.Alias, MaxLength = 128 };
        AutomationProperties.SetAutomationId(input, "ProviderCredentialRenameInput");
        AutomationProperties.SetName(input, "Key 别名");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "重命名 API Key", Content = input, PrimaryButtonText = "重命名",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary ||
            _currentProvider?.Id != provider.Id || !ProviderCredentialRows.Contains(row)) return;
        var alias = input.Text.Trim();
        if (alias.Length == 0 || alias.Any(char.IsControl) || _providerCredentialDraft.Any(item =>
            item.Id != credentialId && string.Equals(item.Alias, alias, StringComparison.OrdinalIgnoreCase)))
        {
            SetProviderCredentialFeedback("别名不能为空、重复或包含控制字符。");
            return;
        }
        row.Alias = alias;
    }, nameof(ProviderCredentialRename_Click), ShowAsyncEventFailure);

    private void ProviderCredentialReplace_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is null || sender is not FrameworkElement { Tag: string credentialId }) return;
        if (IsProviderCredentialMigrationLocked())
        {
            SetProviderCredentialFeedback("首次保存完成前，所有 Key 的替换已锁定；请等旧 Key 自动迁移完成。");
            return;
        }
        var providerId = _currentProvider.Id;
        var existing = _providerCredentialDraft.FirstOrDefault(credential =>
            string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;
        var passwordBox = new PasswordBox { Header = "新的 API Key", PasswordRevealMode = PasswordRevealMode.Hidden };
        AutomationProperties.SetName(passwordBox, "新的 API Key");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"替换“{existing.Alias}”",
            Content = passwordBox,
            PrimaryButtonText = "替换 Key",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        var value = passwordBox.Password.Trim();
        passwordBox.Password = string.Empty;
        if (result != ContentDialogResult.Primary || _currentProvider?.Id != providerId) return;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || value.Any(char.IsControl))
        {
            SetProviderCredentialFeedback("新 Key 不能为空、不能超过 8192 个字符，也不能包含控制字符；未保存。");
            return;
        }
        var hash = HashCredential(value);
        try
        {
            foreach (var credential in _providerCredentialDraft.Where(item => !string.Equals(item.Id, credentialId, StringComparison.OrdinalIgnoreCase)))
            {
                if (HashCredential(_secretProtector.Unprotect(credential.ProtectedApiKey)) == hash)
                {
                    SetProviderCredentialFeedback("新 Key 与其他凭据重复；未保存。");
                    return;
                }
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            SetProviderCredentialFeedback("另一个凭据无法解密，已停止替换以防止重复保存。");
            return;
        }

        var index = _providerCredentialDraft.FindIndex(item => string.Equals(item.Id, credentialId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        var replacementId = Guid.NewGuid().ToString("N");
        var protocol = _currentProvider.Protocol ?? UpstreamProtocol.ChatCompletions;
        string protectedKey;
        try
        {
            protectedKey = _secretProtector.Protect(value);
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidOperationException or PlatformNotSupportedException)
        {
            SetProviderCredentialFeedback("新 Key 加密失败，原凭据未更改；请检查本机数据保护服务后重试。");
            return;
        }
        _providerCredentialDraft[index] = existing with
        {
            Id = replacementId,
            ProtectedApiKey = protectedKey,
            BaseUrlBinding = _currentProvider.BaseUrl,
            ProtocolBinding = protocol,
            LastTestedAtUtc = null,
            LastTestSucceeded = null,
            LastTestCode = null
        };
        if (string.Equals(_providerCredentialPrimaryId, credentialId, StringComparison.OrdinalIgnoreCase))
            _providerCredentialPrimaryId = replacementId;
        RefreshProviderCredentialRows();
        SetProviderCredentialFeedback("Key 替换正在自动保存；原 Responses 续聊仍绑定旧凭据。");
    }, nameof(ProviderCredentialReplace_Click), ShowAsyncEventFailure);

    private void ProviderCredentialDelete_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not FrameworkElement { Tag: string credentialId } || _currentProvider is not { } provider) return;
        if (IsProviderCredentialMigrationLocked())
        {
            SetProviderCredentialFeedback("首次保存完成前，所有 Key 的删除已锁定；请等旧 Key 自动迁移完成。");
            return;
        }
        var credential = _providerCredentialDraft.FirstOrDefault(item => string.Equals(item.Id, credentialId, StringComparison.OrdinalIgnoreCase));
        if (credential is null) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除 API Key",
            Content = $"删除“{credential.Alias}”？新的请求将无法使用它。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await GatewayDialog.ShowWorkAsync(confirm, XamlRoot) != ContentDialogResult.Primary ||
            _currentProvider?.Id != provider.Id || !_providerCredentialDraft.Contains(credential)) return;
        if (IsProviderCredentialMigrationLocked())
        {
            SetProviderCredentialFeedback("旧 Key 尚未完成迁移；首次保存完成前，所有 Key 的删除操作保持锁定。");
            return;
        }
        _providerCredentialDraft.RemoveAll(item => string.Equals(item.Id, credentialId, StringComparison.OrdinalIgnoreCase));
        if (string.Equals(_providerCredentialPrimaryId, credentialId, StringComparison.OrdinalIgnoreCase))
            _providerCredentialPrimaryId = _providerCredentialDraft.FirstOrDefault()?.Id;
        ProviderCredentialEmptyState.Visibility = _providerCredentialDraft.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshProviderCredentialRows();
        UpdateProviderCredentialDraftStatus();
        SetProviderCredentialFeedback(null);
    }, nameof(ProviderCredentialDelete_Click), ShowAsyncEventFailure);

    private void UpdateProviderCredential(string credentialId, Func<StoredProviderCredential, StoredProviderCredential> update)
    {
        var index = _providerCredentialDraft.FindIndex(credential => string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        _providerCredentialDraft[index] = update(_providerCredentialDraft[index]);
        UpdateProviderCredentialDraftStatus();
    }

    private void ProviderCredentialPaste_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var providerId = _currentProvider?.Id;
        try
        {
            var clipboard = Clipboard.GetContent();
            if (!clipboard.Contains(StandardDataFormats.Text))
            {
                SetProviderCredentialFeedback("剪贴板中没有文本。请复制一把或多把 API Key 后重试。");
                return;
            }

            await ImportProviderCredentialsAsync(providerId, await clipboard.GetTextAsync());
        }
        catch (Exception)
        {
            SetProviderCredentialFeedback("无法读取剪贴板文本；请检查剪贴板内容后重试。");
        }
    }, nameof(ProviderCredentialPaste_Click), ShowAsyncEventFailure);

    private async Task ImportProviderCredentialsAsync(string? providerId, string input)
    {
        if (_currentProvider is not { } provider || provider.Id != providerId) return;
        if (!EnsureLegacyProviderKeyUnchangedBeforeUpgrade() || !EnsureDraftSingleKeyUnchangedBeforeAddingCredential()) return;
        var existingValues = new List<string>(_providerCredentialDraft.Count);
        try
        {
            foreach (var credential in _providerCredentialDraft)
            {
                var value = _secretProtector.Unprotect(credential.ProtectedApiKey);
                if (!string.Equals(value, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal))
                    existingValues.Add(value);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            SetProviderCredentialFeedback("已有凭据无法解密，已停止导入以免覆盖或重复保存。");
            return;
        }

        var parsed = ProviderCredentialInputParser.Parse(input, existingValues);
        if (parsed.Error is not null)
        {
            SetProviderCredentialFeedback(parsed.Error);
            return;
        }

        if (_providerCredentialDraft.Count + parsed.Candidates.Count > ProviderCredentialInputParser.MaximumCredentialCount)
        {
            SetProviderCredentialFeedback("每个供应商最多保存 100 把 Key；本次导入超过上限。");
            return;
        }
        var effective = parsed.Candidates;
        var enableBox = new CheckBox { Content = "添加后启用", IsChecked = _providerCredentialDraft.Count == 0 };
        AutomationProperties.SetAutomationId(enableBox, "ProviderCredentialPasteEnableBox");
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = $"可新增 {effective.Count}；重复 {parsed.DuplicateCount}；空行 {parsed.EmptyLineCount}；无效 {parsed.InvalidCount}。",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock
        {
            Text = effective.Count == 0
                ? "没有可导入的新 Key。"
                : string.Join(Environment.NewLine, effective.Select(candidate =>
                    $"第 {candidate.LineNumber} 行：可导入 {candidate.Mask}")),
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas")
        });
        content.Children.Add(enableBox);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "预览 API Key 导入",
            Content = new ScrollViewer { MaxHeight = 480, Content = content },
            PrimaryButtonText = effective.Count == 0 ? "关闭" : "追加有效 Key",
            CloseButtonText = "取消",
            DefaultButton = effective.Count == 0 ? ContentDialogButton.Close : ContentDialogButton.Primary
        };
        if (effective.Count == 0)
        {
            await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
            return;
        }
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary ||
            _currentProvider is not { } current || current.Id != provider.Id || current.CredentialRevision != provider.CredentialRevision) return;

        var usedAliases = _providerCredentialDraft.Select(static credential => credential.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = new List<StoredProviderCredential>(effective.Count);
        try
        {
            foreach (var candidate in effective)
            {
                var aliasBase = $"Key {_providerCredentialDraft.Count + additions.Count + 1}";
                var alias = aliasBase;
                var suffix = 2;
                while (!usedAliases.Add(alias)) alias = $"{aliasBase} ({suffix++})";
                var protocol = provider.Protocol ?? UpstreamProtocol.ChatCompletions;
                additions.Add(new StoredProviderCredential(
                    Guid.NewGuid().ToString("N"), provider.Id, alias, _secretProtector.Protect(candidate.Value),
                    provider.BaseUrl, protocol, Enabled: enableBox.IsChecked == true,
                    SortOrder: (_providerCredentialDraft.Count + additions.Count) * 10));
            }
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidOperationException or PlatformNotSupportedException)
        {
            SetProviderCredentialFeedback("API Key 加密失败，未导入任何凭据；请检查本机数据保护服务后重试。");
            return;
        }
        _providerCredentialDraft.AddRange(additions);
        RestoreManagedProviderCredentialStrategyAfterAddingKey();
        _providerCredentialPrimaryId ??= _providerCredentialDraft.FirstOrDefault()?.Id;
        RefreshProviderCredentialRows();
        SetProviderCredentialFeedback(null);
    }

    private async Task<bool> ResolveProviderCredentialDraftAsync(string action)
    {
        _providerAutoSaveTimer.Stop();
        if (_providerAutoSaveTask is { IsCompleted: false } saving) await saving;
        if (!HasPendingProviderDetails()) return true;
        if (!_providerAutoSaveBlocked && await SaveCurrentProviderDetailsAsync()) return true;
        if (XamlRoot is not { } root || VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count != 0) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "供应商设置尚未保存",
            Content = $"{action}前请修正未保存的设置，或丢弃改动并恢复上次保存的配置。",
            PrimaryButtonText = "丢弃改动",
            CloseButtonText = "继续编辑",
            DefaultButton = ContentDialogButton.Close
        };
        AutomationProperties.SetAutomationId(dialog, "ProviderUnsavedChangesDialog");
        var result = await GatewayDialog.ShowWorkAsync(dialog, root);
        if (result == ContentDialogResult.Primary)
        {
            if (_currentProvider is { } provider) await ShowProviderDetailAsync(provider);
            return true;
        }
        return false;
    }

    internal bool HasProviderChangesBeforeExit()
        => IsProviderDetailVisible() &&
           (_providerDetailsSavePending || HasPendingProviderDetails() ||
            _quotaReferenceAutoSave.HasPendingChanges || _quotaReferenceAutoSave.IsSaving ||
            _basaltEditorBusy || _basaltHasDraft?.Invoke() == true);

    internal async Task<bool> ResolveProviderChangesBeforeExitAsync()
    {
        if ((_providerAutoSaveTask is { IsCompleted: false } || HasPendingProviderDetails()) &&
            !await ResolveProviderCredentialDraftAsync("退出应用"))
        {
            return false;
        }

        return !IsProviderDetailVisible() ||
               (await SaveQuotaReferenceAsync() != QuotaReferenceSaveResult.Failed && await ResolveBasaltDraftAsync());
    }

    private static string HashCredential(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private string GetProviderCredentialMask(string protectedKey)
    {
        try
        {
            var key = _secretProtector.Unprotect(protectedKey);
            return string.Equals(key, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal)
                ? "未配置"
                : MaskProviderCredential(key);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            return "凭据不可读取";
        }
    }

    private static string MaskProviderCredential(string value)
        => value.Length <= 4 ? new string('*', value.Length) : "••••" + value[^4..];

    private Task<bool> SaveCurrentProviderDetailsAsync()
    {
        if (_providerAutoSaveTask is { IsCompleted: false } saving) return saving;
        return _providerAutoSaveTask = RunProviderAutoSaveAsync();
    }

    private async Task<bool> RunProviderAutoSaveAsync()
    {
        if (_providerDetailsSavePending || _providerCredentialTestsInProgress.Count != 0) return false;
        _providerAutoSaveTimer.Stop();
        _providerDetailsSavePending = true;
        _providerAutoSaveError = null;
        // Keep focus in the next text field while blocking edits to the snapshot being saved.
        var textInputs = new[] { DetailNameBox, DetailUrlBox, DetailRevealedKeyBox, ProviderNetworkProxyBox };
        var previousReadOnly = textInputs.Select(static input => input.IsReadOnly).ToArray();
        foreach (var input in textInputs) input.IsReadOnly = true;
        var inputs = new Control[] { DetailProtocolBox, DetailKeyBox, DetailKeyToggleButton, DetailEnabledBox,
            DetailConcurrencyBox, DetailTimeoutBox, ProviderNetworkModeRadio };
        var previousEnabled = inputs.Select(static input => input.IsEnabled).ToArray();
        foreach (var input in inputs) input.IsEnabled = false;
        UpdateProviderCredentialDraftStatus(scheduleSave: false);
        ApplyProviderCredentialMode();
        try
        {
            if (await SaveProviderDetailsCoreAsync()) return true;
            _providerAutoSaveBlocked = HasPendingProviderDetails();
            if (_providerAutoSaveBlocked) _providerAutoSaveError ??= "未保存，请检查设置后重试。";
            return false;
        }
        catch (Exception)
        {
            _providerAutoSaveBlocked = true;
            _providerAutoSaveError = "自动保存未完成，请检查设置后重试。";
            return false;
        }
        finally
        {
            for (var i = 0; i < textInputs.Length; i++) textInputs[i].IsReadOnly = previousReadOnly[i];
            for (var i = 0; i < inputs.Length; i++) inputs[i].IsEnabled = previousEnabled[i];
            _providerDetailsSavePending = false;
            ApplyProviderCredentialMode();
            UpdateProviderCredentialDraftStatus(scheduleSave: false);
        }
    }

    private void ProviderCredentialMigration_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_providerDetailsSavePending || _currentProvider is not { Kind: ProviderKind.OpenAiCompatibleApiKey, CredentialStrategy: ProviderCredentialStrategy.LegacySingle }) return;
        if (HasPendingProviderDetails() && !await SaveCurrentProviderDetailsAsync()) return;
        if (_currentProvider is not { Kind: ProviderKind.OpenAiCompatibleApiKey, CredentialStrategy: ProviderCredentialStrategy.LegacySingle } ||
            !EnsureLegacyProviderKeyUnchangedBeforeUpgrade()) return;
        _providerCredentialMigrationRequested = true;
        await SaveCurrentProviderDetailsAsync();
    }, nameof(ProviderCredentialMigration_Click), ShowAsyncEventFailure);

    private async Task<bool> SaveProviderDetailsCoreAsync()
    {
        if (ProviderEditBaseline is not { } baseline) return false;
        var existing = baseline;
        var metadata = ReadProviderMetadata(baseline);
        var (baseUrl, protocol, endpointError) = ReadProviderEndpointDraft(baseline);
        if (endpointError is not null)
        {
            await SaveProviderMetadataOnlyAsync(baseline, metadata);
            if (!HasPendingProviderDetails()) return true;
            _providerAutoSaveError = "地址尚未应用。请修正地址，再保存其他待处理的更改。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(metadata.Name))
        {
            _providerAutoSaveError = "未保存：供应商名称不能为空。";
            return false;
        }

        if (_snapshot?.Providers.Any(provider => provider.Id == baseline.Id) == true &&
            !HasUnsavedProviderEndpointOrProtocolChange() && !IsProviderCredentialListDraftDirtyFor(baseline) &&
            !(ProviderKeyRow.Visibility == Visibility.Visible && HasEditedLegacyProviderKey(baseline)) &&
            !HasUnsavedProviderNetworkChanges())
        {
            await SaveProviderMetadataOnlyAsync(baseline, metadata);
            return true;
        }

        var isOAuth = IsOAuthProviderKind(existing.Kind) || existing.Kind == ProviderKind.AcpAgent;
        var isApiKey = !isOAuth && existing.Kind != ProviderKind.AcpAgent;
        var isBailianMedia = BailianMediaProvider.IsNativeMedia(existing.Kind);
        var isMultikey = isApiKey && existing.Kind == ProviderKind.OpenAiCompatibleApiKey;
        var strategy = GetProviderCredentialDraftStrategy();
        if (isMultikey) SynchronizeProviderCredentialDraftFromRows();

        var enteredKey = DetailKeyBox.Password.Trim();
        var oldKey = string.Empty;
        if (isApiKey && !isMultikey)
        {
            try { oldKey = _secretProtector.Unprotect(existing.ProtectedApiKey); }
            catch { oldKey = string.Empty; }
            if (string.Equals(oldKey, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal)) oldKey = string.Empty;
            if (isBailianMedia && enteredKey.Length > 0 && !BailianMediaProvider.AcceptsApiKey(existing.Kind, enteredKey))
            {
                _providerAutoSaveError = "未保存：密钥与百炼计费模式不匹配。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(oldKey) && string.IsNullOrWhiteSpace(enteredKey) &&
                (!isBailianMedia || DetailEnabledBox.IsOn))
            {
                _providerAutoSaveError = "未保存：请先填写 API Key。";
                return false;
            }
            if (existing.Kind is ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey &&
                !OpenCodeApiKeyFormat.IsSingleToken(enteredKey.Length == 0 ? oldKey : enteredKey))
            {
                _providerAutoSaveError = "未保存：请填写单个 OpenCode API Key，不要包含空格或配置文字。";
                return false;
            }
        }

        var updated = existing with
        {
            Name = metadata.Name,
            BaseUrl = baseUrl,
            Enabled = metadata.Enabled,
            TestConcurrency = metadata.TestConcurrency,
            TimeoutSeconds = metadata.TimeoutSeconds,
            Protocol = protocol
        };

        IReadOnlyList<StoredProviderCredential> credentials = isMultikey
            ? _providerCredentialDraft.ToArray()
            : Array.Empty<StoredProviderCredential>();
        string? primaryCredentialId = null;
        var legacyKeyIsUnconfigured = false;
        var hasTransportTargetChange = !ProviderCredentialEndpoint.Matches(existing.BaseUrl, updated.BaseUrl) ||
                                      (existing.Protocol ?? UpstreamProtocol.ChatCompletions) != (updated.Protocol ?? UpstreamProtocol.ChatCompletions);

        if (isMultikey)
        {
            var singleKeyEdited = HasEditedLegacyProviderKey(existing);
            strategy = ProviderCredentialOrderRules.ResolveSaveStrategy(existing.CredentialStrategy,
                _providerCredentialLastDraftStrategy, strategy, _providerCredentialMigrationRequested, _providerCredentialDraft.Count);
            if (existing.CredentialStrategy == ProviderCredentialStrategy.LegacySingle && strategy != ProviderCredentialStrategy.LegacySingle)
                legacyKeyIsUnconfigured = IsLegacyProviderKeyUnconfigured(existing);
            if (strategy == ProviderCredentialStrategy.LegacySingle &&
                existing.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
            {
                var selected = ProviderCredentialOrderRules.SelectSingleKeyCredential(credentials, _providerCredentialPrimaryId);
                if (selected is null || !selected.Enabled)
                {
                    SetProviderCredentialFeedback("请启用所选主 Key 后再保存为单 Key 模式。");
                    return false;
                }
                updated = updated with { ProtectedApiKey = selected.ProtectedApiKey };
                primaryCredentialId = selected.Id;
                legacyKeyIsUnconfigured = false;
                credentials = [];
            }
            else if (strategy == ProviderCredentialStrategy.LegacySingle)
            {
                credentials = [];
                primaryCredentialId = existing.PrimaryCredentialId ?? _providerCredentialLegacyMigrationId;
                if (singleKeyEdited)
                {
                    if (enteredKey.Length > 8192 || enteredKey.Any(char.IsControl) || enteredKey == UnconfiguredProviderApiKeyMarker)
                    {
                        SetProviderCredentialFeedback("API Key 格式无效，未保存。");
                        return false;
                    }
                    try { updated = updated with { ProtectedApiKey = _secretProtector.Protect(enteredKey) }; }
                    catch (Exception exception) when (exception is CryptographicException or InvalidOperationException or PlatformNotSupportedException)
                    {
                        SetProviderCredentialFeedback("API Key 加密失败，配置未保存。");
                        return false;
                    }
                    primaryCredentialId = existing.PrimaryCredentialId ?? Guid.NewGuid().ToString("N");
                    legacyKeyIsUnconfigured = false;
                }
            }
            else if (singleKeyEdited)
            {
                SetProviderCredentialFeedback("请先保存单 Key 改动，再启用多 Key 管理。");
                return false;
            }
            if (!TryValidateProviderCredentialDraft(strategy)) return false;
            if (strategy != ProviderCredentialStrategy.LegacySingle && ProviderCredentialOrderRules.RequiresNoEnabledKeysConfirmation(updated.Enabled,
                _providerCredentialBaseline.Any(static item => item.Enabled), credentials.Any(static item => item.Enabled)))
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot, Title = "停用所有 API Key？", Content = "保存后，该供应商将无法处理新请求。",
                    PrimaryButtonText = "停用", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
                };
                if (await GatewayDialog.ShowWorkAsync(confirm, XamlRoot) != ContentDialogResult.Primary)
                {
                    LoadProviderCredentialDraft(existing);
                    return false;
                }
            }
            if (hasTransportTargetChange)
            {
                credentials = credentials.Select(credential => credential with
                {
                    BaseUrlBinding = updated.BaseUrl,
                    ProtocolBinding = updated.Protocol ?? UpstreamProtocol.ChatCompletions,
                    LastTestedAtUtc = null,
                    LastTestSucceeded = null,
                    LastTestCode = null
                }).ToArray();
            }
            if (strategy != ProviderCredentialStrategy.LegacySingle) primaryCredentialId = _providerCredentialPrimaryId;
            if (existing.CredentialStrategy == ProviderCredentialStrategy.LegacySingle &&
                strategy != ProviderCredentialStrategy.LegacySingle && _providerCredentialLegacyMigrationId is not null)
            {
                var legacy = credentials.FirstOrDefault(credential =>
                    string.Equals(credential.Id, _providerCredentialLegacyMigrationId, StringComparison.OrdinalIgnoreCase));
                if (legacy is null)
                {
                    SetProviderCredentialFeedback("首次切换多 Key 时必须保留原 Key；请重新打开供应商详情后保存。");
                    return false;
                }
                if (!string.Equals(legacy.ProtectedApiKey, existing.ProtectedApiKey, StringComparison.Ordinal))
                {
                    SetProviderCredentialFeedback("首次切换多 Key 前原 Key 不能替换；请先保存完成迁移。");
                    return false;
                }
                primaryCredentialId = legacy.Id;
            }
        }
        else if (isApiKey)
        {
            var keyChanged = !string.IsNullOrWhiteSpace(enteredKey) && !string.Equals(enteredKey, oldKey, StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(enteredKey) && !string.IsNullOrWhiteSpace(oldKey))
                enteredKey = oldKey;
            if (!string.IsNullOrWhiteSpace(enteredKey) && (keyChanged || string.IsNullOrWhiteSpace(existing.ProtectedApiKey)))
            {
                try { updated = updated with { ProtectedApiKey = _secretProtector.Protect(enteredKey), CredentialRevision = existing.CredentialRevision + 1 }; }
                catch (Exception exception) when (exception is CryptographicException or InvalidOperationException or PlatformNotSupportedException)
                {
                    _providerAutoSaveError = "未保存：本机数据保护服务无法加密 API Key。";
                    return false;
                }
            }
            legacyKeyIsUnconfigured = string.IsNullOrWhiteSpace(enteredKey);
        }

        string? settingKey = null;
        string? settingValue = null;
        ProviderNetworkOptions? network = null;
        var isCommandCode = updated.Kind == ProviderKind.CommandCodeApiKey ||
                            CommandCodeProviderIdentity.IsCommandCode(updated.Kind, updated.BaseUrl);
        if (isCommandCode)
        {
            if (_loadingProviderNetworkSettings || _providerSavedNetworkOptions is null)
            {
                _providerAutoSaveError = "未保存：无法读取已保存的网络设置，请重新打开供应商详情。";
                return false;
            }
            try { network = ReadProviderNetworkOptions(); settingKey = ProviderNetworkSettings.Key(updated.Id); settingValue = ProviderNetworkSettings.Serialize(network); }
            catch (Exception exception) when (exception is ArgumentException or UriFormatException)
            {
                _providerAutoSaveError = "未保存：请填写不含凭据、路径或参数的 HTTP / HTTPS / SOCKS5 代理地址。";
                return false;
            }
        }

        if (isApiKey && hasTransportTargetChange &&
            (existing.CredentialStrategy != ProviderCredentialStrategy.LegacySingle ||
             !IsLegacyProviderKeyUnconfigured(existing)))
        {
            var rebind = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "确认更改 API Key 目标",
                Content = "确认后，供应商的 API Key 将可用于新的 Base URL 和协议。请确认新目标可信；现有 Key 的测试结果将清除。",
                PrimaryButtonText = "确认更改",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await GatewayDialog.ShowWorkAsync(rebind, XamlRoot) != ContentDialogResult.Primary)
            {
                DetailUrlBox.Text = baseline.BaseUrl;
                SelectProviderDetailProtocol(baseline);
                await SaveProviderMetadataOnlyAsync(baseline, metadata);
                return !HasPendingProviderDetails();
            }
            updated = updated with { ConfirmCredentialEndpointRebind = true };
        }

        _providerCredentialSaveInProgress = true;
        ApplyProviderCredentialMode();
        var persisted = false;
        try
        {
            if (isMultikey)
            {
                await _repository.SaveProviderConfigurationAsync(new ProviderConfigurationSaveRequest(
                    updated,
                    ProviderId: null,
                    ExpectedCredentialRevision: baseline.CredentialRevision,
                    CredentialStrategy: strategy,
                    Credentials: credentials,
                    PrimaryCredentialId: primaryCredentialId,
                    LegacyKeyIsUnconfigured: legacyKeyIsUnconfigured,
                    AppSettingKey: settingKey,
                    AppSettingValue: settingValue,
                    ExpectedProvider: baseline));
            }
            else
            {
                await _repository.SaveExistingProviderDetailsAsync(baseline, updated, settingKey, settingValue);
            }
            persisted = true;
            _providerSavedNetworkOptions = network;
            await AfterSaveAsync();
            if (_currentProvider is { } savedProvider)
            {
                _providerEditBaseline = savedProvider;
                LoadProviderCredentialDraft(savedProvider);
                LoadProviderBalancePanel(savedProvider);
            }
            SetProviderCredentialFeedback(null);
            return true;
        }
        catch (Exception)
        {
            _providerAutoSaveError = persisted
                ? "设置已保存，但界面未能同步；请重新打开供应商详情。"
                : "自动保存失败，请检查设置或重新打开供应商详情。";
            _providerAutoSaveBlocked = true;
            return persisted;
        }
        finally
        {
            _providerCredentialSaveInProgress = false;
            ApplyProviderCredentialMode();
        }
    }

    private bool TryValidateProviderCredentialDraft(ProviderCredentialStrategy strategy)
    {
        if (_providerCredentialDraft.Count > ProviderCredentialInputParser.MaximumCredentialCount)
        {
            SetProviderCredentialFeedback("每个供应商最多保存 100 把 Key；请先删除多余凭据。");
            return false;
        }
        if (_providerCredentialDraft.Any(static credential =>
                string.IsNullOrWhiteSpace(credential.Alias) ||
                credential.Alias.Trim().Length > 128 ||
                credential.Alias.Any(char.IsControl)))
        {
            SetProviderCredentialFeedback("Key 别名不能为空、不能超过 128 个字符，也不能包含控制字符。");
            return false;
        }
        if (_providerCredentialDraft.Select(static credential => credential.Alias.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() != _providerCredentialDraft.Count)
        {
            SetProviderCredentialFeedback("Key 别名不能重复，请修改重复项后再保存。");
            return false;
        }
        if (strategy != ProviderCredentialStrategy.LegacySingle &&
            _providerCredentialDraft.Count > 0 &&
            (_providerCredentialPrimaryId is null ||
             _providerCredentialDraft.All(credential =>
                 !string.Equals(credential.Id, _providerCredentialPrimaryId, StringComparison.OrdinalIgnoreCase))))
        {
            SetProviderCredentialFeedback("请选择一把主 Key 后再保存。");
            return false;
        }
        return true;
    }

    private void SynchronizeProviderCredentialDraftFromRows()
    {
        var rows = ProviderCredentialRows.ToArray();
        for (var index = 0; index < _providerCredentialDraft.Count; index++)
        {
            var credential = _providerCredentialDraft[index];
            var row = rows.FirstOrDefault(item =>
                string.Equals(item.CredentialId, credential.Id, StringComparison.OrdinalIgnoreCase));
            if (row is null) continue;
            _providerCredentialDraft[index] = credential with { Alias = row.Alias.Trim(), Enabled = row.IsEnabled };
        }
    }

    private void ProviderDetailDelete_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is not { } selected || _basaltEditorBusy) return;
        await ConfirmAndDeleteProviderAsync(selected.Id, fromDetail: true);
    }, nameof(ProviderDetailDelete_Click), ShowAsyncEventFailure);

    private bool _providerDeletionInProgress;

    private async Task ConfirmAndDeleteProviderAsync(string providerId, bool fromDetail)
    {
        if (_providerDeletionInProgress) return;
        _providerDeletionInProgress = true;
        try
        {
            var snapshot = await _repository.LoadAsync();
            var provider = snapshot.Providers.FirstOrDefault(candidate => candidate.Id == providerId);
            if (provider is null || (fromDetail && _currentProvider?.Id != providerId)) return;

            var modelCount = snapshot.ProviderModels.Count(model => model.ProviderId == providerId);
            var warning = new List<string>();
            if (IsOAuthProviderKind(provider.Kind))
                warning.Add("会移除此供应商在本机绑定的 OAuth 账号、凭据和相关授权记录。再次使用时需要重新登录；不会撤销上游账号的授权。");
            if (provider.Kind == ProviderKind.AcpAgent)
                warning.Add("会清除此供应商的本地 ACP 配置和托管登录资料；不会修改外部客户端的配置。");
            if (modelCount > 0)
                warning.Add($"会删除 {modelCount} 个模型，使用这些模型的路由或竞争池可能受影响。");
            warning.Add("此操作无法撤销。");
            if (!await ConfirmDeleteAsync($"删除供应商「{provider.Name}」？", string.Join(Environment.NewLine, warning))) return;

            if (fromDetail)
            {
                if (_currentProvider?.Id != providerId || _basaltEditorBusy) return;
                if (!await ResolveProviderCredentialDraftAsync("删除供应商") || _currentProvider?.Id != providerId) return;
                if (await SaveQuotaReferenceAsync() == QuotaReferenceSaveResult.Failed || _currentProvider?.Id != providerId) return;
            }

            if (provider.Kind == ProviderKind.AcpAgent)
            {
                await AcpConfigurationTransaction.DeleteAsync(
                    new AcpAgentConfigurationStore(_dataDirectories),
                    providerId,
                    () => _repository.DeleteProviderAsync(providerId));
            }
            else
            {
                if (provider.Kind == ProviderKind.Basalt && GetBasaltManager() is { } manager)
                    await manager.StopAsync(providerId);
                await _repository.DeleteProviderAsync(providerId);
            }

            ((App)Application.Current).AgentProgressOAuthCatalog.Forget(providerId);
            _oauthQuotaFreshnessByProvider.Remove(providerId);
            if (_currentProvider?.Id == providerId)
            {
                StopQuotaPolling();
                NotifyOAuthQuotaDetailLeft(provider);
                _quotaLoadVersion++;
                _oauthQuotaLoadVersion++;
                InvalidateProviderNetworkSettingsLoad();
                ResetBasaltEditor();
                ClearProviderEditSelection();
                AddProviderButton.Visibility = Visibility.Visible;
                ProviderDetailBackTopButton.Visibility = Visibility.Collapsed;
                ProviderListPanel.Visibility = Visibility.Visible;
                ProviderDetailPanel.Visibility = Visibility.Collapsed;
                SetDetailKeyRevealed(false);
            }
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能完成删除操作", "请刷新供应商列表确认当前状态。", exception);
        }
        finally
        {
            _providerDeletionInProgress = false;
        }
    }

    // ---------- 供应商限额参考与官方余额 ----------
    // 本地限额估算只读取网关请求账本，不影响路由；官方余额由独立的只读接口按需获取。

    private void ProviderBalanceRefresh_Click(object sender, RoutedEventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await RefreshProviderBalanceAsync(_currentProvider);
    }, nameof(ProviderBalanceRefresh_Click), ShowAsyncEventFailure);

    private async Task RefreshProviderBalanceAsync(StoredProvider? provider)
    {
        if (provider is null || IsOAuthProviderKind(provider.Kind))
        {
            return;
        }

        if (IsProviderDetailVisible() && _currentProvider?.Id == provider.Id &&
            !await ResolveProviderCredentialDraftAsync("刷新余额")) return;

        if (IsProviderDetailVisible() && _currentProvider?.Id == provider.Id &&
            await SaveQuotaReferenceAsync() == QuotaReferenceSaveResult.Failed)
        {
            return;
        }
        provider = _currentProvider;
        if (provider is null)
        {
            return;
        }

        var balanceConfiguration = GatewayConfigurationJson.DeserializeQuotaReference(provider.QuotaReferenceJson);
        var customEndpoint = balanceConfiguration.CustomBalanceEndpointUrl?.Trim();
        if (!balanceConfiguration.BalanceEnabled ||
            (string.IsNullOrWhiteSpace(customEndpoint) && !ProviderBalanceClient.TryResolve(provider.BaseUrl, out _)) ||
            (!string.IsNullOrWhiteSpace(customEndpoint) && !ProviderBalanceClient.TryValidateCustomEndpoint(customEndpoint, out _)))
        {
            return;
        }

        var credentialId = provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle
            ? null
            : await ChooseProviderCredentialForTestAsync(provider, "查询余额");
        if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle && credentialId is null)
            return;

        var version = ++_providerBalanceLoadVersion;
        ProviderBalanceRefreshButton.IsEnabled = false;
        ProviderBalanceText.Text = "正在读取供应商账户余额…";
        try
        {
            var app = (App)Application.Current;
            if (!app.GatewayRunning)
            {
                ApplyProviderBalanceError(version, provider, "gateway_not_running");
                return;
            }

            var localApiKey = ResolveLocalApiKeyForDisplay();
            if (string.IsNullOrWhiteSpace(localApiKey))
            {
                ApplyProviderBalanceError(version, provider, "local_api_key_required");
                return;
            }

            var balanceUrl = GatewayHost.BuildListenUrl(app.GatewayPort) +
                             "/admin/providers/" + Uri.EscapeDataString(provider.Id) + "/balance" +
                             (credentialId is null ? string.Empty : "?credentialId=" + Uri.EscapeDataString(credentialId));
            using var request = new HttpRequestMessage(HttpMethod.Get, balanceUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                ApplyProviderBalanceError(version, provider, ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}");
                return;
            }

            if (!TryParseProviderBalanceSnapshot(body, out var snapshot) || !IsCurrentProviderBalanceRequest(version, provider))
            {
                if (IsCurrentProviderBalanceRequest(version, provider))
                {
                    ApplyProviderBalanceError(version, provider, "provider_balance_response_invalid");
                }

                return;
            }

            var lines = snapshot.Values.Select(FormatProviderBalanceValue).ToList();
            var credentialAlias = _snapshot?.ProviderCredentials?.FirstOrDefault(credential =>
                string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase))?.Alias;
            if (credentialAlias is not null) lines.Insert(0, "API Key：" + credentialAlias);
            if (!string.IsNullOrWhiteSpace(snapshot.StatusText))
            {
                lines.Insert(0, snapshot.StatusText);
            }

            var updatedAt = snapshot.FetchedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
            lines.Add("更新于 " + updatedAt);
            ProviderBalanceText.Text = string.Join(Environment.NewLine, lines);
        }
        catch (HttpRequestException)
        {
            ApplyProviderBalanceError(version, provider, "provider_balance_unreachable");
        }
        catch (TaskCanceledException)
        {
            ApplyProviderBalanceError(version, provider, "provider_balance_timeout");
        }
        catch (JsonException)
        {
            ApplyProviderBalanceError(version, provider, "provider_balance_response_invalid");
        }
        catch (InvalidOperationException)
        {
            ApplyProviderBalanceError(version, provider, "provider_balance_response_invalid");
        }
        finally
        {
            if (IsCurrentProviderBalanceRequest(version, provider))
            {
                ProviderBalanceRefreshButton.IsEnabled = true;
            }
        }
    }

    private static string FormatProviderBalanceValue(ProviderBalanceValue value)
    {
        var amount = value.Amount.ToString("0.####", CultureInfo.CurrentCulture);
        var formatted = value.Currency switch
        {
            "CNY" => "¥" + amount,
            "USD" => "$" + amount,
            "Credits" => amount + " Credits",
            _ => amount
        };
        return $"{value.Label}：{formatted}";
    }

    private void LoadProviderBalancePanel(StoredProvider provider)
    {
        _providerBalanceLoadVersion++;
        ProviderBalanceRefreshButton.IsEnabled = true;
        ProviderBalanceText.Text = "尚未获取";

        if (provider.Kind == ProviderKind.CodexOAuth)
        {
            ProviderBalancePanel.Visibility = Visibility.Collapsed;
            ProviderBalanceRefreshButton.Visibility = Visibility.Collapsed;
            ProviderBalanceHintText.Text = string.Empty;
            return;
        }

        var isOAuth = IsOAuthProviderKind(provider.Kind) || provider.Kind == ProviderKind.AcpAgent;
        _providerBalanceEditorLoading = true;
        try
        {
            var reference = GatewayConfigurationJson.DeserializeQuotaReference(provider.QuotaReferenceJson);
            ProviderBalanceEnabledToggle.IsOn = reference.BalanceEnabled;
            ProviderBalanceEndpointBox.Text = reference.CustomBalanceEndpointUrl ?? string.Empty;
            ProviderBalanceBody.Visibility = reference.BalanceEnabled ? Visibility.Visible : Visibility.Collapsed;
            ProviderBalancePanel.Visibility = !isOAuth && QuotaMasterToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            ProviderBalanceText.Text = "尚未获取";
            UpdateProviderBalanceControls(provider.BaseUrl);
        }
        finally
        {
            _providerBalanceEditorLoading = false;
        }
    }

    private void ProviderBalanceEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_providerBalanceEditorLoading || _currentProvider is null)
        {
            return;
        }

        ProviderBalanceBody.Visibility = ProviderBalanceEnabledToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        UpdateProviderBalanceControls(_currentProvider.BaseUrl);
        ScheduleQuotaAutoSave();
    }

    private void ProviderBalanceEndpoint_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_providerBalanceEditorLoading || _currentProvider is null)
        {
            return;
        }

        UpdateProviderBalanceControls(_currentProvider.BaseUrl);
        ScheduleQuotaAutoSave();
    }

    private void UpdateProviderBalanceControls(string baseUrl)
    {
        var endpoint = ProviderBalanceEndpointBox.Text.Trim();
        var hasCustomEndpoint = !string.IsNullOrWhiteSpace(endpoint);
        var customValid = hasCustomEndpoint && ProviderBalanceClient.TryValidateCustomEndpoint(endpoint, out _);
        var officialSupported = ProviderBalanceClient.TryResolve(baseUrl, out _);
        var enabled = ProviderBalanceEnabledToggle.IsOn;
        ProviderBalanceRefreshButton.Visibility = enabled && (customValid || (!hasCustomEndpoint && officialSupported))
            ? Visibility.Visible
            : Visibility.Collapsed;

        ProviderBalanceHintText.Text = hasCustomEndpoint
            ? customValid
                ? "仅在点击“获取余额”时，向此 HTTPS 地址发送供应商 API Key。"
                : "地址无效：必须使用标准端口的 HTTPS 地址，且不能包含用户名、密码或锚点。"
            : officialSupported
                ? ProviderBalanceClient.GetSupportHint(baseUrl) + " 点击“获取余额”后才会请求。"
                : "请填写并保存 HTTPS 查询地址，系统不会自动向未知地址发送 API Key。";
        if (enabled && !hasCustomEndpoint && !officialSupported)
        {
            ProviderBalanceText.Text = "请配置自定义 HTTPS 查询接口";
        }
    }

    private bool IsCurrentProviderBalanceRequest(int version, StoredProvider provider)
        => version == _providerBalanceLoadVersion &&
           _currentProvider?.Id == provider.Id &&
           IsProviderDetailVisible();

    private void ApplyProviderBalanceError(int version, StoredProvider provider, string code)
    {
        if (!IsCurrentProviderBalanceRequest(version, provider))
        {
            return;
        }

        ProviderBalanceText.Text = code switch
        {
            "provider_balance_disabled" => "请先开启账户余额查询。",
            "provider_balance_custom_endpoint_invalid" => "自定义查询地址必须使用标准端口的 HTTPS 地址。",
            "provider_balance_management_key_required" => "OpenRouter 余额接口需要 Management Key。",
            "provider_balance_minimax_secret_key_required" => "MiniMax 账户余额查询仅支持 sk-api- 开头的 Secret API Key。",
            "provider_balance_auth_failed" => "API Key 无效或权限不足，请检查后重试。",
            "provider_balance_api_key_required" => "请先填写并保存有效的供应商 API Key。",
            "provider_balance_key_unavailable" => "保存的 API Key 无法读取，请重新保存密钥。",
            "provider_balance_unreachable" => "暂时无法连接供应商余额接口。",
            "provider_balance_timeout" => "供应商余额查询超时。",
            "provider_balance_response_invalid" => "返回的余额数据无法识别。",
            "provider_balance_upstream_error" => "供应商余额接口暂时不可用。",
            "gateway_not_running" => "网关未运行。",
            "local_api_key_required" => "请先创建并启用 Local API Key。",
            _ => "获取余额失败，请检查网关和供应商配置。"
        };
    }

    private static bool TryParseProviderBalanceSnapshot(string body, out ProviderBalanceSnapshot snapshot)
    {
        snapshot = default!;
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("values", out var valuesElement) || valuesElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var values = new List<ProviderBalanceValue>();
        foreach (var element in valuesElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("label", out var labelElement) || labelElement.ValueKind != JsonValueKind.String ||
                !element.TryGetProperty("amount", out var amountElement) || amountElement.ValueKind != JsonValueKind.Number ||
                !amountElement.TryGetDecimal(out var amount))
            {
                return false;
            }

            var currency = element.TryGetProperty("currency", out var currencyElement) && currencyElement.ValueKind == JsonValueKind.String
                ? currencyElement.GetString() ?? string.Empty
                : string.Empty;
            values.Add(new ProviderBalanceValue(labelElement.GetString() ?? "余额", amount, currency));
        }

        var statusText = root.TryGetProperty("statusText", out var statusElement) && statusElement.ValueKind == JsonValueKind.String
            ? statusElement.GetString()
            : null;
        if (values.Count == 0 && string.IsNullOrWhiteSpace(statusText))
        {
            return false;
        }

        var fetchedAt = root.TryGetProperty("fetchedAtUtc", out var fetchedElement) && fetchedElement.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(fetchedElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedFetchedAt)
            ? parsedFetchedAt
            : DateTimeOffset.UtcNow;
        snapshot = new ProviderBalanceSnapshot(fetchedAt, values, statusText);
        return true;
    }

    private void QuotaRefresh_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider?.Kind == ProviderKind.CodexOAuth)
        {
            await RefreshCodexOAuthQuotaAsync(_currentProvider, manual: true);
        }
        else if (_currentProvider?.Kind == ProviderKind.AntigravityOAuth)
        {
            await RefreshAntigravityOAuthQuotaAsync(_currentProvider, manual: true);
        }
        else
        {
            await RefreshQuotaUsageAsync();
        }
    }, nameof(QuotaRefresh_Click), ShowAsyncEventFailure);

    private void QuotaOAuthEstimateButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is not { } provider)
        {
            return;
        }

        if (provider.Kind == ProviderKind.AntigravityOAuth)
        {
            await RefreshAntigravityOAuthQuotaEstimateAsync(provider);
            return;
        }
        if (provider.Kind != ProviderKind.CodexOAuth) return;

        // Refresh once before reading history so the estimate can use the
        // latest account observation without requiring a separate click.
        var lifetime = _quotaLifetime;
        await RefreshCodexOAuthQuotaAsync(provider, manual: true);
        if (lifetime is not null && lifetime == _quotaLifetime && _currentProvider?.Id == provider.Id &&
            _displayedOAuthQuotaIdentity is not null)
            await RefreshCodexOAuthQuotaEstimateAsync(provider);
    }, nameof(QuotaOAuthEstimateButton_Click), ShowAsyncEventFailure);

    private async Task<SidebarQuotaProvider> ResolveCodexQuotaProviderAsync(StoredProvider provider, CancellationToken token)
    {
        var account = await _oauthRepository.FindAccountAsync(provider.Id, token);
        if (account is not { Kind: OAuthProviderKind.Codex, Enabled: true } ||
            account.State is OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid or OAuthAccountState.Disabled ||
            account.ProviderId != provider.Id || OAuthAccountScopeKey.FromCodexAccount(account) is not { } scope)
            throw new InvalidOperationException("oauth_account_identity_missing");
        return new(provider.Id, account.Id, provider.Name, AccountScopeKey: scope);
    }

    private async Task RefreshCodexOAuthQuotaAsync(StoredProvider? provider, bool manual = false)
    {
        if (provider is null || provider.Kind != ProviderKind.CodexOAuth || _quotaLifetime is null) return;
        var token = _quotaLifetime.Token;
        var version = ++_oauthQuotaLoadVersion;
        _quotaRefreshTimer.Stop();
        QuotaRefreshButton.IsEnabled = false;
        QuotaOAuthRefreshButton.IsEnabled = false;
        SetQuotaStatus("正在获取 OpenAI 账号额度与 Credits 余额…");
        _displayQuotaProvider = null;
        try
        {
            var identity = await ResolveCodexQuotaProviderAsync(provider, token);
            if (token.IsCancellationRequested || !IsCurrentOAuthQuotaRequest(version, provider)) return;
            PrepareOAuthQuotaIdentity(identity);
            QuotaRefreshButton.IsEnabled = false;
            QuotaOAuthRefreshButton.IsEnabled = false;
            var result = await ((App)Application.Current).QuotaSource.RefreshQuotaAsync(identity, token, manual);
            if (token.IsCancellationRequested || !IsCurrentOAuthQuotaRequest(version, provider)) return;
            if (_oauthQuotaHasDisplayedSnapshot && _lastQuotaFetchedAtUtc >= result.FetchedAtUtc)
                SetQuotaStatus(string.Empty);
            else
                ApplyOAuthQuotaSnapshot(ToOAuthQuotaSnapshotView(result.Codex!), isCached: result.IsCached);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (IsCurrentOAuthQuotaRequest(version, provider))
                ApplyOAuthQuotaError(provider, OAuthQuotaFreshnessState.IsAccountUnavailable(error)
                    ? OAuthQuotaWarning.AccountUnavailable : OAuthQuotaWarning.RefreshFailed);
        }
        finally
        {
            if (!token.IsCancellationRequested && IsCurrentOAuthQuotaRequest(version, provider))
            {
                QuotaRefreshButton.IsEnabled = true;
                QuotaOAuthRefreshButton.IsEnabled = true;
                ArmQuotaTimer();
            }
        }
    }

    private async Task RestoreCachedCodexOAuthQuotaAsync(StoredProvider provider)
    {
        if (provider.Kind != ProviderKind.CodexOAuth || _quotaLifetime is null) return;
        var token = _quotaLifetime.Token;
        var version = _oauthQuotaLoadVersion;
        try
        {
            var identity = await ResolveCodexQuotaProviderAsync(provider, token);
            var saved = await ((App)Application.Current).QuotaSource.ReadSavedQuotaAsync(identity, token);
            if (token.IsCancellationRequested || saved?.Codex is not { } snapshot ||
                !IsCurrentOAuthQuotaRequest(version, provider)) return;
            PrepareOAuthQuotaIdentity(identity);
            if (_lastQuotaFetchedAtUtc >= snapshot.FetchedAtUtc) return;
            ApplyOAuthQuotaSnapshot(ToOAuthQuotaSnapshotView(snapshot), isCached: true);
            SetQuotaStatus("正在刷新账号额度…");
        }
        catch
        {
            // 缓存只改善打开详情页时的显示体验；读取失败不应阻止后续实时刷新。
        }
    }

    private async Task RestoreCachedAntigravityOAuthQuotaAsync(StoredProvider provider)
    {
        if (provider.Kind != ProviderKind.AntigravityOAuth) return;
        var version = _oauthQuotaLoadVersion;
        try
        {
            var account = await ResolveAntigravityOAuthAccountAsync(provider);
            var scopeKey = OAuthAccountScopeKey.FromAntigravitySubject(account.SubjectId);
            if (scopeKey is null) throw new InvalidOperationException("antigravity_account_identity_missing");
            var snapshot = await _antigravityOAuthQuotaHistoryStore.GetLatestAsync(provider.Id, account.Id, scopeKey);
            if (snapshot is null || !IsCurrentAntigravityOAuthQuotaRequest(version, provider)) return;
            var currentAccount = await ResolveAntigravityOAuthAccountAsync(provider);
            if (currentAccount.Id != account.Id ||
                OAuthAccountScopeKey.FromAntigravitySubject(currentAccount.SubjectId) != scopeKey ||
                !IsCurrentAntigravityOAuthQuotaRequest(version, provider))
            {
                return;
            }

            var identity = new SidebarQuotaProvider(provider.Id, account.Id, provider.Name,
                SidebarQuotaProviderKind.Antigravity, scopeKey);
            PrepareOAuthQuotaIdentity(identity);
            snapshot = ((App)Application.Current).QuotaSource.Observe(identity, SidebarQuotaSnapshot.FromAntigravity(snapshot)).Antigravity!;
            if (_antigravityOAuthQuotaSnapshot?.FetchedAtUtc >= snapshot.FetchedAtUtc) return;
            _antigravityOAuthQuotaScopeKey = scopeKey;
            ApplyAntigravityOAuthQuotaSnapshot(snapshot, isCached: true);
            SetQuotaStatus("正在刷新 Antigravity 账号额度…");
        }
        catch
        {
            // Cached data improves the initial display only; a fresh OAuth read still follows.
        }
    }

    private async Task RefreshAntigravityOAuthQuotaAsync(StoredProvider? provider, bool manual = false)
    {
        if (provider is null || provider.Kind != ProviderKind.AntigravityOAuth || _quotaLifetime is null) return;
        var token = _quotaLifetime.Token;
        _quotaRefreshTimer.Stop();
        var version = ++_oauthQuotaLoadVersion;
        QuotaOAuthRefreshButton.IsEnabled = false;
        QuotaOAuthEstimateButton.IsEnabled = false;
        SetQuotaStatus("正在获取 Antigravity 账号额度…");
        _displayQuotaProvider = null;
        string? expectedScopeKey = null;
        try
        {
            var account = await ResolveAntigravityOAuthAccountAsync(provider);
            if (token.IsCancellationRequested || !IsCurrentAntigravityOAuthQuotaRequest(version, provider)) return;
            expectedScopeKey = OAuthAccountScopeKey.FromAntigravitySubject(account.SubjectId);
            if (expectedScopeKey is null) throw new InvalidOperationException("antigravity_account_identity_missing");
            var identity = new SidebarQuotaProvider(provider.Id, account.Id, provider.Name,
                SidebarQuotaProviderKind.Antigravity, expectedScopeKey);
            PrepareOAuthQuotaIdentity(identity);
            var quota = await ((App)Application.Current).QuotaSource.RefreshQuotaAsync(identity, token, manual);
            if (token.IsCancellationRequested || !IsCurrentAntigravityOAuthQuotaRequest(version, provider)) return;
            var snapshot = quota.Antigravity!;
            _antigravityOAuthQuotaScopeKey = expectedScopeKey;
            if (_antigravityOAuthQuotaSnapshot?.FetchedAtUtc >= snapshot.FetchedAtUtc)
                SetQuotaStatus(string.Empty);
            else
                ApplyAntigravityOAuthQuotaSnapshot(snapshot, isCached: quota.IsCached);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await ApplyAntigravityOAuthQuotaErrorAsync(version, provider, expectedScopeKey,
                OAuthQuotaFreshnessState.IsAccountUnavailable(error)
                    ? OAuthQuotaWarning.AccountUnavailable : OAuthQuotaWarning.RefreshFailed);
        }
        finally
        {
            if (!token.IsCancellationRequested && IsCurrentAntigravityOAuthQuotaRequest(version, provider))
            {
                QuotaOAuthRefreshButton.IsEnabled = true;
                QuotaOAuthEstimateButton.IsEnabled = true;
                ArmQuotaTimer();
            }
        }
    }

    private async Task RefreshAntigravityOAuthQuotaEstimateAsync(StoredProvider provider)
    {
        if (provider.Kind != ProviderKind.AntigravityOAuth) return;
        var version = ++_oauthQuotaLoadVersion;
        _quotaRefreshTimer.Stop();
        QuotaOAuthRefreshButton.IsEnabled = false;
        QuotaOAuthEstimateButton.IsEnabled = false;
        SetQuotaStatus("正在推算套餐额度…");
        string? expectedScopeKey = null;
        try
        {
            var account = await ResolveAntigravityOAuthAccountAsync(provider);
            expectedScopeKey = OAuthAccountScopeKey.FromAntigravitySubject(account.SubjectId);
            if (expectedScopeKey is null) throw new InvalidOperationException("antigravity_account_identity_missing");
            if (!IsCurrentAntigravityOAuthQuotaRequest(version, provider)) return;
            var identity = new SidebarQuotaProvider(provider.Id, account.Id, provider.Name,
                SidebarQuotaProviderKind.Antigravity, expectedScopeKey);
            PrepareOAuthQuotaIdentity(identity);
            var snapshot = await FetchAntigravityOAuthQuotaSnapshotAsync(
                provider, account, expectedScopeKey, "/admin/oauth/antigravity/quota-estimate");
            if (!IsCurrentAntigravityOAuthQuotaRequest(version, provider)) return;
            // Historical estimates may enrich the display, but must not enter the live poll cache.
            if (_antigravityOAuthQuotaSnapshot?.FetchedAtUtc > snapshot.FetchedAtUtc)
            {
                SetQuotaStatus(string.Empty);
                return;
            }
            _antigravityOAuthQuotaScopeKey = expectedScopeKey;
            GetOAuthQuotaFreshness(provider.Id).RecordEstimateSuccess();
            ApplyAntigravityOAuthQuotaSnapshot(snapshot, isCached: true);
        }
        catch (Exception error)
        {
            await ApplyAntigravityOAuthQuotaErrorAsync(version, provider, expectedScopeKey,
                OAuthQuotaFreshnessState.IsAccountUnavailable(error)
                    ? OAuthQuotaWarning.AccountUnavailable : OAuthQuotaWarning.EstimateFailed);
        }
        finally
        {
            if (IsCurrentAntigravityOAuthQuotaRequest(version, provider))
            {
                QuotaOAuthRefreshButton.IsEnabled = true;
                QuotaOAuthEstimateButton.IsEnabled = true;
                ArmQuotaTimer();
            }
        }
    }

    private async Task<OAuthAccount> ResolveAntigravityOAuthAccountAsync(StoredProvider provider)
    {
        var account = await _oauthRepository.FindAccountAsync(provider.Id);
        if (account is null || !account.Enabled || account.Kind != OAuthProviderKind.Antigravity ||
            account.State is OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid or OAuthAccountState.Disabled ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("oauth_account_missing");
        }
        return account;
    }

    private async Task<AntigravityQuotaSnapshot> FetchAntigravityOAuthQuotaSnapshotAsync(
        StoredProvider provider,
        OAuthAccount account,
        string expectedScopeKey,
        string route)
    {
        var app = (App)Application.Current;
        if (!app.GatewayRunning) throw new InvalidOperationException("网关未运行");
        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey)) throw new InvalidOperationException("没有可用的 Local API Key");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var uri = GatewayHost.BuildListenUrl(app.GatewayPort) + route + "?providerId=" + Uri.EscapeDataString(provider.Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
        using var response = await SharedHttpClient.SendAsync(request, deadline.Token);
        var body = await response.Content.ReadAsStringAsync(deadline.Token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}");

        var snapshot = JsonSerializer.Deserialize<AntigravityQuotaSnapshot>(body,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (snapshot is null || snapshot.FetchedAtUtc == default || snapshot.Groups.Count == 0 ||
            snapshot.Source != AntigravityQuotaSource.OAuth ||
            snapshot.IdentityStatus != AntigravityQuotaIdentityStatus.Verified)
        {
            throw new JsonException("Invalid Antigravity OAuth quota response.");
        }

        var currentAccount = await ResolveAntigravityOAuthAccountAsync(provider);
        if (currentAccount.Id != account.Id ||
            OAuthAccountScopeKey.FromAntigravitySubject(currentAccount.SubjectId) != expectedScopeKey)
        {
            throw new InvalidOperationException("antigravity_account_changed");
        }
        return snapshot;
    }

    private bool IsCurrentAntigravityOAuthQuotaRequest(int version, StoredProvider provider)
        => version == _oauthQuotaLoadVersion &&
           _currentProvider?.Id == provider.Id &&
           _currentProvider.Kind == ProviderKind.AntigravityOAuth;

    private void PrepareOAuthQuotaIdentity(SidebarQuotaProvider identity)
    {
        if (_displayedOAuthQuotaIdentity != identity.Key)
        {
            if (identity.Kind == SidebarQuotaProviderKind.Codex)
            {
                ResetOAuthQuotaDisplay();
            }
            else
            {
                _antigravityOAuthQuotaSnapshot = null;
                _antigravityOAuthQuotaScopeKey = identity.AccountScopeKey;
                AntigravityQuotaReferenceView.ResetTracking();
                AntigravityQuotaReferenceView.Apply(
                    OAuthQuotaReferencePresentation.Empty(identity.Name, "正在读取账号额度…"),
                    DateTimeOffset.UtcNow, showHeader: false);
            }
            GetOAuthQuotaFreshness(identity.ProviderId).ClearSnapshot();
            UpdateOAuthQuotaReferenceHeader(identity.ProviderId, DateTimeOffset.UtcNow);
            _displayedOAuthQuotaIdentity = identity.Key;
        }
        _displayQuotaProvider = identity;
    }

    private void ApplyAntigravityOAuthQuotaSnapshot(AntigravityQuotaSnapshot snapshot, bool isCached = false)
    {
        _antigravityOAuthQuotaSnapshot = snapshot;
        var now = DateTimeOffset.UtcNow;
        AntigravityQuotaReferenceView.Apply(
            OAuthQuotaReferencePresentation.FromAntigravity(_currentProvider?.Name ?? "Antigravity", snapshot),
            now,
            showHeader: false,
            isCached: isCached);
        if (_currentProvider is { } provider)
        {
            var freshness = GetOAuthQuotaFreshness(provider.Id);
            if (isCached)
            {
                freshness.RecordCachedSnapshot(snapshot.FetchedAtUtc);
            }
            else
            {
                freshness.RecordLiveSnapshot(snapshot.FetchedAtUtc);
            }
            UpdateOAuthQuotaReferenceHeader(provider.Id, now);
        }
        else
        {
            SetQuotaReferenceUpdatedTime(null, now);
        }
        SetQuotaStatus(string.Empty);
    }

    private async Task ApplyAntigravityOAuthQuotaErrorAsync(
        int version,
        StoredProvider provider,
        string? expectedScopeKey,
        OAuthQuotaWarning warning)
    {
        if (!IsCurrentAntigravityOAuthQuotaRequest(version, provider)) return;
        if (warning != OAuthQuotaWarning.AccountUnavailable && expectedScopeKey is not null)
        {
            try
            {
                var account = await ResolveAntigravityOAuthAccountAsync(provider);
                var current = new SidebarQuotaProvider(provider.Id, account.Id, provider.Name,
                    SidebarQuotaProviderKind.Antigravity, OAuthAccountScopeKey.FromAntigravitySubject(account.SubjectId));
                if (current.AccountScopeKey != expectedScopeKey || current.Key != _displayedOAuthQuotaIdentity)
                    warning = OAuthQuotaWarning.AccountUnavailable;
            }
            catch
            {
                warning = OAuthQuotaWarning.AccountUnavailable;
            }
        }
        if (!IsCurrentAntigravityOAuthQuotaRequest(version, provider)) return;
        var now = DateTimeOffset.UtcNow;
        var freshness = GetOAuthQuotaFreshness(provider.Id);
        if (warning == OAuthQuotaWarning.AccountUnavailable || expectedScopeKey is null ||
            _antigravityOAuthQuotaScopeKey != expectedScopeKey)
        {
            warning = OAuthQuotaWarning.AccountUnavailable;
            _antigravityOAuthQuotaSnapshot = null;
            _antigravityOAuthQuotaScopeKey = null;
            _displayedOAuthQuotaIdentity = null;
            _displayQuotaProvider = null;
            AntigravityQuotaReferenceView.ResetTracking();
            freshness.ClearSnapshot();
        }
        if (_antigravityOAuthQuotaSnapshot is null)
            AntigravityQuotaReferenceView.Apply(
                OAuthQuotaReferencePresentation.Empty(provider.Name, "额度未知"), now, showHeader: false);

        freshness.RecordWarning(warning);
        UpdateOAuthQuotaReferenceHeader(provider.Id, now);
        SetQuotaStatus(warning switch
        {
            OAuthQuotaWarning.AccountUnavailable => "请检查账号登录状态。",
            OAuthQuotaWarning.EstimateFailed => "暂时无法推算额度，请稍后重试。",
            _ => "暂时无法获取最新额度，请稍后重试。"
        });
    }

    private void ClearCodexModelUsage()
    {
        _codexModelUsageVersion++;
        // Hiding the window or changing sections can stop polling before Providers is loaded.
        if (CodexModelUsageRows is { } rows) rows.Children.Clear();
        if (CodexModelUsageSummaryGrid is { } summary) summary.Visibility = Visibility.Collapsed;
        if (CodexModelUsageTotalTokensText is { } totalTokens) totalTokens.Text = "—";
        if (CodexModelUsageTotalCostText is { } totalCost) totalCost.Text = "—";
        if (CodexModelUsageStatus is { } status)
        {
            status.Text = string.Empty;
            status.Visibility = Visibility.Collapsed;
        }
        if (CodexModelUsageReadButton is { } button)
        {
            button.Content = "读取记录";
            button.IsEnabled = true;
        }
    }

    private void CodexModelUsageRead_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProvider is not { Kind: ProviderKind.CodexOAuth } provider)
            return;

        _ = LoadCodexModelUsageAsync(provider);
    }

    private async Task LoadCodexModelUsageAsync(StoredProvider provider)
    {
        if (provider.Kind != ProviderKind.CodexOAuth || _quotaLifetime is not { } lifetime)
            return;

        ClearCodexModelUsage();
        var version = _codexModelUsageVersion;
        var token = lifetime.Token;
        bool Current() => version == _codexModelUsageVersion && !token.IsCancellationRequested &&
            lifetime == _quotaLifetime && _currentProvider?.Id == provider.Id &&
            _currentProvider.Kind == ProviderKind.CodexOAuth && IsProviderDetailVisible();

        CodexModelUsageReadButton.IsEnabled = false;
        SetCodexModelUsageStatus("正在读取…");
        try
        {
            var app = (App)Application.Current;
            var key = ResolveLocalApiKeyForDisplay();
            if (!app.GatewayRunning || string.IsNullOrWhiteSpace(key))
            {
                SetCodexModelUsageStatus("启动网关并启用本机 API Key 后再试。");
                return;
            }

            var initial = await ResolveCodexQuotaProviderAsync(provider, token);
            if (!Current()) return;
            if (string.IsNullOrEmpty(initial.AccountScopeKey))
            {
                SetCodexModelUsageStatus("登录 OpenAI 账号后再试。");
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get,
                GatewayHost.BuildListenUrl(app.GatewayPort) + "/admin/oauth/codex/model-usage?providerId=" +
                Uri.EscapeDataString(provider.Id) + "&lookbackDays=7");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Add(CodexOAuthEndpoints.ModelUsageAccountScopeHeader, initial.AccountScopeKey);
            using var response = await SharedHttpClient.SendAsync(request, token);
            var body = response.IsSuccessStatusCode
                ? JsonSerializer.Deserialize<CodexModelUsageResponse>(
                    await response.Content.ReadAsStringAsync(token), CodexModelUsageJson)
                : null;
            if (!Current()) return;
            var confirmed = await ResolveCodexQuotaProviderAsync(provider, token);
            if (!Current()) return;
            if (confirmed.Key != initial.Key || confirmed.AccountScopeKey != initial.AccountScopeKey)
            {
                SetCodexModelUsageStatus("账号已切换，请重新读取。");
                return;
            }

            if (body?.Observations is not { } observations || body.ProviderId != provider.Id)
            {
                SetCodexModelUsageStatus("暂时无法读取本机记录，请稍后重试。");
                return;
            }

            var view = CodexModelUsagePresentation.Build(observations);
            CodexModelUsageReadButton.Content = "刷新";
            SetCodexModelUsageStatus(view.StatusText);

            if (view.Rows.Count == 0)
            {
                CodexModelUsageSummaryGrid.Visibility = Visibility.Collapsed;
                return;
            }

            CodexModelUsageTotalTokensText.Text = view.TotalTokensText;
            CodexModelUsageTotalCostText.Text = view.TotalCostText;
            CodexModelUsageSummaryGrid.Visibility = Visibility.Visible;

            var cardBackground = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
            var secondaryForeground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

            foreach (var row in view.Rows)
            {
                var header = new Grid { ColumnSpacing = 12 };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var modelText = new TextBlock
                {
                    Text = row.ModelId,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                header.Children.Add(modelText);

                var metrics = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                metrics.Children.Add(new TextBlock
                {
                    Text = row.TotalTokensText,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                metrics.Children.Add(new TextBlock
                {
                    Text = row.CostText,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                Grid.SetColumn(metrics, 1);
                header.Children.Add(metrics);

                var content = new StackPanel { Spacing = 3 };
                content.Children.Add(header);
                content.Children.Add(new TextBlock
                {
                    Text = row.BreakdownText,
                    FontSize = 12,
                    Foreground = secondaryForeground,
                    TextWrapping = TextWrapping.Wrap
                });

                var card = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = cardBackground,
                    Child = content
                };
                ToolTipService.SetToolTip(card, row.ToolTipText);
                CodexModelUsageRows.Children.Add(card);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException
            or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (Current()) SetCodexModelUsageStatus("暂时无法读取本机记录，请稍后重试。");
        }
        finally
        {
            if (Current())
            {
                CodexModelUsageReadButton.IsEnabled = true;
                if (CodexModelUsageStatus.Visibility == Visibility.Visible)
                {
                    RaiseLiveRegionChanged(CodexModelUsageStatus);
                }
            }
        }
    }

    private void SetCodexModelUsageStatus(string? message)
    {
        CodexModelUsageStatus.Text = message ?? string.Empty;
        CodexModelUsageStatus.Visibility = string.IsNullOrWhiteSpace(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async Task RefreshCodexOAuthQuotaEstimateAsync(StoredProvider? provider)
    {
        if (provider is null || provider.Kind != ProviderKind.CodexOAuth || _quotaLifetime is null)
        {
            return;
        }

        var token = _quotaLifetime.Token;
        var version = _oauthQuotaEstimateActivity.Begin();
        QuotaOAuthEstimateButton.IsEnabled = false;
        ClearOAuthQuotaEstimateTitles();
        QuotaOAuthEstimateText.Text = OAuthQuotaEstimateActivity.PendingText;
        var requestedIdentity = _displayedOAuthQuotaIdentity;
        bool Current() => !token.IsCancellationRequested && IsCurrentOAuthQuotaEstimateRequest(version, provider);
        try
        {
            var result = await OAuthQuotaEstimateGuard.RunAsync<OAuthQuotaEstimateView>(
                requestedIdentity, Current, async () => (await ResolveCodexQuotaProviderAsync(provider, token)).Key,
                FetchAsync, token);
            if (!Current() || result is not { } outcome) return;

            if (outcome.Warning == OAuthQuotaWarning.AccountUnavailable || requestedIdentity != _displayedOAuthQuotaIdentity)
            {
                ApplyOAuthQuotaError(provider, OAuthQuotaWarning.AccountUnavailable);
                return;
            }
            if (outcome.Estimate is not { } estimate)
            {
                ApplyOAuthQuotaEstimateError(version, provider);
                return;
            }

            GetOAuthQuotaFreshness(provider.Id).RecordEstimateSuccess();
            UpdateOAuthQuotaReferenceHeader(provider.Id, DateTimeOffset.UtcNow);
            ApplyOAuthQuotaEstimate(estimate);
        }
        finally
        {
            _oauthQuotaEstimateActivity.Finish(version);
            if (Current()) QuotaOAuthEstimateButton.IsEnabled = true;
        }

        async Task<(OAuthQuotaEstimateView? Estimate, string? ErrorCode)> FetchAsync()
        {
            var app = (App)Application.Current;
            if (!app.GatewayRunning) return (null, null);
            var localApiKey = ResolveLocalApiKeyForDisplay();
            if (string.IsNullOrWhiteSpace(localApiKey)) return (null, null);

            var estimateUrl = GatewayHost.BuildListenUrl(app.GatewayPort) +
                              "/admin/oauth/codex/quota-estimate?providerId=" +
                              Uri.EscapeDataString(provider.Id) + "&lookbackDays=7";
            using var request = new HttpRequestMessage(HttpMethod.Get, estimateUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request, token);
            if (!Current()) return (null, null);
            var body = await response.Content.ReadAsStringAsync(token);
            if (!Current()) return (null, null);
            if (!response.IsSuccessStatusCode) return (null, ReadOAuthErrorCode(body));
            return (TryParseOAuthQuotaEstimate(body, out var estimate) ? estimate : null, null);
        }
    }

    private bool IsCurrentOAuthQuotaEstimateRequest(int version, StoredProvider provider)
        => _oauthQuotaEstimateActivity.IsCurrent(version) &&
           _currentProvider?.Id == provider.Id &&
           _currentProvider.Kind == ProviderKind.CodexOAuth;

    private void ApplyOAuthQuotaEstimateError(int version, StoredProvider provider)
    {
        if (!IsCurrentOAuthQuotaEstimateRequest(version, provider))
        {
            return;
        }

        ClearOAuthQuotaEstimateTitles();
        GetOAuthQuotaFreshness(provider.Id).RecordWarning(OAuthQuotaWarning.EstimateFailed);
        UpdateOAuthQuotaReferenceHeader(provider.Id, DateTimeOffset.UtcNow);
        QuotaOAuthEstimateText.Text = "暂时无法推算额度，请稍后重试。";
    }

    private void ApplyOAuthQuotaEstimate(OAuthQuotaEstimateView estimate)
    {
        ApplyOAuthQuotaEstimateTitle(
            QuotaFiveHourEstimateText,
            estimate.Primary,
            estimate.PrimaryDiagnostic);
        ApplyOAuthQuotaEstimateTitle(
            QuotaWeekEstimateText,
            estimate.Secondary,
            estimate.SecondaryDiagnostic);

        var lines = new List<string>();
        if (estimate.Primary is null)
        {
            lines.Add(FormatOAuthQuotaEstimateDiagnostic("5 小时", estimate.PrimaryDiagnostic));
        }

        if (estimate.Secondary is null)
        {
            lines.Add(FormatOAuthQuotaEstimateDiagnostic("周", estimate.SecondaryDiagnostic));
        }

        if (estimate.Primary is null && estimate.Secondary is null &&
            estimate.PrimaryDiagnostic is null && estimate.SecondaryDiagnostic is null)
        {
            QuotaOAuthEstimateText.Text = "额度数据不足或两档结果不一致，暂不显示估算。";
            return;
        }

        QuotaOAuthEstimateText.Text = string.Join(Environment.NewLine, lines);
    }

    private static void ApplyOAuthQuotaEstimateTitle(
        TextBlock target,
        OAuthQuotaEstimateWindowView? estimate,
        OAuthQuotaEstimateDiagnosticView? diagnostic)
    {
        if (estimate is null)
        {
            target.Text = string.Empty;
            target.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(target, null);
            return;
        }

        var suffix = string.Empty;
        if (estimate.Quality == "conservative") suffix += "·保守";
        if (estimate.IsHistorical || diagnostic?.IsHistorical == true) suffix += "·历史";

        target.Text = $"(≈{FormatQuotaCny(estimate.EstimatedCycleLimitCny)}{suffix})";
        target.Visibility = Visibility.Visible;

        var tooltip = "按 API 用量估算的整周期等效额度，仅供参考，不代表官方配额。" + Environment.NewLine +
            $"采样区间: {estimate.ObservedFromUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} 至 {estimate.ObservedToUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}" + Environment.NewLine +
            $"额度变化: {estimate.ObservedPercentDelta:N2}% · 已知成本: {FormatQuotaCny(estimate.GatewayCostCny)}";
        if (estimate.Quality == "conservative")
        {
            tooltip += Environment.NewLine + "保守估算：部分调用缺少价格或使用历史数据。";
        }
        tooltip += Environment.NewLine +
            $"置信度: {estimate.Confidence} · 完整计价: {estimate.FullyPricedAttemptCount} · 部分计价: {estimate.PartiallyPricedAttemptCount} · 未计价: {estimate.UnpricedAttemptCount} · 未归属: {estimate.UnattributedAttemptCount}";
        if (estimate.Warnings.Count > 0)
        {
            tooltip += Environment.NewLine + "提示: " + string.Join(", ", estimate.Warnings);
        }

        ToolTipService.SetToolTip(target, tooltip);
    }

    private void ClearOAuthQuotaEstimateTitles()
    {
        ClearOAuthQuotaEstimateTitle(QuotaFiveHourEstimateText);
        ClearOAuthQuotaEstimateTitle(QuotaWeekEstimateText);
    }

    private static void ClearOAuthQuotaEstimateTitle(TextBlock target)
    {
        target.Text = string.Empty;
        target.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(target, null);
    }

    private static string FormatOAuthQuotaEstimateDiagnostic(
        string label,
        OAuthQuotaEstimateDiagnosticView? diagnostic)
    {
        if (diagnostic is null)
        {
            return $"{label}：等待额度数据，继续刷新后自动计算。";
        }

        var detail = diagnostic.ReasonCode switch
        {
            "insufficient_observations" => "样本不足，继续刷新后自动计算。",
            "quota_window_reset_waiting" => "额度刚重置，正在建立新基线。",
            "awaiting_usage_change" when diagnostic.ObservedPercentDelta is { } delta =>
                $"已累计变化 {delta:N2} 个百分点，继续使用后自动计算。",
            "awaiting_usage_change" => "等待额度变化，继续使用后自动计算。",
            "unpriced_gateway_usage" => "部分用量缺少价格，暂不估算。",
            "inconsistent_window_estimate" => "周限额推算低于 5 小时限额，样本可能受外部使用影响，暂不显示。",
            "no_gateway_cost" => "该时段暂无可统计的网关用量。",
            "no_observations" => "尚无额度历史，请先刷新账号额度。",
            "quota_window_not_reported" => "当前套餐未返回该额度窗口。",
            _ => "暂不显示估算。"
        };
        var prefix = diagnostic.IsHistorical ? "历史参考：" : string.Empty;
        return $"{label}：{prefix}{detail}";
    }

    private bool IsCurrentOAuthQuotaRequest(int version, StoredProvider provider)
        => version == _oauthQuotaLoadVersion &&
           _currentProvider?.Id == provider.Id &&
           _currentProvider.Kind == ProviderKind.CodexOAuth;

    // Both refresh and estimate paths check their own request version before updating the shared display.
    private void ApplyOAuthQuotaError(StoredProvider provider, OAuthQuotaWarning warning)
    {
        ClearCodexPaceExpiry();
        var freshness = GetOAuthQuotaFreshness(provider.Id);
        if (warning == OAuthQuotaWarning.AccountUnavailable)
        {
            ResetOAuthQuotaDisplay();
            _displayQuotaProvider = null;
            freshness.ClearSnapshot();
        }
        freshness.RecordWarning(warning);
        UpdateOAuthQuotaReferenceHeader(provider.Id, DateTimeOffset.UtcNow);
        SetQuotaStatus(warning == OAuthQuotaWarning.AccountUnavailable
            ? "请检查账号登录状态。" : "暂时无法获取最新额度，请稍后重试。");
        if (_oauthQuotaHasDisplayedSnapshot)
        {
            QuotaFiveHourRemainingText.Text = OAuthQuotaReferencePresentation.FormatCodexPace(null, null, null, DateTimeOffset.UtcNow, true);
            QuotaWeekRemainingText.Text = QuotaFiveHourRemainingText.Text;
            return;
        }

        ResetOAuthQuotaRing(QuotaFiveHourRing, QuotaFiveHourUsedText, QuotaFiveHourRemainingText, QuotaFiveHourWindowText, QuotaFiveHourBaselineText, "暂不可用");
        ResetOAuthQuotaRing(QuotaWeekRing, QuotaWeekUsedText, QuotaWeekRemainingText, QuotaWeekWindowText, QuotaWeekBaselineText, "暂不可用");
        QuotaOAuthMetaText.Text = string.Empty;
    }

    private static bool TryParseOAuthQuotaSnapshot(string body, out OAuthQuotaSnapshotView snapshot)
    {
        snapshot = default!;
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var primary = ParseOAuthQuotaWindow(root, "primary");
        var secondary = ParseOAuthQuotaWindow(root, "secondary");
        var credits = ParseOAuthQuotaCredits(root);
        var limitId = ReadOAuthQuotaString(root, "limitId");
        var planType = ReadOAuthQuotaString(root, "planType");
        var fetchedAt = ReadOAuthQuotaDateTime(root, "fetchedAtUtc") ?? DateTimeOffset.UtcNow;
        if (primary is null && secondary is null && credits is null && limitId is null && planType is null)
        {
            return false;
        }

        snapshot = new OAuthQuotaSnapshotView(fetchedAt, limitId, planType, primary, secondary, credits);
        return true;
    }

    private static bool TryParseOAuthQuotaEstimate(string body, out OAuthQuotaEstimateView estimate)
    {
        estimate = default!;
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var primary = ParseOAuthQuotaEstimateWindow(root, "primary");
        var secondary = ParseOAuthQuotaEstimateWindow(root, "secondary");
        var primaryDiagnostic = ParseOAuthQuotaEstimateDiagnostic(root, "primaryStatus");
        var secondaryDiagnostic = ParseOAuthQuotaEstimateDiagnostic(root, "secondaryStatus");
        var snapshotCount = ReadOAuthQuotaInt(root, "snapshotCount") ?? 0;
        var lookbackDays = ReadOAuthQuotaInt(root, "lookbackDays") ?? 7;
        var message = ReadOAuthQuotaString(root, "message");
        if (primary is null && secondary is null && snapshotCount == 0 && string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        estimate = new(
            snapshotCount,
            lookbackDays,
            message,
            primary,
            secondary,
            primaryDiagnostic,
            secondaryDiagnostic);
        return true;
    }

    private static OAuthQuotaEstimateDiagnosticView? ParseOAuthQuotaEstimateDiagnostic(
        JsonElement root,
        string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var status = ReadOAuthQuotaString(element, "status");
        var reasonCode = ReadOAuthQuotaString(element, "reasonCode");
        if (string.IsNullOrWhiteSpace(status) || string.IsNullOrWhiteSpace(reasonCode))
        {
            return null;
        }

        return new(
            status,
            reasonCode,
            ReadOAuthQuotaInt(element, "sampleCount") ?? 0,
            ReadOAuthQuotaDecimal(element, "observedPercentDelta"),
            ReadOAuthQuotaInt(element, "unknownAttemptCount") ?? 0,
            ReadOAuthQuotaDateTime(element, "observedFromUtc"),
            ReadOAuthQuotaDateTime(element, "observedToUtc"),
            ReadOAuthQuotaBoolean(element, "isHistorical") ?? false);
    }

    private static OAuthQuotaEstimateWindowView? ParseOAuthQuotaEstimateWindow(JsonElement root, string propertyName)
    {
        var window = OAuthQuotaEstimateResponseParser.ParseWindow(root, propertyName);
        return window is null
            ? null
            : new OAuthQuotaEstimateWindowView(
                window.EstimatedCycleLimitCny,
                window.ObservedPercentDelta,
                window.GatewayCostCny,
                window.UnknownAttemptCount,
                window.SampleCount,
                window.ObservedFromUtc,
                window.ObservedToUtc,
                window.WindowMinutes,
                window.ResetsAtUtc,
                window.Confidence,
                window.Quality,
                window.IsHistorical,
                window.Warnings,
                window.FullyPricedAttemptCount,
                window.PartiallyPricedAttemptCount,
                window.UnpricedAttemptCount,
                window.UnattributedAttemptCount);
    }

    private static OAuthQuotaWindowView? ParseOAuthQuotaWindow(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var used = ReadOAuthQuotaDecimal(element, "usedPercent");
        var remaining = ReadOAuthQuotaDecimal(element, "remainingPercent");
        var minutes = ReadOAuthQuotaInt(element, "windowMinutes");
        var reset = ReadOAuthQuotaDateTime(element, "resetsAtUtc");
        var pace = OAuthQuotaReferencePresentation.ParseCodexPace(element);
        return used is null && remaining is null && minutes is null && reset is null
            ? null
            : new OAuthQuotaWindowView(used, remaining, minutes, reset, pace);
    }

    private static OAuthQuotaCreditsView? ParseOAuthQuotaCredits(JsonElement root)
    {
        if (!root.TryGetProperty("credits", out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var hasCredits = ReadOAuthQuotaBoolean(element, "hasCredits");
        var unlimited = ReadOAuthQuotaBoolean(element, "unlimited");
        var balance = ReadOAuthQuotaString(element, "balance");
        return hasCredits is null && unlimited is null && balance is null
            ? null
            : new OAuthQuotaCreditsView(hasCredits, unlimited, balance);
    }

    private void ApplyOAuthQuotaSnapshot(OAuthQuotaSnapshotView snapshot, bool isCached = false)
    {
        _oauthQuotaHasDisplayedSnapshot = true;
        _lastQuotaFetchedAtUtc = snapshot.FetchedAtUtc;
        var periods = (snapshot.LimitId, snapshot.Primary?.WindowMinutes, snapshot.Secondary?.WindowMinutes);
        if (_displayedCodexQuotaPeriods != periods)
        {
            _codexOAuthRolloverTracker.Reset();
            _displayedCodexQuotaPeriods = periods;
        }
        var paceNow = DateTimeOffset.UtcNow;
        ApplyOAuthQuotaRing(snapshot.Primary, "primary", snapshot.FetchedAtUtc, isCached, paceNow, QuotaFiveHourRing, QuotaFiveHourUsedText, QuotaFiveHourRemainingText, QuotaFiveHourWindowText, QuotaFiveHourBaselineText);
        ApplyOAuthQuotaRing(snapshot.Secondary, "secondary", snapshot.FetchedAtUtc, isCached, paceNow, QuotaWeekRing, QuotaWeekUsedText, QuotaWeekRemainingText, QuotaWeekWindowText, QuotaWeekBaselineText);
        _codexShortPaceExpiresAt = OAuthQuotaReferencePresentation.GetCodexPaceExpiry(snapshot.Primary?.Pace,
            snapshot.FetchedAtUtc, snapshot.Primary?.ResetsAtUtc, paceNow, isCached);
        _codexWeeklyPaceExpiresAt = OAuthQuotaReferencePresentation.GetCodexPaceExpiry(snapshot.Secondary?.Pace,
            snapshot.FetchedAtUtc, snapshot.Secondary?.ResetsAtUtc, paceNow, isCached);
        UpdateCodexPaceExpiry();
        QuotaMonthRing.Update(0d, QuotaRingState.Unknown, "—");

        var creditsText = snapshot.Credits is { } credits
            ? ProviderQuotaText.Credits(credits.Unlimited, credits.HasCredits, credits.Balance)
            : null;
        QuotaOAuthMetaText.Text = ProviderQuotaText.AccountInfo(
            snapshot.PlanType,
            snapshot.LimitId,
            creditsText,
            "账号实时额度已获取");
        var now = DateTimeOffset.UtcNow;
        if (_currentProvider is { } provider)
        {
            var freshness = GetOAuthQuotaFreshness(provider.Id);
            if (isCached)
            {
                freshness.RecordCachedSnapshot(snapshot.FetchedAtUtc);
            }
            else
            {
                freshness.RecordLiveSnapshot(snapshot.FetchedAtUtc);
            }
            UpdateOAuthQuotaReferenceHeader(provider.Id, now);
        }
        else
        {
            SetQuotaReferenceUpdatedTime(null, now);
        }
        SetQuotaStatus(string.Empty);
    }

    private void ResetOAuthQuotaDisplay()
    {
        ClearCodexPaceExpiry();
        ClearCodexModelUsage();
        _oauthQuotaEstimateActivity.Invalidate();
        _oauthQuotaHasDisplayedSnapshot = false;
        _displayedOAuthQuotaIdentity = null;
        _displayedCodexQuotaPeriods = null;
        _codexOAuthRolloverTracker.Reset();
        QuotaFiveHourRing.StopAnimation();
        QuotaWeekRing.StopAnimation();
        ResetOAuthQuotaRing(QuotaFiveHourRing, QuotaFiveHourUsedText, QuotaFiveHourRemainingText, QuotaFiveHourWindowText, QuotaFiveHourBaselineText, "尚未获取");
        ResetOAuthQuotaRing(QuotaWeekRing, QuotaWeekUsedText, QuotaWeekRemainingText, QuotaWeekWindowText, QuotaWeekBaselineText, "尚未获取");
        QuotaMonthRing.Update(0d, QuotaRingState.Unknown, "—");
        ClearOAuthQuotaEstimateTitles();
        QuotaOAuthMetaText.Text = string.Empty;
        QuotaOAuthEstimateText.Text = string.Empty;
        SetQuotaReferenceUpdatedTime(null, DateTimeOffset.UtcNow);
        SetQuotaStatus(string.Empty);
        QuotaRefreshButton.IsEnabled = true;
        QuotaOAuthRefreshButton.IsEnabled = true;
        QuotaOAuthEstimateButton.IsEnabled = true;
    }

    private static OAuthQuotaSnapshotView ToOAuthQuotaSnapshotView(CodexOAuthUsageSnapshot snapshot)
        => new(
            snapshot.FetchedAtUtc,
            snapshot.LimitId,
            snapshot.PlanType,
            ToOAuthQuotaWindowView(snapshot.Primary),
            ToOAuthQuotaWindowView(snapshot.Secondary),
            snapshot.Credits is { } credits
                ? new OAuthQuotaCreditsView(credits.HasCredits, credits.Unlimited, credits.Balance)
                : null);

    private static OAuthQuotaWindowView? ToOAuthQuotaWindowView(CodexOAuthUsageWindow? window)
        => window is null
            ? null
            : new OAuthQuotaWindowView(window.UsedPercent, window.RemainingPercent, window.WindowMinutes, window.ResetsAtUtc, window.DisplayPace);

    private void ApplyOAuthQuotaRing(
        OAuthQuotaWindowView? window,
        string windowKey,
        DateTimeOffset fetchedAtUtc,
        bool isCached,
        DateTimeOffset paceNow,
        QuotaRing ring,
        TextBlock usedText,
        TextBlock remainingText,
        TextBlock windowText,
        TextBlock sourceText)
    {
        if (window is null)
        {
            ResetOAuthQuotaRing(ring, usedText, remainingText, windowText, sourceText, "未知");
            return;
        }

        var used = window.UsedPercent ?? (window.RemainingPercent is { } remaining ? 100m - remaining : null);
        var remainingPercent = window.RemainingPercent ?? (used is { } usedValue ? Math.Clamp(100m - usedValue, 0m, 100m) : null);
        var state = ProviderQuotaUsageCalculator.GetRemainingRingState(used, 100m);
        var sweep = ProviderQuotaUsageCalculator.GetRemainingSweepFraction(used, 100m);
        var centerText = remainingPercent is { } remainingValue ? ProviderQuotaText.Percent(remainingValue) : "—";
        var shouldCharge = _codexOAuthRolloverTracker.TryConsumeConfirmedRollover(
            windowKey,
            remainingPercent is not null ? sweep : null,
            window.ResetsAtUtc,
            fetchedAtUtc,
            isCached,
            out var fromFraction);
        ring.Update(
            sweep,
            state,
            centerText,
            continuousColor: true,
            animateCharge: shouldCharge,
            chargeFromFraction: shouldCharge ? fromFraction : null);

        usedText.Text = used is { } usedForText
            ? "已用 " + ProviderQuotaText.Percent(usedForText)
            : "已用：未知";
        remainingText.Text = OAuthQuotaReferencePresentation.FormatCodexPace(
            window.Pace, fetchedAtUtc, window.ResetsAtUtc, paceNow, isCached);
        windowText.Text = FormatOAuthQuotaWindowDetails(window);
        windowText.Visibility = string.IsNullOrWhiteSpace(windowText.Text) ? Visibility.Collapsed : Visibility.Visible;
        sourceText.Text = string.Empty;
        sourceText.Visibility = Visibility.Collapsed;
    }

    private static void ResetOAuthQuotaRing(
        QuotaRing ring,
        TextBlock usedText,
        TextBlock remainingText,
        TextBlock windowText,
        TextBlock sourceText,
        string stateText)
    {
        ring.Update(0d, QuotaRingState.Unknown, "—");
        usedText.Text = stateText;
        remainingText.Text = stateText;
        windowText.Text = string.Empty;
        windowText.Visibility = Visibility.Collapsed;
        sourceText.Text = string.Empty;
        sourceText.Visibility = Visibility.Collapsed;
    }

    private static string FormatOAuthQuotaWindowDetails(OAuthQuotaWindowView? window)
    {
        if (window is null)
        {
            return string.Empty;
        }

        return window.ResetsAtUtc is { } reset
            ? FormatOAuthQuotaResetCountdown(reset)
            : string.Empty;
    }

    private static string FormatOAuthQuotaResetCountdown(DateTimeOffset resetAtUtc)
        => ProviderQuotaText.ResetCountdown(resetAtUtc, DateTimeOffset.UtcNow);

    private void SetQuotaStatus(string message)
    {
        QuotaUpdatedText.Text = message;
        QuotaUpdatedText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string? ReadOAuthQuotaString(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static decimal? ReadOAuthQuotaDecimal(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String &&
               decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    private static int? ReadOAuthQuotaInt(JsonElement root, string propertyName)
    {
        var value = ReadOAuthQuotaDecimal(root, propertyName);
        return value is { } number && number >= int.MinValue && number <= int.MaxValue ? (int)number : null;
    }

    private static bool? ReadOAuthQuotaBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        return value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed)
            ? parsed
            : null;
    }
    private static string[] ReadOAuthQuotaStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString())
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Cast<string>()
            .ToArray();
    }


    private static DateTimeOffset? ReadOAuthQuotaDateTime(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return null;
    }

    private sealed record OAuthQuotaSnapshotView(
        DateTimeOffset FetchedAtUtc,
        string? LimitId,
        string? PlanType,
        OAuthQuotaWindowView? Primary,
        OAuthQuotaWindowView? Secondary,
        OAuthQuotaCreditsView? Credits);

    private sealed record OAuthQuotaWindowView(
        decimal? UsedPercent,
        decimal? RemainingPercent,
        int? WindowMinutes,
        DateTimeOffset? ResetsAtUtc,
        OAuthQuotaPace? Pace = null);

    private sealed record OAuthQuotaCreditsView(
        bool? HasCredits,
        bool? Unlimited,
        string? Balance);

    private sealed record OAuthQuotaEstimateView(
        int SnapshotCount,
        int LookbackDays,
        string? Message,
        OAuthQuotaEstimateWindowView? Primary,
        OAuthQuotaEstimateWindowView? Secondary,
        OAuthQuotaEstimateDiagnosticView? PrimaryDiagnostic,
        OAuthQuotaEstimateDiagnosticView? SecondaryDiagnostic);

    private sealed record OAuthQuotaEstimateDiagnosticView(
        string Status,
        string ReasonCode,
        int SampleCount,
        decimal? ObservedPercentDelta,
        int UnknownAttemptCount,
        DateTimeOffset? ObservedFromUtc,
        DateTimeOffset? ObservedToUtc,
        bool IsHistorical);

    private sealed record OAuthQuotaEstimateWindowView(
        decimal EstimatedCycleLimitCny,
        decimal ObservedPercentDelta,
        decimal GatewayCostCny,
        int UnknownAttemptCount,
        int SampleCount,
        DateTimeOffset ObservedFromUtc,
        DateTimeOffset ObservedToUtc,
        int? WindowMinutes,
        DateTimeOffset? ResetsAtUtc,
        string Confidence,
        string Quality,
        bool IsHistorical,
        IReadOnlyList<string> Warnings,
        int FullyPricedAttemptCount,
        int PartiallyPricedAttemptCount,
        int UnpricedAttemptCount,
        int UnattributedAttemptCount);
    private void QuotaMasterToggle_Toggled(object sender, RoutedEventArgs e)

    {
        if (QuotaPlansPanel is null)
        {
            return;
        }

        QuotaPlansPanel.Visibility = QuotaMasterToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        ProviderBalancePanel.Visibility = _currentProvider is not null &&
            !IsOAuthProviderKind(_currentProvider.Kind) && QuotaMasterToggle.IsOn
            ? Visibility.Visible
            : Visibility.Collapsed;
        ScheduleQuotaAutoSave();
    }

    private void QuotaPlanToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle)
        {
            return;
        }

        // 三个静态卡片（非虚拟化容器），按发送者名称同步内容可见性即可。
        FrameworkElement? body = toggle.Name switch
        {
            nameof(QuotaFiveHourToggle) => QuotaFiveHourBody,
            nameof(QuotaWeekToggle) => QuotaWeekBody,
            nameof(QuotaMonthToggle) => QuotaMonthBody,
            _ => null
        };
        if (body is not null)
        {
            body.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }

        ScheduleQuotaAutoSave();
    }

    private void QuotaLimit_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        => ScheduleQuotaAutoSave();

    private void ScheduleQuotaAutoSave()
    {
        if (_quotaEditorLoading || _currentProvider is null)
        {
            return;
        }

        // 去抖：连续编辑（如逐键输入额度）合并为一次写库。
        _quotaReferenceAutoSave.MarkPending();
        _quotaAutoSaveTimer.Interval = TimeSpan.FromMilliseconds(600);
        _quotaAutoSaveTimer.Stop();
        _quotaAutoSaveTimer.Start();
    }

    private void QuotaAutoSaveTimer_Tick(object? sender, object e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _quotaAutoSaveTimer.Stop();
        await SaveQuotaReferenceAsync();
    }, nameof(QuotaAutoSaveTimer_Tick), ShowAsyncEventFailure);

    /// <summary>把当前编辑器状态定向写入 providers.QuotaReferenceJson，并同步内存快照后局部刷新用量。</summary>
    private async Task<QuotaReferenceSaveResult> SaveQuotaReferenceAsync()
    {
        var provider = _currentProvider;
        if (provider is null || _quotaEditorLoading)
        {
            return QuotaReferenceSaveResult.NoChanges;
        }

        if (!_quotaReferenceAutoSave.HasPendingChanges && !_quotaReferenceAutoSave.IsSaving)
        {
            return QuotaReferenceSaveResult.NoChanges;
        }

        var result = await _quotaReferenceAutoSave.SaveAsync(async () =>
        {
            var currentProvider = _currentProvider;
            if (currentProvider is null || currentProvider.Id != provider.Id)
            {
                throw new InvalidOperationException("The quota editor provider changed before its save completed.");
            }

            var json = GatewayConfigurationJson.SerializeQuotaReference(BuildQuotaReferenceFromEditor());
            await _repository.UpdateProviderQuotaReferenceAsync(provider.Id, json);
            if (_snapshot is not null)
            {
                // 同步内存快照（陷阱 13）。限额配置不被网关读取，无需热重载信号。
                _snapshot = _snapshot with
                {
                    Providers = _snapshot.Providers
                        .Select(item => item.Id == provider.Id ? item with { QuotaReferenceJson = json } : item)
                        .ToArray()
                };
            }

            _currentProvider = currentProvider with { QuotaReferenceJson = json };
            await RefreshQuotaUsageAsync();
        });

        if (result == QuotaReferenceSaveResult.Failed)
        {
            // 自动保存失败不打断编辑：保持待保存标记并稍后重试。
            // 退避到 5 秒：持续故障（如数据库被锁）时避免 600ms 热循环；下次用户编辑恢复 600ms。
            SetQuotaReferenceSaveError();
            _quotaAutoSaveTimer.Interval = TimeSpan.FromSeconds(5);
            _quotaAutoSaveTimer.Stop();
            _quotaAutoSaveTimer.Start();
            return result;
        }

        _quotaAutoSaveTimer.Stop();
        ClearQuotaReferenceSaveError();
        return result;
    }

    private void SetQuotaReferenceSaveError()
    {
        QuotaReferenceSaveFeedback.Text = "额度参考未能保存，编辑值已保留；请检查本地数据库后重试。";
        QuotaReferenceSaveFeedback.Visibility = Visibility.Visible;
        RaiseLiveRegionChanged(QuotaReferenceSaveFeedback);
    }

    private void ClearQuotaReferenceSaveError()
    {
        QuotaReferenceSaveFeedback.Text = string.Empty;
        QuotaReferenceSaveFeedback.Visibility = Visibility.Collapsed;
    }

    /// <summary>把指定的限额 JSON 定向写入数据库并同步内存状态；同时清除待保存标记（写入内容已含全部编辑器状态）。</summary>
    private async Task PersistQuotaReferenceJsonAsync(StoredProvider provider, string json)
    {
        await _repository.UpdateProviderQuotaReferenceAsync(provider.Id, json);
        if (_snapshot is not null)
        {
            // 同步内存快照（陷阱 13）。限额配置不被网关读取，无需热重载信号。
            _snapshot = _snapshot with
            {
                Providers = _snapshot.Providers
                    .Select(item => item.Id == provider.Id ? item with { QuotaReferenceJson = json } : item)
                    .ToArray()
            };
        }

        // 写库期间用户可能已切换到其他供应商：只有详情页仍是同一供应商时才回写
        // _currentProvider 并清除待保存标记，否则会覆盖新供应商的编辑状态。
        if (_currentProvider?.Id == provider.Id)
        {
            _currentProvider = provider with { QuotaReferenceJson = json };
            _quotaReferenceAutoSave.MarkPersisted();
            _quotaAutoSaveTimer.Stop();
        }
    }

    /// <summary>
    /// 「调用启动」开关（仅 5 小时/周限额）：立即定向持久化开关转换
    /// （启用 = 武装当前时刻；关闭 = 等待状态以当前时刻启动固定周期），然后刷新展示。
    /// </summary>
    private void QuotaCallActivationToggle_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_quotaEditorLoading || _currentProvider is null)
        {
            return;
        }

        if (sender is not ToggleSwitch { Tag: string kindName } ||
            !Enum.TryParse<ProviderQuotaPeriodKind>(kindName, out var kind))
        {
            return;
        }

        var provider = _currentProvider;
        try
        {
            var enable = kind switch
            {
                ProviderQuotaPeriodKind.FiveHours => QuotaFiveHourCallActivationToggle.IsOn,
                ProviderQuotaPeriodKind.Weekly => QuotaWeekCallActivationToggle.IsOn,
                _ => false
            };
            var reference = BuildQuotaReferenceFromEditor();
            var plan = reference.Plans.GetPlan(kind);
            var updated = ProviderQuotaCycleActivation.SetCallActivation(plan, kind, enable, DateTimeOffset.UtcNow);
            var calibrated = reference with { Plans = reference.Plans.WithPlan(kind, updated) };
            await PersistQuotaReferenceJsonAsync(provider, GatewayConfigurationJson.SerializeQuotaReference(calibrated));
            await RefreshQuotaUsageAsync();
        }
        catch (Exception exception)
        {
            // 写库失败回拨开关：先摘 Tag 防重入（陷阱 12 模式），再恢复状态。
            if (sender is ToggleSwitch toggle)
            {
                toggle.Tag = null;
                toggle.IsOn = !toggle.IsOn;
                toggle.Tag = kindName;
            }

            await ShowMessageAsync("未能更新调用启动", "设置未保存，请重试。", exception);
        }
    }, nameof(QuotaCallActivationToggle_Toggled), ShowAsyncEventFailure);

    private void LoadQuotaEditor(StoredProvider provider)
    {
        _oauthQuotaEstimateActivity.Invalidate();
        _antigravityOAuthQuotaSnapshot = null;
        _antigravityOAuthQuotaScopeKey = null;
        LoadProviderBalancePanel(provider);
        var isCodexOAuth = provider.Kind == ProviderKind.CodexOAuth;
        var isWorkBuddy = provider.Kind == ProviderKind.WorkBuddyOAuth;
        var isAntigravityOAuth = provider.Kind == ProviderKind.AntigravityOAuth;
        var isOAuth = isCodexOAuth || isAntigravityOAuth;
        QuotaReferenceDescriptionText.Text = isOAuth
            ? string.Empty
            : "自动保存。根据经过网关的请求估算额度用量，仅供参考，不会拦截请求。";
        QuotaReferenceDescriptionText.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaMasterToggle.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaFiveHourToggle.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaWeekToggle.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaMonthToggle.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaFiveHourConfigPanel.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaWeekConfigPanel.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaFiveHourCard.Visibility = isAntigravityOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaWeekCard.Visibility = isAntigravityOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaMonthCard.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        CodexModelUsagePanel.Visibility = isCodexOAuth ? Visibility.Visible : Visibility.Collapsed;
        QuotaOAuthMetaText.Visibility = isCodexOAuth ? Visibility.Visible : Visibility.Collapsed;
        QuotaOAuthEstimateText.Visibility = isCodexOAuth ? Visibility.Visible : Visibility.Collapsed;
        QuotaOAuthEstimateButton.Visibility = isOAuth ? Visibility.Visible : Visibility.Collapsed;
        AntigravityQuotaPanel.Visibility = isAntigravityOAuth ? Visibility.Visible : Visibility.Collapsed;
        QuotaRefreshButton.Content = "刷新用量";
        QuotaRefreshButton.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaOAuthRefreshButton.Visibility = isOAuth ? Visibility.Visible : Visibility.Collapsed;
        QuotaOAuthRefreshButton.Content = isAntigravityOAuth ? "获取额度" : "获取余额";
        ResetOAuthQuotaDisplay();
        QuotaFiveHourWindowText.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaFiveHourBaselineText.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaWeekWindowText.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        QuotaWeekBaselineText.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;

        _quotaEditorLoading = true;
        try
        {
            var reference = GatewayConfigurationJson.DeserializeQuotaReference(provider.QuotaReferenceJson);
            // 设置 IsOn/Value 会同步触发事件处理器完成可见性联动；加载期间抑制自动保存。
            QuotaMasterToggle.IsOn = reference.Enabled;
            LoadQuotaPlanEditor(reference.Plans.FiveHour, QuotaFiveHourToggle, QuotaFiveHourLimitBox, QuotaFiveHourCallActivationToggle, QuotaFiveHourBaselineText);
            LoadQuotaPlanEditor(reference.Plans.Weekly, QuotaWeekToggle, QuotaWeekLimitBox, QuotaWeekCallActivationToggle, QuotaWeekBaselineText);
            LoadQuotaPlanEditor(reference.Plans.Monthly, QuotaMonthToggle, QuotaMonthLimitBox, null, QuotaMonthBaselineText);
        }
        finally
        {
            _quotaEditorLoading = false;
        }

        // OAuth 没有本地 CNY 方案开关，直接展开已有圆环；API 供应商仍按原配置控制展开状态。
        QuotaPlansPanel.Visibility = isOAuth || QuotaMasterToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        ProviderBalancePanel.Visibility = !BailianMediaProvider.IsNativeMedia(provider.Kind) &&
            !IsOAuthProviderKind(provider.Kind) && QuotaMasterToggle.IsOn
            ? Visibility.Visible
            : Visibility.Collapsed;
        QuotaFiveHourBody.Visibility = isCodexOAuth || (!isAntigravityOAuth && QuotaFiveHourToggle.IsOn) ? Visibility.Visible : Visibility.Collapsed;
        QuotaWeekBody.Visibility = isCodexOAuth || (!isAntigravityOAuth && QuotaWeekToggle.IsOn) ? Visibility.Visible : Visibility.Collapsed;
        AntigravityQuotaReferenceView.ResetTracking();
        AntigravityQuotaReferenceView.Apply(
            OAuthQuotaReferencePresentation.Empty(provider.Name, "尚未获取额度"), DateTimeOffset.UtcNow, showHeader: false);
        if (isOAuth)
        {
            GetOAuthQuotaFreshness(provider.Id).ClearSnapshot();
        }
        SetQuotaReferenceUpdatedTime(null, DateTimeOffset.UtcNow);

        _quotaReferenceAutoSave.MarkPersisted();
        _quotaAutoSaveTimer.Stop();
    }

    private static void LoadQuotaPlanEditor(
        ProviderQuotaPlan plan,
        ToggleSwitch toggle,
        NumberBox limitBox,
        ToggleSwitch? callActivationToggle,
        TextBlock baselineText)
    {
        toggle.IsOn = plan.Enabled;
        limitBox.Value = plan.LimitCny is { } limit ? (double)limit : double.NaN;
        if (callActivationToggle is not null)
        {
            // 月限额不传此开关（不支持调用启动）。
            callActivationToggle.IsOn = plan.CallActivation is { Enabled: true };
        }

        // 周期刷新时间只负责锚定窗口；当前已用额度对应的校准时刻记录在 Baseline 中。
        baselineText.Text = plan.Baseline is { } baseline
            ? $"额度刷新 {ProviderQuotaTime.ToLocal(baseline.StartedAtUtc):MM-dd HH:mm}，校准时已用 {FormatQuotaCny(baseline.InitialUsedCny)}"
            : "未校准：按默认周期统计。点击“校准”可填入供应商显示的已用额度。";
    }

    private ProviderQuotaReference BuildQuotaReferenceFromEditor()
    {
        // 以已保存配置为底版，保留各方案已有的校准起点（编辑器不改校准，校准由「校准」按钮管理）。
        var current = _currentProvider is null
            ? ProviderQuotaReference.Default
            : GatewayConfigurationJson.DeserializeQuotaReference(_currentProvider.QuotaReferenceJson);
        var fiveHour = BuildQuotaPlanFromEditor(current.Plans.FiveHour, QuotaFiveHourToggle.IsOn, QuotaFiveHourLimitBox);
        var weekly = BuildQuotaPlanFromEditor(current.Plans.Weekly, QuotaWeekToggle.IsOn, QuotaWeekLimitBox);
        var monthly = BuildQuotaPlanFromEditor(current.Plans.Monthly, QuotaMonthToggle.IsOn, QuotaMonthLimitBox);
        return new(
            ProviderQuotaReference.CurrentVersion,
            QuotaMasterToggle.IsOn,
            new ProviderQuotaPlanSet(fiveHour, weekly, monthly),
            ProviderBalanceEnabledToggle.IsOn,
            string.IsNullOrWhiteSpace(ProviderBalanceEndpointBox.Text) ? null : ProviderBalanceEndpointBox.Text.Trim());
    }

    private static ProviderQuotaPlan BuildQuotaPlanFromEditor(
        ProviderQuotaPlan existing,
        bool enabled,
        NumberBox limitBox)
    {
        decimal? limit = double.IsNaN(limitBox.Value)
            ? null
            : decimal.Round((decimal)limitBox.Value, 2, MidpointRounding.AwayFromZero);
        return existing with { Enabled = enabled, LimitCny = limit };
    }

    private void QuotaCalibrate_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is null ||
            sender is not Button { Tag: string kindName } ||
            !Enum.TryParse<ProviderQuotaPeriodKind>(kindName, out var kind))
        {
            return;
        }

        // 编辑器改动已自动保存，这里直接以当前编辑器状态为基线。
        var reference = BuildQuotaReferenceFromEditor();
        var plan = reference.Plans.GetPlan(kind);
        if (!reference.Enabled || !plan.Enabled)
        {
            return;
        }

        // ContentDialog 在 UI 线程创建（陷阱 5），且不在其他对话框内（陷阱 15）。
        var nowLocal = DateTime.Now;
        // 等宽数字列：月/日固定两位，三列宽度一致（修复「月」列过宽）。
        // 注意：代码里设置格式模板不能带 XAML 的 "{}" 转义前缀，否则 DateTimeFormatter
        // 抛 E_INVALIDARG 直接崩进程（0.9.12 实测，combase 80070057）。
        var dateBox = new DatePicker
        {
            Header = "额度刷新日期",
            Date = new DateTimeOffset(nowLocal),
            YearFormat = "{year.full}",
            MonthFormat = "{month.integer(2)}",
            DayFormat = "{day.integer(2)}"
        };
        var timeBox = new TimePicker { Header = "额度刷新时间", ClockIdentifier = "24HourClock", Time = nowLocal.TimeOfDay };
        var modeCombo = new ComboBox
        {
            Header = "目前已使用额度输入方式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        modeCombo.Items.Add("金额（CNY）");
        modeCombo.Items.Add("当前周期额度的百分比");
        var usedBox = new NumberBox
        {
            Header = "目前已使用额度（CNY）",
            Minimum = 0,
            Value = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden
        };
        modeCombo.SelectionChanged += (_, _) =>
        {
            // 百分比模式：按「额度 × 百分比」换算目前已使用额度；无额度时退回金额模式。
            if (modeCombo.SelectedIndex == 1)
            {
                if (plan.LimitCny is { } limit && limit > 0m)
                {
                    usedBox.Header = "目前已使用百分比（%）";
                    usedBox.Minimum = 0;
                    // 允许超过 100%，以便录入供应商已经超限的当前读数。
                    usedBox.Maximum = double.MaxValue;
                }
                else
                {
                    modeCombo.SelectedIndex = 0;
                    _ = ShowMessageAsync("无法按百分比校准", "当前方案未设置额度，请先填写额度，或改用金额输入。", null);
                }
            }
            else
            {
                usedBox.Header = "目前已使用额度（CNY）";
                usedBox.Minimum = 0;
                usedBox.Maximum = double.MaxValue;
            }
        };

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "刷新日期和时间仅用于确定重置周期；下方请输入供应商当前显示的已用额度。校准后将在此基础上累计新请求，再次校准会覆盖旧值。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75
        });
        panel.Children.Add(dateBox);
        panel.Children.Add(timeBox);
        panel.Children.Add(modeCombo);
        panel.Children.Add(usedBox);

        var dialogContent = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = panel
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"校准{QuotaKindName(kind)}",
            PrimaryButtonText = "应用校准",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = dialogContent
        };
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            var localDate = dateBox.Date.LocalDateTime;
            var time = timeBox.Time;
            var startedAtUtc = ProviderQuotaTime.ToUtc(new DateTime(localDate.Year, localDate.Month, localDate.Day, time.Hours, time.Minutes, 0));
            var calibratedAtUtc = DateTimeOffset.UtcNow;
            decimal currentUsed;
            if (modeCombo.SelectedIndex == 1)
            {
                // 百分比模式：目前已使用额度 = 周期额度 × 当前已用百分比。
                if (plan.LimitCny is not { } limit || limit <= 0m)
                {
                    await ShowMessageAsync("无法按百分比校准", "当前方案未设置额度，请先填写额度，或改用金额输入。", null);
                    return;
                }

                var percent = double.IsNaN(usedBox.Value) ? 0m : (decimal)usedBox.Value;
                currentUsed = decimal.Round(limit * percent / 100m, 2, MidpointRounding.AwayFromZero);
            }
            else
            {
                currentUsed = double.IsNaN(usedBox.Value)
                    ? 0m
                    : decimal.Round((decimal)usedBox.Value, 2, MidpointRounding.AwayFromZero);
            }

            var calibrated = reference with
            {
                Plans = reference.Plans.WithPlan(kind, plan with
                {
                    // 起始时间只决定刷新周期；currentUsed 是 calibratedAtUtc 当下的供应商读数。
                    Baseline = new ProviderQuotaBaseline(startedAtUtc, currentUsed, calibratedAtUtc)
                })
            };
            // 定向更新：只改 QuotaReferenceJson，不触碰表单里其他未保存内容。
            await PersistQuotaReferenceJsonAsync(_currentProvider, GatewayConfigurationJson.SerializeQuotaReference(calibrated));
            await RefreshQuotaUsageAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("校准失败", "校准未保存，请重试。", exception);
        }
    }, nameof(QuotaCalibrate_Click), ShowAsyncEventFailure);

    private async Task RefreshQuotaUsageAsync()
    {
        var provider = _currentProvider;
        if (provider is null)
        {
            return;
        }

        // 以编辑器状态为底版（含尚未落库的额度改动），避免恢复落库时丢失用户输入。
        var workingReference = BuildQuotaReferenceFromEditor();
        if (!workingReference.Enabled)
        {
            SetQuotaReferenceUpdatedTime(null, DateTimeOffset.UtcNow);
            SetQuotaStatus(string.Empty);
            return;
        }

        var version = ++_quotaLoadVersion;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var presentations = new Dictionary<ProviderQuotaPeriodKind, QuotaUsagePresentation>();
            var referenceChanged = false;
            foreach (var kind in new[]
            {
                ProviderQuotaPeriodKind.FiveHours,
                ProviderQuotaPeriodKind.Weekly,
                ProviderQuotaPeriodKind.Monthly
            })
            {
                var plan = workingReference.Plans.GetPlan(kind);
                if (!plan.Enabled)
                {
                    continue;
                }

                // 调用启动：恢复周期状态（可能以真实首调时间启动新周期，稍后统一落库）。
                if (plan.CallActivation is { Enabled: true } && kind != ProviderQuotaPeriodKind.Monthly)
                {
                    var recovery = await ProviderQuotaCycleActivation.RecoverAsync(
                        plan,
                        kind,
                        now,
                        fromUtc => _quotaUsageReader.GetFirstAttemptAtOrAfterAsync(provider.Id, fromUtc, now));
                    if (recovery.Changed)
                    {
                        plan = recovery.Plan;
                        workingReference = workingReference with { Plans = workingReference.Plans.WithPlan(kind, plan) };
                        referenceChanged = true;
                    }

                    if (recovery.Waiting)
                    {
                        // 等待首次调用：0% 绿环，不计用量，无倒计时。
                        presentations[kind] = BuildWaitingPresentation(plan, kind);
                        continue;
                    }
                }

                var window = ProviderQuotaWindowCalculator.GetWindow(plan, kind, now);
                var windowCost = await _quotaUsageReader.GetCostAsync(provider.Id, window.FromUtc, now);
                var calibrationTailCost = ProviderCostAggregate.Empty;
                if (ProviderQuotaWindowCalculator.IsBaselineActive(plan, window, now))
                {
                    // 输入值是校准当下的供应商读数，因此只查询校准时刻之后的新调用，避免重复累计历史记录。
                    calibrationTailCost = await _quotaUsageReader.GetCostAsync(
                        provider.Id,
                        plan.Baseline!.EffectiveCalibratedAtUtc,
                        now);
                }

                var compute = ProviderQuotaUsageCalculator.Compute(plan, window, windowCost, calibrationTailCost, now);
                presentations[kind] = BuildQuotaUsagePresentation(plan, compute, window, now);
            }

            // 版本守卫：快速切换供应商/离开详情页时丢弃过期结果。
            // 恢复落库同样放在守卫之后：过期刷新直接跳过（恢复是幂等的，下次刷新重新收敛），
            // 避免把旧供应商的编辑器快照写回 _currentProvider 造成跨供应商串写。
            if (version != _quotaLoadVersion)
            {
                return;
            }

            if (referenceChanged)
            {
                await PersistQuotaReferenceJsonAsync(provider, GatewayConfigurationJson.SerializeQuotaReference(workingReference));
            }

            ApplyQuotaUsage(presentations, now);
        }
        catch
        {
            // 展示型功能：用量读取失败不打断编辑，等待下个刷新周期重试。
        }
    }

    /// <summary>「调用启动」等待态：周期尚未开始，100% 剩余的绿环，无倒计时。</summary>
    private static QuotaUsagePresentation BuildWaitingPresentation(ProviderQuotaPlan plan, ProviderQuotaPeriodKind kind)
    {
        var remainingText = plan.LimitCny is { } limit
            ? $"剩余 {FormatQuotaCny(limit)} (100.0%)"
            : "剩余：未知";
        var periodName = kind switch
        {
            ProviderQuotaPeriodKind.FiveHours => "5 小时",
            _ => "7 天"
        };
        return new QuotaUsagePresentation(
            1d,
            QuotaRingState.Green,
            "100.0%",
            "已用 ¥0.00 (0.0%)",
            remainingText,
            "等待首次请求；发起第一次请求后开始 " + periodName + " 计时",
            "周期未开始，不进行用量统计");
    }

    private static QuotaUsagePresentation BuildQuotaUsagePresentation(
        ProviderQuotaPlan plan,
        QuotaUsageComputation compute,
        ProviderQuotaWindow window,
        DateTimeOffset now)
    {
        var state = ProviderQuotaUsageCalculator.GetRemainingRingState(compute.KnownUsedCny, plan.LimitCny);
        var sweep = ProviderQuotaUsageCalculator.GetRemainingSweepFraction(compute.KnownUsedCny, plan.LimitCny);
        var percent = ProviderQuotaUsageCalculator.GetUsedPercent(compute.KnownUsedCny, plan.LimitCny);
        var remainingPercent = ProviderQuotaUsageCalculator.GetRemainingPercent(compute.KnownUsedCny, plan.LimitCny);
        var centerText = remainingPercent is { } percentValue ? FormatQuotaPercent(percentValue) : "—";

        string usedText;
        string remainingText;
        if (compute.KnownUsedCny is not { } used || percent is not { } usedPercent)
        {
            usedText = "已用：未知";
            remainingText = "剩余：未知";
        }
        else
        {
            var limit = plan.LimitCny!.Value;
            if (compute.UnknownAttemptCount > 0)
            {
                // 部分成本未知：只展示已知下界，不伪造完整值。
                usedText = $"已知已用 ≥ {FormatQuotaCny(used)} (≥ {FormatQuotaPercent(usedPercent)})";
                remainingText = used <= limit
                    ? $"剩余 ≤ {FormatQuotaCny(limit - used)} (≤ {FormatQuotaPercent(100m - usedPercent)})"
                    : $"已超出 ≥ {FormatQuotaCny(used - limit)}";
            }
            else
            {
                usedText = $"已用 {FormatQuotaCny(used)} ({FormatQuotaPercent(usedPercent)})";
                remainingText = used <= limit
                    ? $"剩余 {FormatQuotaCny(limit - used)} ({FormatQuotaPercent(100m - usedPercent)})"
                    : $"已超出 {FormatQuotaCny(used - limit)} ({FormatQuotaPercent(usedPercent - 100m)})";
            }
        }

        var windowText = window.NextResetUtc is { } next
            ? $"本期 {ProviderQuotaTime.ToLocal(window.FromUtc):MM-dd HH:mm} – {ProviderQuotaTime.ToLocal(next):MM-dd HH:mm}"
            : $"本期 {ProviderQuotaTime.ToLocal(window.FromUtc):MM-dd HH:mm} – {ProviderQuotaTime.ToLocal(now):MM-dd HH:mm}";
        if (compute.UnknownAttemptCount > 0)
        {
            windowText += $"；{compute.UnknownAttemptCount} 次调用缺少价格数据";
        }

        string baselineText;
        if (compute.BaselineApplied && plan.Baseline is { } activeBaseline)
        {
            baselineText = $"额度刷新 {ProviderQuotaTime.ToLocal(activeBaseline.StartedAtUtc):MM-dd HH:mm}，校准时已用 {FormatQuotaCny(activeBaseline.InitialUsedCny)}";
        }
        else if (plan.Baseline is { } savedBaseline)
        {
            baselineText = savedBaseline.EffectiveCalibratedAtUtc > now
                ? "校准时间尚未到达，暂按周期自动统计"
                : "已保存校准已移出当前周期，按周期自动统计";
        }
        else
        {
            baselineText = "未校准：按默认周期统计";
        }

        return new(sweep, state, centerText, usedText, remainingText, windowText, baselineText);
    }

    private void ApplyQuotaUsage(IReadOnlyDictionary<ProviderQuotaPeriodKind, QuotaUsagePresentation> presentations, DateTimeOffset now)
    {
        if (presentations.TryGetValue(ProviderQuotaPeriodKind.FiveHours, out var fiveHour))
        {
            QuotaFiveHourRing.Update(fiveHour.Sweep, fiveHour.State, fiveHour.CenterText);
            QuotaFiveHourUsedText.Text = fiveHour.UsedText;
            QuotaFiveHourRemainingText.Text = fiveHour.RemainingText;
            QuotaFiveHourWindowText.Text = fiveHour.WindowText;
            QuotaFiveHourBaselineText.Text = fiveHour.BaselineText;
        }

        if (presentations.TryGetValue(ProviderQuotaPeriodKind.Weekly, out var weekly))
        {
            QuotaWeekRing.Update(weekly.Sweep, weekly.State, weekly.CenterText);
            QuotaWeekUsedText.Text = weekly.UsedText;
            QuotaWeekRemainingText.Text = weekly.RemainingText;
            QuotaWeekWindowText.Text = weekly.WindowText;
            QuotaWeekBaselineText.Text = weekly.BaselineText;
        }

        if (presentations.TryGetValue(ProviderQuotaPeriodKind.Monthly, out var monthly))
        {
            QuotaMonthRing.Update(monthly.Sweep, monthly.State, monthly.CenterText);
            QuotaMonthUsedText.Text = monthly.UsedText;
            QuotaMonthRemainingText.Text = monthly.RemainingText;
            QuotaMonthWindowText.Text = monthly.WindowText;
            QuotaMonthBaselineText.Text = monthly.BaselineText;
        }

        SetQuotaReferenceUpdatedTime(now, now);
        SetQuotaStatus(string.Empty);
    }

    private static string QuotaKindName(ProviderQuotaPeriodKind kind) => kind switch
    {
        ProviderQuotaPeriodKind.FiveHours => "5 小时限额",
        ProviderQuotaPeriodKind.Weekly => "周限额",
        _ => "月限额"
    };

    private static string FormatQuotaCny(decimal value) => $"¥{value.ToString("N2", CultureInfo.CurrentCulture)}";

    private static string FormatQuotaPercent(decimal percent) => $"{percent.ToString("N1", CultureInfo.CurrentCulture)}%";

    private sealed record QuotaUsagePresentation(
        double Sweep,
        QuotaRingState State,
        string CenterText,
        string UsedText,
        string RemainingText,
        string WindowText,
        string BaselineText);

    private void ProviderToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.Tag is not StoredProvider providerAtEvent)
        {
            return;
        }

        var enabledAtEvent = toggle.IsOn;
        // 延迟到下一帧再处理（v0.8.5）：ListView 容器回收/重建时 x:Bind 批量更新
        // 属性，Tag 与 IsOn 切换不在同一时刻；若事件源于绑定切换（Tag 已换数据源，
        // ReferenceEquals 失败）而非用户操作，直接跳过写库——修复"刷新模型页后
        // 最后一个供应商被停用"（旧 Tag + 新 IsOn 写库致错）。
        DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (toggle.Tag is not StoredProvider provider || !ReferenceEquals(provider, providerAtEvent))
            {
                return;
            }

            var enabled = toggle.IsOn;
            // 幂等保护：状态未变（初始化/绑定同源）跳过写库。
            if (provider.Enabled == enabled)
            {
                Providers.FirstOrDefault(card => card.Source.Id == provider.Id)?.ApplyEnabled(enabled);
                return;
            }

            try
            {
                // 只写库 + 同步内存快照 + 更新卡片视觉 + 通知网关热重载；禁止在此全量
                // ReloadAsync —— 在 Toggled 处理期间重建 ItemsSource 会销毁正在交互的
                // ToggleSwitch 容器，WinUI 原生层访问违例闪退（0xc0000005，v0.7.1 实测）。
                await _repository.UpsertProviderAsync(provider with { Enabled = enabled });
                if (!enabled) ((App)Application.Current).AgentProgressOAuthCatalog.Forget(provider.Id);
                if (_snapshot is not null)
                {
                    _snapshot = _snapshot with
                    {
                        Providers = _snapshot.Providers
                            .Select(item => item.Id == provider.Id ? item with { Enabled = enabled } : item)
                            .ToArray()
                    };
                }

                Providers.FirstOrDefault(card => card.Source.Id == provider.Id)?.ApplyEnabled(enabled);
                // Keep the event tag aligned with the card's new state so a second
                // user toggle is not mistaken for an idempotent binding update.
                toggle.Tag = provider with { Enabled = enabled };
            }
            catch (Exception exception)
            {
                // 写库失败把开关拨回原状态；先摘除 Tag 让 Toggled 处理器早退，避免回拨重入。
                toggle.Tag = null;
                toggle.IsOn = !enabled;
                toggle.Tag = provider;
                await ShowMessageAsync("未能更新供应商状态", "状态未保存，请重试。", exception);
            }

        }, "MainPage.ProviderEnabledToggle", ShowAsyncEventFailure));
    }

    private void ProviderDelete_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is Button { Tag: StoredProvider selected })
            await ConfirmAndDeleteProviderAsync(selected.Id, fromDetail: false);
    }, nameof(ProviderDelete_Click), ShowAsyncEventFailure);

    // ---------- 供应商测试 ----------

    private void ProviderTest_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (((Button)sender).Tag is not StoredProvider provider)
        {
            return;
        }

        if (IsProviderDetailVisible() && _currentProvider?.Id == provider.Id &&
            !await ResolveProviderCredentialDraftAsync("测试供应商连接")) return;
        provider = _snapshot?.Providers.FirstOrDefault(candidate => candidate.Id == provider.Id) ?? provider;

        if (!IsOAuthProviderKind(provider.Kind) && !HasConfiguredApiKey(provider))
        {
            await ShowMessageAsync("尚未配置 API Key", "请先打开供应商详情并保存有效的 API Key，再测试连接。", null);
            return;
        }

        var button = (Button)sender;
        button.IsEnabled = false;
        button.Content = "测试中…";
        try
        {
            var credentialId = provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle
                ? null
                : await ChooseProviderCredentialForTestAsync(provider);
            if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle && credentialId is null) return;
            await TestProviderConnectionAsync(provider, credentialId);
        }
        finally
        {
            button.IsEnabled = true;
            button.Content = "测试连接";
        }
    }, nameof(ProviderTest_Click), ShowAsyncEventFailure);

    /// <summary>测试连接：GET /models 鉴权 + 最小文本请求。失败不影响模型测试状态。</summary>
    private async Task TestProviderConnectionAsync(StoredProvider provider, string? providerCredentialId = null, bool showDialog = true)
    {
        if (provider.Kind == ProviderKind.Basalt && GetBasaltManager()?.CanDispatch(provider.Id, provider.BaseUrl) != true)
        {
            if (showDialog) await ShowMessageAsync("Basalt 尚未启动", "请在供应商详情的 Basalt 托管配置中启动。", null);
            return;
        }
        if (BailianMediaProvider.IsNativeMedia(provider.Kind))
        {
            if (showDialog)
                await ShowMessageAsync("百炼账号未实测", provider.Kind == ProviderKind.BailianTokenPlan
                    ? "请用本地转写接口和获准上传的短 WAV 验证账号；真实调用可能消耗套餐 Credits。"
                    : "普通百炼当前仅保存配置，不运行按量测试。", null);
            return;
        }
        if (provider.Protocol == UpstreamProtocol.SystemOne)
        {
            await TestSystemOneAsync(provider, null, providerCredentialId, showDialog);
            return;
        }
        var decisionModels = _snapshot?.ProviderModels
            .Where(model => model.ProviderId == provider.Id && model.Enabled &&
                DecisionModelProtocolPolicy.IsDecisionModel(
                    GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson), model.PrimaryModelType))
            .ToArray() ?? [];
        if (decisionModels.Length > 0 && decisionModels.All(model =>
                (model.Protocol ?? provider.Protocol) is { } protocol && DecisionModelProtocolPolicy.IsSupported(protocol)))
        {
            await TestDecisionModelAsync(provider, decisionModels[0], providerCredentialId, showDialog);
            return;
        }
        if (provider.Kind == ProviderKind.AcpAgent)
        {
            try { await ShowMessageAsync("ACP 连接测试", await ProbeAcpAsync(new AcpAgentConfigurationStore(_dataDirectories).Load(provider.Id)), null); }
            catch (Exception) { await ShowMessageAsync("ACP 握手失败", "请检查 ACP 本机配置中的 CLI 路径和参数。", null); }
            return;
        }
        if (provider.Kind == ProviderKind.CodexOAuth)
        {
            await TestCodexOAuthConnectionAsync(provider);
            return;
        }
        if (provider.Kind == ProviderKind.AntigravityOAuth)
        {
            await TestAntigravityOAuthConnectionAsync(provider);
            return;
        }
        if (provider.Kind == ProviderKind.WorkBuddyOAuth)
        {
            await TestWorkBuddyOAuthConnectionAsync(provider);
            return;
        }
        if (provider.Kind == ProviderKind.SenseNovaLegacyApiKey)
        {
            await ShowMessageAsync("该接口不支持自动获取模型", "请先手动添加模型 ID，再运行测试。", null);
            return;
        }

        try
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var models = await FetchProviderModelsAsync(provider, providerCredentialId);
            stopwatch.Stop();
            if (!string.IsNullOrWhiteSpace(providerCredentialId))
                await PersistProviderCredentialTestResultAsync(provider.Id, providerCredentialId, true, "connection_test_passed");
            if (!showDialog) return;
            var credentialAlias = _snapshot?.ProviderCredentials?.FirstOrDefault(credential =>
                string.Equals(credential.Id, providerCredentialId, StringComparison.OrdinalIgnoreCase))?.Alias;
            await ShowMessageAsync(
                "供应商测试通过",
                $"{provider.Name}" + (credentialAlias is null ? string.Empty : $" · {credentialAlias}") +
                $" 连接正常（{DisplayFormatters.FormatDurationMilliseconds(stopwatch.ElapsedMilliseconds)}），获取到 {models.Length} 个模型。",
                null);
        }
        catch (Exception exception)
        {
            if (!string.IsNullOrWhiteSpace(providerCredentialId))
                await PersistProviderCredentialTestResultAsync(provider.Id, providerCredentialId, false, "connection_test_failed");
            if (showDialog) await ShowMessageAsync("供应商测试失败", exception.Message + "\n模型状态保持不变。", null);
        }
    }

    /// <summary>通过网关已有的本地 OAuth usage API 校验登录态并读取额度/余额，不调用模型推理端点。</summary>
    private async Task TestCodexOAuthConnectionAsync(StoredProvider provider)
    {
        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            await ShowMessageAsync("OpenAI OAuth 连接测试失败", "网关未运行，请先启动网关。", null);
            return;
        }

        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            await ShowMessageAsync("OpenAI OAuth 连接测试失败", "没有可用的 Local API Key，请先在「API Key」页创建并启用一个。", null);
            return;
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var usageUrl = GatewayHost.BuildListenUrl(app.GatewayPort) +
                           "/admin/oauth/codex/usage?providerId=" + Uri.EscapeDataString(provider.Id);
            using var request = new HttpRequestMessage(HttpMethod.Get, usageUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            stopwatch.Stop();
            if (!response.IsSuccessStatusCode)
            {
                var code = ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}";
                await ShowMessageAsync("OpenAI OAuth 连接测试失败", "无法验证账号登录状态（" + code + "）。", null);
                return;
            }

            if (!TryParseOAuthQuotaSnapshot(body, out var snapshot))
            {
                await ShowMessageAsync("OpenAI OAuth 连接测试失败", "账号状态返回格式无效，请重试。", null);
                return;
            }

            var balanceSummary = snapshot.Credits switch
            {
                { Unlimited: true } => "Credits 为无限额度",
                { Balance.Length: > 0 } credits => "Credits 余额 " + credits.Balance,
                { HasCredits: false } => "账号没有可用 Credits",
                _ => "额度接口未返回 Credits 余额"
            };
            var planSummary = string.IsNullOrWhiteSpace(snapshot.PlanType) ? string.Empty : $"；方案 {snapshot.PlanType}";
            await ShowMessageAsync(
                "OpenAI OAuth 连接正常",
                $"登录有效{planSummary}，{balanceSummary}（耗时 {DisplayFormatters.FormatDurationMilliseconds(stopwatch.ElapsedMilliseconds)}）。此测试不会消耗模型额度。",
                null);
        }
        catch (HttpRequestException)
        {
            stopwatch.Stop();
            await ShowMessageAsync("OpenAI OAuth 连接测试失败", "无法连接网关，请确认网关正在运行。", null);
        }
        catch (JsonException)
        {
            stopwatch.Stop();
            await ShowMessageAsync("OpenAI OAuth 连接测试失败", "账号状态返回格式异常，请重试。", null);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            await ShowMessageAsync("OpenAI OAuth 连接测试失败", "检测超时或已取消。", null);
        }
        catch (Exception)
        {
            stopwatch.Stop();
            await ShowMessageAsync("OpenAI OAuth 连接测试失败", "检测时发生错误，请重试。", null);
        }
    }

    /// <summary>Verifies Antigravity authorization by reading its model catalog; no inference request is sent.</summary>
    private async Task TestAntigravityOAuthConnectionAsync(StoredProvider provider)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var models = await FetchOAuthProviderModelsAsync(provider);
            stopwatch.Stop();
            await ShowMessageAsync(
                "Google OAuth 连接正常",
                $"连接正常，获取到 {models.Length} 个模型（耗时 {DisplayFormatters.FormatDurationMilliseconds(stopwatch.ElapsedMilliseconds)}）。此测试不会消耗模型额度。",
                null);
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            await ShowMessageAsync("Google OAuth 连接测试失败", exception.Message, null);
        }
    }

    private async Task TestWorkBuddyOAuthConnectionAsync(StoredProvider provider)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var models = await FetchOAuthProviderModelsAsync(provider);
            stopwatch.Stop();
            await ShowMessageAsync(
                "WorkBuddy 连接正常",
                $"连接正常，获取到 {models.Length} 个模型（耗时 {DisplayFormatters.FormatDurationMilliseconds(stopwatch.ElapsedMilliseconds)}）。此测试不会消耗模型额度。",
                null);
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            await ShowMessageAsync("WorkBuddy 连接测试失败", exception.Message, null);
        }
    }

    private void ProviderTestAllModels_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var provider = ((sender as Button)?.Tag as StoredProvider) ?? _currentProvider;
        if (provider is null)
        {
            return;
        }

        if (IsProviderDetailVisible() && _currentProvider?.Id == provider.Id &&
            !await ResolveProviderCredentialDraftAsync("批量测试模型")) return;
        provider = _snapshot?.Providers.FirstOrDefault(candidate => candidate.Id == provider.Id) ?? provider;

        if (provider.Kind == ProviderKind.Basalt && (_basaltEditorBusy || !CanTestBasaltModels(provider)))
        {
            await ShowMessageAsync("没有可测试的模型", "请先启动 Basalt 并验证至少一个已启用的模型。", null);
            return;
        }

        var providerDecisionModels = _snapshot?.ProviderModels
            .Where(model => model.ProviderId == provider.Id && model.Enabled &&
                DecisionModelProtocolPolicy.IsDecisionModel(
                    GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson), model.PrimaryModelType))
            .ToArray() ?? [];
        if (provider.Protocol == UpstreamProtocol.SystemOne ||
            providerDecisionModels.Length > 0 && providerDecisionModels.All(model =>
                (model.Protocol ?? provider.Protocol) is { } protocol && DecisionModelProtocolPolicy.IsSupported(protocol)))
        {
            await ShowMessageAsync("请单独测试判断模型", "判断模型使用原生判断测试，请使用模型卡片上的“测试”。", null);
            return;
        }

        if (!HasConfiguredApiKey(provider))
        {
            await ShowMessageAsync("尚未配置 API Key", "请先保存有效的 API Key，再运行模型测试。", null);
            return;
        }

        var button = sender as Button;
        if (button is not null)
        {
            button.IsEnabled = false;
            button.Content = "测试中…";
        }

        try
        {
            var selection = await ChooseTestSuiteAsync(provider, $"选择 {provider.Name} 的测试范围");
            if (selection is not null)
            {
                await RunBatchModelTestsAsync(provider, selection.TestKeys, selection.CredentialId);
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能完成模型测试", "批量测试发生错误，请重试。", exception);
        }
        finally
        {
            if (button is not null)
            {
                button.Content = "测试所有模型";
                button.IsEnabled = true;
                if (ReferenceEquals(button, ProviderTestAllModelsButton)) RefreshBasaltTestButton();
            }
        }
    }, nameof(ProviderTestAllModels_Click), ShowAsyncEventFailure);

    /// <summary>批量测试该供应商所有已启用模型（基础套件：文本/工具/图片）。</summary>
    private async Task<ProviderTestSuiteSelection?> ChooseTestSuiteAsync(StoredProvider provider, string title)
    {
        var suiteOptions = ModelTestPresentation.CreateSuiteOptions();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "基础测试适合日常快速检查；详细测试会产生更多请求和 Token 消耗。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.72
        });
        panel.Children.Add(suiteOptions.Row);
        var credentialCombo = BuildModelTestCredentialCombo(provider);
        if (credentialCombo is not null) panel.Children.Add(credentialCombo);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            PrimaryButtonText = "开始测试",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = credentialCombo is null || credentialCombo.SelectedItem is not null,
            Content = panel
        };
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return null;
        }
        var credentialId = ModelTestPresentation.GetSelectedCredential(credentialCombo)?.Id;
        if (credentialCombo is not null && credentialId is null) return null;
        return new ProviderTestSuiteSelection(
            (suiteOptions.Detailed.IsChecked == true ? ModelTestService.AllTestKeys : BasicTestKeys).ToArray(), credentialId);
    }

    private ComboBox? BuildModelTestCredentialCombo(StoredProvider provider)
    {
        if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle) return null;
        var choices = (_snapshot?.ProviderCredentials ?? [])
            .Where(credential => string.Equals(credential.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static credential => credential.SortOrder)
            .Select(credential => new ModelTestPresentation.CredentialOption(
                credential.Id, credential.Alias, GetProviderCredentialMask(credential.ProtectedApiKey), credential.Enabled))
            .ToArray();
        return ModelTestPresentation.CreateCredentialCombo(choices, provider.PrimaryCredentialId);
    }

    private static readonly string[] BasicTestKeys =
    [
        TestCapabilityKeys.Text,
        TestCapabilityKeys.ToolCalling,
        TestCapabilityKeys.Vision
    ];

    private async Task RunBatchModelTestsAsync(StoredProvider provider, IReadOnlyCollection<string> keys, string? providerCredentialId = null)
    {
        if (_snapshot is null)
        {
            await ReloadAsync();
        }

        var runningAliases = provider.Kind == ProviderKind.Basalt ? BasaltRunningAliases(provider) : null;
        var models = _snapshot?.ProviderModels
            .Where(model => model.ProviderId == provider.Id && model.Enabled && model.CustomConnectionJson is null &&
                (runningAliases is null || runningAliases.Contains(model.UpstreamModelId)))
            .ToArray() ?? [];
        if (models.Length == 0)
        {
            await ShowMessageAsync("没有可测试的模型", $"供应商“{provider.Name}”没有已启用的模型。", null);
            return;
        }

        var statusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var resultDetails = new StackPanel { Spacing = 6 };
        var credentialAlias = _snapshot?.ProviderCredentials?.FirstOrDefault(credential =>
            string.Equals(credential.Id, providerCredentialId, StringComparison.OrdinalIgnoreCase))?.Alias;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"批量测试：{provider.Name}" + (credentialAlias is null ? string.Empty : $" · {credentialAlias}"),
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = ModelTestPresentation.CreateBatchResultsViewer(statusText, resultDetails)
        };
        var showTask = GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        try
        {
            var domainProvider = ToDomain(provider);
            foreach (var model in models)
            {
                statusText.Text = $"正在测试：{model.DisplayName}" + (credentialAlias is null ? " …" : $" · {credentialAlias} …");
                statusText.Visibility = Visibility.Visible;
                var domainModel = ToDomain(model, provider.Kind);
                var results = await RunModelTestsAsync(domainProvider, domainModel, keys, providerCredentialId, provider.CredentialRevision);
                foreach (var (resultKey, result) in results)
                {
                    resultDetails.Children.Add(ModelTestPresentation.CreateResultCard(
                        dialog,
                        model.DisplayName,
                        resultKey,
                        result,
                        StatusText(result.Status)));
                }
                // 批量测试对话框（ContentDialog）打开期间保存结果：冲突不弹第二个对话框（WinUI 限制），保留现有能力值。
                await SaveTestResultsAsync(model, results, askOnConflict: false);
            }

            statusText.Text = string.Empty;
            statusText.Visibility = Visibility.Collapsed;
        }
        catch (Exception exception)
        {
            var message = exception.Message.ReplaceLineEndings(" ").Trim();
            statusText.Text = "测试中断：" + (message.Length > 200 ? message[..200] + "…" : message);
            statusText.Visibility = Visibility.Visible;
        }

        await showTask;
        await ReloadAsync();
    }

    // ---------- 模型操作 ----------

    private void AddProviderModelButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is null)
        {
            await ShowMessageAsync("请先进入供应商详情", "请先在「供应商」页点击一个供应商卡片进入详情，再为其添加模型。", null);
            return;
        }

        if (!await ResolveProviderCredentialDraftAsync("获取或添加模型")) return;

        if (_currentProvider is not { } provider) return;
        if (!IsOAuthProviderKind(provider.Kind) && _snapshot?.Providers.Any(item => item.Id == provider.Id) != true)
        {
            if (!await SaveCurrentProviderDetailsAsync() || _currentProvider is not { } saved) return;
            provider = saved;
        }

        await AddProviderModelsFromProviderAsync(provider);
    }, nameof(AddProviderModelButton_Click), ShowAsyncEventFailure);

    /// <summary>同步模型：调用供应商 GET /models 拉取列表，勾选后导入；也可在此手动输入。</summary>
    private Task AddProviderModelsFromProviderAsync(StoredProvider provider)
        => IsBailianNativeModelOwner(provider)
            ? ShowBailianNativeModelEditorAsync(provider)
            : BailianMediaProvider.IsNativeMedia(provider.Kind)
            ? ShowMessageAsync("百炼原生模型", "套餐转写模型随供应商添加；此处不导入聊天模型。", null)
            : provider.Protocol == UpstreamProtocol.SystemOne || ProviderHasOpenAiDecisionModel(provider)
            ? AddSystemOneModelAsync(provider)
            : OpenProviderModelImportAsync(provider);

    private bool ProviderHasOpenAiDecisionModel(StoredProvider provider)
        => _snapshot?.ProviderModels.Any(model => model.ProviderId == provider.Id &&
            (model.Protocol ?? provider.Protocol) == UpstreamProtocol.OpenAiDecisions) == true;

    private async Task AddSystemOneModelAsync(StoredProvider provider)
    {
        var hasDecisionModel = ProviderHasOpenAiDecisionModel(provider);
        var protocolContext = new ModelEditorProtocolContext(provider.Kind, provider.Protocol ?? UpstreamProtocol.ChatCompletions, provider.BaseUrl);
        var addProtocolCombo = new ComboBox
        {
            Header = "模型协议",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var (optionProtocol, label) in DecisionModelProtocolPolicy.Labels)
            if (ModelEditorProtocolLabels.CallableProtocolLabel(ModelType.Decision, protocolContext, optionProtocol) is not null)
                addProtocolCombo.Items.Add(new ComboBoxItem { Content = label, Tag = optionProtocol });
        if (addProtocolCombo.Items.Count == 0)
        {
            await ShowMessageAsync("没有匹配的决策协议", "请检查供应商的端点地址。", null);
            return;
        }
        addProtocolCombo.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(addProtocolCombo, "DecisionAddProtocolSelector");
        var input = new TextBox { Header = "上游模型 ID", MaxLength = 256 };
        if (BailianSystemOneProtocol.IsEndpoint(provider.BaseUrl)) input.Text = BailianSystemOneProtocol.DefaultModel;
        AutomationProperties.SetAutomationId(input, "SystemOneModelId");
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(addProtocolCombo);
        content.Children.Add(input);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = hasDecisionModel ? "添加决策模型" : "添加判断模型",
            PrimaryButtonText = "添加", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary, Content = content
        };
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        var id = input.Text.Trim();
        var protocol = addProtocolCombo.SelectedItem is ComboBoxItem { Tag: UpstreamProtocol selectedProtocol } &&
                       DecisionModelProtocolPolicy.IsSupported(selectedProtocol)
            ? selectedProtocol
            : UpstreamProtocol.SystemOne;
        if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsWhiteSpace))
        {
            await ShowMessageAsync("模型 ID 无效", "请填写上游控制台中的精确模型 ID。", null);
            return;
        }
        try
        {
            var snapshot = await _repository.LoadAsync();
            if (!snapshot.Providers.Any(candidate => candidate.Id == provider.Id))
                throw new InvalidOperationException("供应商已变更，请重新打开供应商详情。");
            if (snapshot.ProviderModels.Any(model => model.ProviderId == provider.Id && model.UpstreamModelId == id))
            {
                await ShowMessageAsync("模型已存在", "请在供应商模型列表中选择它。", null);
                return;
            }
            var beautify = await EnsureModelNameBeautificationLoadedAsync();
            await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                "model-" + Guid.NewGuid().ToString("N"), provider.Id, id,
                ModelNameBeautificationSettings.FormatForStorage(id, beautify),
                GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.Empty.With(Capability.Audio, CapabilityState.Unsupported)), true,
                snapshot.ProviderModels.Count * 10, Protocol: protocol,
                ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.Decision]),
                PrimaryModelType: ModelType.Decision));
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能添加判断模型", "请检查供应商配置后重试。", exception);
        }
    }

    private async Task TestSystemOneAsync(StoredProvider provider, StoredProviderModel? model, string? credentialId, bool showDialog)
    {
        var candidate = model ?? _snapshot?.ProviderModels.Where(item => item.ProviderId == provider.Id && item.Enabled)
            .OrderByDescending(item => item.UpstreamModelId == BailianSystemOneProtocol.DefaultModel)
            .ThenBy(static item => item.SortOrder).FirstOrDefault();
        if (candidate is null)
        {
            const string detail = "请先在该供应商下添加并启用一个判断模型。";
            if (showDialog) await ShowMessageAsync("未配置 System One 模型", detail, null);
            else SetProviderCredentialFeedback(detail);
            return;
        }
        try
        {
            var service = ((App)Application.Current).GetEmbeddedGatewayServices()?.GetService<SystemOneDecisionService>();
            if (service is null)
            {
                if (showDialog) await ShowMessageAsync("网关未运行", "请先启动 Gateway，再测试 System One 模型。", null);
                else SetProviderCredentialFeedback("请先启动 Gateway，再检查该 Key。");
                return;
            }
            var result = await service.ProbeAsync(provider.Id, candidate.UpstreamModelId, credentialId, CancellationToken.None);
            if (credentialId is not null)
                await PersistProviderCredentialTestResultAsync(provider.Id, credentialId, result.IsSuccess, result.ErrorCode ?? "connection_test_passed");
            if (showDialog)
                await ShowMessageAsync(result.IsSuccess ? "System One 判断测试通过" : "System One 判断测试失败",
                    result.IsSuccess ? $"{candidate.DisplayName} 已返回有效的原生判断结果。"
                        : $"HTTP {result.StatusCode} · {result.ErrorCode}", null);
        }
        catch (Exception)
        {
            if (showDialog) await ShowMessageAsync("System One 判断测试失败", "请检查端点、模型及凭据配置后重试。", null);
            else SetProviderCredentialFeedback("System One 判断测试失败，请检查配置后重试。");
        }
    }

    private async Task TestDecisionModelAsync(StoredProvider provider, StoredProviderModel model, string? credentialId, bool showDialog)
    {
        try
        {
            var service = ((App)Application.Current).GetEmbeddedGatewayServices()?.GetService<SystemOneDecisionService>();
            if (service is null)
            {
                if (showDialog) await ShowMessageAsync("网关未运行", "请先启动 Gateway，再测试决策模型。", null);
                else SetProviderCredentialFeedback("请先启动 Gateway，再检查该 Key。");
                return;
            }
            var result = await service.ProbeAsync(provider.Id, model.UpstreamModelId, credentialId, CancellationToken.None);
            if (credentialId is not null)
                await PersistProviderCredentialTestResultAsync(provider.Id, credentialId, result.IsSuccess, result.ErrorCode ?? "connection_test_passed");
            if (showDialog)
                await ShowMessageAsync(result.IsSuccess ? "决策模型测试通过" : "决策模型测试失败",
                    result.IsSuccess ? $"{model.DisplayName} 已返回有效的原生判断结果。"
                        : $"HTTP {result.StatusCode} · {result.ErrorCode}", null);
        }
        catch (Exception)
        {
            if (showDialog) await ShowMessageAsync("决策模型测试失败", "请检查 Base URL、模型及凭据配置后重试。", null);
            else SetProviderCredentialFeedback("决策模型测试失败，请检查配置后重试。");
        }
    }

    /// <summary>
    /// Import loop for one provider. The dialog is rebuilt after an OAuth recovery round trip so
    /// checked upstream IDs, explicit entries, and the current filter survive the recovery round trip.
    /// </summary>
    private async Task<ModelImportOutcome> OpenProviderModelImportAsync(StoredProvider provider)
    {
        var snapshot = await _repository.LoadAsync();
        var existingIds = ModelImportCatalog.CollectExistingUpstreamIds(snapshot.ProviderModels, provider.Id);
        return await RunProviderModelImportAsync(provider, ModelImportSession.WithSelected(existingIds));
    }

    private async Task<ModelImportOutcome> RunProviderModelImportAsync(StoredProvider provider, ModelImportSession session)
    {
        while (true)
        {
            var outcome = await ShowProviderModelImportDialogAsync(provider, session);
            if (outcome.Reason == ModelImportCloseReason.Completed)
                return outcome;

            if (outcome.Session is null || outcome.Session.RecoveryAction == OAuthModelCatalogRecoveryAction.None)
                return outcome;

            // WinUI allows a single ContentDialog at a time: the import dialog fully closed above,
            // so the existing browser-login flow may own its dialogs now. Catalog success is
            // judged by the next fetch, not by the login helper's return value.
            if (provider.Kind == ProviderKind.WorkBuddyOAuth)
            {
                await StartWorkBuddyLoginAsync(provider);
            }
            else
            {
                await StartOAuthBrowserLoginAsync(
                    provider,
                    modelCatalogOnly: outcome.Session.RecoveryAction == OAuthModelCatalogRecoveryAction.CatalogAuthorization);
            }
            session = outcome.Session;
        }
    }

    private async Task<ModelImportOutcome> ShowProviderModelImportDialogAsync(StoredProvider provider, ModelImportSession session)
    {
        const string inputHelp = "输入时筛选；填入模型 ID 后按回车加入待导入列表。多个 ID 用逗号分隔。";
        var searchBox = new TextBox { PlaceholderText = "输入模型名称或 ID", Text = session.SearchText };
        AutomationProperties.SetName(searchBox, "筛选或添加模型");
        AutomationProperties.SetAutomationId(searchBox, "ProviderModelImportSearchInput");
        AutomationProperties.SetHelpText(searchBox, inputHelp);
        var entryFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(entryFeedback, "ProviderModelImportEntryFeedback");
        AutomationProperties.SetLiveSetting(entryFeedback, AutomationLiveSetting.Polite);
        var fetchButton = new Button { Content = "重新获取", HorizontalAlignment = HorizontalAlignment.Stretch };
        var statusText = new TextBlock { Opacity = 0.72, TextWrapping = TextWrapping.Wrap };
        var modelList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Multiple,
            DisplayMemberPath = nameof(OAuthModelOption.DisplayName)
        };
        var catalogCredentialCombo = new ComboBox { Header = "获取模型使用的 API Key", HorizontalAlignment = HorizontalAlignment.Stretch };
        var usesManagedCredentials = provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle;
        var catalogCredentials = (_snapshot?.ProviderCredentials ?? [])
            .Where(credential => string.Equals(credential.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static credential => credential.SortOrder)
            .ToArray();
        if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
        {
            foreach (var credential in catalogCredentials)
                catalogCredentialCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{credential.Alias} · {GetProviderCredentialMask(credential.ProtectedApiKey)}{(credential.Enabled ? string.Empty : " · 已停用，仅本次获取使用")}",
                    Tag = credential.Id
                });
            catalogCredentialCombo.SelectedIndex = Array.FindIndex(catalogCredentials,
                credential => string.Equals(credential.Id, provider.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase));
            if (catalogCredentialCombo.SelectedIndex < 0 && catalogCredentialCombo.Items.Count > 0)
                catalogCredentialCombo.SelectedIndex = 0;
        }

        var supportsModelDiscovery = true;
        if (IsOAuthProviderKind(provider.Kind))
        {
            statusText.Text = provider.Kind == ProviderKind.CodexOAuth
                ? "获取 OpenAI 模型列表需要单独授权，该授权仅用于读取列表。"
                : "将使用当前已登录的账号获取模型列表。";
        }
        else if (provider.Kind == ProviderKind.SenseNovaLegacyApiKey)
        {
            supportsModelDiscovery = false;
            fetchButton.Visibility = Visibility.Collapsed;
            modelList.Visibility = Visibility.Collapsed;
            statusText.Text = "该接口不支持自动获取模型列表，在下方输入模型 ID 后按回车添加。";
        }
        else if (provider.Kind == ProviderKind.AcpAgent)
        {
            statusText.Text = "正在读取可用模型；如果获取失败，仍可在下方输入模型 ID 后按回车添加。";
        }
        else if (usesManagedCredentials && catalogCredentials.Length == 0)
        {
            fetchButton.IsEnabled = false;
            statusText.Text = "请先导入并保存 API Key 后再获取模型列表；也可在下方输入模型 ID 后按回车添加。";
        }

        var pendingRecoveryAction = OAuthModelCatalogRecoveryAction.None;
        // Serializes the initial auto-fetch with manual refreshes; saves are guarded separately below.
        var fetchGate = new SemaphoreSlim(1, 1);
        var saveInProgress = false;

        var catalog = new ModelImportCatalog<OAuthModelOption>(
            static model => model.Id, static model => model.DisplayName, session.SelectedUpstreamIds, session.EnteredModels);
        var updatingVisibleRows = false;
        var dialogClosed = false;

        void RenderCatalog()
        {
            var visible = catalog.Filter(searchBox.Text);
            modelList.Visibility = supportsModelDiscovery || catalog.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            updatingVisibleRows = true;
            try
            {
                modelList.ItemsSource = visible;
                foreach (var model in visible)
                    if (catalog.IsSelected(model.Id)) modelList.SelectedItems.Add(model);
            }
            finally
            {
                updatingVisibleRows = false;
            }
        }

        searchBox.TextChanged += (_, _) => RenderCatalog();
        var enterGesture = new ModelImportEnterGesture();
        searchBox.TextCompositionStarted += (_, _) => enterGesture.CompositionStarted();
        searchBox.TextCompositionEnded += (_, _) => enterGesture.CompositionEnded(Environment.TickCount64);
        searchBox.LostFocus += (_, _) => enterGesture.Cancel();
        searchBox.PreviewKeyDown += (_, args) =>
        {
            var physicalEnter = args.Key == Windows.System.VirtualKey.Enter && args.OriginalKey == Windows.System.VirtualKey.Enter;
            if (enterGesture.Begin(physicalEnter, args.KeyStatus.WasKeyDown, Environment.TickCount64))
                args.Handled = true;
        };
        searchBox.PreviewKeyUp += (_, args) =>
        {
            var physicalEnter = args.Key == Windows.System.VirtualKey.Enter && args.OriginalKey == Windows.System.VirtualKey.Enter;
            if (!enterGesture.Release(physicalEnter)) return;

            args.Handled = true;
            if (dialogClosed || saveInProgress) return;

            var (added, alreadySelected, invalid) = catalog.StageIds(searchBox.Text, static id => new OAuthModelOption(id, id));
            var hasEntries = added + alreadySelected > 0;
            if (hasEntries)
            {
                searchBox.Text = string.Empty;
                searchBox.Focus(FocusState.Keyboard);
            }

            entryFeedback.Text = added > 0
                ? $"已勾选 {added} 个待导入模型。"
                : alreadySelected > 0
                    ? "这些模型已勾选，不会重复添加。"
                    : "请输入完整的模型 ID。";
            if (added > 0 && alreadySelected > 0)
                entryFeedback.Text += $" 已跳过 {alreadySelected} 个已勾选模型。";
            if (hasEntries && invalid > 0)
                entryFeedback.Text += $" 已跳过 {invalid} 个含空格或无效字符的 ID。";
            entryFeedback.Visibility = Visibility.Visible;
            RaiseLiveRegionChanged(entryFeedback);
        };
        modelList.SelectionChanged += (_, args) =>
        {
            if (updatingVisibleRows) return;
            foreach (var item in args.RemovedItems.OfType<OAuthModelOption>())
                catalog.SetSelected(item.Id, false);
            foreach (var item in args.AddedItems.OfType<OAuthModelOption>())
                catalog.SetSelected(item.Id, true);
        };

        async Task FetchIntoListAsync()
        {
            if (dialogClosed || saveInProgress) return;
            if (usesManagedCredentials && catalogCredentialCombo.SelectedItem is not ComboBoxItem { Tag: string })
            {
                statusText.Text = "请先导入并保存 API Key 后再获取模型列表；也可在下方输入模型 ID 后按回车添加。";
                return;
            }
            if (!await fetchGate.WaitAsync(0))
                return;
            fetchButton.IsEnabled = false;
            var selectedCredentialId = (catalogCredentialCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            var selectedCredentialAlias = catalogCredentials.FirstOrDefault(credential => credential.Id == selectedCredentialId)?.Alias;
            statusText.Text = $"正在获取“{provider.Name}”的模型列表" + (selectedCredentialAlias is null ? "…" : $"（{selectedCredentialAlias}）…");
            catalog.ReplaceSnapshot(Array.Empty<OAuthModelOption>());
            RenderCatalog();
            try
            {
                OAuthModelOption[] models;
                if (IsOAuthProviderKind(provider.Kind))
                {
                    models = await FetchOAuthProviderModelsAsync(provider);
                }
                else if (provider.Kind == ProviderKind.AcpAgent)
                {
                    models = (await ((App)Application.Current).GetAcpApiAdapter().GetModelsAsync(
                            new Provider(provider.Id, provider.Name, string.Empty, ProviderKind.AcpAgent),
                            CancellationToken.None))
                        .Select(static model => new OAuthModelOption(
                            model.ModelId,
                            string.IsNullOrWhiteSpace(model.DisplayName) ? model.ModelId : $"{model.DisplayName} ({model.ModelId})"))
                        .ToArray();
                }
                else if (provider.Kind == ProviderKind.CommandCodeApiKey || CommandCodeProviderIdentity.IsCommandCode(provider.Kind, provider.BaseUrl))
                {
                    var apiKey = _secretProtector.Unprotect(provider.ProtectedApiKey);
                    var entries = await CommandCodeModelCatalogClient
                        .FetchCatalogAsync(new Uri(provider.BaseUrl), apiKey, networkOptions: await ReadProviderNetworkOptionsAsync(provider));
                    models = entries.Select(OAuthModelOption.FromCommandCode).ToArray();
                }
                else
                {
                    models = (await FetchProviderModelsAsync(provider, selectedCredentialId))
                        .Select(static id => new OAuthModelOption(id, id))
                        .ToArray();
                }
                if (dialogClosed) return;
                catalog.ReplaceSnapshot(models);
                pendingRecoveryAction = OAuthModelCatalogRecoveryAction.None;
                RenderCatalog();
                statusText.Text = models.Length == 0
                    ? provider.Kind == ProviderKind.AcpAgent
                        ? "未获取到可用模型。请确认官方 CLI 已登录，或输入模型 ID 后按回车添加。"
                        : IsOAuthProviderKind(provider.Kind)
                        ? "未获取到可用模型，请确认账号已登录且有可用权限。"
                        : "未获取到模型。请检查 Base URL 和 API Key 是否正确，或确认供应商支持获取模型列表。"
                    : $"共 {models.Length} 个模型，勾选后点「导入并完成」；也可以输入模型 ID 后按回车添加。";
            }
            catch (Exception exception)
            {
                if (dialogClosed) return;
                var code = exception is OAuthModelCatalogException catalogException ? catalogException.Code : null;
                pendingRecoveryAction = OAuthModelCatalogRecovery.ResolveAction(provider.Kind, code);

                statusText.Text = pendingRecoveryAction == OAuthModelCatalogRecoveryAction.None
                    ? (provider.Kind == ProviderKind.AcpAgent
                        ? "ACP 模型目录获取失败：" + GetAcpCatalogFailureMessage(exception) + " 可在下方输入精确模型 ID 后按回车添加。"
                        : "获取失败：" + exception.Message)
                    : exception.Message + (pendingRecoveryAction == OAuthModelCatalogRecoveryAction.CatalogAuthorization
                        ? " 可点击下方“完成 OpenAI 模型目录授权”后重试。"
                        : " 可点击下方“完成账号登录”后重试。");
            }
            finally
            {
                if (!dialogClosed)
                {
                    UpdateRecoveryButton();
                    fetchButton.IsEnabled = !usesManagedCredentials || catalogCredentials.Length > 0;
                }
                fetchGate.Release();
            }
        }

        var recoverButton = new Button
        {
            Content = provider.Kind == ProviderKind.CodexOAuth ? "完成 OpenAI 模型目录授权" : "完成账号登录",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        var recoverHint = new TextBlock { Text = "授权或登录完成后关闭窗口，将自动重新获取模型列表。", Opacity = 0.65, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        void UpdateRecoveryButton()
        {
            var visible = pendingRecoveryAction != OAuthModelCatalogRecoveryAction.None;
            recoverButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            recoverHint.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        ModelImportSession CaptureSession() => new(
            catalog.CaptureSelection(),
            catalog.CaptureEntered(),
            searchBox.Text,
            pendingRecoveryAction);

        ContentDialog? dialog = null;
        ModelImportOutcome? completeOutcome = null;
        recoverButton.Click += (_, _) =>
        {
            if (saveInProgress)
                return;
            // Keep the captured action even if a later fetch succeeds before this dialog closes.
            var captured = CaptureSession() with { RecoveryAction = pendingRecoveryAction };
            dialog?.Hide();
            completeOutcome = new ModelImportOutcome(ModelImportCloseReason.Canceled, captured);
        };
        fetchButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {await FetchIntoListAsync();
        }, "MainPage.FetchProviderModels", ShowAsyncEventFailure);

        var heading = new StackPanel { Spacing = 8 };
        if (usesManagedCredentials)
            heading.Children.Add(catalogCredentialCombo);
        heading.Children.Add(fetchButton);
        heading.Children.Add(statusText);
        heading.Children.Add(recoverButton);
        heading.Children.Add(recoverHint);

        // Keep the shared input fixed; only the model list scrolls.
        var footer = new StackPanel { Spacing = 6, Children = { searchBox, entryFeedback } };
        var contentGrid = new Grid { RowSpacing = 8 };
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AutomationProperties.SetAutomationId(modelList, "ProviderModelImportList");
        ScrollViewer.SetHorizontalScrollMode(modelList, ScrollMode.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(modelList, ScrollBarVisibility.Disabled);
        Grid.SetRow(modelList, 1);
        Grid.SetRow(footer, 2);
        contentGrid.Children.Add(heading);
        contentGrid.Children.Add(modelList);
        contentGrid.Children.Add(footer);

        dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"同步模型：{provider.Name}",
            PrimaryButtonText = "导入并完成",
            CloseButtonText = "取消",
            // Enter in the input stages rows only; the primary button commits the import.
            DefaultButton = ContentDialogButton.None,
            Content = contentGrid
        };

        dialog.Closed += (_, _) => dialogClosed = true;
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            Action? completeDeferral = null;
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
            var deferral = args.GetDeferral();
            var deferralCompleted = false;
            completeDeferral = () =>
            {
                if (deferralCompleted) return;
                deferralCompleted = true;
                deferral.Complete();
            };
            try
            {
                var selectedModels = catalog.SelectedModels().ToList();
                if (selectedModels.Count == 0)
                {
                    args.Cancel = true;
                    statusText.Text = "请先勾选模型，或输入模型 ID 后按回车添加。";
                    return;
                }

                if (saveInProgress)
                {
                    args.Cancel = true;
                    return;
                }

                saveInProgress = true;
                try
                {
                    var snapshot = await _repository.LoadAsync();
                    var existingIds = snapshot.ProviderModels
                        .Where(model => model.ProviderId == provider.Id)
                        .Select(static model => model.UpstreamModelId)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var sortOrder = snapshot.ProviderModels.Count(model => model.ProviderId == provider.Id) * 10;
                    var beautify = await EnsureModelNameBeautificationLoadedAsync();
                    var imported = 0;
                    foreach (var model in selectedModels)
                    {
                        if (existingIds.Contains(model.Id))
                        {
                            var existing = snapshot.ProviderModels.First(candidate => candidate.ProviderId == provider.Id && string.Equals(candidate.UpstreamModelId, model.Id, StringComparison.OrdinalIgnoreCase));
                            if (provider.Kind == ProviderKind.AntigravityOAuth && string.Equals(model.Id, "gemini-4-argon", StringComparison.OrdinalIgnoreCase) && existing.ReasoningEffortsJson is null)
                            {
                                var capabilities = GatewayConfigurationJson.DeserializeCapabilities(existing.CapabilitiesJson);
                                if (capabilities.GetState(Capability.Reasoning) == CapabilityState.Unknown)
                                {
                                    var states = new Dictionary<Capability, CapabilityState>(capabilities.States) { [Capability.Reasoning] = CapabilityState.Supported };
                                    await _repository.UpsertProviderModelAsync(existing with
                                    {
                                        CapabilitiesJson = GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(states)),
                                        ReasoningEffortsJson = GatewayConfigurationJson.SerializeReasoningEfforts(model.ReasoningEfforts ?? [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High])
                                    });
                                }
                            }
                            continue;
                        }

                        UpstreamProtocol? modelProtocol = null;
                        int? contextTokens = ModelContextWindowTiers.GetProviderSpecificNewModelDefaultTokenCount(provider.Kind, model.Id);
                        var reasoningEfforts = ModelCapabilityEditorDefaults.GetProviderSpecificNewModelReasoningEfforts(provider.Kind)
                            ?? model.ReasoningEfforts;
                        var displayName = model.DisplayName;

                        if (model.CommandCodeEntry is { } catalogEntry)
                        {
                            displayName = string.IsNullOrWhiteSpace(catalogEntry.Name) ? model.Id : catalogEntry.Name;
                            contextTokens = catalogEntry.ContextLength;
                            modelProtocol = ResolveCommandCodeProtocol(catalogEntry, provider.Protocol);
                        }

                        displayName = ModelNameBeautificationSettings.FormatForStorage(displayName, beautify);

                        var initialCapabilities = reasoningEfforts is { Count: > 0 }
                            ? CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Reasoning)
                            : CapabilityProfile.FromSupported(Capability.TextGeneration);
                        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                            "provider-model-" + Guid.NewGuid().ToString("N"),
                            provider.Id,
                            model.Id,
                            displayName,
                            GatewayConfigurationJson.SerializeCapabilities(
                                initialCapabilities.With(Capability.Audio, CapabilityState.Unsupported)),
                            true,
                            sortOrder,
                            ModelPricePresets.TryGet(model.Id, provider.Kind) is { } preset
                                ? GatewayConfigurationJson.SerializePricing(preset)
                                : null,
                            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(reasoningEfforts),
                            Protocol: modelProtocol,
                            UseFastMode: false,
                            ContextWindowTokens: contextTokens));
                        sortOrder += 10;
                        imported++;
                    }

                    statusText.Text = imported == 0 ? "所选模型已全部存在，未重复导入。" : $"已导入 {imported} 个模型（重复项已跳过）。";
                    completeOutcome = new ModelImportOutcome(ModelImportCloseReason.Completed, ModelImportSession.Empty);
                }
                finally
                {
                    saveInProgress = false;
                }
            }
            catch (Exception exception)
            {
                args.Cancel = true;
                statusText.Text = "导入失败：" + exception.Message;
            }
            finally
            {
                completeDeferral();
            }
            }, "MainPage.ModelImportDialogClosing", exception =>
            {
                args.Cancel = true;
                completeDeferral?.Invoke();
                ShowAsyncEventFailure(exception);
            });
        };

        RenderCatalog();
        var showTask = GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        if (supportsModelDiscovery && (!usesManagedCredentials || catalogCredentials.Length > 0))
        {
            await FetchIntoListAsync();
        }
        await showTask;
        if (completeOutcome?.Reason == ModelImportCloseReason.Completed)
        {
            await AfterSaveAsync();
        }
        return completeOutcome ?? new ModelImportOutcome(ModelImportCloseReason.Canceled, CaptureSession() with { RecoveryAction = OAuthModelCatalogRecoveryAction.None });
    }
    private void ProviderModelCard_Tapped(object sender, TappedRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Border cardBorder || cardBorder.DataContext is not ProviderModelCard card)
        {
            return;
        }

        if (ShouldBlockModelCardActivation(e.OriginalSource as DependencyObject, cardBorder))
        {
            return;
        }

        e.Handled = true;
        await EditProviderModelAsync(card.Source);
    }, nameof(ProviderModelCard_Tapped), ShowAsyncEventFailure);

    private void ProviderModelCard_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space))
        {
            return;
        }

        if (sender is not ContentControl host || host.DataContext is not ProviderModelCard card)
        {
            return;
        }

        if (ShouldBlockModelCardActivation(e.OriginalSource as DependencyObject, host))
        {
            return;
        }

        e.Handled = true;
        await EditProviderModelAsync(card.Source);
    }, nameof(ProviderModelCard_KeyDown), ShowAsyncEventFailure);

    private bool ShouldBlockModelCardActivation(DependencyObject? origin, DependencyObject boundary)
    {
        var ancestorTypes = new List<string?>();
        var hasTextSelection = false;
        var isToggleContainerHit = false;

        for (var node = origin; node is not null && !ReferenceEquals(node, boundary); node = VisualTreeHelper.GetParent(node))
        {
            ancestorTypes.Add(node.GetType().Name);
            if (node is FrameworkElement { Name: "ProviderModelToggleContainer" })
            {
                isToggleContainerHit = true;
            }

            if (node is TextBlock textBlock && !string.IsNullOrEmpty(textBlock.SelectedText))
            {
                hasTextSelection = true;
            }
            else if (node is RichTextBlock richTextBlock && !string.IsNullOrEmpty(richTextBlock.SelectedText))
            {
                hasTextSelection = true;
            }
        }

        return ModelCardInteractionRules.ShouldBlockCardActivation(
            ancestorTypes,
            hasTextSelection,
            isToggleContainerHit,
            _providerSort is { Dragging: true },
            Environment.TickCount64,
            _lastModelCardDragCompletedTick);
    }

    private void ProviderModelActionRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid)
        {
            return;
        }

        var buttons = grid.FindName("ProviderModelActionButtons") as FrameworkElement;
        var toggle = grid.FindName("ProviderModelActionToggles") as FrameworkElement;
        if (buttons is null || toggle is null)
        {
            return;
        }

        var hasFastMode = grid.FindName("ProviderModelFastModeGroup") is FrameworkElement { Visibility: Visibility.Visible };
        var stacked = ModelCardInteractionRules.ShouldStackCardActionRow(e.NewSize.Width, hasFastMode);
        var targetToggleRow = stacked ? 1 : 0;
        var targetToggleCol = stacked ? 0 : 1;
        var targetToggleSpan = stacked ? 2 : 1;
        var targetButtonsSpan = stacked ? 2 : 1;

        if (Grid.GetRow(toggle) != targetToggleRow ||
            Grid.GetColumn(toggle) != targetToggleCol ||
            Grid.GetColumnSpan(toggle) != targetToggleSpan ||
            Grid.GetColumnSpan(buttons) != targetButtonsSpan)
        {
            Grid.SetColumnSpan(buttons, targetButtonsSpan);
            Grid.SetRow(toggle, targetToggleRow);
            Grid.SetColumn(toggle, targetToggleCol);
            Grid.SetColumnSpan(toggle, targetToggleSpan);
        }
    }

    private async Task EditProviderModelAsync(StoredProviderModel taggedModel)
    {
        var model = GetLatestProviderModel(taggedModel);
        var provider = _snapshot?.Providers.FirstOrDefault(candidate => candidate.Id == model.ProviderId);
        if (provider is { Kind: ProviderKind.BailianTokenPlan } && FindBailianNativeIdentity(model) is not null)
        {
            await ShowBailianNativeModelEditorAsync(provider, model);
            return;
        }
        BasaltModelEditSession? basaltModelSession = null;
        if (provider?.Kind == ProviderKind.Basalt)
        {
            if (_basaltEditorBusy)
            {
                await ShowMessageAsync("请稍候", "正在部署或卸载 Basalt 实例，请完成后再编辑模型。", null);
                return;
            }
            basaltModelSession = TryCreateBasaltModelEditSession(provider, model);
            if (basaltModelSession is null)
            {
                await ShowMessageAsync("请稍候", "托管配置正在读取，请稍候再试。", null);
                return;
            }
        }
        UsagePerformanceMetrics? modelPerformance = null;
        var performanceUnavailable = false;
        try
        {
            var performance = await GetRecentUsagePerformanceSnapshotAsync();
            performance.ByProviderModelId.TryGetValue(model.Id, out modelPerformance);
        }
        catch
        {
            performanceUnavailable = true;
        }

        var performancePanel = BuildPerformanceMetricsPanel("API 性能统计（最近 7 天）", modelPerformance, performanceUnavailable);
        var displayNameBox = new TextBox { Text = model.DisplayName, Header = "显示名称" };
        var protocolCombo = new ComboBox { Header = "该模型的请求协议", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(protocolCombo, "ModelProtocolSelector");
        protocolCombo.Items.Add(new ComboBoxItem { Content = "继承供应商设置", Tag = null });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "Chat Completions", Tag = UpstreamProtocol.ChatCompletions });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "Responses", Tag = UpstreamProtocol.Responses });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "Anthropic Messages", Tag = UpstreamProtocol.AnthropicMessages });
        protocolCombo.SelectedIndex = model.Protocol switch
        {
            UpstreamProtocol.ChatCompletions => 1,
            UpstreamProtocol.Responses => 2,
            UpstreamProtocol.AnthropicMessages => 3,
            _ => 0
        };
        var protocolControlsFixed = provider?.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent or ProviderKind.SenseNovaLegacyApiKey or ProviderKind.SenseNovaResponsesApiKey or ProviderKind.BailianTokenPlan or ProviderKind.BailianPayAsYouGo or ProviderKind.Basalt;
        if (protocolControlsFixed)
        {
            while (protocolCombo.Items.Count > 1) protocolCombo.Items.RemoveAt(protocolCombo.Items.Count - 1);
            protocolCombo.SelectedIndex = 0;
        }
        var customEditor = new CustomModelProtocolEditor(model);
        var defaultParamsEditor = new ProtocolDefaultParametersEditor(model);
        CustomModelProtocolEditor.AddOption(protocolCombo, model.CustomConnectionJson is not null);
        var inheritedProtocol = provider?.Protocol ?? UpstreamProtocol.ChatCompletions;
        var protocolLabelContext = new ModelEditorProtocolContext(provider?.Kind,
            provider is null ? null : inheritedProtocol, provider?.BaseUrl,
            OfficialGeminiEndpoint: GeminiTextProtocolAdapter.IsOfficialEndpoint(provider?.BaseUrl),
            UpstreamModelId: model.UpstreamModelId);
        var modelTypeEditor = BuildModelTypeEditor(model);
        var originalModelType = ReadModelType(modelTypeEditor);
        var decisionProtocolCombo = new ComboBox
        {
            Header = "决策协议",
            PlaceholderText = "选择决策协议",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 36
        };
        foreach (var (protocol, label) in DecisionModelProtocolPolicy.Labels)
        {
            if (protocol != UpstreamProtocol.SystemOne || (model.Protocol ?? inheritedProtocol) == protocol)
                decisionProtocolCombo.Items.Add(new ComboBoxItem { Content = label, Tag = protocol });
        }
        decisionProtocolCombo.SelectedItem = decisionProtocolCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is UpstreamProtocol protocol && protocol == (model.Protocol ?? inheritedProtocol));
        AutomationProperties.SetAutomationId(decisionProtocolCombo, "DecisionProtocolSelector");
        CustomModelProtocolEditor.AddOption(decisionProtocolCombo, model.CustomConnectionJson is not null);
        decisionProtocolCombo.Visibility = Visibility.Collapsed;
        var specialTextProtocolCombo = new ComboBox
        {
            Header = "该模型的请求协议",
            PlaceholderText = "选择专用协议",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 36
        };
        AutomationProperties.SetAutomationId(specialTextProtocolCombo, "ModelSpecialTextProtocolSelector");
        var specialProtocolInfo = new TextBlock { TextWrapping = TextWrapping.Wrap };
        ComboBox ActiveProtocolCombo(ModelType type) => type switch
        {
            ModelType.TextGeneration => protocolCombo,
            ModelType.Decision => decisionProtocolCombo,
            _ => specialTextProtocolCombo
        };
        AutomationProperties.SetAutomationId(specialProtocolInfo, "ModelSpecialRequestProtocol");
        UpstreamProtocol? ResolveEffectiveSpecialProtocol(ModelType type)
            => CustomModelProtocolEditor.IsSelected(ActiveProtocolCombo(type))
                ? customEditor.SelectedProtocol
                : type is ModelType.TextGeneration or ModelType.Decision
                    ? null
                    : (specialTextProtocolCombo.SelectedItem as ComboBoxItem)?.Tag as UpstreamProtocol?;
        void RefreshProtocolAndModelTypeLabels()
        {
            var type = ReadModelType(modelTypeEditor);
            customEditor.Refresh(ActiveProtocolCombo(type), type);
            defaultParamsEditor.Refresh(ResolveEffectiveSpecialProtocol(type));
            specialProtocolInfo.Visibility = type == ModelType.TextGeneration || CustomModelProtocolEditor.IsSelected(ActiveProtocolCombo(type))
                ? Visibility.Collapsed : Visibility.Visible;
            var textProtocol = (protocolCombo.SelectedItem as ComboBoxItem)?.Tag as UpstreamProtocol?;
            var decisionProtocol = (decisionProtocolCombo.SelectedItem as ComboBoxItem)?.Tag as UpstreamProtocol?;
            var compatibleDecision = decisionProtocolCombo.Items.OfType<ComboBoxItem>().FirstOrDefault()?.Tag as UpstreamProtocol?;
            foreach (var item in modelTypeEditor.Selector.Items.OfType<ComboBoxItem>())
            {
                if (item.Tag is ModelType optionType)
                    item.Content = ModelEditorProtocolLabels.ModelTypeLabel(optionType, protocolLabelContext,
                        optionType switch
                        {
                            ModelType.TextGeneration => textProtocol,
                            ModelType.Decision => decisionProtocol ?? compatibleDecision,
                            _ => ModelEditorProtocolLabels.SpecialProtocolChoice(optionType, protocolLabelContext)
                        });
            }
            foreach (var item in protocolCombo.Items.OfType<ComboBoxItem>())
                item.Content = ModelEditorProtocolLabels.ProtocolLabel(type, protocolLabelContext, item.Tag as UpstreamProtocol?);
            foreach (var item in decisionProtocolCombo.Items.OfType<ComboBoxItem>())
                item.Content = ModelEditorProtocolLabels.ProtocolLabel(ModelType.Decision, protocolLabelContext, item.Tag as UpstreamProtocol?);

            var selectedSpecial = (specialTextProtocolCombo.SelectedItem as ComboBoxItem)?.Tag as UpstreamProtocol?;
            var requestPath = ModelEditorProtocolLabels.SpecialRequestPath(type, protocolLabelContext, selectedSpecial);
            specialProtocolInfo.Text = type switch
            {
                _ when (decisionProtocol is not null && type == ModelType.Decision || selectedSpecial is not null) &&
                    provider is not null && !SpecialModelEndpointPolicy.SupportsApiKeyDispatch(provider.Kind)
                    => "可保存协议。当前供应商没有适用于此接口的 API Key 调用方式。",
                ModelType.Decision when decisionProtocol is not null => "网关入口：POST /v1/systemone",
                ModelType.Decision when compatibleDecision is not null => "当前未配置匹配的决策协议。",
                ModelType.VideoGeneration when selectedSpecial == UpstreamProtocol.BailianVideos
                    => $"网关入口：POST {requestPath}\n查询：GET /v1/bailian/videos/<ID>\n提交时使用模型卡片中的调用 ID。",
                ModelType.VideoGeneration when selectedSpecial == UpstreamProtocol.OpenAiVideos
                    => $"网关入口：POST {requestPath}\n查询：GET /v1/videos/<ID>\n取回视频：GET /v1/videos/<ID>/content\n提交时使用模型卡片中的调用 ID。",
                _ when requestPath is not null && specialTextProtocolCombo.SelectedIndex >= 0
                    => specialTextProtocolCombo.SelectedItem is ComboBoxItem { Tag: UpstreamProtocol.ChatCompletions }
                        ? $"网关入口：POST {requestPath}\n调用时需使用已启用的直接映射公开 ID。"
                        : $"网关入口：POST {requestPath}\n请求使用模型卡片中的调用 ID。",
                _ when requestPath is not null => "当前未配置匹配的专用协议。",
                _ => "请求协议：当前供应商和模型暂无可用协议"
            };
            AutomationProperties.SetName(modelTypeEditor.Selector, "模型类型：" + (modelTypeEditor.Selector.SelectedItem as ComboBoxItem)?.Content);
            AutomationProperties.SetName(decisionProtocolCombo, "决策协议：" + (decisionProtocolCombo.SelectedItem as ComboBoxItem)?.Content);
        }
        var storedCapabilities = GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson);
        var audioInputSwitch = CreateCapabilityToggle(
            "ModelCapabilityAudio", "音频输入", storedCapabilities.Supports(Capability.Audio));
        ToolTipService.SetToolTip(audioInputSwitch, "仅标记模型是否支持独立音频输入，不会启用网关音频转发或转写。");
        var videoInputSwitch = CreateCapabilityToggle(
            "ModelCapabilityVideo", "视频输入", storedCapabilities.Supports(Capability.Video));
        var otherCapabilities = new Expander
        {
            Header = "其他能力",
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 4,
                Children = { BuildToggleRow("音频输入", audioInputSwitch), BuildToggleRow("视频输入", videoInputSwitch) }
            }
        };
        AutomationProperties.SetAutomationId(otherCapabilities, "ModelCapabilityOtherExpander");
        var capabilityEditor = BuildCapabilityEditor(
            model,
            provider?.Kind ?? ProviderKind.OpenAiCompatibleApiKey);
        var capabilitySection = new StackPanel { Spacing = 4 };
        capabilitySection.Children.Add(new TextBlock { Text = "文本生成配置", Opacity = 0.78, TextWrapping = TextWrapping.Wrap });
        capabilitySection.Children.Add(capabilityEditor.Root);
        void UpdateModelEditorVisibility()
        {
            var type = ReadModelType(modelTypeEditor);
            var isDecision = type == ModelType.Decision;
            var isText = type == ModelType.TextGeneration;
            var choices = ModelEditorProtocolLabels.SpecialProtocolChoices(type, protocolLabelContext);
            specialTextProtocolCombo.Items.Clear();
            foreach (var choice in choices)
            {
                specialTextProtocolCombo.Items.Add(new ComboBoxItem
                {
                    Content = ModelEditorProtocolLabels.CallableProtocolLabel(type, protocolLabelContext, choice) ??
                        CompatibleModelProtocolPolicy.LabelFor(choice),
                    Tag = choice
                });
            }
            if (choices.Count > 0)
            {
                specialTextProtocolCombo.SelectedItem = type == originalModelType
                    ? specialTextProtocolCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                        item.Tag is UpstreamProtocol choice && choice == (model.Protocol ?? inheritedProtocol))
                    : choices.Count == 1 && VendorModelProtocols.Find(choices[0]) is null ? specialTextProtocolCombo.Items[0] : null;
                if (type == ModelType.Embedding && type == originalModelType &&
                    choices.Contains(UpstreamProtocol.OpenAiEmbeddings) &&
                    (model.Protocol ?? inheritedProtocol) == UpstreamProtocol.ChatCompletions &&
                    ModelEditorProtocolLabels.SpecialTextRequestPath(type, protocolLabelContext) is not null &&
                    _snapshot?.ExposedModels.Any(exposed => exposed.Enabled &&
                        string.Equals(exposed.Kind, nameof(ExposedModelKind.Direct), StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(exposed.DirectProviderModelId, model.Id, StringComparison.OrdinalIgnoreCase)) == true)
                {
                    specialTextProtocolCombo.Items.Insert(0, new ComboBoxItem
                    {
                        Content = "OpenAI Embeddings（旧版直接映射）",
                        Tag = UpstreamProtocol.ChatCompletions
                    });
                    specialTextProtocolCombo.SelectedIndex = 0;
                }
            }
            if (choices.Count > 0)
                CustomModelProtocolEditor.AddOption(specialTextProtocolCombo, model.CustomConnectionJson is not null);
            capabilitySection.Visibility = isText
                ? Visibility.Visible
                : Visibility.Collapsed;
            decisionProtocolCombo.Visibility = isDecision && decisionProtocolCombo.Items.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            protocolCombo.Visibility = isText
                ? Visibility.Visible
                : Visibility.Collapsed;
            specialTextProtocolCombo.Visibility = choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            specialProtocolInfo.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
        }
        modelTypeEditor.Selector.SelectionChanged += (_, _) =>
        {
            UpdateModelEditorVisibility();
            RefreshProtocolAndModelTypeLabels();
        };
        protocolCombo.SelectionChanged += (_, _) => RefreshProtocolAndModelTypeLabels();
        decisionProtocolCombo.SelectionChanged += (_, _) => RefreshProtocolAndModelTypeLabels();
        specialTextProtocolCombo.SelectionChanged += (_, _) => RefreshProtocolAndModelTypeLabels();
        customEditor.ProtocolChanged += () => defaultParamsEditor.Refresh(ResolveEffectiveSpecialProtocol(ReadModelType(modelTypeEditor)));
        UpdateModelEditorVisibility();
        RefreshProtocolAndModelTypeLabels();
        var pricingPanel = BuildPricingEditor(model, provider?.Kind);
        var pricingHint = provider?.Kind == ProviderKind.CodexOAuth
            ? "API 参考价（每百万 Token）。预填值按标准短上下文计算，不代表 ChatGPT 订阅扣费。"
            : "价格（每百万 Token，留空 = 未知；未知价格不计费）";
        var reasoningPolicyCombo = new ComboBox { Header = "Reasoning 参数处理", HorizontalAlignment = HorizontalAlignment.Stretch };
        reasoningPolicyCombo.Items.Add("透传（客户端发什么就发什么）");
        reasoningPolicyCombo.Items.Add("缺省补充（客户端未指定时加默认档）");
        reasoningPolicyCombo.Items.Add("强制覆盖（总是用配置档）");
        reasoningPolicyCombo.SelectedIndex = (int)GatewayConfigurationJson.DeserializeReasoningHandling(model.ReasoningHandlingJson).Policy;
        if (provider?.Kind == ProviderKind.Basalt)
        {
            // Basalt uses its own engine/model reasoning-effort defaults; ChatCompletionProxy passes requests through unchanged.
            reasoningPolicyCombo.Visibility = Visibility.Collapsed;
        }

        var dialogChildren = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                displayNameBox, modelTypeEditor.Root,
                protocolCombo, decisionProtocolCombo, specialTextProtocolCombo, customEditor.Root, specialProtocolInfo,
                defaultParamsEditor.Root,
                capabilitySection,
                otherCapabilities,
                new TextBlock { Text = pricingHint, Opacity = 0.68, TextWrapping = TextWrapping.Wrap },
                pricingPanel, reasoningPolicyCombo, performancePanel
            }
        };
        if (basaltModelSession is not null)
            dialogChildren.Children.Insert(1, basaltModelSession.Root);


        var dialogContent = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = dialogChildren
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "编辑模型",
            PrimaryButtonText = basaltModelSession is not null ? "保存配置" : "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = dialogContent
        };

        string? customConnection = null;
        string? defaultParametersJson = model.DefaultParametersJson;

        StoredProviderModel BuildUpdatedModel(string displayName, string? savedAlias, int? savedContextTokens)
        {
            var primaryModelType = ReadModelType(modelTypeEditor);
            var modelTypes = new[] { primaryModelType };
            var efforts = ReadReasoningEfforts(capabilityEditor);
            var policy = reasoningPolicyCombo.SelectedIndex switch
            {
                1 => ReasoningHandlingPolicy.DefaultIfMissing,
                2 => ReasoningHandlingPolicy.ForceOverride,
                _ => ReasoningHandlingPolicy.Passthrough
            };
            var defaultEffort = policy == ReasoningHandlingPolicy.Passthrough ? (ReasoningEffort?)null : ReasoningEffort.Medium;
            var effectiveAlias = string.IsNullOrWhiteSpace(savedAlias) ? model.UpstreamModelId : savedAlias;
            var effectiveDisplayName = !string.IsNullOrWhiteSpace(savedAlias) &&
                !string.Equals(savedAlias, model.UpstreamModelId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(displayName, model.UpstreamModelId, StringComparison.OrdinalIgnoreCase)
                ? savedAlias
                : displayName;
            return model with
            {
                UpstreamModelId = effectiveAlias,
                DisplayName = effectiveDisplayName,
                CapabilitiesJson = GatewayConfigurationJson.SerializeCapabilities(
                    ReadCapabilityEditor(capabilityEditor, storedCapabilities, primaryModelType,
                        audioInputSwitch.IsOn, videoInputSwitch.IsOn)),
                PricingJson = GatewayConfigurationJson.SerializePricing(ReadPricingEditor(pricingPanel)),
                ReasoningEffortsJson = GatewayConfigurationJson.SerializeReasoningEfforts(efforts),
                ReasoningHandlingJson = provider?.Kind == ProviderKind.Basalt
                    ? model.ReasoningHandlingJson
                    : GatewayConfigurationJson.SerializeReasoningHandling(policy, defaultEffort),
                ContextWindowTokens = provider?.Kind == ProviderKind.Basalt
                    ? (savedContextTokens ?? model.ContextWindowTokens)
                    : ReadContextWindow(capabilityEditor),
                ModelTypesJson = GatewayConfigurationJson.SerializeModelTypes(modelTypes),
                PrimaryModelType = primaryModelType,
                DefaultParametersJson = defaultParametersJson,
                Protocol = primaryModelType switch
                {
                    _ when CustomModelProtocolEditor.IsSelected(ActiveProtocolCombo(primaryModelType)) => model.Protocol,
                    ModelType.Decision when decisionProtocolCombo.SelectedItem is ComboBoxItem { Tag: UpstreamProtocol decisionProtocol }
                        => originalModelType == primaryModelType && (model.Protocol ?? inheritedProtocol) == decisionProtocol
                            ? model.Protocol : decisionProtocol,
                    // The existing specialized adapters use this stored compatibility value, not the chat endpoint.
                    ModelType.Embedding or ModelType.Rerank when specialTextProtocolCombo.SelectedIndex >= 0
                        && specialTextProtocolCombo.SelectedItem is ComboBoxItem { Tag: UpstreamProtocol.ChatCompletions }
                        => inheritedProtocol != UpstreamProtocol.ChatCompletions ||
                           (originalModelType == primaryModelType && model.Protocol == UpstreamProtocol.ChatCompletions)
                            ? UpstreamProtocol.ChatCompletions : null,
                    ModelType.TextGeneration => provider?.Kind switch
                    {
                        ProviderKind.SenseNovaLegacyApiKey => UpstreamProtocol.ChatCompletions,
                        ProviderKind.SenseNovaResponsesApiKey => UpstreamProtocol.Responses,
                        _ when protocolControlsFixed => model.Protocol,
                        _ => (protocolCombo.SelectedItem as ComboBoxItem)?.Tag as UpstreamProtocol?
                    },
                    _ when specialTextProtocolCombo.SelectedItem is ComboBoxItem { Tag: UpstreamProtocol explicitSpecialProtocol }
                        => explicitSpecialProtocol,
                    _ => primaryModelType == originalModelType ? model.Protocol : null
                }
            };
        }

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var type = ReadModelType(modelTypeEditor);
            var customOk = customEditor.TryBuild(ActiveProtocolCombo(type), type, model, _secretProtector, out customConnection);
            var defaultsOk = defaultParamsEditor.TryBuild(ResolveEffectiveSpecialProtocol(type), out defaultParametersJson);
            args.Cancel = !customOk || !defaultsOk;
        };
        Task PersistEditedModelAsync(StoredProviderModel updated)
            => customConnection is null && model.CustomConnectionJson is null
                ? _repository.UpsertProviderModelAsync(updated)
                : _repository.SaveProviderModelConnectionAsync(model, updated with { CustomConnectionJson = customConnection });

        var basaltSaveFlow = new BasaltModelEditSaveFlow();
        if (basaltModelSession is not null)
        {
            dialog.Closing += (_, args) => args.Cancel = basaltSaveFlow.IsSaving;
            dialog.PrimaryButtonClick += (sender, args) =>
            {
                if (args.Cancel) return;
                Action? completeDeferral = null;
                _ = UiAsyncEventGuard.RunSafeAsync(async () =>
                {
                    if (basaltSaveFlow.IsSaving || basaltSaveFlow.IsSaved)
                    {
                        args.Cancel = true;
                        return;
                    }

                    var displayName = displayNameBox.Text.Trim();
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        basaltModelSession.SetError("显示名称是必填项。");
                        args.Cancel = true;
                        return;
                    }

                    var deferral = args.GetDeferral();
                    var deferralCompleted = false;
                    completeDeferral = () =>
                    {
                        if (deferralCompleted) return;
                        deferralCompleted = true;
                        deferral.Complete();
                    };

                    await basaltSaveFlow.TrySaveAsync(
                        basaltModelSession.SaveAsync,
                        saveResult =>
                        {
                            var updated = BuildUpdatedModel(displayName, saveResult.SavedAlias, saveResult.SavedContextTokens);
                            return PersistEditedModelAsync(updated);
                        },
                        basaltModelSession.SetError,
                        enabled => dialog.IsPrimaryButtonEnabled = enabled,
                        () => args.Cancel = true,
                        completeDeferral);
                }, "MainPage.BasaltModelEditPrimaryClick", exception =>
                {
                    args.Cancel = true;
                    dialog.IsPrimaryButtonEnabled = !basaltSaveFlow.IsSaved;
                    completeDeferral?.Invoke();
                    ShowAsyncEventFailure(exception);
                });
            };
        }

        var dialogResult = await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        if (basaltSaveFlow.IsSaved)
        {
            await basaltSaveFlow.RunPostCloseRefreshAsync(
                ReloadAsync,
                () => RefreshCodexCatalogAfterModelSaveAsync(),
                ShowAsyncEventFailure);
            return;
        }

        if (dialogResult != ContentDialogResult.Primary)
        {
            return;
        }

        var displayName = displayNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(displayName))
        {
            await ShowMessageAsync("请检查输入", "显示名称是必填项。", null);
            return;
        }

        try
        {
            var updated = BuildUpdatedModel(displayName, savedAlias: null, savedContextTokens: null);
            await PersistEditedModelAsync(updated);
            await ReloadAsync();
            await RefreshCodexCatalogAfterModelSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存模型", "配置未保存，请重试。" + exception.Message, null);
        }
    }

    private void ProviderModelToggleContainer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: StoredProviderModel taggedModel })
        {
            return;
        }

        var card = ProviderModels.FirstOrDefault(candidate => candidate.Source.Id == taggedModel.Id);
        if (card is { IsBasalt: true, CanToggleEnabled: false })
        {
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
                _basaltNotifyLockedToggle?.Invoke();
                await ShowMessageAsync("请先卸载当前实例", "Basalt 实例正在运行。请先在左侧点击「卸载」关闭当前实例，再切换要使用的模型。", null);
            }, nameof(ProviderModelToggleContainer_Tapped), ShowAsyncEventFailure);
        }
    }

    private void ProviderModelToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.Tag is not StoredProviderModel modelAtEvent)
        {
            return;
        }

        // 延迟到下一帧再处理（v0.8.5）：同供应商开关——容器回收/重建时 Tag 可能
        // 尚未切换到新数据源；ReferenceEquals 失败（绑定切换）跳过写库。
        DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (toggle.Tag is not StoredProviderModel taggedModel || !ReferenceEquals(taggedModel, modelAtEvent))
            {
                return;
            }

            var model = GetLatestProviderModel(taggedModel);
            var enabled = toggle.IsOn;
            // 幂等保护：状态未变（初始化/容器回收绑定）跳过写库。
            if (model.Enabled == enabled)
            {
                ProviderModels.FirstOrDefault(card => card.Source.Id == model.Id)?.ApplyEnabled(enabled);
                return;
            }

            var provider = _snapshot?.Providers.FirstOrDefault(candidate => candidate.Id == model.ProviderId);
            var isBasalt = provider?.Kind == ProviderKind.Basalt;
            if (isBasalt && provider is not null && GetBasaltManager()?.CanDispatch(provider.Id, provider.BaseUrl) == true)
            {
                toggle.Tag = null;
                toggle.IsOn = model.Enabled;
                toggle.Tag = model;
                _basaltNotifyLockedToggle?.Invoke();
                await ShowMessageAsync("请先卸载当前实例", "Basalt 实例正在运行。请先在左侧点击「卸载」关闭当前实例，再切换要使用的模型。", null);
                return;
            }

            try
            {
                // 同供应商开关：只写库 + 同步快照 + 更新卡片视觉 + 热重载信号，
                // 不在 Toggled 处理期间全量重建集合。
                if (isBasalt)
                {
                    // Reserve the editor before any database write. A busy or failed selection
                    // restores the switch without ever publishing a partial model list.
                    var saved = _basaltOnActiveModelChanged is { } select && await select(model, enabled);
                    if (toggle.Tag is StoredProviderModel current && current.Id == model.Id)
                    {
                        var selected = saved ? model with { Enabled = enabled } : GetLatestProviderModel(model);
                        toggle.Tag = null;
                        toggle.IsOn = selected.Enabled;
                        toggle.Tag = selected;
                    }
                    return;
                }

                var updatedModel = model with { Enabled = enabled };
                await _repository.UpsertProviderModelAsync(updatedModel);
                if (_snapshot is not null)
                {
                    _snapshot = _snapshot with
                    {
                        ProviderModels = _snapshot.ProviderModels
                            .Select(item => item.Id == model.Id ? updatedModel : item)
                            .ToArray()
                    };
                }

                ProviderModels.FirstOrDefault(card => card.Source.Id == model.Id)?.ApplyEnabled(enabled);
                toggle.Tag = updatedModel;
            }
            catch (Exception exception)
            {
                // 失败回拨开关；先摘除 Tag 让 Toggled 处理器早退，避免回拨重入。
                toggle.Tag = null;
                toggle.IsOn = !enabled;
                toggle.Tag = model;
                await ShowMessageAsync("未能更新模型状态", "状态未保存，请重试。", exception);
            }

        }, "MainPage.ProviderModelEnabledToggle", ShowAsyncEventFailure));
    }

    private void ProviderModelFastModeToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.Tag is not StoredProviderModel modelAtEvent)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (toggle.Tag is not StoredProviderModel taggedModel || !ReferenceEquals(taggedModel, modelAtEvent))
            {
                return;
            }

            var model = GetLatestProviderModel(taggedModel);
            var enabled = toggle.IsOn;
            if (model.UseFastMode == enabled)
            {
                ProviderModels.FirstOrDefault(card => card.Source.Id == model.Id)?.ApplyUseFastMode(enabled);
                return;
            }

            try
            {
                var updatedModel = model with { UseFastMode = enabled };
                await _repository.UpsertProviderModelAsync(updatedModel);
                if (_snapshot is not null)
                {
                    _snapshot = _snapshot with
                    {
                        ProviderModels = _snapshot.ProviderModels
                            .Select(item => item.Id == model.Id ? updatedModel : item)
                            .ToArray()
                    };
                }

                ProviderModels.FirstOrDefault(card => card.Source.Id == model.Id)?.ApplyUseFastMode(enabled);
                toggle.Tag = updatedModel;
            }
            catch (Exception exception)
            {
                toggle.Tag = null;
                toggle.IsOn = !enabled;
                toggle.Tag = model;
                await ShowMessageAsync("未能更新模型加速状态", "1.5x 设置未保存，请重试。", exception);
            }

        }, "MainPage.ProviderModelFastModeToggle", ShowAsyncEventFailure));
    }

    private StoredProviderModel GetLatestProviderModel(StoredProviderModel model)
        => _snapshot?.ProviderModels.FirstOrDefault(item => item.Id == model.Id) ?? model;

    private void ProviderModelDelete_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (((Button)sender).Tag is not StoredProviderModel taggedModel)
        {
            return;
        }

        var model = GetLatestProviderModel(taggedModel);
        var provider = _snapshot?.Providers.FirstOrDefault(candidate => candidate.Id == model.ProviderId);
        if (provider?.Kind == ProviderKind.BailianTokenPlan && FindBailianNativeIdentity(model) is not null)
        {
            await ShowMessageAsync("请停用此原生模型", "直接删除可能重新启用兼容调用。请使用模型卡片上的开关停用。", null);
            return;
        }
        if (provider?.Kind == ProviderKind.Basalt && _basaltRemoveModel is not null &&
            _currentProviderId == provider.Id && _basaltEditorProviderId == provider.Id)
        {
            await _basaltRemoveModel(model.UpstreamModelId);
            return;
        }

        try
        {
            if (!await ConfirmDeleteAsync($"删除模型“{model.DisplayName}”？", "此操作不可撤销。引用它的映射模型将一并处理。"))
            {
                return;
            }

            await _repository.DeleteProviderModelAsync(model.Id);
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能删除模型", "删除未完成，请重试。", exception);
        }
    }, nameof(ProviderModelDelete_Click), ShowAsyncEventFailure);

    private void ProviderModelTest_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (((Button)sender).Tag is not StoredProviderModel taggedModel)
        {
            return;
        }

        var model = GetLatestProviderModel(taggedModel);
        if (model.CustomConnectionJson is not null)
        {
            await ShowMessageAsync("请通过网关测试自定义连接", "使用所选协议的网关接口和可调用的模型 ID。供应商测试不会使用自定义连接。", null);
            return;
        }
        var provider = _snapshot?.Providers.FirstOrDefault(candidate => candidate.Id == model.ProviderId);
        if (IsProviderDetailVisible() && provider?.Id == _currentProvider?.Id &&
            !await ResolveProviderCredentialDraftAsync("测试模型")) return;
        if (provider is not null)
            provider = _snapshot?.Providers.FirstOrDefault(candidate => candidate.Id == provider.Id) ?? provider;
        if (provider is not null && BailianMediaProvider.IsNativeMedia(provider.Kind))
        {
            await TestProviderConnectionAsync(provider);
            return;
        }
        if (provider is not null && !HasConfiguredApiKey(provider))
        {
            await ShowMessageAsync("尚未配置 API Key", "请先打开供应商详情并保存有效的 API Key，再运行模型测试。", null);
            return;
        }
        if (provider is null)
        {
            await ShowMessageAsync("供应商不可用", "该模型所属的供应商已删除或停用。", null);
            return;
        }
        if (provider.Kind == ProviderKind.Basalt && !BasaltRunningAliases(provider).Contains(model.UpstreamModelId))
        {
            await ShowMessageAsync("模型未运行", "启动并验证该 Basalt 模型后，才能运行测试。", null);
            return;
        }

        var button = (Button)sender;
        button.IsEnabled = false;
        button.Content = "测试中…";
        try
        {
            var modelProtocol = provider.Protocol == UpstreamProtocol.SystemOne
                ? UpstreamProtocol.SystemOne
                : (model.Protocol ?? provider.Protocol) ?? UpstreamProtocol.ChatCompletions;
            var isDecisionModel = DecisionModelProtocolPolicy.IsDecisionModel(
                GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson), model.PrimaryModelType) ||
                DecisionModelProtocolPolicy.IsSupported(modelProtocol);
            if (!isDecisionModel || !DecisionModelProtocolPolicy.IsSupported(modelProtocol))
            {
                await ShowModelTestCenterAsync(model, provider);
                return;
            }

            // Native decision tests have no test suite picker.
            var credentialId = await ChooseProviderCredentialForTestAsync(provider);
            if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle && credentialId is null)
                return;
            if (modelProtocol == UpstreamProtocol.SystemOne)
                await TestSystemOneAsync(provider, model, credentialId, showDialog: true);
            else
                await TestDecisionModelAsync(provider, model, credentialId, showDialog: true);
        }
        finally
        {
            button.IsEnabled = true;
            button.Content = "测试";
        }
    }, nameof(ProviderModelTest_Click), ShowAsyncEventFailure);

    private void ProviderModelCopyId_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Button { Tag: StoredProviderModel taggedModel } copyButton)
        {
            return;
        }

        try
        {
            if (_snapshot is null)
            {
                await ReloadAsync();
            }

            var snapshot = _snapshot;
            var model = snapshot?.ProviderModels.FirstOrDefault(candidate => candidate.Id == taggedModel.Id);
            if (snapshot is null || model is null)
            {
                await ShowMessageAsync("无法复制模型 ID", "该模型已不存在，请刷新供应商详情后重试。", null);
                return;
            }

            var publicModelId = ProviderModelClipboardId.Resolve(snapshot, model);
            if (string.IsNullOrWhiteSpace(publicModelId))
            {
                await ShowMessageAsync("无法复制模型 ID", "当前配置没有可用的客户端调用 ID。", null);
                return;
            }

            var package = new DataPackage();
            package.SetText(publicModelId);
            Clipboard.SetContent(package);
            if (Equals(copyButton.Content, "复制ID"))
            {
                copyButton.Content = "已复制";
                await Task.Delay(TimeSpan.FromSeconds(1.2));
                if (Equals(copyButton.Content, "已复制")) copyButton.Content = "复制ID";
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("复制模型 ID 失败", "未能写入系统剪贴板。", exception);
        }
    }, nameof(ProviderModelCopyId_Click), ShowAsyncEventFailure);

    /// <summary>模型测试中心：选择测试项运行，结果写回模型（冲突时让用户选择）。</summary>
    private async Task ShowModelTestCenterAsync(StoredProviderModel model, StoredProvider provider)
    {
        var credentialCombo = BuildModelTestCredentialCombo(provider);

        var checks = new Dictionary<string, CheckBox>
        {
            [TestCapabilityKeys.Text] = new() { Content = "纯文本", IsChecked = true },
            [TestCapabilityKeys.Streaming] = new() { Content = "流式输出", IsChecked = true },
            [TestCapabilityKeys.Reasoning] = new() { Content = "Reasoning", IsChecked = true },
            [TestCapabilityKeys.ToolCalling] = new() { Content = "Tool Calling", IsChecked = true },
            [TestCapabilityKeys.Vision] = new() { Content = "图片", IsChecked = false },
            [TestCapabilityKeys.Video] = new() { Content = "视频", IsChecked = false },
            [TestCapabilityKeys.ContextLimit] = new() { Content = "Context Limit", IsChecked = false },
            [TestCapabilityKeys.ContextAttention] = new() { Content = "Context Attention", IsChecked = false },
            [TestCapabilityKeys.PromptCache] = new() { Content = "Prompt Cache", IsChecked = false },
            [TestCapabilityKeys.Ttft] = new() { Content = "TTFT", IsChecked = false },
            [TestCapabilityKeys.TokenSpeed] = new() { Content = "Token Speed", IsChecked = false }
        };
        var resultText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.72,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(resultText, "模型测试状态");
        AutomationProperties.SetLiveSetting(resultText, AutomationLiveSetting.Polite);
        var panel = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0)
        };
        var resultDetails = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0)
        };
        foreach (var check in checks.Values)
        {
            check.Visibility = Visibility.Collapsed;
            panel.Children.Add(check);
        }

        var suiteOptions = ModelTestPresentation.CreateSuiteOptions();
        panel.Children.Insert(0, suiteOptions.Row);
        if (credentialCombo is not null) panel.Children.Insert(1, credentialCombo);
        panel.Children.Add(resultText);
        panel.Children.Add(resultDetails);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = model.DisplayName,
            PrimaryButtonText = "运行测试",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = credentialCombo is null || credentialCombo.SelectedItem is not null,
            Content = new ScrollViewer
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                Margin = new Thickness(0),
                Content = panel
            }
        };

        void SetTestStatus(string text)
        {
            resultText.Text = text;
            var peer = FrameworkElementAutomationPeer.FromElement(resultText)
                       ?? FrameworkElementAutomationPeer.CreatePeerForElement(resultText);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        void SetTestControlsEnabled(bool enabled)
        {
            suiteOptions.Basic.IsEnabled = enabled;
            suiteOptions.Detailed.IsEnabled = enabled;
            if (credentialCombo is not null) credentialCombo.IsEnabled = enabled;
            dialog.IsPrimaryButtonEnabled = enabled &&
                (credentialCombo is null || ModelTestPresentation.GetSelectedCredential(credentialCombo) is not null);
        }

        if (credentialCombo is { Items.Count: 0 })
            SetTestStatus("没有可用于测试的 API Key，请先在供应商详情中导入并保存。");

        dialog.PrimaryButtonClick += (sender, args) =>
        {
            // Keep progress and results in this dialog, and capture the current selection once.
            args.Cancel = true;
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
            if (_modelTestRunning)
            {
                SetTestStatus("正在测试中，请等待当前流程完成。");
                return;
            }

            var selectedCredential = ModelTestPresentation.GetSelectedCredential(credentialCombo);
            if (credentialCombo is not null && selectedCredential is null)
            {
                SetTestStatus("请先选择本次使用的 API Key。");
                return;
            }
            var providerCredentialId = selectedCredential?.Id;
            var credentialAlias = selectedCredential?.Alias;
            var keys = (suiteOptions.Detailed.IsChecked == true ? ModelTestService.AllTestKeys : BasicTestKeys).ToArray();
            if (keys.Length == 0)
            {
                SetTestStatus("请至少选择一个测试项。");
                return;
            }

            dialog.Title = model.DisplayName + (credentialAlias is null ? string.Empty : $" · {credentialAlias}");
            SetTestStatus("准备测试…");
            _modelTestRunning = true;
            SetTestControlsEnabled(false);
            var allResults = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
            resultDetails.Children.Clear();
            try
            {
                var domainProvider = ToDomain(provider);
                var domainModel = ToDomain(model, provider.Kind);
                foreach (var key in keys)
                {
                    SetTestStatus($"正在测试：{key}" + (credentialAlias is null ? " …" : $" · {credentialAlias} …"));
                    var results = await RunModelTestsAsync(domainProvider, domainModel, new[] { key }, providerCredentialId, provider.CredentialRevision);
                    foreach (var (resultKey, result) in results)
                    {
                        allResults[resultKey] = result;
                        var details = new StackPanel
                        {
                            Spacing = 3,
                            Children =
                            {
                                new TextBlock { Text = "Detail: " + result.Detail, TextWrapping = TextWrapping.Wrap },
                                new TextBlock { Text = "Source: " + result.Source },
                                new TextBlock { Text = "TestedAtUtc: " + result.TestedAtUtc.ToString("O") },
                                new TextBlock { Text = "Duration: " + DisplayFormatters.FormatDurationMilliseconds(result.DurationMilliseconds, 3, "null") },
                                new TextBlock { Text = "MetricJson: " + (result.MetricJson ?? "null"), TextWrapping = TextWrapping.Wrap }
                            }
                        };
                        ModelTestPresentation.AddRawPayloadDetails(details, result);
                        resultDetails.Children.Add(new Expander
                        {
                            Header = $"{resultKey} · {StatusText(result.Status)}",
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            Margin = new Thickness(0),
                            Content = details
                        });
                    }
                }

                // 测试中心对话框打开期间保存结果：冲突不弹第二个对话框（WinUI 限制），保留现有能力值。
                await SaveTestResultsAsync(model, allResults, askOnConflict: false);
                SetTestStatus("测试完成。展开下方结果项可查看详情。");
            }
            catch (Exception exception)
            {
                SetTestStatus("测试失败：" + exception.Message);
            }
            finally
            {
                _modelTestRunning = false;
                SetTestControlsEnabled(true);
            }

            }, "MainPage.ModelTestDialogClosing", exception =>
            {
                SetTestStatus("测试失败，请重试。详情已写入诊断日志。");
                _modelTestRunning = false;
                SetTestControlsEnabled(true);
            });
        };

        await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        await ReloadAsync();
    }

    /// <summary>保存测试结果到模型，并在能力冲突时让用户选择保留或采用测试结论。</summary>
    /// <param name="askOnConflict">
    /// 是否在能力冲突时弹窗询问。测试中心/批量测试在 ContentDialog 打开期间执行，
    /// 再弹第二个 ContentDialog 会抛 "Only a single ContentDialog can be open at any time."
    /// （v0.7.3 实测）→ 这些调用点传 false，冲突时保留现有能力值。
    /// </param>
    private async Task SaveTestResultsAsync(StoredProviderModel model, IReadOnlyDictionary<string, ModelTestResult> results, bool askOnConflict = true)
    {
        var latest = GetLatestProviderModel(model);
        var existing = GatewayConfigurationJson.DeserializeTestResults(latest.TestResultsJson);
        var merged = new Dictionary<string, ModelTestResult>(existing, StringComparer.Ordinal);
        foreach (var (key, result) in results)
        {
            merged[key] = result;
        }

        var capabilities = GatewayConfigurationJson.DeserializeCapabilities(latest.CapabilitiesJson);
        var merge = ModelTestCapabilityMergePolicy.Merge(capabilities, results);
        var applyConflicts = false;
        if (askOnConflict && merge.Conflicts.Count > 0)
        {
            applyConflicts = await AskKeepExistingValueAsync(merge.Conflicts[0],
                capabilities.GetState(merge.Conflicts[0]), CapabilityState.Supported);
        }
        if (applyConflicts)
        {
            merge = ModelTestCapabilityMergePolicy.Merge(capabilities, results, applyConflicts: true);
        }

        await _repository.MergeProviderModelTestResultsAsync(
            latest.Id,
            merge.Profile,
            GatewayConfigurationJson.SerializeTestResults(merged) ?? "{}");
        await AfterSaveAsync();
    }

    private async Task<bool> AskKeepExistingValueAsync(Capability capability, CapabilityState current, CapabilityState tested)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "测试结果与现有配置冲突",
            PrimaryButtonText = "使用测试结果",
            CloseButtonText = "保留现有值",
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = $"{capability}：现有值 {current}，测试结果 {tested}。",
                TextWrapping = TextWrapping.Wrap
            }
        };
        return await GatewayDialog.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    // ---------- 映射模型（Direct / Auto Fast） ----------

    private void AddRacePoolButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            var snapshot = await _repository.LoadAsync();
            if (await ShowRacePoolEditorAsync(snapshot, null))
            {
                await AfterRacePoolSaveAsync();
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能添加竞争模型", "配置未保存，请重试。", exception);
        }
    }, nameof(AddRacePoolButton_Click), ShowAsyncEventFailure);

    private void InteractiveControl_Tapped(object sender, TappedRoutedEventArgs e)
        => e.Handled = true;

    private void RacePoolInteractive_Tapped(object sender, TappedRoutedEventArgs e)
        => InteractiveControl_Tapped(sender, e);

    private static bool IsInsideInteractiveControl(DependencyObject? source, DependencyObject root)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, root); current = VisualTreeHelper.GetParent(current))
        {
            if (current is ComboBox or ToggleSwitch or ButtonBase or TextBox)
            {
                return true;
            }

            if (CardInteractiveRules.IsInteractiveControlTypeName(current.GetType().Name))
            {
                return true;
            }
        }

        return false;
    }

    private async Task OpenRacePoolEditorAsync(RacePoolCard card)
    {
        try
        {
            var snapshot = await _repository.LoadAsync();
            var exposed = snapshot.ExposedModels.FirstOrDefault(item => item.Id == card.Source.Id);
            if (exposed is not null && await ShowRacePoolEditorAsync(snapshot, exposed))
            {
                await AfterRacePoolSaveAsync();
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存模型选择器", "配置未保存，请重试。", exception);
        }
    }

    private void RacePoolView_EditRequested(object? sender, RacePoolEditRequestedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var card = RacePools.FirstOrDefault(candidate => string.Equals(candidate.Source.Id, e.ExposedModelId, StringComparison.OrdinalIgnoreCase));
        if (card is not null)
            await OpenRacePoolEditorAsync(card);
    }, nameof(RacePoolView_EditRequested), ShowAsyncEventFailure);

    private void RacePoolView_AddMembersRequested(object? sender, RacePoolAddMembersRequestedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var stage = e.Group == RacePoolMemberGroup.Fallback ? RaceMemberStage.Fallback : RaceMemberStage.Competition;
        await AddRacePoolMembersAsync(e.ExposedModelId, stage);
    }, nameof(RacePoolView_AddMembersRequested), ShowAsyncEventFailure);

    private async Task AddRacePoolMembersAsync(string exposedModelId, RaceMemberStage stage)
    {
        try
        {
            var snapshot = await _repository.LoadAsync();
            var exposed = snapshot.ExposedModels.FirstOrDefault(model => string.Equals(model.Id, exposedModelId, StringComparison.OrdinalIgnoreCase));
            var pool = exposed is null ? null : GetPool(snapshot, exposed.RacePoolId);
            if (pool is null)
                return;
            var poolId = pool.Id;

            // Shared across picker rebuilds so an import round trip keeps the user's checks.
            var selection = new RacePoolPickerSelectionState();
            IReadOnlyList<StoredProviderModel>? selected = null;
            while (selected is null)
            {
                var picker = await RacePoolModelPickerDialogAsync(snapshot, poolId, selection);
                if (!string.IsNullOrWhiteSpace(picker.Result.ImportProviderId))
                {
                    var provider = snapshot.Providers.FirstOrDefault(item => string.Equals(item.Id, picker.Result.ImportProviderId, StringComparison.OrdinalIgnoreCase));
                    if (provider is null)
                        return;
                    await AddProviderModelsFromProviderAsync(provider);
                    snapshot = await _repository.LoadAsync();
                    pool = GetPool(snapshot, poolId);
                    if (pool is null)
                        return;
                    continue;
                }

                selected = picker.Result.Selected;
                if (selected is null || selected.Count == 0)
                    return;
            }

            if (selected is null || selected.Count == 0)
                return;

            await _racePoolMutations.AddMembersAsync(pool.Id, selected.Select(static model => model.Id).ToArray(), stage);
            await AfterRacePoolSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能添加竞争池成员", "配置未保存，请重试。", exception);
        }
    }

    private void RacePoolView_RemoveMemberRequested(object? sender, RacePoolRemoveMemberRequestedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            await _racePoolMutations.RemoveMemberAsync(e.ExposedModelId, e.MemberId);
            await AfterRacePoolSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能移除竞争池成员", "配置未保存，请重试。", exception);
        }
    }, nameof(RacePoolView_RemoveMemberRequested), ShowAsyncEventFailure);

    private void RacePoolView_DeletePoolRequested(object? sender, RacePoolDeleteRequestedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var card = RacePools.FirstOrDefault(candidate => string.Equals(candidate.Source.Id, e.ExposedModelId, StringComparison.OrdinalIgnoreCase));
        if (card is null || !await ConfirmDeleteAsync($"删除竞争模型“{card.PublicModelId}”？", "竞争池及其成员配置将一并删除。此操作不可撤销。"))
            return;

        try
        {
            await _racePoolMutations.DeletePoolAsync(e.ExposedModelId);
            await AfterRacePoolSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能删除竞争模型", "删除未完成，请重试。", exception);
        }
    }, nameof(RacePoolView_DeletePoolRequested), ShowAsyncEventFailure);

    private void RacePoolView_TogglePoolRequested(object? sender, RacePoolToggleRequestedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var card = RacePools.FirstOrDefault(candidate => string.Equals(candidate.Source.Id, e.ExposedModelId, StringComparison.OrdinalIgnoreCase));
        if (card is null || card.Source.Enabled == e.IsEnabled)
            return;

        try
        {
            _snapshot = await _racePoolMutations.SetPoolEnabledAsync(e.ExposedModelId, e.IsEnabled);
            card.ApplyEnabled(e.IsEnabled);
            await RefreshCodexCatalogAfterModelSaveAsync();
        }
        catch (Exception exception)
        {
            await ReloadAsync();
            await ShowMessageAsync("未能更新竞争模型状态", "状态未保存，请重试。", exception);
        }
    }, nameof(RacePoolView_TogglePoolRequested), ShowAsyncEventFailure);

    private void RacePoolView_SettingToggledRequested(object? sender, RacePoolSettingToggledEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            var unknownCapabilities = e.Setting == RacePoolSetting.UnknownCapabilities;
            _snapshot = await _racePoolMutations.SetPoolSettingAsync(e.ExposedModelId, unknownCapabilities, e.IsEnabled);
            var card = RacePools.FirstOrDefault(candidate => string.Equals(candidate.Source.Id, e.ExposedModelId, StringComparison.OrdinalIgnoreCase));
            if (card is not null && GetPool(_snapshot, card.Source.RacePoolId) is { } updated)
                card.ApplyPool(updated);
            await RefreshVisionModelComboAsync();
            await RefreshVoiceInputModelComboAsync();
            await RefreshInspirationReviewModelComboAsync();
            await RefreshCodexCatalogAfterModelSaveAsync();
        }
        catch (Exception exception)
        {
            await ReloadAsync();
            await ShowMessageAsync("未能更新竞争池设置", "设置没有保存，请重试。", exception);
        }
    }, nameof(RacePoolView_SettingToggledRequested), ShowAsyncEventFailure);

    private void RacePoolView_ReorderRequested(object? sender, RacePoolReorderRequestedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var saved = false;
        StoredRacePool? updatedPool = null;
        try
        {
            if (e.Kind == RacePoolReorderKind.Pool)
            {
                var cards = RacePoolViewControl.Items.ToArray();
                var sourceIndex = Array.FindIndex(cards, card => string.Equals(card.Pool.Id, e.SourcePoolId, StringComparison.OrdinalIgnoreCase));
                if (sourceIndex < 0)
                    return;
                var order = cards.Select(static card => card.Pool.Id).ToList();
                order.RemoveAt(sourceIndex);
                order.Insert(Math.Clamp(e.TargetIndex, 0, order.Count), e.SourcePoolId);
                var mapping = cards.ToDictionary(static card => card.Pool.Id, static card => card.Source.Id, StringComparer.OrdinalIgnoreCase);
                var exposedIds = order.Select(id => mapping[id]).ToArray();
                _snapshot = await _racePoolMutations.ReorderPoolsAsync(exposedIds);
                for (var index = 0; index < order.Count; index++)
                {
                    var card = RacePools.FirstOrDefault(candidate => string.Equals(candidate.Pool.Id, order[index], StringComparison.OrdinalIgnoreCase));
                    card?.UpdateSortOrder(index * 10);
                }
                saved = true;
            }
            else
            {
                var card = RacePools.FirstOrDefault(candidate => string.Equals(candidate.Pool.Id, e.SourcePoolId, StringComparison.OrdinalIgnoreCase));
                if (card is null || e.MemberId is null || e.SourceGroup is null)
                    return;
                var members = e.SourceGroup == RacePoolMemberGroup.Fallback ? card.FallbackMembers : card.CompetitionMembers;
                var sourceIndex = members.ToList().FindIndex(member => string.Equals(member.Source.Id, e.MemberId, StringComparison.OrdinalIgnoreCase));
                if (sourceIndex < 0)
                    return;
                var order = members.Select(static member => member.Source.Id).ToList();
                order.RemoveAt(sourceIndex);
                order.Insert(Math.Clamp(e.TargetIndex, 0, order.Count), e.MemberId);
                var stage = e.SourceGroup == RacePoolMemberGroup.Fallback ? RaceMemberStage.Fallback : RaceMemberStage.Competition;
                _snapshot = await _racePoolMutations.ReorderMembersAsync(card.Source.Id, stage, order);
                updatedPool = GetPool(_snapshot, card.Source.RacePoolId);
                saved = true;
            }
        }
        catch (Exception exception)
        {
            // Release the drag session before opening a modal error dialog;
            // the visual order was never changed for a failed save.
            e.Complete(false);
            await ShowMessageAsync("未能保存排序", "排序没有保存，已恢复原配置。", exception);
        }
        finally
        {
            e.Complete(saved, updatedPool);
        }
    }, nameof(RacePoolView_ReorderRequested), ShowAsyncEventFailure);

    private void RacePoolHelpToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton toggle)
        {
            RacePoolHelpText.Visibility = toggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async Task<bool> ShowRacePoolEditorAsync(StoredGatewaySnapshot snapshot, StoredExposedModel? existing)
        => await RacePoolEditorDialogAsync(snapshot, existing);

    private static StoredRacePool? GetPool(StoredGatewaySnapshot snapshot, string? poolId)
        => string.IsNullOrWhiteSpace(poolId) ? null : snapshot.RacePools.FirstOrDefault(pool => pool.Id == poolId);

    // ---------- Local API Key ----------

    private void GenerateLocalApiKeyButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            var rawKey = _localApiKeyService.GenerateKey();
            var keyId = "local-key-" + Guid.NewGuid().ToString("N");
            var nameBox = new TextBox { Text = "Desktop Key", Header = "Key 名称" };
            // 先命名再落库：名称在弹窗内可改，确认时若有变化则更新。
            await _repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                keyId,
                nameBox.Text.Trim(),
                _localApiKeyService.HashKey(rawKey),
                true,
                DateTime.UtcNow,
                null,
                _secretProtector.Protect(rawKey)));
            // 会话内缓存用于避免重复解密；重启后从 DPAPI 密文按需恢复。
            _rawKeysById[keyId] = rawKey;
            await AfterSaveAsync();

            // TextBlock 展示（ContentDialog 内只读 TextBox 有 Text 渲染 bug）。
            var keyText = new TextBlock { Text = rawKey, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas"), FontSize = 13 };
            var copyButton = new Button { Content = "一键复制", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            copyButton.Click += (_, _) =>
            {
                try
                {
                    var package = new DataPackage();
                    package.SetText(rawKey);
                    Clipboard.SetContent(package);
                    copyButton.Content = "已复制 ✓";
                }
                catch (Exception)
                {
                    copyButton.Content = "无法访问剪贴板";
                }
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "请立即保存 Local API Key",
                PrimaryButtonText = "我已保存",
                DefaultButton = ContentDialogButton.Primary,
                Content = new ScrollViewer { MaxHeight = 520, Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        nameBox,
                        new TextBlock { Text = "Key 已加密保存在本机，之后可随时在列表中查看或复制。请勿分享给他人。", TextWrapping = TextWrapping.Wrap },
                        keyText,
                        copyButton
                    }
                } }
            };
            var selectOnceDone = false;
            var dialogClosed = false;
            Windows.Foundation.TypedEventHandler<ContentDialog, ContentDialogOpenedEventArgs> onOpened = (_, _) =>
            {
                dialog.DispatcherQueue.TryEnqueue(() =>
                {
                    if (dialogClosed || selectOnceDone) return;
                    selectOnceDone = true;
                    nameBox.Focus(FocusState.Programmatic);
                    nameBox.SelectAll();
                });
            };
            dialog.Opened += onOpened;
            ContentDialogResult result;
            try
            {
                result = await GatewayDialog.ShowAsync(dialog);
            }
            finally
            {
                dialogClosed = true;
                dialog.Opened -= onOpened;
            }
            if (result == ContentDialogResult.Primary)
            {
                var finalName = nameBox.Text.Trim();
                if (finalName.Length > 0 && !string.Equals(finalName, "Desktop Key", StringComparison.Ordinal))
                {
                    // 名称变更时更新（Key 明文/哈希不变）。
                    var snapshot = await _repository.LoadAsync();
                    var stored = snapshot.LocalApiKeys.FirstOrDefault(item => item.Id == keyId);
                    if (stored is not null)
                    {
                        await _repository.UpsertLocalApiKeyAsync(stored with { Name = finalName });
                        await AfterSaveAsync();
                    }
                }
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能生成 Local API Key", "请检查本机数据目录后重试。", exception);
        }
    }, nameof(GenerateLocalApiKeyButton_Click), ShowAsyncEventFailure);

    private void ApiKeyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        // Key 卡片右侧开关（v0.8.2：原「停用/启用」按钮移除）。Tag 绑定卡片自身。
        if (sender is not ToggleSwitch toggle || toggle.Tag is not LocalApiKeyCard cardAtEvent)
        {
            return;
        }

        var enabledAtEvent = toggle.IsOn;
        // 延迟到下一帧（v0.8.5）：容器回收/重建时 Tag 可能尚未切换到新数据源；
        // ReferenceEquals 失败（绑定切换）跳过写库。
        DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (toggle.Tag is not LocalApiKeyCard card || !ReferenceEquals(card, cardAtEvent))
            {
                return;
            }

            var enabled = toggle.IsOn;
            // 幂等保护：初始化/容器回收绑定（Tag 与 IsOn 同源）时状态一致，跳过写库。
            if (card.Source.Enabled == enabled)
            {
                card.ApplyEnabled(enabled);
                return;
            }

            var key = card.Source;
            try
            {
                // 只写库 + 同步内存快照 + 更新卡片视觉 + 热重载信号，不在此全量重建集合（陷阱 12）。
                await _repository.UpsertLocalApiKeyAsync(key with { Enabled = enabled });
                if (_snapshot is not null)
                {
                    _snapshot = _snapshot with
                    {
                        LocalApiKeys = _snapshot.LocalApiKeys
                            .Select(item => item.Id == key.Id ? item with { Enabled = enabled } : item)
                            .ToArray()
                    };
                }

                card.ApplyEnabled(enabled);
            }
            catch (Exception exception)
            {
                // 失败回拨开关；先摘除 Tag 让 Toggled 处理器早退，避免回拨重入。
                toggle.Tag = null;
                toggle.IsOn = !enabled;
                toggle.Tag = card;
                await ShowMessageAsync("未能更新 Key 状态", "状态未保存，请重试。", exception);
            }

        }, "MainPage.ApiKeyEnabledToggle", ShowAsyncEventFailure));
    }

    private void ApiKeyDelete_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (((Button)sender).Tag is not StoredLocalApiKey key)
        {
            return;
        }

        if (!await ConfirmDeleteAsync($"删除 API Key“{key.Name}”？", "使用此 Key 的客户端将立即无法访问网关。"))
        {
            return;
        }

        try
        {
            await _repository.DeleteLocalApiKeyAsync(key.Id);
            _rawKeysById.Remove(key.Id);
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能删除 Key", "删除未完成，请重试。", exception);
        }
    }, nameof(ApiKeyDelete_Click), ShowAsyncEventFailure);

    private void ApiKeyRename_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (((Button)sender).Tag is not StoredLocalApiKey key)
        {
            return;
        }

        var nameBox = new TextBox { Text = key.Name, Header = "Key 名称", MaxLength = 64 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "重命名 API Key",
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = "只修改显示名称，不会影响 Key 本身。", Opacity = 0.68, TextWrapping = TextWrapping.Wrap }, nameBox } }
        };

        if (await GatewayDialog.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var newName = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            await ShowMessageAsync("请检查输入", "Key 名称不能为空。", null);
            return;
        }

        try
        {
            await _repository.UpsertLocalApiKeyAsync(key with { Name = newName });
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能重命名 Key", "名称未保存，请重试。", exception);
        }
    }, nameof(ApiKeyRename_Click), ShowAsyncEventFailure);

    private bool TryGetRawLocalApiKey(StoredLocalApiKey key, out string rawKey)
    {
        if (_rawKeysById.TryGetValue(key.Id, out rawKey!))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(key.ProtectedRawKey))
        {
            rawKey = string.Empty;
            return false;
        }

        try
        {
            rawKey = _secretProtector.Unprotect(key.ProtectedRawKey);
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                rawKey = string.Empty;
                return false;
            }

            _rawKeysById[key.Id] = rawKey;
            return true;
        }
        catch (CryptographicException)
        {
            rawKey = string.Empty;
            return false;
        }
        catch (FormatException)
        {
            rawKey = string.Empty;
            return false;
        }
    }

    private void ApiKeyShow_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (((Button)sender).Tag is not StoredLocalApiKey key)
        {
            return;
        }

        if (!TryGetRawLocalApiKey(key, out var rawKey))
        {
            await ShowMessageAsync("无法显示 Key",
                "无法读取该 Key（可能是旧版创建或加密已失效）。请重新生成一个 Key。", null);
            return;
        }

        var keyText = new TextBlock { Text = rawKey, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas"), FontSize = 13 };
        var copyButton = new Button { Content = "一键复制", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        copyButton.Click += (_, _) =>
        {
            try
            {
                var package = new DataPackage();
                package.SetText(rawKey);
                Clipboard.SetContent(package);
                copyButton.Content = "已复制 ✓";
            }
            catch (Exception)
            {
                copyButton.Content = "无法访问剪贴板";
            }
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Local API Key：{key.Name}",
            PrimaryButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { MaxHeight = 520, Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Key 已加密保存在本机，仅在查看或复制时临时读取。", Opacity = 0.68, TextWrapping = TextWrapping.Wrap },
                    keyText,
                    copyButton
                }
            } }
        };
        await GatewayDialog.ShowAsync(dialog);
    }, nameof(ApiKeyShow_Click), ShowAsyncEventFailure);

    private void ApiKeyCopy_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (((Button)sender).Tag is not StoredLocalApiKey key)
        {
            return;
        }

        if (!TryGetRawLocalApiKey(key, out var rawKey))
        {
            await ShowMessageAsync("无法复制 Key",
                "无法读取该 Key（可能是旧版创建或加密已失效）。请重新生成一个 Key。", null);
            return;
        }

        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(rawKey);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            if (sender is Button button)
            {
                button.Content = "已复制 ✓";
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("复制失败", "剪贴板暂时不可用。", exception);
        }
    }, nameof(ApiKeyCopy_Click), ShowAsyncEventFailure);

    // ---------- 设置 ----------

    private async Task RefreshCodexOAuthStatusAsync()
    {
        await PopulateCodexOAuthSettingsFieldsAsync();
        try
        {
            if (await TryRefreshCodexOAuthRuntimeStatusAsync())
            {
                return;
            }

            var settings = await LoadCodexOAuthSettingsAsync();
            var oauthReady = IsHttpsEndpoint(settings.AuthorizationEndpoint) &&
                              IsHttpsEndpoint(settings.TokenEndpoint) &&
                              !string.IsNullOrWhiteSpace(settings.ClientId);
            var profileReady = IsHttpsEndpoint(settings.ResponsesEndpoint) &&
                               !string.IsNullOrWhiteSpace(settings.Originator) &&
                               !string.IsNullOrWhiteSpace(settings.UserAgent);

            CodexOAuthStatusText.Text = oauthReady && profileReady
                ? (IsHttpsEndpoint(settings.DeviceAuthorizationEndpoint)
                    ? "已就绪：一键浏览器登录会自动完成 OpenAI 授权，设备码可作备用。"
                    : "已就绪：一键浏览器登录会自动完成 OpenAI 授权；设备码备用方式未配置。")
                : "OAuth 登录参数尚未加载，请重启网关后重试。";
            if (settings.HasClientSecret && !settings.ClientSecretUsable)
            {
                CodexOAuthStatusText.Text += " 已保存的 client_secret 无法在本机解密，请重新保存。";
            }
        }
        catch (Exception exception)
        {
            CodexOAuthStatusText.Text = "OAuth 配置状态暂时无法读取：" + exception.Message;
        }
    }

    private async Task<bool> TryRefreshCodexOAuthRuntimeStatusAsync()
    {
        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            return false;
        }

        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                GatewayHost.BuildListenUrl(app.GatewayPort) + "/admin/oauth/codex/configuration");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
            using var response = await SharedHttpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = document.RootElement;
            var oauthConfigured = ReadJsonBoolean(root, "oauthClientConfigured");
            var deviceConfigured = ReadJsonBoolean(root, "deviceCodeConfigured");
            var identityConfigured = ReadJsonBoolean(root, "identityConfigured");
            var responsesConfigured = ReadJsonBoolean(root, "responsesConfigured");
            var clientSecretConfigured = ReadJsonBoolean(root, "clientSecretConfigured");
            CodexOAuthStatusText.Text = BuildCodexOAuthStatusText(
                oauthConfigured,
                deviceConfigured,
                identityConfigured,
                responsesConfigured,
                clientSecretConfigured,
                runtimeLoaded: true);
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException)
        {
            // The local gateway may be restarting or still waiting for its reload
            // watcher. Fall back to the persisted UI view instead of showing a
            // transient network error as a configuration failure.
            return false;
        }
    }

    private static bool ReadJsonBoolean(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static string BuildCodexOAuthStatusText(
        bool oauthConfigured,
        bool deviceConfigured,
        bool identityConfigured,
        bool responsesConfigured,
        bool clientSecretConfigured,
        bool runtimeLoaded)
    {
        var prefix = runtimeLoaded ? "已生效：" : string.Empty;
        if (!oauthConfigured)
        {
            return prefix + "OAuth 登录参数尚未加载。";
        }

        if (!identityConfigured || !responsesConfigured)
        {
            var missing = new List<string>();
            if (!identityConfigured) missing.Add("账号身份解析");
            if (!responsesConfigured) missing.Add("Responses 地址和协议参数");
            var detail = prefix + "配置不完整，缺少：" + string.Join("、", missing) + "。";
            if (!deviceConfigured)
            {
                detail += "设备码仅作为备用登录方式，可稍后补充。";
            }

            return detail;
        }

        return prefix + "浏览器登录、账号识别与 Responses 均已就绪" +
               (deviceConfigured ? "，备用设备码已启用" : "，未配置备用设备码") +
               (clientSecretConfigured ? "（client_secret 已加密保存）。" : "。");
    }

    private async Task PopulateCodexOAuthSettingsFieldsAsync()
    {
        if (CodexOAuthUseBuiltInDefaultsBox is null)
        {
            return;
        }

        try
        {
            var settings = await LoadCodexOAuthSettingsAsync();
            CodexOAuthUseBuiltInDefaultsBox.IsChecked = settings.UseBuiltInDefaults;
            CodexOAuthAuthorizationEndpointBox.Text = settings.AuthorizationEndpoint ?? string.Empty;
            CodexOAuthTokenEndpointBox.Text = settings.TokenEndpoint ?? string.Empty;
            CodexOAuthUserInfoEndpointBox.Text = settings.UserInfoEndpoint ?? string.Empty;
            CodexOAuthDeviceAuthorizationEndpointBox.Text = settings.DeviceAuthorizationEndpoint ?? string.Empty;
            CodexOAuthClientIdBox.Text = settings.ClientId ?? string.Empty;
            CodexOAuthClientSecretBox.Password = string.Empty;
            CodexOAuthClientSecretBox.PlaceholderText = settings.HasClientSecret ? "留空表示保留已保存值" : "如供应商要求则输入";
            CodexOAuthClearClientSecretBox.IsEnabled = settings.HasClientSecret;
            CodexOAuthClearClientSecretBox.IsChecked = false;
            CodexOAuthScopeBox.Text = settings.Scope ?? CodexOAuthDefaults.Scope;
            CodexOAuthResponsesEndpointBox.Text = settings.ResponsesEndpoint ?? string.Empty;
            CodexOAuthOriginatorBox.Text = settings.Originator ?? CodexOAuthDefaults.Originator;
            CodexOAuthUserAgentBox.Text = settings.UserAgent ?? CodexOAuthDefaults.UserAgent;
            CodexOAuthRevisionBox.Text = settings.ProtocolRevision ?? "1";
            CodexOAuthProfileIdBox.Text = settings.ProtocolProfileId ?? "codex-account-v1";
        }
        catch
        {
            // Ignore background load failures for form fields
        }
    }

    private void CodexOAuthSaveButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var authorizationEndpoint = CodexOAuthAuthorizationEndpointBox.Text.Trim();
        var tokenEndpoint = CodexOAuthTokenEndpointBox.Text.Trim();
        var userInfoEndpoint = CodexOAuthUserInfoEndpointBox.Text.Trim();
        var deviceAuthorizationEndpoint = CodexOAuthDeviceAuthorizationEndpointBox.Text.Trim();
        var clientId = CodexOAuthClientIdBox.Text.Trim();
        var scope = CodexOAuthScopeBox.Text.Trim();
        var responsesEndpoint = CodexOAuthResponsesEndpointBox.Text.Trim();
        var originator = CodexOAuthOriginatorBox.Text.Trim();
        var userAgent = CodexOAuthUserAgentBox.Text.Trim();
        var revision = CodexOAuthRevisionBox.Text.Trim();
        var profileId = CodexOAuthProfileIdBox.Text.Trim();
        var useBuiltInDefaults = CodexOAuthUseBuiltInDefaultsBox.IsChecked == true;
        var validationErrors = new List<string>();

        if (!useBuiltInDefaults)
        {
            AddHttpsValidationError(validationErrors, authorizationEndpoint, "Authorization endpoint");
            AddHttpsValidationError(validationErrors, tokenEndpoint, "Token endpoint");
            AddHttpsValidationError(validationErrors, userInfoEndpoint, "User-info endpoint");
            if (!string.IsNullOrWhiteSpace(deviceAuthorizationEndpoint))
            {
                AddHttpsValidationError(validationErrors, deviceAuthorizationEndpoint, "Device authorization endpoint");
            }
            AddHttpsValidationError(validationErrors, responsesEndpoint, "Codex Responses endpoint");
            if (string.IsNullOrWhiteSpace(clientId)) validationErrors.Add("client_id 不能为空。");
            if (string.IsNullOrWhiteSpace(originator)) validationErrors.Add("originator 不能为空。");
            if (string.IsNullOrWhiteSpace(userAgent)) validationErrors.Add("User-Agent 不能为空。");
            if (!int.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var revisionNumber) || revisionNumber < 1)
            {
                validationErrors.Add("Protocol revision 必须是大于等于 1 的整数。");
            }
        }

        if (validationErrors.Count > 0)
        {
            await ShowMessageAsync("请检查 OAuth 配置", string.Join("\n", validationErrors), null);
            return;
        }

        try
        {
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UseBuiltInDefaults, useBuiltInDefaults ? "true" : "false");
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.AuthorizationEndpoint, authorizationEndpoint);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.TokenEndpoint, tokenEndpoint);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientId, clientId);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UserInfoEndpoint, userInfoEndpoint);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.DeviceAuthorizationEndpoint, deviceAuthorizationEndpoint);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.Scope, string.IsNullOrWhiteSpace(scope) ? CodexOAuthDefaults.Scope : scope);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ResponsesEndpoint, responsesEndpoint);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.Originator, originator);
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UserAgent, userAgent);
            await _repository.SetAppSettingAsync(
                CodexOAuthSettingKeys.ProtocolRevision,
                useBuiltInDefaults || !int.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var revisionNumber)
                    ? CodexOAuthDefaults.ProtocolRevision.ToString(CultureInfo.InvariantCulture)
                    : revisionNumber.ToString(CultureInfo.InvariantCulture));
            await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ProtocolProfileId, string.IsNullOrWhiteSpace(profileId) ? "codex-account-v1" : profileId);

            if (CodexOAuthClearClientSecretBox.IsChecked == true)
            {
                await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientSecret, string.Empty);
            }
            else if (!string.IsNullOrWhiteSpace(CodexOAuthClientSecretBox.Password))
            {
                await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientSecret, _secretProtector.Protect(CodexOAuthClientSecretBox.Password));
            }

            await AfterSaveAsync();
            await RefreshCodexOAuthStatusAsync();
            await ShowMessageAsync("OAuth 配置已保存", "OpenAI OAuth 高级配置已保存并自动生效。", null);
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("未能保存 OAuth 配置", "配置未保存。请检查本机数据目录和系统加密权限后重试。", exception);
        }
    }, nameof(CodexOAuthSaveButton_Click), ShowAsyncEventFailure);

    private void CodexOAuthResetButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await PopulateCodexOAuthSettingsFieldsAsync();
        await ShowMessageAsync("已还原配置", "已恢复为上次保存的配置。", null);
    }, nameof(CodexOAuthResetButton_Click), ShowAsyncEventFailure);

    private async Task<CodexOAuthSettingsForm> LoadCodexOAuthSettingsAsync()
    {
        var protectedClientSecret = await _repository.GetAppSettingAsync(CodexOAuthSettingKeys.ClientSecret);
        var hasClientSecret = !string.IsNullOrWhiteSpace(protectedClientSecret);
        var clientSecretUsable = false;
        if (hasClientSecret)
        {
            try
            {
                clientSecretUsable = !string.IsNullOrEmpty(_secretProtector.Unprotect(protectedClientSecret!));
            }
            catch
            {
                clientSecretUsable = false;
            }
        }

        return new CodexOAuthSettingsForm(
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.AuthorizationEndpoint, CodexOAuthDefaults.AuthorizationEndpoint.ToString()),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.TokenEndpoint, CodexOAuthDefaults.TokenEndpoint.ToString()),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.ClientId, CodexOAuthDefaults.ClientId),
            await _repository.GetAppSettingAsync(CodexOAuthSettingKeys.UserInfoEndpoint),
            await _repository.GetAppSettingAsync(CodexOAuthSettingKeys.DeviceAuthorizationEndpoint),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.Scope, CodexOAuthDefaults.Scope),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.ResponsesEndpoint, CodexOAuthDefaults.ResponsesEndpoint.ToString()),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.Originator, CodexOAuthDefaults.Originator),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.UserAgent, CodexOAuthDefaults.UserAgent),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.ProtocolRevision, CodexOAuthDefaults.ProtocolRevision.ToString(CultureInfo.InvariantCulture)),
            await ReadCodexSettingOrDefaultAsync(CodexOAuthSettingKeys.ProtocolProfileId, CodexOAuthDefaults.ProtocolProfileId),
            await ReadCodexBuiltInDefaultsAsync(),
            hasClientSecret,
            clientSecretUsable);
    }

    private async Task<bool> ReadCodexBuiltInDefaultsAsync()
    {
        var value = await _repository.GetAppSettingAsync(CodexOAuthSettingKeys.UseBuiltInDefaults);
        return !bool.TryParse(value, out var parsed) || parsed;
    }

    private async Task<string> ReadCodexSettingOrDefaultAsync(string key, string defaultValue)
        => await _repository.GetAppSettingAsync(key).ConfigureAwait(true) ?? defaultValue;

    private static void AddHttpsValidationError(ICollection<string> errors, string value, string label)
    {
        if (!IsHttpsEndpoint(value))
        {
            errors.Add($"{label} 必须是 HTTPS 绝对 URI。");
        }
    }

    private static bool IsHttpsEndpoint(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
           string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private void DetailedLoggingSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingDetailedLogging)
        {
            return;
        }

        try
        {
            // 开关持久化到 app_settings，运行中的网关热重载后立即生效。
            await _repository.SetAppSettingAsync("DetailedRequestLogging", DetailedLoggingSwitch.IsOn ? "true" : "false");
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("保存失败", "无法保存详细请求记录设置，请重试。", exception);
        }
    }, nameof(DetailedLoggingSwitch_Toggled), ShowAsyncEventFailure);

    private void ElementMarkerSettingsControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ElementMarkerSettingsControl control && Application.Current is App app)
            control.Connect(app.ElementMarkerPreferences);
    }

    private void AppearanceSettingsControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is AppearanceSettingsControl control && Application.Current is App app)
        {
            control.Connect(app.MainWindowBackgroundPreferences, app.MainWindowBackgroundImageStore);
            control.SetHostVisible(SettingsCategoryRules.IsAppearancePreviewVisible(_mainWindowVisible, _currentSectionTag, _settingsCategory));
        }
    }

    private void TypographySettingsControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TypographySettingsControl control && Application.Current is App app)
            control.Connect(app.UiTypographyPreferences);
    }

    private readonly HashSet<Border> _materialCards = new();

    private void MaterialCard_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is Border card) TrackContentCard(card, true);
    }

    private void MaterialCard_Unloaded(object sender, RoutedEventArgs args)
    {
        if (sender is Border card) TrackContentCard(card, false);
    }

    private void TrackContentCard(Border card, bool active)
    {
        if (!active)
        {
            if (!_materialCards.Remove(card)) return;
            MaterialSurface.Restore(card);
            return;
        }
        if (!_materialCards.Add(card)) return;
        if (_latestWindowAppearanceState is { } state) ApplyCardMaterial(card, state);
    }

    private void ApplyCardMaterial(Border card, MainWindowBackgroundRenderState state)
    {
        var floating = ContentCard.GetIsFloatingSurface(card);
        MaterialSurface.Apply(card, state, floating: floating,
            preserveBoundBorder: card.Name == "ProviderModelCardSurface",
            liquidGlassOnly: ContentCard.GetIsLiquidGlassOnly(card));
        if (floating) LiquidGlassSurface.SetLensSource(card, _lensSource);
    }

    private void QuotaReferenceView_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is OAuthQuotaReferenceView view && _latestWindowAppearanceState is { } state)
            view.ApplyAppearanceState(state);
    }

    private void ApplyPageMaterials(MainWindowBackgroundRenderState state)
    {
        ApplyFrostedHintContrast(state);
        MaterialSurface.Apply(McpStatusToastSurface, state);
        LiquidGlassSurface.SetLensSource(McpStatusToastSurface, _lensSource);
        MaterialSurface.Apply(WebDavSyncStatusToastSurface, state, floating: true);
        LiquidGlassSurface.SetLensSource(WebDavSyncStatusToastSurface, _lensSource);
        MaterialSurface.Apply(GatewayStatusToastSurface, state);
        LiquidGlassSurface.SetLensSource(GatewayStatusToastSurface, _lensSource);
        MaterialSurface.Apply(HomeFloatingActionBar, state);
        LiquidGlassSurface.SetLensSource(HomeFloatingActionBar, _lensSource);
        AntigravityQuotaReferenceView?.ApplyAppearanceState(state);
        foreach (var card in _materialCards)
            ApplyCardMaterial(card, state);
    }

    private const double NormalFrostedHintOpacity = 0.68;

    public static readonly DependencyProperty FrostedHintOpacityProperty = DependencyProperty.Register(
        nameof(FrostedHintOpacity), typeof(double), typeof(MainPage), new PropertyMetadata(NormalFrostedHintOpacity));

    public double FrostedHintOpacity => (double)GetValue(FrostedHintOpacityProperty);

    private void ApplyFrostedHintContrast(MainWindowBackgroundRenderState state)
    {
        // The named hints are in x:Load sections. Publish the value without touching
        // those controls; OneWay bindings pick it up when their sections materialize.
        var opacity = MainWindowBackgroundPolicy.ResolveFrostedHintOpacity(
            state, ActualTheme == ElementTheme.Light, NormalFrostedHintOpacity);
        SetValue(FrostedHintOpacityProperty, opacity);
    }

    private MainWindowBackgroundRenderState? _latestWindowAppearanceState;

    private FrameworkElement? _lensSource;

    internal void ApplyWindowAppearanceState(MainWindowBackgroundRenderState state, FrameworkElement? lensSource)
    {
        _lensSource = lensSource;
        _latestWindowAppearanceState = state;
        if (RootNavView is null)
            return;

        ApplyPageMaterials(state);
        if (state.UseTransparentContentBackdrop)
        {
            RootNavView.Resources["NavigationViewContentBackground"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            if (FindVisualDescendantByName(RootNavView, "ContentGrid") is Grid contentGrid)
            {
                contentGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
        }
        else
        {
            RootNavView.Resources.Remove("NavigationViewContentBackground");
            if (FindVisualDescendantByName(RootNavView, "ContentGrid") is Grid contentGrid)
            {
                if (Application.Current?.Resources.TryGetValue("NavigationViewContentBackground", out var raw) == true &&
                    raw is Brush themeBrush)
                {
                    contentGrid.Background = themeBrush;
                }
                else
                {
                    contentGrid.ClearValue(Panel.BackgroundProperty);
                }
            }
        }
    }

    private static FrameworkElement? FindVisualDescendantByName(DependencyObject root, string name)
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && string.Equals(element.Name, name, StringComparison.Ordinal))
                return element;

            var nested = FindVisualDescendantByName(child, name);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private void UpdateAppearancePreviewHostVisibility()
    {
        if (SettingsSectionState.IsLoaded && AppearanceSettingsPanel is not null)
        {
            AppearanceSettingsPanel.SetHostVisible(SettingsCategoryRules.IsAppearancePreviewVisible(_mainWindowVisible, _currentSectionTag, _settingsCategory));
        }
    }

    private void CloseToTraySwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingWindowSettings)
        {
            return;
        }

        try
        {
            await _repository.SetAppSettingAsync("CloseToTray", CloseToTraySwitch.IsOn ? "true" : "false");
            App.CloseToTrayEnabled = CloseToTraySwitch.IsOn;
            await AfterSaveAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("保存失败", "无法保存托盘最小化设置，请重试。", exception);
        }
    }, nameof(CloseToTraySwitch_Toggled), ShowAsyncEventFailure);

    private void AutoStartSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingWindowSettings)
        {
            return;
        }

        try
        {
            var requested = AutoStartSwitch.IsOn;
            var previous = !requested;
            var silent = AutoStartSilentSwitch.IsOn;
            AutoStartSilentSwitch.IsEnabled = requested;
            if (!App.SetAutoStart(requested, silent))
            {
                _updatingWindowSettings = true;
                AutoStartSwitch.IsOn = previous;
                AutoStartSilentSwitch.IsEnabled = previous;
                _updatingWindowSettings = false;
                await ShowMessageAsync("未能保存设置", "无法设置开机自启动，请检查当前用户权限后重试。", null);
                return;
            }

            try
            {
                await _repository.SetAppSettingAsync("AutoStart", requested ? "true" : "false");
            }
            catch
            {
                // Keep the registry and the persisted UI setting consistent if the database write fails.
                App.SetAutoStart(previous, silent);
                throw;
            }
        }
        catch (Exception exception)
        {
            _updatingWindowSettings = true;
            AutoStartSwitch.IsOn = !AutoStartSwitch.IsOn;
            AutoStartSilentSwitch.IsEnabled = AutoStartSwitch.IsOn;
            _updatingWindowSettings = false;
            await ShowMessageAsync("保存失败", "无法保存开机自启动设置，请重试。", exception);
        }
    }, nameof(AutoStartSwitch_Toggled), ShowAsyncEventFailure);

    private void AutoStartSilentSwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingWindowSettings)
        {
            return;
        }

        try
        {
            var requested = AutoStartSilentSwitch.IsOn;
            var previous = !requested;
            if (AutoStartSwitch.IsOn)
            {
                if (!App.SetAutoStart(true, requested))
                {
                    _updatingWindowSettings = true;
                    AutoStartSilentSwitch.IsOn = previous;
                    _updatingWindowSettings = false;
                    await ShowMessageAsync("未能保存设置", "无法设置开机自启动，请检查当前用户权限后重试。", null);
                    return;
                }
            }

            try
            {
                await _repository.SetAppSettingAsync("AutoStartSilent", requested ? "true" : "false");
            }
            catch
            {
                if (AutoStartSwitch.IsOn)
                {
                    App.SetAutoStart(true, previous);
                }
                throw;
            }
        }
        catch (Exception exception)
        {
            _updatingWindowSettings = true;
            AutoStartSilentSwitch.IsOn = !AutoStartSilentSwitch.IsOn;
            _updatingWindowSettings = false;
            await ShowMessageAsync("保存失败", "无法保存开机静默启动设置，请重试。", exception);
        }
    }, nameof(AutoStartSilentSwitch_Toggled), ShowAsyncEventFailure);

    private void SidebarOpenAiQuotaVisibilitySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { IsLoaded: true } toggle)
            _ = UiAsyncEventGuard.RunSafeAsync(
                () => QueueSidebarQuotaVisibilitySaveAsync(new(OpenAi: toggle.IsOn)),
                nameof(SidebarOpenAiQuotaVisibilitySwitch_Toggled), ShowAsyncEventFailure);
    }

    private void SidebarGoogleQuotaVisibilitySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { IsLoaded: true } toggle)
            _ = UiAsyncEventGuard.RunSafeAsync(
                () => QueueSidebarQuotaVisibilitySaveAsync(new(Google: toggle.IsOn)),
                nameof(SidebarGoogleQuotaVisibilitySwitch_Toggled), ShowAsyncEventFailure);
    }

    private async Task QueueSidebarQuotaVisibilitySaveAsync(SidebarQuotaVisibilityEdits edit)
    {
        if (_applyingSidebarQuotaVisibilityControls || !SettingsSectionState.IsLoaded) return;

        _sidebarQuotaVisibilityRevision++;
        _pendingSidebarQuotaVisibility = _pendingSidebarQuotaVisibility.Then(edit);
        if (_sidebarQuotaVisibilitySaveRunning) return;
        _sidebarQuotaVisibilitySaveRunning = true;
        Exception? lastFailure = null;
        try
        {
            await _sidebarQuotaVisibilityLock.WaitAsync();
            try
            {
                while (_pendingSidebarQuotaVisibility.HasChanges)
                {
                    var requested = _pendingSidebarQuotaVisibility;
                    _pendingSidebarQuotaVisibility = default;
                    try
                    {
                        var previous = _lastSavedSidebarQuotaVisibility ??= await ReadSidebarQuotaVisibilityAsync();
                        await _repository.SetAppSettingsAsync(requested.ToStoredChanges());
                        var saved = requested.ApplyTo(previous);
                        _lastSavedSidebarQuotaVisibility = saved;
                        // Preserve clicks that arrived during the write, even if the first load was pending.
                        ApplySidebarQuotaVisibilityControls(_pendingSidebarQuotaVisibility.ApplyTo(saved));
                        RefreshOpenSidebarQuotaVisibility(saved);
                    }
                    catch (Exception exception)
                    {
                        lastFailure = exception;
                        if (_lastSavedSidebarQuotaVisibility is { } saved)
                            ApplySidebarQuotaVisibilityControls(_pendingSidebarQuotaVisibility.ApplyTo(saved));
                    }
                }
            }
            finally { _sidebarQuotaVisibilityLock.Release(); }
        }
        finally { _sidebarQuotaVisibilitySaveRunning = false; }

        if (lastFailure is not null)
            await ShowMessageAsync("未能保存部分设置", "请核对侧栏额度开关并重试未保存的更改。", lastFailure);
    }

    private void SidebarPresetCompact_Click(object sender, RoutedEventArgs e)
    {
        SidebarWidthBox.Value = 380;
        SidebarHeightBox.Value = 600;
        _ = ApplySidebarDimensionsAsync(380, 600);
    }

    private void SidebarPresetStandard_Click(object sender, RoutedEventArgs e)
    {
        SidebarWidthBox.Value = 520;
        SidebarHeightBox.Value = 760;
        _ = ApplySidebarDimensionsAsync(520, 760);
    }

    private void SidebarPresetExtended_Click(object sender, RoutedEventArgs e)
    {
        SidebarWidthBox.Value = 680;
        SidebarHeightBox.Value = 820;
        _ = ApplySidebarDimensionsAsync(680, 820);
    }

    private void SidebarSizeSettingsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.PreviousSize.Width == e.NewSize.Width) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (SidebarSizeSettingsPanel is not { } panel) return;
            var orientation = panel.ActualWidth < 440 ? Orientation.Vertical : Orientation.Horizontal;
            SidebarPresetsPanel.Orientation = orientation;
            SidebarDimensionsPanel.Orientation = orientation;
            SidebarMinimumWidthPanel.Orientation = orientation;
        });
    }

    private int _savedSidebarMinimumWidthDip = SidebarWindowLayout.MinimumWidthDip;

    private async Task LoadSidebarMinimumWidthAsync()
    {
        var stored = await _repository.GetAppSettingAsync(SidebarWindowLayout.MinimumWidthSettingKey);
        if (!ApplySidebarMinimumWidthButton.IsEnabled) return;

        _savedSidebarMinimumWidthDip = SidebarWindowLayout.ParseMinimumWidth(stored);
        SidebarMinimumWidthBox.Value = _savedSidebarMinimumWidthDip;
    }

    private void ApplySidebarMinimumWidthButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (!ApplySidebarMinimumWidthButton.IsEnabled) return;
        if (!double.IsFinite(SidebarMinimumWidthBox.Value))
        {
            SidebarMinimumWidthBox.Value = _savedSidebarMinimumWidthDip;
            return;
        }

        var minimumWidth = SidebarWindowLayout.NormalizeMinimumWidth(SidebarMinimumWidthBox.Value);
        ApplySidebarMinimumWidthButton.IsEnabled = false;
        SidebarMinimumWidthBox.IsEnabled = false;
        try
        {
            try
            {
                await _repository.SetAppSettingAsync(
                    SidebarWindowLayout.MinimumWidthSettingKey,
                    minimumWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception exception)
            {
                SidebarMinimumWidthBox.Value = _savedSidebarMinimumWidthDip;
                await ShowMessageAsync("侧边栏最小宽度保存失败", exception.Message, exception);
                return;
            }

            _savedSidebarMinimumWidthDip = minimumWidth;
            SidebarMinimumWidthBox.Value = minimumWidth;
            try
            {
                if (Application.Current is App app) await app.ApplySidebarMinimumWidthAsync(minimumWidth);
            }
            catch (Exception exception)
            {
                await ShowMessageAsync("最小宽度已保存", "当前侧边栏未能更新，请重新打开侧边栏或重试。", exception);
                return;
            }

            await ShowMessageAsync("最小宽度已保存", $"侧边栏最小宽度设为 {minimumWidth} DIP。", null);
        }
        finally
        {
            SidebarMinimumWidthBox.IsEnabled = true;
            ApplySidebarMinimumWidthButton.IsEnabled = true;
        }
    }, nameof(ApplySidebarMinimumWidthButton_Click), ShowAsyncEventFailure);

    private void ApplySidebarSizeButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var w = (int)Math.Clamp(Math.Round(SidebarWidthBox.Value), SidebarWindowLayout.MinimumWidthDip, SidebarWindowLayout.MaximumWidthDip);
        var h = (int)Math.Clamp(Math.Round(SidebarHeightBox.Value), SidebarWindowLayout.MinimumHeightDip, SidebarWindowLayout.MaximumHeightDip);
        var applied = await ApplySidebarDimensionsAsync(w, h);
        if (applied)
            await ShowMessageAsync("已应用尺寸", "外置侧边栏尺寸已保存，宽度以最小宽度和屏幕可用范围为准。", null);
    }, nameof(ApplySidebarSizeButton_Click), ShowAsyncEventFailure);

    private async Task<bool> ApplySidebarDimensionsAsync(int width, int height)
    {
        try
        {
            var existingJson = await _repository.GetAppSettingAsync("Inspiration.WindowBounds");
            if (Application.Current is App app)
            {
                var result = await app.TryResizeInspirationWindowAsync(width, height, existingJson);
                if (result == SidebarResizeResult.Locked)
                    return false;
                if (result == SidebarResizeResult.Applied)
                    return true;
            }
            var existingBounds = SidebarWindowLayout.ParseBounds(existingJson);
            var savedScale = existingBounds?.DpiScale;
            var scale = savedScale is { } value && double.IsFinite(value) && value > 0
                ? value
                : XamlRoot?.RasterizationScale ?? 1.0;
            var (physicalWidth, physicalHeight) = SidebarWindowLayout.ScaleAndClampSize(width, height, scale);
            var bounds = existingBounds is null
                ? new SidebarWindowBounds
                {
                    X = 100,
                    Y = 100,
                    Width = physicalWidth,
                    Height = physicalHeight,
                    DpiScale = scale
                }
                : existingBounds with
            {
                Width = physicalWidth,
                Height = physicalHeight,
                DpiScale = scale
            };
            await _repository.SetAppSettingAsync(
                "Inspiration.WindowBounds",
                SidebarWindowLayout.SerializeBounds(bounds));
            return true;
        }
        catch (Exception exception)
        {
            await ShowMessageAsync("侧边栏尺寸保存失败", exception.Message, exception);
            return false;
        }
    }

    private async Task LoadMicrosoftToDoSettingsAsync()
    {
        if (Application.Current is not App app) return;
        try
        {
            MicrosoftToDoCustomClientIdBox.Text = await app.MicrosoftToDoAccount.GetCustomClientIdAsync() ?? string.Empty;
            var activeClientId = await app.MicrosoftToDoAccount.GetClientIdAsync();
            var savedListId = await app.MicrosoftToDoAccount.GetSelectedTaskListIdAsync();
            _hasMicrosoftToDoCredentials = await app.MicrosoftToDoAccount.HasSavedCredentialsAsync();
            if (_hasMicrosoftToDoCredentials)
            {
                var usesProjectClient = string.Equals(
                    activeClientId,
                    app.MicrosoftToDoAccount.DefaultClientId,
                    StringComparison.OrdinalIgnoreCase);
                MicrosoftToDoStatusText.Text = string.IsNullOrWhiteSpace(activeClientId)
                    ? "检测到旧版登录信息，但缺少应用 ID。请在高级设置中重新登录。"
                    : usesProjectClient
                        ? string.IsNullOrWhiteSpace(savedListId)
                            ? "已连接 Microsoft To Do（项目应用）；刷新清单并选择导出目标。"
                            : "已连接 Microsoft To Do（项目应用）；刷新清单以确认导出目标仍可用。"
                        : string.IsNullOrWhiteSpace(savedListId)
                            ? "已保留旧版或自定义应用的 Microsoft 登录；刷新清单并选择导出目标。"
                            : "已保留旧版或自定义应用的登录与导出清单；刷新以确认仍可用。";
            }
            else
            {
                var hasCustomClientId = !string.IsNullOrWhiteSpace(MicrosoftToDoCustomClientIdBox.Text);
                MicrosoftToDoStatusText.Text = string.IsNullOrWhiteSpace(app.MicrosoftToDoAccount.DefaultClientId)
                    ? hasCustomClientId
                        ? "已填写自定义应用 ID，点击「使用自定义 ID 登录」即可授权。"
                        : "未内置默认应用 ID。请展开「自定义 Microsoft 应用（可选）」，填入自有应用 ID 后登录。"
                    : "未登录。点击「连接 Microsoft To Do」在浏览器完成授权，返回后刷新清单并选择导出目标。";
            }

            MicrosoftToDoListCombo.Items.Clear();
            MicrosoftToDoListCombo.PlaceholderText = string.IsNullOrWhiteSpace(savedListId)
                ? "登录并刷新后选择清单"
                : "已保存清单；点击刷新以确认名称";
            UpdateMicrosoftToDoButtons();
        }
        catch (Exception exception)
        {
            MicrosoftToDoStatusText.Text = "读取 To Do 设置失败：" + exception.Message;
        }
    }

    private void MicrosoftToDoSignInButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await StartMicrosoftToDoSignInAsync(useCustomClient: false);
    }, nameof(MicrosoftToDoSignInButton_Click), ShowAsyncEventFailure);

    private void MicrosoftToDoCustomSignInButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await StartMicrosoftToDoSignInAsync(useCustomClient: true);
    }, nameof(MicrosoftToDoCustomSignInButton_Click), ShowAsyncEventFailure);

    private void MicrosoftToDoCustomClientIdBox_TextChanged(object sender, TextChangedEventArgs e)
        => UpdateMicrosoftToDoButtons();

    private async Task StartMicrosoftToDoSignInAsync(bool useCustomClient)
    {
        if (Application.Current is not App app) return;
        var customClientId = MicrosoftToDoCustomClientIdBox.Text.Trim();
        if (useCustomClient && customClientId.Length == 0)
        {
            MicrosoftToDoStatusText.Text = "请先填写自有 Microsoft 应用 ID 再登录。";
            MicrosoftToDoCustomClientIdBox.Focus(FocusState.Programmatic);
            return;
        }

        _microsoftToDoLoginInProgress = true;
        UpdateMicrosoftToDoButtons();
        MicrosoftToDoStatusText.Text = "正在打开浏览器；请登录 Microsoft 账号，并在页面上允许连接 To Do。";
        try
        {
            if (useCustomClient)
                await app.MicrosoftToDoAccount.SignInWithCustomClientAsync(customClientId);
            else
                await app.MicrosoftToDoAccount.SignInWithDefaultClientAsync();

            _hasMicrosoftToDoCredentials = true;
            MicrosoftToDoStatusText.Text = "账号已连接，正在读取你的 To Do 清单……";
            try
            {
                await RefreshMicrosoftToDoListsAsync(app.MicrosoftToDoAccount);
            }
            catch (Exception exception)
            {
                MicrosoftToDoStatusText.Text = "账号已连接，但读取 To Do 清单失败：" + TruncateToDoError(exception.Message);
            }
        }
        catch (Exception exception)
        {
            MicrosoftToDoStatusText.Text = "Microsoft 登录未完成：" + TruncateToDoError(exception.Message);
        }
        finally
        {
            _microsoftToDoLoginInProgress = false;
            UpdateMicrosoftToDoButtons();
        }
    }

    private void UpdateMicrosoftToDoButtons()
    {
        if (MicrosoftToDoSignInButton is null || MicrosoftToDoCustomSignInButton is null)
            return;

        MicrosoftToDoSignInButton.IsEnabled = !_microsoftToDoLoginInProgress &&
                                              !string.IsNullOrWhiteSpace(MicrosoftToDoClientConfiguration.DefaultClientId);
        MicrosoftToDoCustomSignInButton.IsEnabled = !_microsoftToDoLoginInProgress &&
                                                    !string.IsNullOrWhiteSpace(MicrosoftToDoCustomClientIdBox.Text);
        MicrosoftToDoRefreshListsButton.IsEnabled = !_microsoftToDoLoginInProgress && _hasMicrosoftToDoCredentials;
        MicrosoftToDoSignOutButton.IsEnabled = !_microsoftToDoLoginInProgress && _hasMicrosoftToDoCredentials;
        if (MicrosoftToDoConnectedPanel is not null)
        {
            MicrosoftToDoConnectedPanel.Visibility = _hasMicrosoftToDoCredentials ? Visibility.Visible : Visibility.Collapsed;
            MicrosoftToDoSignInButton.Visibility = _hasMicrosoftToDoCredentials ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void MicrosoftToDoRefreshListsButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (Application.Current is not App app) return;
        if (!_hasMicrosoftToDoCredentials) return;
        MicrosoftToDoRefreshListsButton.IsEnabled = false;
        try
        {
            await RefreshMicrosoftToDoListsAsync(app.MicrosoftToDoAccount);
        }
        catch (Exception exception)
        {
            MicrosoftToDoStatusText.Text = "读取 To Do 清单失败：" + TruncateToDoError(exception.Message);
        }
        finally
        {
            MicrosoftToDoRefreshListsButton.IsEnabled = true;
        }
    }, nameof(MicrosoftToDoRefreshListsButton_Click), ShowAsyncEventFailure);

    private async Task RefreshMicrosoftToDoListsAsync(MicrosoftToDoAccountService service)
    {
        _updatingMicrosoftToDoTaskList = true;
        try
        {
            var savedListId = await service.GetSelectedTaskListIdAsync();
            var lists = await service.GetTaskListsAsync();
            MicrosoftToDoListCombo.Items.Clear();
            foreach (var list in lists)
                MicrosoftToDoListCombo.Items.Add(new ComboBoxItem { Content = list.DisplayName, Tag = list.Id });

            if (lists.Count == 0)
            {
                MicrosoftToDoStatusText.Text = "该 Microsoft 账号没有可用的 To Do 清单。";
                return;
            }

            var selection = MicrosoftToDoListCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), savedListId, StringComparison.Ordinal))
                ?? MicrosoftToDoListCombo.Items[0] as ComboBoxItem;
            MicrosoftToDoListCombo.SelectedItem = selection;
            if (selection?.Tag is string selectedId && !string.Equals(selectedId, savedListId, StringComparison.Ordinal))
                await service.SaveSelectedTaskListAsync(selectedId);
            MicrosoftToDoStatusText.Text = $"已读取 {lists.Count} 个清单。导出是单向操作，不会同步后续修改。";
        }
        finally
        {
            _updatingMicrosoftToDoTaskList = false;
        }
    }

    private void MicrosoftToDoListCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingMicrosoftToDoTaskList ||
            MicrosoftToDoListCombo.SelectedItem is not ComboBoxItem { Tag: string taskListId } ||
            Application.Current is not App app)
            return;
        try
        {
            await app.MicrosoftToDoAccount.SaveSelectedTaskListAsync(taskListId);
            MicrosoftToDoStatusText.Text = "导出目标清单已保存。";
        }
        catch (Exception exception)
        {
            MicrosoftToDoStatusText.Text = "保存导出目标失败：" + exception.Message;
        }
    }, nameof(MicrosoftToDoListCombo_SelectionChanged), ShowAsyncEventFailure);

    private void MicrosoftToDoSignOutButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (Application.Current is not App app) return;
        try
        {
            await app.MicrosoftToDoAccount.SignOutAsync();
            _hasMicrosoftToDoCredentials = false;
            MicrosoftToDoListCombo.Items.Clear();
            MicrosoftToDoStatusText.Text = "已清除本机 To Do 登录信息；Microsoft 账号的授权不会被自动撤销。";
        }
        catch (Exception exception)
        {
            MicrosoftToDoStatusText.Text = "退出登录失败：" + exception.Message;
        }
        finally
        {
            UpdateMicrosoftToDoButtons();
        }
    }, nameof(MicrosoftToDoSignOutButton_Click), ShowAsyncEventFailure);

    private static string TruncateToDoError(string message)
        => message.Length <= 700 ? message : message[..700] + "…";

    // ---------- 搜索中转管理与测试 ----------

    private void CopySearchEndpointButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var port = ((App)Application.Current).GatewayPort;
            var searchUrl = GatewayHost.BuildListenUrl(port) + "/v1/search";
            var package = new DataPackage();
            package.SetText(searchUrl);
            Clipboard.SetContent(package);
            CopyApiBaseUrlButtonFeedback(sender as Button);
        }
        catch (Exception exception)
        {
            _ = ShowMessageAsync("复制失败", "搜索接口地址暂时无法复制，请重试。", exception);
        }
    }

    private void SearchProxySwitch_Toggled(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingSearchProxySwitch)
        {
            return;
        }

        var enabled = SearchProxySwitch.IsOn;
        SearchProxySwitch.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync("Search.Enabled", enabled ? "true" : "false");
        }
        catch (Exception ex)
        {
            _updatingSearchProxySwitch = true;
            try { SearchProxySwitch.IsOn = !enabled; }
            finally { _updatingSearchProxySwitch = false; }
            await ShowMessageAsync("保存失败", "无法更新搜索中转开关状态: " + ex.Message, ex);
        }
        finally
        {
            SearchProxySwitch.IsEnabled = true;
        }
    }, nameof(SearchProxySwitch_Toggled), ShowAsyncEventFailure);

    private void SearchStrategyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingSearchStrategy || SearchStrategyComboBox.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;

        var previous = e.RemovedItems.FirstOrDefault();
        SearchStrategyComboBox.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync("Search.Strategy", tag);
        }
        catch (Exception ex)
        {
            _updatingSearchStrategy = true;
            try { SearchStrategyComboBox.SelectedItem = previous; }
            finally { _updatingSearchStrategy = false; }
            await ShowMessageAsync("保存失败", "无法更新搜索调度策略: " + ex.Message, ex);
        }
        finally
        {
            SearchStrategyComboBox.IsEnabled = true;
            RefreshSearchSummary();
        }
    }, nameof(SearchStrategyComboBox_SelectionChanged), ShowAsyncEventFailure);

    private void SearchProviderSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.Tag is not SearchProviderCard cardAtEvent)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (toggle.Tag is not SearchProviderCard card || !ReferenceEquals(card, cardAtEvent))
            {
                return;
            }

            var enabled = toggle.IsOn;
            if (card.IsEnabled == enabled)
            {
                return;
            }

            toggle.IsEnabled = false;
            try
            {
                var updated = card.Source with { Enabled = enabled };
                await _repository.UpsertSearchProviderAsync(updated);
                card.ApplyEnabled(enabled);
                RefreshSearchSummary();
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(toggle.Tag, card))
                    toggle.IsOn = card.IsEnabled;
                await ShowMessageAsync("更新状态失败", "未能更新搜索源启用状态: " + ex.Message, ex);
            }
            finally
            {
                toggle.IsEnabled = true;
            }

        }, "MainPage.SearchProviderEnabledToggle", ShowAsyncEventFailure));
    }

    private void AddSearchProviderButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await ShowSearchProviderEditDialogAsync(null);
    }, nameof(AddSearchProviderButton_Click), ShowAsyncEventFailure);

    private void EditSearchProviderButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is Button { Tag: StoredSearchProvider sp })
        {
            await ShowSearchProviderEditDialogAsync(sp);
        }
    }, nameof(EditSearchProviderButton_Click), ShowAsyncEventFailure);

    private void DeleteSearchProviderButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Button { Tag: StoredSearchProvider sp })
        {
            return;
        }

        var confirmDialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除搜索源",
            Content = $"确定要删除搜索源「{sp.Name}」吗？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        if (await GatewayDialog.ShowAsync(confirmDialog) == ContentDialogResult.Primary)
        {
            try
            {
                await _repository.DeleteSearchProviderAsync(sp.Id);
                var card = _searchProviderCards.FirstOrDefault(c => c.Id == sp.Id);
                if (card is not null)
                {
                    _searchProviderCards.Remove(card);
                    RefreshSearchSummary();
                }
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("删除失败", "删除搜索源失败: " + ex.Message, ex);
            }
        }
    }, nameof(DeleteSearchProviderButton_Click), ShowAsyncEventFailure);

    private void TestSearchProviderButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Button { Tag: StoredSearchProvider sp })
        {
            return;
        }

        var progress = new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 20, 0, 20) };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"测试搜索源连接性 - {sp.Name}",
            Content = progress,
            CloseButtonText = "取消"
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var testTask = Task.Run(async () =>
        {
            try
            {
                string? apiKey = null;
                if (!string.IsNullOrWhiteSpace(sp.ProtectedApiKey))
                {
                    apiKey = _secretProtector.Unprotect(sp.ProtectedApiKey);
                }

                var adapter = LLMGateway.Providers.Search.SearchAdapterFactory.Create(
                    new LLMGateway.Core.Search.SearchProviderConfig(
                        sp.Id, sp.Name,
                        Enum.TryParse<LLMGateway.Core.Search.SearchProviderKind>(sp.Kind, out var k) ? k : LLMGateway.Core.Search.SearchProviderKind.CustomHttp,
                        sp.EndpointUrl,
                        CustomJsonConfig: sp.CustomJsonConfig),
                    apiKey,
                    new HttpClient { Timeout = TimeSpan.FromSeconds(15) });

                var res = await adapter.SearchAsync(new LLMGateway.Core.Search.SearchQuery("ping", MaxResults: 1), cts.Token);
                return (Success: true, Message: $"测试成功，耗时 {res.ElapsedMilliseconds} ms，返回 {res.Results.Count} 条结果。");
            }
            catch (Exception ex)
            {
                return (Success: false, Message: $"测试失败: {ex.Message}");
            }
        });

        var dialogTask = GatewayDialog.ShowAsync(dialog);
        if (await Task.WhenAny(testTask, dialogTask) != testTask)
        {
            cts.Cancel();
            await dialogTask;
            await testTask;
            return;
        }

        var result = await testTask;
        if (!dialogTask.IsCompleted)
        {
            progress.IsActive = false;
            dialog.Title = result.Success ? "连接成功" : "连接失败";
            dialog.Content = new TextBlock { Text = result.Message, TextWrapping = TextWrapping.Wrap };
            dialog.CloseButtonText = "关闭";
        }

        await dialogTask;
    }, nameof(TestSearchProviderButton_Click), ShowAsyncEventFailure);

    private void ViewSearchMcpConfigButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var rawKey = await PickLocalApiKeyAsync();
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return;
        }

        var listenPort = ((App)Application.Current).GatewayPort;
        var mcpUrl = GatewayHost.BuildMcpEndpointUrl(listenPort);

        var configObj = new Dictionary<string, object>
        {
            ["mcpServers"] = new Dictionary<string, object>
            {
                ["llm-gateway-search"] = new Dictionary<string, object>
                {
                    ["url"] = mcpUrl,
                    ["headers"] = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {rawKey}"
                    }
                }
            }
        };

        var json = JsonSerializer.Serialize(configObj, new JsonSerializerOptions { WriteIndented = true });
        var textBlock = new TextBlock
        {
            Text = json,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            LineHeight = 18
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "MCP 搜索配置",
            PrimaryButtonText = "复制",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { MaxHeight = 420, Content = textBlock }
        };

        if (await GatewayDialog.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(json);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        }
    }, nameof(ViewSearchMcpConfigButton_Click), ShowAsyncEventFailure);

    private void SearchTestButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await ExecuteSearchTestAsync();
    }, nameof(SearchTestButton_Click), ShowAsyncEventFailure);

    private void SearchTestQueryBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await ExecuteSearchTestAsync();
        }
    }, nameof(SearchTestQueryBox_KeyDown), ShowAsyncEventFailure);

    private async Task ExecuteSearchTestAsync()
    {
        if (!SearchTestButton.IsEnabled) return;
        SearchTestResultBorder.Visibility = Visibility.Collapsed;
        SearchResponseDetails.IsExpanded = false;
        var query = SearchTestQueryBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            SearchTestStatusText.Text = "请输入搜索关键词。";
            return;
        }

        SearchTestButton.IsEnabled = false;
        SearchTestStatusText.Text = "正在搜索…";

        var sw = Stopwatch.StartNew();
        try
        {
            var listenPort = ((App)Application.Current).GatewayPort;
            var searchUrl = GatewayHost.BuildListenUrl(listenPort) + "/v1/search";

            string? effectiveKey = null;
            if (_snapshot?.LocalApiKeys is { Count: > 0 } keys)
            {
                foreach (var k in keys.Where(k => k.Enabled))
                {
                    if (!string.IsNullOrWhiteSpace(k.ProtectedRawKey))
                    {
                        try { effectiveKey = _secretProtector.Unprotect(k.ProtectedRawKey); break; } catch { }
                    }
                }
            }

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var req = new HttpRequestMessage(HttpMethod.Post, searchUrl)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { query = query, max_results = 5 }),
                    Encoding.UTF8,
                    new MediaTypeHeaderValue("application/json"))
            };
            if (!string.IsNullOrWhiteSpace(effectiveKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", effectiveKey);
            }

            using var resp = await http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            sw.Stop();

            SearchTestStatusText.Text = resp.IsSuccessStatusCode
                ? $"搜索完成 · {sw.ElapsedMilliseconds} ms · HTTP {(int)resp.StatusCode}"
                : $"搜索失败 · HTTP {(int)resp.StatusCode}";
            SearchTestPreviewText.Text = SearchPagePresentation.DescribeResponse((int)resp.StatusCode, body);
            SearchTestResultText.Text = FormatJson(body);
            SearchTestResultBorder.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            SearchTestStatusText.Text = ex is TaskCanceledException
                ? "搜索超时，请稍后重试。"
                : "无法完成搜索，请检查网关是否正在运行。";
        }
        finally
        {
            SearchTestButton.IsEnabled = true;
        }
    }

    private static string FormatJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return json;
        }
    }

    private async Task ShowSearchProviderEditDialogAsync(StoredSearchProvider? existing)
    {
        var isNew = existing is null;
        var nameBox = new TextBox { Header = "名称", Text = existing?.Name ?? "", PlaceholderText = "例如：日常搜索" };
        var kindCombo = new ComboBox { Header = "供应商类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        var kinds = new[] { "Tavily", "Bailian", "Metaso", "Yuanbao", "Serper", "Brave", "SearXNG", "CustomHttp", "Mcp" };
        var kindLabels = new[] { "Tavily Search API", "阿里云百炼 WebSearch", "秘塔 AI 搜索", "腾讯元宝搜索", "Serper (Google Search)", "Brave Search API", "SearXNG 自建引擎", "通用自定义 HTTP API", "外部 MCP 搜索服务" };
        for (var i = 0; i < kinds.Length; i++)
        {
            kindCombo.Items.Add(new ComboBoxItem { Content = kindLabels[i], Tag = kinds[i] });
        }
        kindCombo.SelectedIndex = existing is not null ? Array.IndexOf(kinds, existing.Kind) : 0;
        if (kindCombo.SelectedIndex < 0) kindCombo.SelectedIndex = 0;

        var urlBox = new TextBox { Header = "接口地址", Text = existing?.EndpointUrl ?? "https://api.tavily.com/search" };
        kindCombo.SelectionChanged += (s, e) =>
        {
            var selectedKind = (kindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            urlBox.Text = selectedKind switch
            {
                "Tavily" => "https://api.tavily.com/search",
                "Bailian" => "https://dashscope.aliyuncs.com/api/v1/apps/web-search/completion",
                "Metaso" => "https://metaso.cn/api/v1/search",
                "Yuanbao" => "https://api.wsa.cloud.tencent.com/SearchPro",
                "Serper" => "https://google.serper.dev/search",
                "Brave" => "https://api.search.brave.com/res/v1/web/search",
                "SearXNG" => "http://127.0.0.1:8080/search",
                "Mcp" => "http://127.0.0.1:3000/mcp",
                _ => urlBox.Text
            };
        };

        string initialKey = string.Empty;
        var hasSavedKey = !string.IsNullOrWhiteSpace(existing?.ProtectedApiKey);
        var keepUnreadableKey = false;
        if (hasSavedKey && existing is not null)
        {
            try
            {
                initialKey = _secretProtector.Unprotect(existing.ProtectedApiKey);
            }
            catch
            {
                keepUnreadableKey = true;
            }
        }

        var keyBox = new PasswordBox
        {
            Header = "API Key / Token",
            Password = initialKey,
            PlaceholderText = keepUnreadableKey ? "无法读取原密钥，留空将保留原值" :
                hasSavedKey ? "留空将保留原密钥" : "输入搜索源的 API Key / Token",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var keyToggleBtn = new Button
        {
            Content = "显示",
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 1)
        };
        keyToggleBtn.Click += (s, e) =>
        {
            if (keyBox.PasswordRevealMode == PasswordRevealMode.Visible)
            {
                keyBox.PasswordRevealMode = PasswordRevealMode.Hidden;
                keyToggleBtn.Content = "显示";
            }
            else
            {
                keyBox.PasswordRevealMode = PasswordRevealMode.Visible;
                keyToggleBtn.Content = "隐藏";
            }
        };

        var keyGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto }
            },
            ColumnSpacing = 8
        };
        keyGrid.Children.Add(keyBox);
        keyGrid.Children.Add(keyToggleBtn);
        Grid.SetColumn(keyBox, 0);
        Grid.SetColumn(keyToggleBtn, 1);

        var priorityBox = new TextBox { Header = "优先级", Text = (existing?.Priority ?? 1).ToString() };
        var weightBox = new TextBox { Header = "权重", Text = (existing?.Weight ?? 1).ToString() };
        var dailyLimitBox = new TextBox { Header = "每日上限（次）", PlaceholderText = "不限", Text = existing?.DailyLimit?.ToString() ?? "" };
        var monthlyLimitBox = new TextBox { Header = "每月上限（次）", PlaceholderText = "不限", Text = existing?.MonthlyLimit?.ToString() ?? "" };
        var costBox = new TextBox { Header = "单次费用（元）", PlaceholderText = "免费或包月可留空", Text = existing?.CostPerSearch?.ToString("G") ?? "" };
        var customConfigBox = new TextBox
        {
            Header = "配置 JSON",
            Text = existing?.CustomJsonConfig ?? "",
            PlaceholderText = "例如：{\"toolName\": \"web_search\"}",
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 84
        };

        static Grid Pair(TextBox first, TextBox second)
        {
            Grid.SetColumn(second, 1);
            return new Grid
            {
                ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() },
                ColumnSpacing = 10,
                Children = { first, second }
            };
        }

        var limits = new Expander
        {
            Header = "调度、额度与费用",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false,
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    Pair(priorityBox, weightBox),
                    new TextBlock { Text = "优先级数字越小越优先，权重越大被选中的机会越多。", TextWrapping = TextWrapping.Wrap },
                    Pair(dailyLimitBox, monthlyLimitBox),
                    costBox
                }
            }
        };
        var custom = new Expander
        {
            Header = "自定义配置",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false,
            Content = customConfigBox
        };
        var validation = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Assertive);
        AutomationProperties.SetAutomationId(validation, "SearchProviderValidation");
        AutomationProperties.SetAutomationId(nameBox, "SearchProviderName");
        AutomationProperties.SetAutomationId(urlBox, "SearchProviderEndpoint");
        AutomationProperties.SetAutomationId(keyBox, "SearchProviderKey");
        AutomationProperties.SetAutomationId(kindCombo, "SearchProviderKind");
        AutomationProperties.SetAutomationId(limits, "SearchProviderLimits");
        AutomationProperties.SetAutomationId(custom, "SearchProviderAdvanced");
        AutomationProperties.SetName(keyToggleBtn, "显示或隐藏搜索源密钥");
        var panel = new StackPanel
        {
            Spacing = 12,
            Children = { kindCombo, nameBox, urlBox, keyGrid, limits, custom, validation }
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = isNew ? "添加搜索源" : "编辑搜索源",
            PrimaryButtonText = isNew ? "添加" : "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { HorizontalScrollMode = ScrollMode.Disabled, Content = panel }
        };

        // Keep the editor open so correcting a field never discards the other inputs.
        dialog.PrimaryButtonClick += (_, args) =>
        {
            void Reject(Control field, string message)
            {
                args.Cancel = true;
                validation.Text = message;
                validation.Visibility = Visibility.Visible;
                field.Focus(FocusState.Programmatic);
                validation.StartBringIntoView();
            }

            if (string.IsNullOrWhiteSpace(nameBox.Text))
                Reject(nameBox, "请填写搜索源名称。");
            else if (string.IsNullOrWhiteSpace(urlBox.Text))
                Reject(urlBox, "请填写接口地址。");
            else if (!hasSavedKey && string.IsNullOrWhiteSpace(keyBox.Password))
                Reject(keyBox, "请填写搜索源的 API Key 或 Token。");
            else
            {
                foreach (var field in new[] { priorityBox, weightBox, dailyLimitBox, monthlyLimitBox })
                {
                    if (!string.IsNullOrWhiteSpace(field.Text) && (!int.TryParse(field.Text, out var value) || value < 1))
                    {
                        limits.IsExpanded = true;
                        Reject(field, $"{field.Header}请填写正整数，或留空使用默认值。");
                        return;
                    }
                }

                if (!string.IsNullOrWhiteSpace(costBox.Text) && (!decimal.TryParse(costBox.Text, out var cost) || cost < 0))
                {
                    limits.IsExpanded = true;
                    Reject(costBox, "请填写非负的单次费用，或留空。");
                }
            }
        };

        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot, maximumWidth: 560) == ContentDialogResult.Primary)
        {
            var name = nameBox.Text.Trim();
            var kind = (kindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "CustomHttp";
            var url = urlBox.Text.Trim();

            // The protected-key store rejects empty plaintext. Keep an existing envelope untouched.
            var protectedKey = hasSavedKey && (string.IsNullOrWhiteSpace(keyBox.Password) || keyBox.Password == initialKey)
                ? existing!.ProtectedApiKey
                : _secretProtector.Protect(keyBox.Password.Trim());

            int.TryParse(priorityBox.Text.Trim(), out var priority);
            if (priority <= 0) priority = 1;
            int.TryParse(weightBox.Text.Trim(), out var weight);
            if (weight <= 0) weight = 1;

            int? dailyLimit = int.TryParse(dailyLimitBox.Text.Trim(), out var dl) && dl > 0 ? dl : null;
            int? monthlyLimit = int.TryParse(monthlyLimitBox.Text.Trim(), out var ml) && ml > 0 ? ml : null;
            decimal? cost = decimal.TryParse(costBox.Text.Trim(), out var c) && c >= 0 ? c : null;
            var customConfig = string.IsNullOrWhiteSpace(customConfigBox.Text) ? null : customConfigBox.Text.Trim();

            var id = existing?.Id ?? ("search_" + Guid.NewGuid().ToString("N")[..8]);
            var provider = new StoredSearchProvider(
                id,
                name,
                kind,
                url,
                protectedKey,
                priority,
                weight,
                cost,
                dailyLimit,
                monthlyLimit,
                existing?.TotalLimit,
                existing?.RequestsPerMinute,
                customConfig,
                existing?.Enabled ?? true,
                existing?.SortOrder ?? (_searchProviderCards.Count * 10));

            try
            {
                await _repository.UpsertSearchProviderAsync(provider);
                await ReloadAsync();
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("保存失败", "未能保存搜索源配置: " + ex.Message, ex);
            }
        }
    }

    // ---------- 辅助 ----------

    private string GetProviderApiKeyForManagement(StoredProvider provider, string? providerCredentialId)
    {
        if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
        {
            var value = _secretProtector.Unprotect(provider.ProtectedApiKey);
            if (string.Equals(value, UnconfiguredProviderApiKeyMarker, StringComparison.Ordinal))
                throw new InvalidOperationException("This provider has no configured API Key.");
            return value;
        }

        if (string.IsNullOrWhiteSpace(providerCredentialId))
            throw new InvalidOperationException("Select the API Key to use for this provider operation.");
        var credential = _snapshot?.ProviderCredentials?.FirstOrDefault(candidate =>
            string.Equals(candidate.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.Id, providerCredentialId, StringComparison.OrdinalIgnoreCase));
        if (credential is null)
            throw new InvalidOperationException("The selected API Key no longer exists. Reload the provider and try again.");
        var expectedProtocol = provider.Protocol ?? UpstreamProtocol.ChatCompletions;
        if (!ProviderCredentialEndpoint.Matches(credential.BaseUrlBinding, provider.BaseUrl) ||
            credential.ProtocolBinding != expectedProtocol)
            throw new InvalidOperationException("The selected API Key is bound to a different endpoint or protocol. Confirm the endpoint change before using it.");
        return _secretProtector.Unprotect(credential.ProtectedApiKey);
    }

    private async Task<string[]> FetchProviderModelsAsync(StoredProvider provider, string? providerCredentialId = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind == ProviderKind.Basalt)
        {
            var models = GetBasaltManager()?.GetRunningModels(provider.Id, provider.BaseUrl);
            if (models is not { Count: > 0 })
                throw new InvalidOperationException("请先从供应商详情启动 Basalt 托管实例。");
            return models.Select(m => m.Alias).ToArray();
        }
        if (BailianMediaProvider.IsNativeMedia(provider.Kind))
            throw new InvalidOperationException("百炼原生媒体不调用通用模型列表；尚未进行账号实测。");
        if (provider.Kind == ProviderKind.CodexOAuth)
        {
            throw new InvalidOperationException("OAuth 供应商不支持自动获取模型，请手动添加模型 ID。");
        }

        if (provider.Protocol == UpstreamProtocol.GoogleGemini)
        {
            var geminiKey = GetProviderApiKeyForManagement(provider, providerCredentialId);
            return await FetchGeminiModelIdsAsync(provider.BaseUrl, geminiKey).ConfigureAwait(false);
        }

        var apiKey = GetProviderApiKeyForManagement(provider, providerCredentialId);
        if (provider.Kind == ProviderKind.SenseNovaResponsesApiKey)
        {
            return await SenseNovaModelCatalogClient
                .FetchModelIdsAsync(provider.BaseUrl, apiKey)
                .ConfigureAwait(false);
        }

        if (provider.Kind == ProviderKind.CommandCodeApiKey || CommandCodeProviderIdentity.IsCommandCode(provider.Kind, provider.BaseUrl))
        {
            var entries = await CommandCodeModelCatalogClient
                .FetchCatalogAsync(new Uri(provider.BaseUrl), apiKey, networkOptions: await ReadProviderNetworkOptionsAsync(provider))
                .ConfigureAwait(false);
            return entries.Select(static entry => entry.Id).ToArray();
        }

        if (provider.Kind is (ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey) &&
            !OpenCodeApiKeyFormat.IsSingleToken(apiKey))
        {
            throw new InvalidOperationException("保存的 OpenCode API Key 格式无效，请从控制台重新复制单个 API Key 并保存。");
        }
        var baseUrl = provider.BaseUrl.TrimEnd('/');
        var candidates = provider.Kind == ProviderKind.OpenCodeGoApiKey
            ? new[] { OpenCodeProviderEndpoints.GoModelsUrl }
            : baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? new[] { baseUrl + "/models" }
                : new[] { baseUrl + "/models", baseUrl + "/v1/models" };
        HttpResponseMessage? response = null;
        int? failedStatusCode = null;
        foreach (var candidate in candidates)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            if (provider.Kind is ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey)
            {
                var productVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "unknown";
                request.Headers.UserAgent.ParseAdd($"LLMGateway/{productVersion}");
                request.Headers.TryAddWithoutValidation("x-opencode-client", "llm-gateway");
                request.Headers.TryAddWithoutValidation("x-opencode-project", "llm-gateway");
                request.Headers.TryAddWithoutValidation("x-opencode-request", Guid.NewGuid().ToString("N"));
            }
            response = await SharedHttpClient.SendAsync(request).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                break;
            }

            failedStatusCode = (int)response.StatusCode;
            response.Dispose();
            response = null;
            if (provider.Kind is (ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey) &&
                failedStatusCode is 401 or 403)
            {
                throw new InvalidOperationException($"HTTP {failedStatusCode}：OpenCode 拒绝了 API Key。请确认密钥来自对应的 Zen 或 Go 服务控制台。");
            }
        }

        if (response is null || !response.IsSuccessStatusCode)
        {
            var detail = failedStatusCode is null ? "请求失败" : $"HTTP {failedStatusCode}";
            throw new InvalidOperationException($"供应商返回 {detail}。请确认 Base URL 和 API Key 有效，且支持获取模型列表。");
        }

        using (response)
        {
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return data.EnumerateArray()
                .Select(static element => element.TryGetProperty("id", out var id) ? id.GetString() : null)
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Select(static id => id!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    private static string GetAcpCatalogFailureMessage(Exception exception)
        => exception switch
        {
            AcpApiException { Code: "acp_authentication_required" } => "官方 CLI 尚未登录，或当前登录已失效。",
            AcpApiException { Code: "acp_not_configured" } => "请先保存 ACP 本机配置。",
            AcpApiException { Code: "acp_isolated_profile_required" } => "请重新保存 ACP 配置，并在独立目录中认证。",
            AcpApiException { Code: "acp_api_key_missing" } => "尚未设置 GEMINI_API_KEY。",
            AcpApiException { Code: "acp_catalog_timeout" } => "读取模型目录超时。",
            _ => exception.Message
        };

    private async Task<OAuthModelOption[]> FetchOAuthProviderModelsAsync(StoredProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var app = (App)Application.Current;
        if (!app.GatewayRunning)
        {
            throw new InvalidOperationException("网关未运行，请先启动网关。");
        }

        var localApiKey = ResolveLocalApiKeyForDisplay();
        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            throw new InvalidOperationException("没有可用的 Local API Key，请先在「API Key」页创建并启用一个。");
        }

        var oauthRoute = provider.Kind switch
        {
            ProviderKind.AntigravityOAuth => "antigravity",
            ProviderKind.WorkBuddyOAuth => "workbuddy",
            _ => "codex"
        };
        var url = GatewayHost.BuildListenUrl(app.GatewayPort) +
                  $"/admin/oauth/{oauthRoute}/models?providerId=" + Uri.EscapeDataString(provider.Id);
        if (provider.Kind == ProviderKind.CodexOAuth &&
            await new CodexModelCatalogSyncService(_dataDirectories, SharedHttpClient).TryReadInstalledVersionAsync() is { } localVersion)
        {
            url += "&codexClientVersion=" + Uri.EscapeDataString(localVersion);
        }
        var providerSupportsProgress = provider is { Enabled: true, Kind: ProviderKind.CodexOAuth };
        var generation = providerSupportsProgress
            ? await app.ReadAgentProgressOAuthGenerationAsync(provider.Id).ConfigureAwait(false)
            : null;
        using var progressCatalogFetch = generation is not null
            ? app.AgentProgressOAuthCatalog.BeginFetch(provider.Id, generation)
            : null;
        using var accountWitness = progressCatalogFetch is not null && generation is not null
            ? app.RegisterAgentProgressCatalogFetch(provider.Id, generation.Scope)
            : null;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (accountWitness is not null)
            request.Headers.Add(CodexCatalogScopeWitness.RequestHeader, accountWitness.RequestId);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
        using var response = await SharedHttpClient.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        progressCatalogFetch?.ObserveFailure(accountWitness);
        if (!response.IsSuccessStatusCode)
        {
            var code = ReadOAuthErrorCode(body) ?? $"http_{(int)response.StatusCode}";
            var detail = code switch
            {
                "oauth_account_missing" or "oauth_login_required" => GetOAuthProviderDisplayName(provider) + " 尚未登录，请先在供应商详情页登录。",
                "codex_siwc_catalog_login_required" => "尚未授权读取 OpenAI 模型列表，请先完成授权。",
                "codex_siwc_account_mismatch" => "授权模型列表时登录的 OpenAI 账号与当前账号不一致，请在浏览器中切换为同一账号后重试。",
                "codex_siwc_permission_missing" => "OpenAI 未授予读取模型列表的权限，暂时无法获取。",
                "oauth_account_disabled" => GetOAuthProviderDisplayName(provider) + " 账号已停用，请先启用。",
                "oauth_models_unreachable" => provider.Kind == ProviderKind.AntigravityOAuth
                    ? "无法连接 Antigravity 模型列表服务，请检查网络后重试。"
                    : "无法连接 Codex 模型列表服务，请检查网络后重试。",
                "codex_models_http_401" or "codex_models_http_403" => provider.Kind == ProviderKind.AntigravityOAuth
                    ? "Google 登录已失效，请重新登录。"
                    : "OpenAI 登录已失效，请重新登录。",
                "codex_models_http_429" => provider.Kind == ProviderKind.AntigravityOAuth
                    ? "Antigravity 模型列表请求过于频繁，请稍后重试。"
                    : "OpenAI 模型列表请求过于频繁，请稍后重试。",
                "codex_models_response_invalid" => provider.Kind == ProviderKind.AntigravityOAuth
                    ? "Antigravity 返回的模型列表格式无法识别，请稍后重试。"
                    : "OpenAI 返回的模型列表格式无法识别，请稍后重试。",
                "oauth_provider_missing" => GetOAuthProviderDisplayName(provider) + " 供应商不存在或已停用。",
                _ => "模型列表获取失败（" + code + "）。"
            };
            // Keep the sanitized code so the import dialog can offer the right recovery flow.
            throw new OAuthModelCatalogException(code, detail);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            if (progressCatalogFetch is not null)
            {
                var current = accountWitness?.Confirmed == true
                    ? await app.ReadAgentProgressOAuthGenerationAsync(provider.Id).ConfigureAwait(false)
                    : null;
                progressCatalogFetch.CompleteSuccessfulResponse(models, accountWitness, current);
            }
            return models.EnumerateArray()
                .Where(static model => model.ValueKind == JsonValueKind.Object)
                .Select(static model =>
                {
                    var id = model.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString()
                        : null;
                    var displayName = model.TryGetProperty("displayName", out var displayNameElement) && displayNameElement.ValueKind == JsonValueKind.String
                        ? displayNameElement.GetString()
                        : null;
                    var efforts = model.TryGetProperty("reasoningEfforts", out var effortArray) && effortArray.ValueKind == JsonValueKind.Array
                        ? effortArray.EnumerateArray().Where(static e => e.ValueKind == JsonValueKind.String)
                            .Select(static e => Enum.TryParse<ReasoningEffort>(e.GetString(), true, out var effort) ? (ReasoningEffort?)effort : null)
                            .Where(static e => e.HasValue).Select(static e => e!.Value).Distinct().ToArray()
                        : null;
                    return string.IsNullOrWhiteSpace(id)
                        ? null
                        : new OAuthModelOption(id, string.IsNullOrWhiteSpace(displayName) ? id : displayName, efforts);
                })
                .Where(static model => model is not null)
                .Select(static model => model!)
                .GroupBy(static model => model.Id, StringComparer.OrdinalIgnoreCase)
                .Select(static group => group.First())
                .ToArray();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("返回的模型列表格式无法识别，请重试。", exception);
        }
    }

    private static Provider ToDomain(StoredProvider provider)
        => new(provider.Id, provider.Name, provider.BaseUrl, provider.Kind, provider.Enabled, provider.TestConcurrency, provider.TimeoutSeconds, provider.Protocol);

    private static ProviderModel ToDomain(StoredProviderModel model, ProviderKind providerKind, int? contextWindowTokens = null)
    {
        var (policy, defaultEffort) = GatewayConfigurationJson.DeserializeReasoningHandling(model.ReasoningHandlingJson);
        return new ProviderModel(
            model.Id,
            model.ProviderId,
            model.UpstreamModelId,
            GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson),
            model.Enabled,
            model.DisplayName,
            GatewayConfigurationJson.DeserializePricing(model.PricingJson) ?? (providerKind == ProviderKind.Basalt ? null : ModelPricePresets.TryGet(model.UpstreamModelId, providerKind)),
            model.PublicModelId,
            GatewayConfigurationJson.DeserializeReasoningEfforts(model.ReasoningEffortsJson),
            policy,
            defaultEffort,
            model.Protocol,
            model.UseFastMode,
            contextWindowTokens ?? ModelContextWindowTiers.ResolveStored(model.ContextWindowTokens, providerKind),
            GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson),
            model.PrimaryModelType,
            preserveContextWindow: providerKind == ProviderKind.Basalt,
            defaultParameters: VendorProtocolDefaultParameters.Read(model.DefaultParametersJson));
    }

    private static string StatusText(TestStatus status)
        => status switch
        {
            TestStatus.Passed => "通过",
            // 用户要求合并展示：不确定与失败统一显示「未通过」（v0.8.5）；内部状态仍区分。
            TestStatus.Failed => "未通过",
            TestStatus.Inconclusive => "未通过",
            _ => "未测试"
        };

    private async Task AfterSaveAsync()
    {
        await ReloadAsync();
    }

    private async Task AfterRacePoolSaveAsync()
    {
        await ReloadAsync();
        await RefreshCodexCatalogAfterModelSaveAsync();
    }

    private async Task<bool> ConfirmDeleteAsync(string title, string detail)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap }
        };
        return await GatewayDialog.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task ShowMessageAsync(string title, string message, Exception? exception)
    {
        var detail = exception is null ? message : message + "\n\n" + exception.Message;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            CloseButtonText = "关闭",
            Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap }
        };
        await GatewayDialog.ShowAsync(dialog);
    }

    internal Task ShowLayoutLockedMessageAsync(string message)
        => ShowMessageAsync("侧边栏布局已锁定", message, null);

    // ---------- 能力与价格编辑器 ----------

    private sealed record ModelTypeEditor(StackPanel Root, ComboBox Selector);

    private static ModelTypeEditor BuildModelTypeEditor(StoredProviderModel model)
    {
        var storedTypes = GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson);
        var selectedType = ModelTypeEditorPolicy.ResolveInitialType(storedTypes, model.PrimaryModelType);
        var selector = new ComboBox
        {
            Header = "模型类型",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 36
        };
        foreach (var (type, label) in ModelTypeEditorPolicy.Labels)
        {
            var comboItem = new ComboBoxItem { Content = label, Tag = type };
            AutomationProperties.SetAutomationId(comboItem, $"ModelTypeOption{type}");
            selector.Items.Add(comboItem);
            if (type == selectedType)
            {
                selector.SelectedItem = comboItem;
            }
        }
        if (selector.SelectedItem is null)
        {
            selector.SelectedIndex = 0;
        }
        AutomationProperties.SetAutomationId(selector, "ModelTypeSelector");
        AutomationProperties.SetName(selector, "模型类型：" + ModelTypeEditorPolicy.LabelFor(selectedType));

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(selector);
        return new ModelTypeEditor(panel, selector);
    }

    private static ModelType ReadModelType(ModelTypeEditor editor)
        => editor.Selector.SelectedItem is ComboBoxItem { Tag: ModelType selected }
            ? selected
            : ModelType.TextGeneration;

    private sealed record ModelCapabilityEditor(
        StackPanel Root,
        ToggleSwitch VisionSwitch,
        ToggleSwitch ReasoningSwitch,
        IReadOnlyList<ToggleSwitch> ReasoningEffortSwitches,
        ComboBox ContextWindowCombo);

    private static readonly (ReasoningEffort Effort, string Label)[] ReasoningEffortLabels =
    [
        (ReasoningEffort.Low, "Low"),
        (ReasoningEffort.Medium, "Medium"),
        (ReasoningEffort.High, "High"),
        (ReasoningEffort.XHigh, "Xhigh"),
        (ReasoningEffort.Max, "Max")
    ];

    private static ModelCapabilityEditor BuildCapabilityEditor(
        StoredProviderModel model,
        ProviderKind providerKind)
    {
        var profile = GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson);
        var panel = new StackPanel { Spacing = 8 };
        var visionSwitch = CreateCapabilityToggle(
            "ModelCapabilityVision",
            "图片输入",
            ModelCapabilityEditorDefaults.IsEnabled(Capability.Vision, profile.GetState(Capability.Vision)));
        panel.Children.Add(BuildToggleRow("图片输入", visionSwitch));

        var configuredEfforts = GatewayConfigurationJson.DeserializeReasoningEfforts(model.ReasoningEffortsJson);
        var defaultEfforts = ModelCapabilityEditorDefaults.ResolveProviderReasoningEfforts(
            profile.GetState(Capability.Reasoning),
            configuredEfforts,
            providerKind);
        var selectedEfforts = new HashSet<ReasoningEffort>(defaultEfforts);
        var reasoningEnabled = ModelCapabilityEditorDefaults.IsEnabled(
            Capability.Reasoning,
            profile.GetState(Capability.Reasoning));
        var reasoningSwitch = CreateCapabilityToggle("ModelCapabilityReasoning", "思考能力", reasoningEnabled);
        var reasoningSwitches = new List<ToggleSwitch>(ReasoningEffortLabels.Length);
        var reasoningStrengthPanel = new StackPanel { Spacing = 4 };
        reasoningStrengthPanel.Children.Add(new TextBlock { Text = "支持的思考强度", Opacity = 0.78, TextWrapping = TextWrapping.Wrap });
        foreach (var (effort, label) in ReasoningEffortLabels)
        {
            var toggle = CreateCapabilityToggle(
                "ModelCapabilityReasoning" + effort,
                "思考强度 " + label,
                selectedEfforts.Contains(effort),
                effort);
            reasoningSwitches.Add(toggle);
            reasoningStrengthPanel.Children.Add(BuildToggleRow(label, toggle));
        }
        var reasoningExpanderContent = new StackPanel { Spacing = 8 };
        reasoningExpanderContent.Children.Add(BuildToggleRow("思考", reasoningSwitch));
        var reasoningStrengthContainer = new Border
        {
            Child = reasoningStrengthPanel,
            IsHitTestVisible = reasoningEnabled,
            Opacity = reasoningEnabled ? 1 : 0.45
        };
        reasoningExpanderContent.Children.Add(reasoningStrengthContainer);
        void SetReasoningControlAvailability(bool isEnabled)
        {
            reasoningStrengthContainer.IsHitTestVisible = isEnabled;
            reasoningStrengthContainer.Opacity = isEnabled ? 1 : 0.45;
            foreach (var toggle in reasoningSwitches)
            {
                toggle.IsEnabled = isEnabled;
            }
        }

        reasoningSwitch.Toggled += (_, _) =>
        {
            SetReasoningControlAvailability(reasoningSwitch.IsOn);
        };
        SetReasoningControlAvailability(reasoningEnabled);
        var reasoningExpander = new Expander
        {
            Header = "思考",
            IsExpanded = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = reasoningExpanderContent
        };
        AutomationProperties.SetAutomationId(reasoningExpander, "ModelCapabilityReasoningExpander");
        panel.Children.Add(reasoningExpander);
        var contextWindowCombo = new ComboBox
        {
            Header = "上下文",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var selectedContextWindow = ModelContextWindowTiers.ResolveStored(
            model.ContextWindowTokens,
            providerKind);
        foreach (var tier in ModelContextWindowTiers.Options)
        {
            var item = new ComboBoxItem { Content = tier.Label, Tag = tier.TokenCount };
            contextWindowCombo.Items.Add(item);
            if (tier.TokenCount == selectedContextWindow)
            {
                contextWindowCombo.SelectedItem = item;
            }
        }

        panel.Children.Add(contextWindowCombo);
        return new ModelCapabilityEditor(
            panel,
            visionSwitch,
            reasoningSwitch,
            reasoningSwitches,
            contextWindowCombo);
    }

    private static ToggleSwitch CreateCapabilityToggle(
        string automationId,
        string automationName,
        bool isOn,
        object? tag = null)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = isOn,
            Tag = tag,
            OnContent = string.Empty,
            OffContent = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 0
        };
        AutomationProperties.SetAutomationId(toggle, automationId);
        AutomationProperties.SetName(toggle, automationName);
        return toggle;
    }

    private static Grid BuildToggleRow(string label, ToggleSwitch toggle)
    {
        var row = new Grid { ColumnSpacing = 12, MinHeight = 40 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        return row;
    }

    private static IReadOnlyList<ReasoningEffort> ReadReasoningEfforts(ModelCapabilityEditor editor)
        => editor.ReasoningEffortSwitches
            .Where(static toggle => toggle.IsOn)
            .Select(static toggle => (ReasoningEffort)toggle.Tag!)
            .Distinct()
            .ToArray();

    private static int ReadContextWindow(ModelCapabilityEditor editor)
        => editor.ContextWindowCombo.SelectedItem is ComboBoxItem { Tag: int tokenCount }
            ? ModelContextWindowTiers.Normalize(tokenCount)
            : ModelContextWindowTiers.DefaultTokenCount;

    private static CapabilityProfile ReadCapabilityEditor(
        ModelCapabilityEditor editor,
        CapabilityProfile stored,
        ModelType modelType,
        bool audioEnabled,
        bool videoEnabled)
    {
        var states = new Dictionary<Capability, CapabilityState>();
        var isText = modelType == ModelType.TextGeneration;
        if (isText)
            states[Capability.Reasoning] = editor.ReasoningSwitch.IsOn
                ? CapabilityState.Supported
                : CapabilityState.Unsupported;
        if (ModelCapabilityEditorDefaults.ResolveMediaToggleEdit(stored.GetState(Capability.Audio), audioEnabled) is { } audio)
            states[Capability.Audio] = audio;
        if (ModelCapabilityEditorDefaults.ResolveMediaToggleEdit(stored.GetState(Capability.Video), videoEnabled) is { } video)
            states[Capability.Video] = video;

        return ModelCapabilityEditorDefaults.ResolveEditedCapabilities(
            stored, modelType, states, visionEnabled: isText ? editor.VisionSwitch.IsOn : null);
    }

    private static StackPanel BuildPricingEditor(StoredProviderModel model, ProviderKind? providerKind)
    {
        var pricing = GatewayConfigurationJson.DeserializePricing(model.PricingJson) ?? ModelPricePresets.TryGet(model.UpstreamModelId, providerKind);
        var panel = new StackPanel { Spacing = 4 };
        var inputBox = new NumberBox { Header = "Input Price（/1M）", Minimum = 0, Value = pricing?.InputPerMillionTokens is { } v ? (double)v : double.NaN };
        var cachedBox = new NumberBox { Header = "Cached Input Price（/1M）", Minimum = 0, Value = pricing?.CachedReadPerMillionTokens is { } c ? (double)c : double.NaN };
        var outputBox = new NumberBox { Header = "Output Price（/1M）", Minimum = 0, Value = pricing?.OutputPerMillionTokens is { } o ? (double)o : double.NaN };
        // 货币固定 RMB / USD 两档，默认 RMB（v0.8.1：由文本框改为下拉，删除 Cache Write 价格字段）。
        var currencyCombo = new ComboBox { Header = "货币", HorizontalAlignment = HorizontalAlignment.Stretch };
        currencyCombo.Items.Add("RMB");
        currencyCombo.Items.Add("USD");
        currencyCombo.SelectedIndex = string.Equals(pricing?.Currency, "USD", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        foreach (var box in new[] { inputBox, cachedBox, outputBox })
        {
            box.SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden;
            box.ValueChanged += (_, _) => { if (box.Value < 0) box.Value = double.NaN; };
        }

        panel.Children.Add(inputBox);
        panel.Children.Add(cachedBox);
        panel.Children.Add(outputBox);
        panel.Children.Add(currencyCombo);
        return panel;
    }

    private static ProviderModelPricing? ReadPricingEditor(Panel panel)
    {
        decimal?[] values = new decimal?[3];
        var index = 0;
        string? currency = null;
        foreach (var child in panel.Children)
        {
            if (child is NumberBox { Header: { } header } box)
            {
                values[index++] = double.IsNaN(box.Value) ? null : (decimal)box.Value;
            }
            else if (child is ComboBox { Header: "货币" } currencyCombo)
            {
                currency = currencyCombo.SelectedIndex == 1 ? "USD" : "RMB";
            }
        }

        if (values.All(static value => value is null))
        {
            return null;
        }

        // Cache Write 价格字段已从 UI 移除，始终保存 null（未知不伪造 0）。
        return new ProviderModelPricing(values[0], values[1], null, values[2], currency);
    }

    private static DataTemplate BuildRaceMemberTemplate()
    {
        const string templateXaml = """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <Grid ColumnSpacing="12">
                    <Grid.ColumnDefinitions>
                        <ColumnDefinition Width="*" />
                        <ColumnDefinition Width="Auto" />
                    </Grid.ColumnDefinitions>
                    <StackPanel Spacing="2">
                        <TextBlock Text="{Binding DisplayName}" FontWeight="SemiBold" />
                        <TextBlock Text="{Binding Detail}" FontSize="11" Opacity="0.7" />
                    </StackPanel>
                    <CheckBox Grid.Column="1" Content="启用" IsChecked="{Binding IsEnabled, Mode=TwoWay}" VerticalAlignment="Center" />
                </Grid>
            </DataTemplate>
            """;
        return (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(templateXaml);
    }
}

// ---------- 卡片模型 ----------

public sealed class ProviderCard : System.ComponentModel.INotifyPropertyChanged
{
    private StoredProvider _source;

    public ProviderCard(
        StoredProvider source,
        bool hasConfiguredApiKey,
        int providerCredentialCount = 0,
        int enabledProviderCredentialCount = 0)
    {
        _source = source;
        HasConfiguredApiKey = hasConfiguredApiKey;
        ProviderCredentialCount = providerCredentialCount;
        EnabledProviderCredentialCount = enabledProviderCredentialCount;
    }

    public StoredProvider Source => _source;
    public bool IsPersisted => true;
    public bool HasConfiguredApiKey { get; }
    public int ProviderCredentialCount { get; }
    public int EnabledProviderCredentialCount { get; }
    public bool IsOAuth => _source.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth;
    public bool IsAcp => _source.Kind == ProviderKind.AcpAgent;
    public Visibility ApiProviderVisibility => !IsOAuth && !HasConfiguredApiKey ? Visibility.Collapsed : Visibility.Visible;
    public Visibility DeleteProviderVisibility => Visibility.Visible;
    public Visibility ToggleProviderVisibility => !IsOAuth && !HasConfiguredApiKey
        ? Visibility.Collapsed
        : Visibility.Visible;
    public string SetupStatus => IsAcp
            ? "点击卡片配置 CLI，配置后添加模型"
            : _source.Protocol == UpstreamProtocol.SystemOne
                ? HasConfiguredApiKey ? "缺少有效的 System One 地址 · 点击卡片设置" : "缺少 API Key · 点击卡片设置"
                : !IsOAuth && !HasConfiguredApiKey
                    ? "缺少 API Key · 点击卡片设置"
                : _source.CredentialStrategy != ProviderCredentialStrategy.LegacySingle && ProviderCredentialCount > 0 && EnabledProviderCredentialCount == 0
                    ? $"已导入 {ProviderCredentialCount} 把 Key（均未启用）· 点击卡片管理"
                    : string.Empty;
    public Visibility SetupStatusVisibility => string.IsNullOrEmpty(SetupStatus) ? Visibility.Collapsed : Visibility.Visible;
    public string Name => _source.Name;
    public string StateText => _source.Enabled ? "已启用" : "已停用";
    public string StateControlName => $"{Name} 启用状态";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    internal void ApplySortOrder(int sortOrder) => _source = _source with { SortOrder = sortOrder };

    /// <summary>开关切换后更新状态文字，不重建集合。</summary>
    public void ApplyEnabled(bool enabled)
    {
        _source = _source with { Enabled = enabled };
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StateText)));
    }
}

public sealed class ProviderModelCard : System.ComponentModel.INotifyPropertyChanged
{
    private static readonly SolidColorBrush TransparentBorderBrush = new(Microsoft.UI.Colors.Transparent);
    private readonly string _providerName;
    private readonly ProviderKind _providerKind;
    private readonly bool _isBasalt;
    private readonly int _contextWindowTokens;
    private StoredProviderModel _source;
    private bool _basaltRunningInstance;
    private bool _basaltModelRunning;
    private BasaltPendingModelChange? _basaltPendingChange;
    private string? _basaltFileName;
    private int? _basaltDraftContextTokens;
    private bool _isSelectedForEdit;

    public ProviderModelCard(
        StoredProviderModel source,
        string providerName,
        ProviderKind providerKind,
        int contextWindowTokens)
    {
        _source = source;
        _providerName = providerName;
        _providerKind = providerKind;
        _contextWindowTokens = contextWindowTokens;
        _isBasalt = providerKind == ProviderKind.Basalt;
    }

    public StoredProviderModel Source => _source;
    public bool IsBasalt => _isBasalt;
    public Visibility BasaltStateVisibility => _isBasalt ? Visibility.Visible : Visibility.Collapsed;
    public bool IsEnabledOn => _source.Enabled;
    public Microsoft.UI.Xaml.Visibility FastModeVisibility => _providerKind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;
    public bool UseFastMode => _source.UseFastMode;
    public string DisplayName => _source.DisplayName;
    public string PublicModelId => "〔" + (string.IsNullOrWhiteSpace(_source.PublicModelId) ? _source.UpstreamModelId : _source.PublicModelId) + "〕";
    public string DetailText => _providerName + " · " + _source.UpstreamModelId + " · [" + (_source.PrimaryModelType?.ToString() ?? "TextGeneration") + "]";
    public string ProtocolText => DecisionModelProtocolPolicy.IsDecisionModel(
        GatewayConfigurationJson.DeserializeModelTypes(_source.ModelTypesJson), _source.PrimaryModelType)
        ? "决策协议：" + (_source.Protocol is { } protocol && DecisionModelProtocolPolicy.IsSupported(protocol)
            ? DecisionModelProtocolPolicy.LabelFor(protocol)
            : "未明确（按 System One 兼容读取）")
        : string.Empty;
    public Microsoft.UI.Xaml.Visibility ProtocolVisibility => DecisionModelProtocolPolicy.IsDecisionModel(
        GatewayConfigurationJson.DeserializeModelTypes(_source.ModelTypesJson), _source.PrimaryModelType)
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string ContextText
    {
        get
        {
            if (_isBasalt && _basaltDraftContextTokens is int draftTokens && draftTokens > 0 && draftTokens != _contextWindowTokens)
                return $"上下文：{draftTokens / 1000}k（待部署）";
            return $"上下文：{_contextWindowTokens / 1000}k";
        }
    }
    private CodexOAuthModelPreset? NativeInputPreset => CodexOAuthModelPresets.TryGet(_providerKind, _source.UpstreamModelId);
    public Visibility NativeInputVisibility => NativeInputPreset is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NativeAudioVisibility => NativeInputPreset is { NativeAudio: true } ? Visibility.Visible : Visibility.Collapsed;
    public string ArchitectureText => ModelCatalogPresets.TryGet(_source.UpstreamModelId) is { } info
        ? $"架构：{info.Architecture} · 参数：{info.Parameters} · 上下文：{info.ContextWindow}"
        : "架构：暂无内置资料";
    public string PriceText
    {
        get
        {
            var pricing = GatewayConfigurationJson.DeserializePricing(_source.PricingJson) ?? ModelPricePresets.TryGet(_source.UpstreamModelId, _providerKind);
            var compositeCost = CompositeModelCost.CalculateCnyPerHundredMillionTokens(pricing);
            var prefix = _providerKind == ProviderKind.CodexOAuth ? string.Empty : "综合成本：";
            return compositeCost is { } cost
                ? $"{prefix}¥{cost.ToString("N2", CultureInfo.CurrentCulture)} / 亿 Token"
                : _providerKind == ProviderKind.CodexOAuth ? "成本未知" : $"{prefix}未知";
        }
    }
    public Microsoft.UI.Xaml.Visibility PriceVisibility =>
        _isBasalt && GatewayConfigurationJson.DeserializePricing(_source.PricingJson) is null
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;
    public string BasaltDetailText => _isBasalt && !string.IsNullOrWhiteSpace(_basaltFileName) ? _basaltFileName : string.Empty;
    public Microsoft.UI.Xaml.Visibility BasaltDetailVisibility =>
        _isBasalt && !string.IsNullOrWhiteSpace(_basaltFileName)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string DeleteButtonText => _isBasalt ? "移除" : "删除";
    public string? DeleteToolTip => _isBasalt ? "仅从配置和模型列表移除，不删除磁盘文件" : null;
    public bool CanTest => !_isBasalt || _basaltModelRunning;
    public string? TestToolTip => _isBasalt && !_basaltModelRunning ? "启动并验证模型后，才能测试。" : null;
    public bool CanToggleEnabled => !_isBasalt || !_basaltRunningInstance;
    public Visibility DeleteModelVisibility =>
        _providerKind == ProviderKind.BailianTokenPlan && MainPage.FindBailianNativeIdentity(_source) is not null
            ? Visibility.Collapsed : Visibility.Visible;
    public string? ToggleToolTip => _isBasalt && _basaltRunningInstance
        ? "请先在左侧点击「卸载」关闭当前实例，再切换模型。"
        : null;
    public Brush CardBorderBrush => _isBasalt && _isSelectedForEdit &&
        Application.Current?.Resources.TryGetValue("AccentFillColorDefaultBrush", out var resource) == true &&
        resource is Brush accent
        ? accent
        : TransparentBorderBrush;
    public Thickness CardBorderThickness => _isBasalt && _isSelectedForEdit ? new Thickness(1.5) : new Thickness(0);
    public string StateText
    {
        get
        {
            if (!_isBasalt) return _source.Enabled ? "已启用" : "已停用";
            var enabledText = _source.Enabled ? "已启用" : "未启用";
            if (_basaltPendingChange == BasaltPendingModelChange.Added)
                return "待部署 · " + enabledText;
            if (_basaltPendingChange == BasaltPendingModelChange.Modified)
                return (_basaltModelRunning ? "运行中" : "未运行") + " · 已修改待部署";
            if (_basaltPendingChange == BasaltPendingModelChange.Removed)
                return "待移除 · 重新部署后下线";
            return (_basaltModelRunning ? "运行中 · " : "未运行 · ") + enabledText;
        }
    }
    public string ToggleText => _source.Enabled ? "停用" : "启用";
    public string CardAccessibleName => ModelCardInteractionRules.BuildCardAccessibleName(DisplayName, StateText);
    public string StateControlName => $"{DisplayName} 启用状态";
    public string FastModeControlName => $"{DisplayName} Fast 模式";
    public string TestSummaryText
    {
        get => ProviderBasicTestSummary.Format(GatewayConfigurationJson.DeserializeTestResults(_source.TestResultsJson), hideUntested: true);
    }
    public Visibility TestSummaryVisibility => TestSummaryText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    internal void ApplySortOrder(int sortOrder) => _source = _source with { SortOrder = sortOrder };

    /// <summary>开关切换后更新状态文字，不重建集合。</summary>
    public void ApplyEnabled(bool enabled)
    {
        _source = _source with { Enabled = enabled };
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Source)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEnabledOn)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StateText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CardAccessibleName)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ToggleText)));
    }

    public void ApplyBasaltState(
        bool isRunningInstance,
        bool isModelRunning,
        BasaltPendingModelChange? pendingChange,
        string? fileName,
        int? draftContextTokens,
        bool isSelectedForEdit)
    {
        _basaltRunningInstance = isRunningInstance;
        _basaltModelRunning = isModelRunning;
        _basaltPendingChange = pendingChange;
        _basaltFileName = fileName;
        _basaltDraftContextTokens = draftContextTokens;
        _isSelectedForEdit = isSelectedForEdit;

        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StateText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CardAccessibleName)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ContextText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BasaltDetailText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BasaltDetailVisibility)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CanTest)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TestToolTip)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CanToggleEnabled)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ToggleToolTip)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CardBorderBrush)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CardBorderThickness)));
    }

    public void ApplyUseFastMode(bool enabled)
    {
        _source = _source with { UseFastMode = enabled };
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Source)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(UseFastMode)));
    }
}

public sealed class LocalApiKeyCard : System.ComponentModel.INotifyPropertyChanged
{
    private StoredLocalApiKey _source;

    public LocalApiKeyCard(StoredLocalApiKey source)
    {
        _source = source;
    }

    public StoredLocalApiKey Source => _source;
    public string Name => _source.Name;
    public bool IsEnabled => _source.Enabled;
    public string KeyHashPrefix => "sk-local-" + (_source.KeyHash.Length > 12 ? _source.KeyHash[..12] : _source.KeyHash);
    public string DetailText => "创建 " + _source.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm") +
                                (_source.LastUsedAtUtc is { } last ? " · 最近使用 " + last.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : " · 未使用") +
                                " · " + (_source.Enabled ? "已启用" : "已停用");

    /// <summary>开关切换后更新状态并通知视觉绑定（不重建集合）。</summary>
    public void ApplyEnabled(bool enabled)
    {
        _source = _source with { Enabled = enabled };
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Source)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEnabled)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DetailText)));
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed class RequestLogEntry(UsageRecord record, StoredGatewaySnapshot? snapshot)
{
    private static readonly Dictionary<string, string> ProviderNames = new(StringComparer.OrdinalIgnoreCase);

public string TimeText => record.StartedAt.ToLocalTime().ToString("HH:mm:ss");
    public string StatusText => record.FinalStatusCode switch
    {
        >= 200 and < 300 => $"✓{record.FinalStatusCode}",
        499 => "✓取消",
        _ => $"✗{record.FinalStatusCode}"
    };
    public string ModelText => RequestLogModelText.Resolve(record, snapshot);

    private readonly Lazy<string> _serviceTierDetails = new(() => RequestLogModelText.ResolveServiceTierDetails(record, snapshot));
    public bool IsServiceTierDetailsExpanded { get; set; }
    public string ServiceTierDetails => _serviceTierDetails.Value;
    public Visibility ServiceTierDetailsVisibility => ServiceTierDetails.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public string ModelToolTip => RequestLogModelText.HasRaceDetails(record, snapshot)
        ? RequestLogModelText.ResolveRaceTooltip(record, snapshot)
        : string.Empty;

    /// <summary>完整请求明细，供请求日志页使用。</summary>
    public string UsageText => string.Join(" · ", BuildDetailParts());

    /// <summary>首页最近请求明细，不重复显示流式状态。</summary>
    public string RecentUsageText => string.Join(" · ", BuildDetailParts(includeStreaming: false));

/// <summary>从缓存开始的用量段：缓存·输入(非缓存)·输出·TTFT·耗时·流式。未知段整段跳过。</summary>
private IEnumerable<string> BuildDetailParts(bool includeStreaming = true)
    {
        var winner = record.Attempts.FirstOrDefault(static attempt => attempt.IsWinner) ?? record.Attempts.FirstOrDefault();
        if (winner is null)
        {
            var fallbackParts = new List<string> { "未发起上游请求" };
            if (record.DurationMilliseconds is { } noWinnerDuration)
            {
                fallbackParts.Add(DisplayFormatters.FormatDurationMilliseconds(noWinnerDuration, 1));
            }

            return fallbackParts;
        }

        var parts = new List<string>();
        if (winner.Tokens.CachedReadTokens is { } cachedRead)
        {
            parts.Add($"缓存 {DisplayFormatters.FormatTokens(cachedRead)}");
        }

        if (winner.Tokens.InputTokens is { } input)
        {
            // OpenAI 风格 prompt_tokens 包含 cached_tokens：输入只显示非缓存命中部分。
            var freshInput = winner.Tokens.CachedReadTokens is { } cached ? Math.Max(0, input - cached) : input;
            parts.Add($"输入 {DisplayFormatters.FormatTokens(freshInput)}");
        }

        if (winner.Tokens.OutputTokens is { } output)
        {
            parts.Add($"输出 {DisplayFormatters.FormatTokens(output)}");
        }

        if (winner.TimeToFirstMeaningfulOutputMilliseconds is { } ttft)
        {
            parts.Add($"首字延迟 {DisplayFormatters.FormatDurationMilliseconds(ttft, 1)}");
        }

        if (record.DurationMilliseconds is { } duration)
        {
            parts.Add(DisplayFormatters.FormatDurationMilliseconds(duration, 1));
        }

        if (includeStreaming)
        {
            parts.Add(record.IsStreaming ? "流式" : "非流式");
        }

        return parts;
    }
    public string CostText
    {
        get
        {
            var cost = UsageCostConversion.SumToReportingCny(record.Attempts);
            if (cost is { } value)
            {
                return DisplayFormatters.FormatCost(value, 2);
            }

            // 失败请求（上游 4xx/5xx）没有 usage，成本无从计算——与「已标价但缺数据」区分开。
            var succeeded = record.FinalStatusCode is >= 200 and < 300;
            return succeeded ? "成本未知" : "失败";
        }
    }

    /// <summary>失败请求整卡淡红底（15% 语义红，深浅主题下都可辨识）。</summary>
    public Microsoft.UI.Xaml.Media.Brush? CardStatusFill
    {
        get
        {
            if (record.FinalStatusCode is >= 200 and < 300)
            {
                return null;
            }

            return new Microsoft.UI.Xaml.Media.SolidColorBrush(new Windows.UI.Color { A = 0x26, R = 0xC4, G = 0x2B, B = 0x1C });
        }
    }
}

public sealed class RaceMemberRow(StoredProviderModel model, bool isEnabled) : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isEnabled = isEnabled;

    public StoredProviderModel Model { get; } = model;
    public string DisplayName => Model.DisplayName;
    public string Detail => Model.ProviderId + " · " + Model.UpstreamModelId;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled != value)
            {
                _isEnabled = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEnabled)));
            }
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed class SearchProviderCard : System.ComponentModel.INotifyPropertyChanged
{
    private StoredSearchProvider _source;
    private StoredSearchQuota? _quota;

    public SearchProviderCard(StoredSearchProvider source, StoredSearchQuota? quota = null)
    {
        _source = source;
        _quota = quota;
    }

    public StoredSearchProvider Source => _source;
    public string TestLabel => $"测试 {Name}";
    public string EditLabel => $"编辑 {Name}";
    public string DeleteLabel => $"删除 {Name}";
    public string ToggleLabel => $"启用 {Name}";
    public string Id => _source.Id;
    public string Name => _source.Name;
    public string Kind => _source.Kind;
    public string EndpointUrl => _source.EndpointUrl;
    public bool IsEnabled => _source.Enabled;
    public int Priority => _source.Priority;
    public int Weight => _source.Weight;

    public string KindBadge => _source.Kind switch
    {
        "Tavily" => "Tavily",
        "Bailian" => "百炼",
        "Metaso" => "秘塔",
        "Yuanbao" => "元宝搜索",
        "Serper" => "Serper",
        "Brave" => "Brave",
        "SearXNG" => "SearXNG",
        "Mcp" => "MCP 服务",
        _ => "自定义 HTTP"
    };

    public string DetailText
    {
        get
        {
            var parts = new List<string> { $"优先级 {_source.Priority}", $"权重 {_source.Weight}" };
            if (_source.DailyLimit.HasValue)
            {
                var usedToday = _quota?.UsedToday ?? 0;
                parts.Add($"今日: {usedToday}/{_source.DailyLimit.Value}");
            }
            if (_source.MonthlyLimit.HasValue)
            {
                var usedMonth = _quota?.UsedThisMonth ?? 0;
                parts.Add($"本月: {usedMonth}/{_source.MonthlyLimit.Value}");
            }
            if (_source.CostPerSearch.HasValue && _source.CostPerSearch.Value > 0)
            {
                parts.Add($"单次: ¥{_source.CostPerSearch.Value:F3}");
            }
            else
            {
                parts.Add("免费/包月");
            }
            return string.Join(" · ", parts);
        }
    }

    public void ApplyEnabled(bool enabled)
    {
        _source = _source with { Enabled = enabled };
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEnabled)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DetailText)));
    }

    public void ApplyQuota(StoredSearchQuota quota)
    {
        _quota = quota;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DetailText)));
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
