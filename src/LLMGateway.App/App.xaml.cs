using System.Runtime.InteropServices;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ToDo;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using LLMGateway.Server;
using LLMGateway.Server.Logging;
using LLMGateway.Server.ProgressChecks;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace LLMGateway.App;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// The Kestrel gateway is hosted in this process so a single exe serves both the
/// management UI and the OpenAI-compatible API.
/// </summary>
public partial class App : Application, IProjectMemoryGatewayStatus, IEmbeddedGatewayServicesProvider, IProjectMemoryWindowHost
{
    private MainWindow? _window;
    private InspirationWindow? _inspirationWindow;

    internal async Task ReloadPortablePreferencesAsync()
    {
        await MainWindowBackgroundPreferences.ReloadAfterSyncAsync();
        if (_inspirationWindow is { } window) await window.ReloadPortablePreferencesAsync();
        if (_window?.CurrentPage is { } page) await page.ReloadPortableSidebarSettingsAsync();
    }

    internal void ApplySidebarTabVisibility(string value)
        => _inspirationWindow?.ApplySidebarTabVisibility(value, fromSettings: true);
    private WebApplication? _gateway;
    private TrayIcon? _trayIcon;
    private IntPtr _ownedTrayIconHandle;
    private SingleInstanceGuard? _singleInstance;
    private bool _pendingActivate;
    private bool _pendingInstallerExit;
    private IntPtr _mainWindowHandle;
    private volatile bool _mainWindowVisible = true;
    private bool _isExiting;
    private readonly SemaphoreSlim _gatewayLock = new(1, 1);
    private readonly ProgressCheckController _progressChecks = new();
    // Initialized only by the primary interactive application before constructing its windows.
    private IDataDirectoryProvider _dataDirectories = null!;
    private SqliteGatewayConfigurationRepository _configurationRepository = null!;
    internal WebDavAutoSyncController? WebDavAutoSync { get; private set; }
    private CodexQuotaProtectionCoordinator _codexQuotaProtectionCoordinator = null!;
    private volatile bool _codexQuotaProtectionEnabled = true;
    private volatile bool _codexQuotaProtectionSmartEnabled = true;
    private long _codexQuotaProtectionIntentRevision;
    private int _codexQuotaProtectionWritesInFlight;
    private FreshInstallLocalKeyBootstrap? _freshInstallLocalKey;
    private SidebarCostDataSource? _quotaSource;
    internal SidebarCostDataSource QuotaSource => _quotaSource ??=
        new SidebarCostDataSource(_dataDirectories, () => (GatewayRunning, GatewayPort));
    private bool _gatewayPortLoaded;

    /// <summary>True once the in-process Kestrel gateway is listening.</summary>
    public bool GatewayRunning { get; private set; }

    internal (bool IsGatewayRunning, bool IsMcpEnabled, bool HasEnabledLocalApiKey) GetLiveGatewayMcpState()
    {
        var gateway = _gateway;
        if (!GatewayRunning || gateway is null)
        {
            return (false, false, false);
        }

        var runtime = gateway.Services.GetService<GatewayRuntimeConfiguration>();
        return (
            true,
            runtime?.McpEnabled == true,
            runtime?.HasEnabledLocalApiKey() == true);
    }

    internal Task StopProgressChecksForMcpUnavailableAsync()
        => StopProgressChecksAsync();

    internal GatewayReloadWatcher? GetRunningGatewayReloadWatcher()
        => GatewayRunning ? _gateway?.Services.GetService<GatewayReloadWatcher>() : null;

    internal bool DefaultLocalKeyInitializationFailed { get; private set; }

    /// <summary>当前内嵌网关监听端口；启动前由首页从 app_settings 设置。</summary>
    public int GatewayPort { get; private set; } = GatewayHost.DefaultPort;

    /// <summary>主窗口句柄，供设置页的文件选择器在解包 WinUI 进程中初始化。</summary>
    internal IntPtr MainWindowHandle => _mainWindowHandle;

    internal bool IsMainWindowVisible => _mainWindowVisible;

    internal ElementMarkerSettings ElementMarkerPreferences { get; private set; } = null!;
    internal MainWindowBackgroundImageStore MainWindowBackgroundImageStore { get; private set; } = null!;
    internal MainWindowBackgroundSettings MainWindowBackgroundPreferences { get; private set; } = null!;
    internal UiTypographySettings UiTypographyPreferences { get; private set; } = null!;

    internal ProgressCheckController ProgressChecks => _progressChecks;

    /// <summary>Executes a catalog-approved model through the embedded gateway without loopback HTTP.</summary>
    public Task<InternalModelExecutionResult> ExecuteInternalModelAsync(
        string rawJson,
        string requestId,
        CancellationToken cancellationToken = default,
        LLMGateway.Core.ReasoningEffort? defaultReasoningEffort = null)
    {
        var services = _gateway?.Services
            ?? throw new InvalidOperationException("The embedded gateway is not running.");
        return services.GetRequiredService<InternalModelExecutionService>()
            .ExecuteAsync(rawJson, requestId, cancellationToken, defaultReasoningEffort);
    }

    /// <summary>Exposes the embedded gateway services to host-local management pages while it is running.</summary>
    public IServiceProvider? GetEmbeddedGatewayServices() => _gateway?.Services;

    public Task<LLMGateway.Core.Inspirations.InspirationPriorityDecisionSettings> GetInspirationPriorityDecisionSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        var services = _gateway?.Services
            ?? throw new InvalidOperationException("The embedded gateway is not running.");
        return services.GetRequiredService<LLMGateway.Server.IInspirationPriorityDecisionService>()
            .GetSettingsAsync(cancellationToken);
    }

    public Task<LLMGateway.Core.Inspirations.InspirationPriorityDecisionResult> ExecuteInspirationPriorityDecisionAsync(
        LLMGateway.Core.Inspirations.InspirationPriorityDecisionSettings settings,
        LLMGateway.Core.Inspirations.InspirationPriorityDecisionInput input,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var services = _gateway?.Services
            ?? throw new InvalidOperationException("The embedded gateway is not running.");
        return services.GetRequiredService<LLMGateway.Server.IInspirationPriorityDecisionService>()
            .ExecuteAsync(settings, input, requestId, cancellationToken);
    }

    /// <summary>设置或更新内嵌网关监听端口。端口变更会在下次启动时生效。</summary>
    public void SetGatewayPort(int port)
    {
        if (port is < 1 or > 65_535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        GatewayPort = port;
    }

    /// <summary>关闭主窗口后是否最小化到托盘保持运行（设置页可切换）。</summary>
    public static bool CloseToTrayEnabled { get; set; } = true;

    /// <summary>Raised when the gateway starts or stops so pages can refresh their status.</summary>
    public event Action? GatewayStatusChanged;

    /// <summary>Raised when the configured inspiration review model or its availability changes.</summary>
    public event Action? InspirationReviewModelChanged;

    public string? InspirationReviewModelId { get; private set; }
    public bool InspirationReviewModelAvailable { get; private set; }

    public void SetInspirationReviewModelState(string? modelId, bool isAvailable)
    {
        if (string.Equals(InspirationReviewModelId, modelId, StringComparison.Ordinal) &&
            InspirationReviewModelAvailable == isAvailable)
            return;
        InspirationReviewModelId = modelId;
        InspirationReviewModelAvailable = isAvailable;
        InspirationReviewModelChanged?.Invoke();
    }

    private readonly SilentSession? _session;
    internal Task InitialGatewayTransition { get; private set; } = Task.CompletedTask;

    public App() : this(null) { }

    internal App(SilentSession? session)
    {
        _session = session;
        if (session?.Host is { } host)
        {
            _gateway = host;
            _progressChecks = session.Checks;
            GatewayPort = session.Port;
            _gatewayPortLoaded = true;
            GatewayRunning = true;
        }
        InitializeComponent();
        UnhandledException += (_, args) => WriteDiagnosticLog(GatewayLogEvent.UnhandledException, args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => WriteDiagnosticLog(GatewayLogEvent.UnhandledException, args.ExceptionObject as Exception);
    }

    public MicrosoftToDoAccountService MicrosoftToDoAccount { get; private set; } = null!;

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        if (Environment.GetCommandLineArgs().Any(argument =>
                string.Equals(argument, "/installer-shutdown", StringComparison.OrdinalIgnoreCase)))
        {
            var exited = SingleInstanceGuard.SignalInstallerExitAndWait(TimeSpan.FromSeconds(20));
            Environment.Exit(exited ? 0 : 1);
            return;
        }

        // 防止重复启动：必须最先执行，任何窗口/网关创建之前。
        // 第二个实例只负责唤醒第一个实例的主窗口，然后立即退出本进程。
        _singleInstance = _session?.Instance ?? new SingleInstanceGuard(exception => WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception));
        if (!_singleInstance.IsFirstInstance)
        {
            var signaled = SingleInstanceGuard.SignalFirstInstance();
            if (!signaled)
            {
                // 事件不可用（极端竞态/ACL 异常）：至少给出可见反馈，避免「双击无响应」。
                MessageBoxW(IntPtr.Zero, "LLM Gateway 已在运行。", "LLM Gateway", 0x40 /*MB_ICONINFORMATION*/);
            }

            this.Exit();
            // 不依赖 WinUI 退出时序：第二实例未创建任何窗口/宿主，直接终止是安全的。
            Environment.Exit(0);
            return;
        }

        if (_session is null)
        {
            _singleInstance.ActivateRequested += OnSecondInstanceActivation;
            _singleInstance.InstallerExitRequested += OnInstallerExitRequested;
        }

        try
        {
            _dataDirectories = GatewayDataDirectories.Default;
            _configurationRepository = new SqliteGatewayConfigurationRepository(_dataDirectories);
            PrepareAgentProgress();
            ElementMarkerPreferences = new ElementMarkerSettings(
                key => Task.Run(async () =>
                {
                    await _configurationRepository.InitializeAsync();
                    return await _configurationRepository.GetAppSettingAsync(key);
                }),
                (key, value) => _configurationRepository.SetAppSettingAsync(key, value),
                exception => WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, "ElementMarkerSettings"));
            MainWindowBackgroundImageStore = new MainWindowBackgroundImageStore(_dataDirectories);
            MainWindowBackgroundPreferences = new MainWindowBackgroundSettings(
                keys => Task.Run(async () =>
                {
                    await _configurationRepository.InitializeAsync();
                    return await _configurationRepository.GetAppSettingsAsync(keys);
                }),
                values => _configurationRepository.SetAppSettingsAsync(values),
                MainWindowBackgroundImageStore,
                exception => WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, "MainWindowBackgroundSettings"));
            UiTypographyPreferences = AppTypographyResources.InitializeStartup(
                Resources,
                keys => Task.Run(async () =>
                {
                    await _configurationRepository.InitializeAsync();
                    return await _configurationRepository.GetAppSettingsAsync(keys);
                }),
                values => _configurationRepository.SetAppSettingsAsync(values),
                exception => WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, "UiTypographySettings"));
            MainWindowBackgroundPreferences.Changed += () =>
                DropdownGlass.SetPreferences(MainWindowBackgroundPreferences.MaterialStyle, MainWindowBackgroundPreferences.Mode);
            GatewayDialog.AttachDialogAppearance = (dialog, root) =>
                WindowBackdropCoordinator.AttachSharedDialogAppearance(
                    dialog,
                    root,
                    () => (MainWindowBackgroundPreferences.MaterialStyle, MainWindowBackgroundPreferences.Mode));
            MicrosoftToDoAccount = new MicrosoftToDoAccountService(
                _configurationRepository,
                new WindowsDpapiSecretProtector(),
                MicrosoftToDoClientConfiguration.DefaultClientId);
            _codexQuotaProtectionCoordinator = new CodexQuotaProtectionCoordinator(
                (key, cancellationToken) => _configurationRepository.GetAppSettingAsync(key, cancellationToken),
                (settings, cancellationToken) => _configurationRepository.SetAppSettingsAsync(settings, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            ReportDataDirectoryStartupFailure(exception);
            _singleInstance.Dispose();
            _singleInstance = null;
            this.Exit();
            Environment.Exit(1);
            return;
        }

        try
        {
            _freshInstallLocalKey = new FreshInstallLocalKeyBootstrap(_dataDirectories);
            _freshInstallLocalKey.Prepare();
        }
        catch (Exception exception)
        {
            _freshInstallLocalKey = null;
            DefaultLocalKeyInitializationFailed = true;
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception);
        }

        // 允许 Win32 弹出菜单（托盘菜单）跟随系统深色主题；WinUI 3 unpackaged 标准做法。
        SetPreferredAppMode(2 /* AllowDark */);
        var isSilent = AutoStartManager.IsSilentLaunch(Environment.GetCommandLineArgs());
        _mainWindowVisible = !isSilent;
        _ = EnsureQuotaResetNotificationSettingLoadedAsync();
        _ = UiAsyncEventGuard.RunSafeAsync(ElementMarkerPreferences.LoadAsync, "ElementMarkerSettings.Load");
        _ = UiAsyncEventGuard.RunSafeAsync(MainWindowBackgroundPreferences.LoadAsync, "MainWindowBackgroundSettings.Load");
        _window = new MainWindow();
        _window.SetHostVisible(_mainWindowVisible);
        WebDavAutoSync = new(_configurationRepository, _dataDirectories);
        var appWindow = _window.AppWindow;
        appWindow.Closing += OnAppWindowClosing;
        appWindow.Changed += OnMainPresenterChanged;
        _window.Closed += OnWindowClosed;

        // App owns startup. Opening a deferred page must never undo an explicit tray stop.
        if (_session?.StopRequested == true)
            InitialGatewayTransition = StopAndRefreshAsync();
        else if (_gateway is null)
            InitialGatewayTransition = StartGatewayAsync();

        if (!isSilent)
        {
            _window.EnsureMainPage();
            _window.Activate();
        }

        // 极端竞态：激活请求先于窗口创建到达。窗口就绪后补一次恢复。
        if (_pendingActivate)
        {
            _pendingActivate = false;
            ShowMainWindow();
        }

        CreateTrayIcon();
        _session?.Attach(OnSecondInstanceActivation, OnInstallerExitRequested);
        UpdateTrayTip();
        if (_session?.Sidebar == true) ShowInspirationWindow();
        _ = InitializeWebDavAutoSyncAsync();
        _agentProgressInitialization = InitializeAgentProgressAsync();
        if (isSilent)
            _ = CompleteSilentStartupAsync();

        // 安装器退出请求若早于窗口就绪到达，则在启动流程结束后立即执行有序退出。
        if (_pendingInstallerExit)
        {
            _pendingInstallerExit = false;
            _window.DispatcherQueue.TryEnqueue(ExitForInstaller);
        }
    }

    private async Task InitializeWebDavAutoSyncAsync()
    {
        try
        {
            await _configurationRepository.InitializeAsync();
            if (WebDavAutoSync is { } sync)
                await sync.RefreshScheduleAsync();
        }
        catch (Exception exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception);
        }
    }

    private async Task CompleteSilentStartupAsync()
    {
        try
        {
            await _configurationRepository.InitializeAsync();
            var closeToTray = await _configurationRepository.GetAppSettingAsync("CloseToTray");
            CloseToTrayEnabled = !string.Equals(closeToTray, "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, "SilentStartupSettings");
        }

        if (_isExiting || _mainWindowVisible)
            return;

        if (!CloseToTrayEnabled || _trayIcon?.IsAvailable != true || _mainWindowHandle == IntPtr.Zero)
        {
            ShowMainWindow();
            return;
        }

        HideToTray();
    }

    private static void ReportDataDirectoryStartupFailure(Exception exception)
    {
        var details = "无法打开 LLM Gateway 的数据目录。请检查安装目录的 data 文件夹与旧版 %LOCALAPPDATA%\\LLMGateway 是否冲突，以及迁移标记和目录写入权限。"
            + "\n\n请先备份并确认哪一份数据是正确的，不要删除数据库。必要时，将 LLMGATEWAY_DATA_DIRECTORY 设为已确认的可写绝对路径，再重新启动。";
        try
        {
            // The usual rolling log cannot open if the data root failed to initialize.
            // Never put the exception's message, paths or other raw contents in the log.
            var diagnostic = Path.GetTempFileName();
            File.WriteAllText(diagnostic, GatewayLogPrivacy.FormatException(GatewayLogEvent.ApplicationFailure, exception));
            details += $"\n\n启动诊断：{diagnostic}";
        }
        catch
        {
            // Diagnostics are optional. The startup error still needs to be visible.
        }
        MessageBoxW(IntPtr.Zero, details, "LLM Gateway 启动失败", 0x10 /*MB_ICONERROR*/);
    }

    private void OnSecondInstanceActivation()
    {
        // 来自 SingleInstanceGuard 监听线程；ShowMainWindow 内部会调度回 UI 线程。
        if (_window is null)
        {
            _pendingActivate = true; // 窗口尚未创建：OnLaunched 窗口就绪后补弹。
            return;
        }

        ShowMainWindow();
    }

    private void OnInstallerExitRequested()
    {
        var window = _window;
        if (window is null)
        {
            _pendingInstallerExit = true; // 窗口尚未创建：OnLaunched 窗口就绪后立即退出。
            return;
        }

        window.DispatcherQueue.TryEnqueue(ExitForInstaller);
    }

    private void ExitForInstaller()
    {
        // Preserve the normal save/discard/cancel choice. A hidden prompt cannot be answered.
        if (_window is MainWindow { CurrentPage: { } page } && page.HasProviderChangesBeforeExit())
            ShowMainWindow();
        ExitApp();
    }

    private void CreateTrayIcon()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            _mainWindowHandle = hwnd;
            _ownedTrayIconHandle = ExtractAppIcon();
            _trayIcon = new TrayIcon(
                hwnd,
                _ownedTrayIconHandle,
                "LLM Gateway",
                onOpen: ShowMainWindow,
                onInspiration: ShowInspirationWindow,
                onExit: ExitApp,
                isGatewayRunning: () => GatewayRunning,
                startGateway: StartGatewayAsync,
                stopGateway: StopAndRefreshAsync,
                hideWindow: HideToTray,
                onUnavailable: RestoreWindowIfTrayUnavailable);
            Program.SetQuotaResetTray(_trayIcon);
        }
        catch (Exception exception)
        {
            DisposeTrayIcon();
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception);
        }
    }

    private void RestoreWindowIfTrayUnavailable()
    {
        if (!_isExiting && !_mainWindowVisible)
            ShowMainWindow();
    }

    private void DisposeTrayIcon()
    {
        Program.SetQuotaResetTray(null);
        _trayIcon?.Dispose();
        _trayIcon = null;
        var icon = _ownedTrayIconHandle;
        _ownedTrayIconHandle = IntPtr.Zero;
        if (icon != IntPtr.Zero) DestroyIcon(icon);
    }

    internal Task ApplySidebarMinimumWidthAsync(int minimumWidthDip)
        => _inspirationWindow?.ApplyMinimumWidthAsync(minimumWidthDip) ?? Task.CompletedTask;

    /// <summary>Applies sidebar dimensions live, or persists the unlocked preference when it is closed.</summary>
    public async Task<SidebarResizeResult> TryResizeInspirationWindowAsync(
        int widthDip,
        int heightDip,
        string? persistedBoundsJson = null)
    {
        if (_inspirationWindow is { } window)
        {
            try
            {
                await window.ApplyCustomDimensionsAsync(widthDip, heightDip);
                return SidebarResizeResult.Applied;
            }
            catch (SidebarLayoutLockedException exception)
            {
                ShowMainWindow();
                await Task.Yield();
                if (_window is MainWindow { CurrentPage: { } page })
                    await page.ShowLayoutLockedMessageAsync(exception.Message);
                return SidebarResizeResult.Locked;
            }
        }

        var saved = persistedBoundsJson ??
            await _configurationRepository.GetAppSettingAsync(InspirationWindow.BoundsSettingKey);
        if (SidebarWindowLayout.ParseBounds(saved)?.Locked == true)
        {
            ShowMainWindow();
            await Task.Yield();
            if (_window is MainWindow { CurrentPage: { } page })
                await page.ShowLayoutLockedMessageAsync("侧边栏已锁定布局，请先在侧边栏解锁后再调整大小。");
            return SidebarResizeResult.Locked;
        }

        return SidebarResizeResult.PersistedWithoutLiveWindow;
    }

    public void ShowInspirationWindow()
    {
        var mainWindow = _window;
        if (mainWindow is null || _isExiting) return;
        mainWindow.DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if (_isExiting) return;
            mainWindow.EnsureMainPage();
            if (_inspirationWindow is null)
            {
                var window = new InspirationWindow();
                window.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_inspirationWindow, window))
                        _inspirationWindow = null;
                };
                _inspirationWindow = window;
            }

            await _inspirationWindow.RevealAsync();

        }, "App.ShowInspirationWindow"));
    }

    internal async Task ApplySidebarQuotaVisibilityAsync(SidebarQuotaVisibilitySettings visibility)
    {
        var window = _inspirationWindow;
        if (window is not null)
            await window.ApplyQuotaVisibilityAsync(visibility);
    }

    public Task NotifySidebarProjectsChangedAsync(
        string? archivedProjectId = null,
        IReadOnlyList<string>? archivedItemIds = null)
    {
        var window = _inspirationWindow;
        if (window is null || _isExiting)
            return Task.CompletedTask;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!window.DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            try
            {
                if (ReferenceEquals(_inspirationWindow, window) && !_isExiting)
                    await window.RefreshProjectsFromCatalogAsync(archivedProjectId, archivedItemIds);
            }
            finally
            {
                completion.TrySetResult();
            }
        }, "App.NotifySidebarProjectsChanged", _ => completion.TrySetResult())))
        {
            completion.TrySetResult();
        }

        return completion.Task;
    }

    internal Task ApplySidebarQuotaVisibilityIfOpenAsync(SidebarQuotaVisibilitySettings visibility)
        => _inspirationWindow is null
            ? Task.CompletedTask
            : ApplySidebarQuotaVisibilityAsync(visibility);

    internal async Task<CodexQuotaProtectionOperationResult> SetCodexQuotaProtectionAsync(bool enabled)
    {
        var previous = _codexQuotaProtectionEnabled;
        var previousSmart = _codexQuotaProtectionSmartEnabled;
        var intentRevision = SetCodexQuotaProtectionIntent(enabled);
        BeginCodexQuotaProtectionWrite();
        try
        {
            try
            {
                await _codexQuotaProtectionCoordinator.SetEnabledAsync(enabled);
            }
            catch (Exception exception)
            {
                WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, "SidebarQuotaProtection.Save");
                var persisted = new CodexQuotaProtectionState(previous, previousSmart);
                try
                {
                    persisted = await _codexQuotaProtectionCoordinator.LoadStateAsync();
                }
                catch (Exception readException)
                {
                    WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, readException, "SidebarQuotaProtection.ReadBack");
                }

                if (Interlocked.Read(ref _codexQuotaProtectionIntentRevision) == intentRevision)
                {
                    _codexQuotaProtectionEnabled = persisted.ManualEnabled;
                    _codexQuotaProtectionSmartEnabled = persisted.SmartEnabled;
                    await SyncSidebarQuotaProtectionToMainPageAsync(persisted.ManualEnabled, persisted.SmartEnabled);
                }

                return new(false, _codexQuotaProtectionEnabled, "保存额度保护设置失败，请重试。", _codexQuotaProtectionSmartEnabled);
            }

            if (Interlocked.Read(ref _codexQuotaProtectionIntentRevision) == intentRevision &&
                !await SyncSidebarQuotaProtectionToMainPageAsync(enabled, _codexQuotaProtectionSmartEnabled))
                return new(true, _codexQuotaProtectionEnabled, "额度保护已保存，主窗口暂未刷新。", _codexQuotaProtectionSmartEnabled);
            var current = _codexQuotaProtectionEnabled;
            var currentSmart = _codexQuotaProtectionSmartEnabled;
            return new(true, current, current ? "额度保护已开启。" : "额度保护已关闭。", currentSmart);
        }
        finally
        {
            UiAsyncEventGuard.RunSafe(EndCodexQuotaProtectionWrite, "SidebarQuotaProtection.EndWrite");
        }
    }

    private async Task<bool> SyncSidebarQuotaProtectionToMainPageAsync(bool enabled, bool smartEnabled)
    {
        try
        {
            await ApplyCodexQuotaProtectionStateToMainPageAsync(enabled, smartEnabled);
            return true;
        }
        catch (Exception exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, "SidebarQuotaProtection.SyncMainPage");
            return false;
        }
    }

    internal long SetCodexQuotaProtectionIntent(bool enabled)
        => SetCodexQuotaProtectionStateIntent(enabled, _codexQuotaProtectionSmartEnabled);

    internal long SetCodexQuotaProtectionSmartIntent(bool smartEnabled)
        => SetCodexQuotaProtectionStateIntent(_codexQuotaProtectionEnabled, smartEnabled);

    private long SetCodexQuotaProtectionStateIntent(bool enabled, bool smartEnabled)
    {
        _codexQuotaProtectionEnabled = enabled;
        _codexQuotaProtectionSmartEnabled = smartEnabled;
        return Interlocked.Increment(ref _codexQuotaProtectionIntentRevision);
    }

    internal async Task SaveAllCodexQuotaProtectionAsync(decimal fiveHourThreshold, decimal weeklyThreshold)
    {
        var intentRevision = Interlocked.Read(ref _codexQuotaProtectionIntentRevision);
        var enabled = _codexQuotaProtectionEnabled;
        var smartEnabled = _codexQuotaProtectionSmartEnabled;
        BeginCodexQuotaProtectionWrite();
        try
        {
            await _codexQuotaProtectionCoordinator.SaveAllAsync(enabled, smartEnabled, fiveHourThreshold, weeklyThreshold)
                .ConfigureAwait(false);
        }
        catch
        {
            if (Interlocked.Read(ref _codexQuotaProtectionIntentRevision) == intentRevision)
            {
                try
                {
                    var state = await _codexQuotaProtectionCoordinator.LoadStateAsync()
                        .ConfigureAwait(false);
                    _codexQuotaProtectionEnabled = state.ManualEnabled;
                    _codexQuotaProtectionSmartEnabled = state.SmartEnabled;
                    await ApplyCodexQuotaProtectionStateToMainPageAsync(state.ManualEnabled, state.SmartEnabled)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Preserve the original save exception; the UI will show its existing inline recovery message.
                }
            }

            throw;
        }
        finally
        {
            EndCodexQuotaProtectionWrite();
        }
    }

    internal async Task<bool> LoadCodexQuotaProtectionAsync()
        => (await LoadCodexQuotaProtectionStateAsync().ConfigureAwait(false)).ManualEnabled;

    internal async Task<CodexQuotaProtectionState> LoadCodexQuotaProtectionStateAsync()
    {
        var intentRevision = Interlocked.Read(ref _codexQuotaProtectionIntentRevision);
        var state = await _codexQuotaProtectionCoordinator.LoadStateAsync().ConfigureAwait(false);
        if (Interlocked.Read(ref _codexQuotaProtectionIntentRevision) == intentRevision)
        {
            _codexQuotaProtectionEnabled = state.ManualEnabled;
            _codexQuotaProtectionSmartEnabled = state.SmartEnabled;
        }
        return new(_codexQuotaProtectionEnabled, _codexQuotaProtectionSmartEnabled);
    }

    internal Task<CodexConnectionOperationResult> SetCodexConnectionAsync(bool connect, bool interactiveDialogs)
    {
        var window = _window as MainWindow;
        if (window is null)
            return Task.FromResult(new CodexConnectionOperationResult(false, false, "主窗口尚未就绪，请稍后重试。"));

        var completion = new TaskCompletionSource<CodexConnectionOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!window.DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            try
            {
                window.EnsureMainPage();
                var page = window.CurrentPage;
                if (page is null)
                {
                    completion.TrySetResult(new(false, false, "主窗口尚未就绪，请稍后重试。"));
                    return;
                }

                completion.TrySetResult(await page.SetCodexConnectionAsync(connect, interactiveDialogs));
            }
            catch
            {
                completion.TrySetResult(new(false, window.CurrentPage?.GetCodexConnectionQuickState().IsConnected ?? false,
                    "Codex 配置操作失败，请检查主窗口状态后重试。"));
            }

        }, "App.SetCodexConnection", exception => { completion.TrySetException(exception); })))
        {
            completion.TrySetResult(new(false, false, "主窗口暂时不可用，请稍后重试。"));
        }

        return completion.Task;
    }

    internal void PublishCodexConnectionState(MainPage source)
    {
        var window = _inspirationWindow;
        if (window is null) return;
        var state = source.GetCodexConnectionQuickState();
        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_inspirationWindow, window))
                window.ApplyCodexConnectionQuickState(state);
        });
    }

    internal async Task RefreshSidebarCodexQuickControlsAsync()
    {
        var window = _inspirationWindow;
        if (window is null) return;

        CodexQuotaProtectionState quotaProtectionState;
        try
        {
            quotaProtectionState = await LoadCodexQuotaProtectionStateAsync().ConfigureAwait(false);
        }
        catch
        {
            quotaProtectionState = new(_codexQuotaProtectionEnabled, _codexQuotaProtectionSmartEnabled);
        }

        SidebarCodexConnectionQuickState connectionState;
        try
        {
            connectionState = await GetCodexConnectionQuickStateAsync().ConfigureAwait(false);
        }
        catch
        {
            connectionState = new(false, false, false, "main_unavailable");
        }
        await ApplyCodexQuotaProtectionStateToMainPageAsync(quotaProtectionState.ManualEnabled, quotaProtectionState.SmartEnabled).ConfigureAwait(false);
        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_inspirationWindow, window))
                window.ApplyCodexQuickControlState(connectionState, quotaProtectionState.ManualEnabled, quotaProtectionState.SmartEnabled);
        });
    }

    private void ApplySidebarCodexQuotaProtectionState(bool enabled, bool smartEnabled, bool busy)
    {
        var window = _inspirationWindow;
        if (window is null) return;
        if (window.DispatcherQueue.HasThreadAccess)
        {
            window.ApplyCodexQuotaProtectionState(enabled, smartEnabled, busy);
            return;
        }
        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_inspirationWindow, window))
                window.ApplyCodexQuotaProtectionState(enabled, smartEnabled, busy);
        });
    }

    private void BeginCodexQuotaProtectionWrite()
    {
        Interlocked.Increment(ref _codexQuotaProtectionWritesInFlight);
        UiAsyncEventGuard.RunSafe(() => ApplySidebarCodexQuotaProtectionState(_codexQuotaProtectionEnabled, _codexQuotaProtectionSmartEnabled, busy: true),
            "SidebarQuotaProtection.BeginWrite");
    }

    private void EndCodexQuotaProtectionWrite()
    {
        var busy = Interlocked.Decrement(ref _codexQuotaProtectionWritesInFlight) > 0;
        ApplySidebarCodexQuotaProtectionState(_codexQuotaProtectionEnabled, _codexQuotaProtectionSmartEnabled, busy);
    }

    private Task ApplyCodexQuotaProtectionStateToMainPageAsync(bool enabled, bool smartEnabled)
    {
        var window = _window as MainWindow;
        if (window is null) return Task.CompletedTask;
        if (window.DispatcherQueue.HasThreadAccess)
        {
            window.CurrentPage?.ApplyCodexQuotaProtectionState(enabled, smartEnabled);
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!window.DispatcherQueue.TryEnqueue(() => UiAsyncEventGuard.RunSafe(() =>
        {
            window.CurrentPage?.ApplyCodexQuotaProtectionState(enabled, smartEnabled);
            completion.TrySetResult();
        }, "App.ApplyCodexQuotaProtectionState", exception => { completion.TrySetException(exception); })))
            completion.TrySetResult();
        return completion.Task;
    }

    private Task<SidebarCodexConnectionQuickState> GetCodexConnectionQuickStateAsync()
    {
        var window = _window as MainWindow;
        if (window is null)
            return Task.FromResult(new SidebarCodexConnectionQuickState(false, false, false, "主窗口尚未就绪，请稍后重试。"));
        if (window.DispatcherQueue.HasThreadAccess)
            return window.CurrentPage?.RefreshCodexConnectionQuickStateAsync()
                ?? Task.FromResult(new SidebarCodexConnectionQuickState(false, false, false, "主窗口尚未就绪，请稍后重试。"));

        var completion = new TaskCompletionSource<SidebarCodexConnectionQuickState>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!window.DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {completion.TrySetResult(
                window.CurrentPage is { } page
                    ? await page.RefreshCodexConnectionQuickStateAsync()
                    : new SidebarCodexConnectionQuickState(false, false, false, "主窗口尚未就绪，请稍后重试。"));
}, "App.GetCodexConnectionQuickState",
            exception => { completion.TrySetException(exception); },
            exception => { completion.TrySetCanceled(exception.CancellationToken); })))
            completion.TrySetResult(new(false, false, false, "主窗口暂时不可用，请稍后重试。"));
        return completion.Task;
    }


    internal static IntPtr ExtractAppIcon()
    {
        var path = Environment.ProcessPath ?? string.Empty;
        ExtractIconEx(path, 0, out var large, out var small, 1);
        if (large == IntPtr.Zero) return small;
        if (small != IntPtr.Zero && small != large) DestroyIcon(small);
        return large;
    }

    public void ShowMainWindow()
    {
        var window = _window;
        if (window is null)
        {
            return;
        }

        // This method is called by the Win32 tray callback, so marshal back to
        // the WinUI dispatcher before touching Window/WinRT objects. Win32
        // ShowWindow is kept as a best-effort reveal for a hidden HWND.
        window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => UiAsyncEventGuard.RunSafe(() =>
        {
            if (_isExiting) return;
            window.EnsureMainPage();
            if (_mainWindowHandle != IntPtr.Zero)
            {
                ShowWindow(_mainWindowHandle, 5 /*SW_SHOW*/);
                ShowWindow(_mainWindowHandle, 9 /*SW_RESTORE*/);
                BringWindowToTop(_mainWindowHandle);
                SetForegroundWindow(_mainWindowHandle);
            }

            window.Activate();
            SetMainWindowVisibility(isVisible: true);
            // Activate again after the native reveal so WinUI reclaims focus
            // when the window was hidden rather than merely minimized.
            window.DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isExiting && _mainWindowVisible)
                    UiAsyncEventGuard.RunSafe(window.Activate, "MainWindow.Activate");
            });
            GatewayStatusChanged?.Invoke();
        }, "MainWindow.Show"));
    }

    private void OnMainPresenterChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // A minimized HWND still counts as visible for tray ownership, but not for polling.
        if (_isExiting || !_mainWindowVisible || _window?.CurrentPage is not { } page) return;
        var minimized = sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } ||
                        (_mainWindowHandle != IntPtr.Zero && IsIconic(_mainWindowHandle));
        page.OnMainWindowVisibilityChanged(!minimized);
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private void SetMainWindowVisibility(bool isVisible)
    {
        if (_mainWindowVisible == isVisible)
        {
            return;
        }

        _mainWindowVisible = isVisible;
        if (_window is not MainWindow mainWindow)
        {
            return;
        }

        void NotifyMainPage(bool windowIsVisible)
        {
            mainWindow.SetHostVisible(windowIsVisible);
            if (mainWindow.CurrentPage is { } mainPage)
            {
                mainPage.OnMainWindowVisibilityChanged(windowIsVisible);
            }
        }

        var dispatcherQueue = mainWindow.DispatcherQueue;
        if (dispatcherQueue.HasThreadAccess)
        {
            NotifyMainPage(isVisible);
        }
        else
        {
            dispatcherQueue.TryEnqueue(() => NotifyMainPage(isVisible));
        }
    }

    private bool HideToTray()
    {
        if (_isExiting)
        {
            return false; // 放行：进程正在退出。
        }

        if (!CloseToTrayEnabled || _trayIcon?.IsAvailable != true || _mainWindowHandle == IntPtr.Zero)
        {
            return false; // 只有托盘可用时才隐藏窗口，避免把用户困在后台。
        }

        SetMainWindowVisibility(isVisible: false);
        ShowWindow(_mainWindowHandle, 0 /*SW_HIDE*/);
        return true;
    }

    /// <summary>设置或清除开机自启动（HKCU Run 键）。</summary>
    public static bool SetAutoStart(bool enabled, bool silent = false)
    {
        return AutoStartManager.SetAutoStart(enabled, silent, exception => WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception));
    }

    private bool _resolvingProviderChangesForExit;

    private void ExitApp() => _ = UiAsyncEventGuard.RunSafeAsync(() => ExitForUpdateAsync(null), nameof(ExitApp));

    private GatewayUpdateClient.VerifiedInstaller? _pendingUpdate;

    internal async Task<bool> ExitForUpdateAsync(GatewayUpdateClient.VerifiedInstaller? installer)
    {
        if (_isExiting || _resolvingProviderChangesForExit) return false;
        _resolvingProviderChangesForExit = true;
        try
        {
            if (_window is MainWindow { CurrentPage: { } page } && !await page.ResolveProviderChangesBeforeExitAsync()) return false;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _resolvingProviderChangesForExit = false;
        }
        _isExiting = true;
        DisposeTrayIcon();
        await StopAgentProgressAsync();
        await StopProgressChecksAsync();
        try
        {
            if (WebDavAutoSync is { } sync)
                await sync.StopAsync();
            if (installer is null)
                await StopGatewayAsync();
            else
                await StopGatewayCoreAsync(requireCleanStop: true);
        }
        catch (Exception exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.BackendShutdownFailure, exception);
            if (installer is not null)
            {
                installer.Dispose();
                installer = null;
                MessageBoxW(_mainWindowHandle, "网关未能正常停止。已取消更新，请重新打开后重试。", "LLM Gateway", 0x10);
            }
        }
        finally
        {
            if (_inspirationWindow is { } inspirationWindow)
                await inspirationWindow.CloseForApplicationExitAsync();
            _inspirationWindow = null;
            _pendingUpdate = installer;
            _window?.Close();
        }
        return true;
    }

    // Called only after the XAML message loop exits. No arbitrary command line, URL or package path
    // is accepted from another process. Inno Setup shows progress and won't restart the app.
    internal void LaunchPendingUpdate()
    {
        if (_pendingUpdate is not { } package) return;
        _pendingUpdate = null;
        using (package)
        {
            try
            {
                package.Launch(GetInstalledDirectory() ?? throw new InvalidOperationException());
            }
            catch (Exception)
            {
                MessageBoxW(IntPtr.Zero, "无法启动安装程序。请重新打开 LLM Gateway 检查更新。", "LLM Gateway", 0x10);
            }
        }
    }

    internal static string? GetInstalledDirectory()
    {
        try
        {
            const string key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{A4DD2E28-7463-4C51-9C6B-2B4171495BC2}_is1";
            using var registration = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
            return GatewayUpdateClient.ResolveInstallDirectory(
                registration?.GetValue("Inno Setup: App Path") as string,
                registration?.GetValue("DisplayVersion") as string,
                typeof(App).Assembly.GetName().Version!, Environment.ProcessPath);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task LoadGatewayPortAsync()
    {
        try
        {
            await _configurationRepository.InitializeAsync();
            var value = await _configurationRepository.GetAppSettingAsync(GatewayHost.PortSettingKey);
            GatewayPort = GatewayHost.ParsePort(value);
        }
        catch (Exception exception)
        {
            GatewayPort = GatewayHost.DefaultPort;
            WriteDiagnosticLog(GatewayLogEvent.BackendStartupFailure, exception);
        }
    }



    /// <summary>Starts the in-process Kestrel gateway. Safe to call multiple times.</summary>
    public async Task StartGatewayAsync()
    {
        await _gatewayLock.WaitAsync();
        WebApplication? host = null;
        try
        {
            if (_isExiting || _gateway is not null)
            {
                return;
            }

            if (!_gatewayPortLoaded)
            {
                await LoadGatewayPortAsync();
                _gatewayPortLoaded = true;
            }

            await EnsureQuotaResetNotificationSettingLoadedAsync();
            host = GatewayHost.CreateHost(GatewayHost.BuildListenUrl(GatewayPort), _dataDirectories, progressChecks: _progressChecks,
                notifyCodexQuotaReset: Program.NotifyCodexQuotaReset);
            // ASP.NET Core host 在 UI（STA）线程上创建/启动可能因
            // DispatcherQueueSynchronizationContext 卡住请求处理；挪到线程池执行。
            await Task.Run(async () => await host.StartAsync());
            if (_freshInstallLocalKey is not null)
            {
                var runtime = host.Services.GetRequiredService<GatewayRuntimeConfiguration>();
                try
                {
                    await _freshInstallLocalKey.CompleteAsync(_configurationRepository,
                        new LocalApiKeyService(), new WindowsDpapiSecretProtector(),
                        () => runtime.ReloadAsync());
                    DefaultLocalKeyInitializationFailed = false;
                }
                catch
                {
                    DefaultLocalKeyInitializationFailed = true;
                    throw;
                }
            }
            _gateway = host;
            host = null;
            GatewayRunning = true;
        }
        catch (Exception exception)
        {
            GatewayRunning = false;
            WriteDiagnosticLog(GatewayLogEvent.BackendStartupFailure, exception);
            if (host is not null)
            {
                try
                {
                    await Task.Run(async () =>
                    {
                        try
                        {
                            await host.StopAsync(CancellationToken.None);
                        }
                        finally
                        {
                            await host.DisposeAsync();
                        }
                    });
                }
                catch (Exception cleanupException)
                {
                    WriteDiagnosticLog(GatewayLogEvent.BackendShutdownFailure, cleanupException);
                }
            }
        }
        finally
        {
            _gatewayLock.Release();
            UpdateTrayTip();
            GatewayStatusChanged?.Invoke();
        }
    }

    private void UpdateTrayTip()
    {
        _trayIcon?.UpdateTip(GatewayRunning ? "LLM Gateway — Running" : "LLM Gateway — Stopped");
    }

    internal static void WriteDiagnosticLog(GatewayLogEvent kind, Exception? exception, string? component = null)
    {
        try
        {
            RollingFileLogger.AppendLine(
                GatewayDataDirectories.Default,
                "LLMGateway-app.log",
                GatewayLogPrivacy.FormatException(kind, exception, component),
                maxFileBytes: 8 * 1024 * 1024);
        }
        catch
        {
            // Diagnostics must never break the app.
        }
    }

    /// <summary>Stops the in-process gateway, if running.</summary>
    public Task StopGatewayAsync() => StopGatewayCoreAsync(requireCleanStop: false);

    private async Task StopGatewayCoreAsync(bool requireCleanStop)
    {
        await StopProgressChecksAsync();
        await _gatewayLock.WaitAsync();
        try
        {
            var gateway = _gateway;
            _gateway = null;
            GatewayRunning = false;
            if (gateway is not null)
            {
                try
                {
                    await Task.Run(async () =>
                    {
                        try
                        {
                            await gateway.StopAsync(CancellationToken.None);
                        }
                        finally
                        {
                            await gateway.DisposeAsync();
                        }
                    });
                }
                catch (Exception exception)
                {
                    if (requireCleanStop) throw;
                    WriteDiagnosticLog(GatewayLogEvent.BackendShutdownFailure, exception);
                }
            }
        }
        finally
        {
            _gatewayLock.Release();
            UpdateTrayTip();
            GatewayStatusChanged?.Invoke();
        }
    }

    private async Task StopAndRefreshAsync()
    {
        await StopGatewayAsync();
        GatewayStatusChanged?.Invoke();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isExiting) return;

        // Keep the main window alive while the gateway drains and flushes its ledger.
        args.Cancel = true;
        if (HideToTray()) return;
        _window?.DispatcherQueue.TryEnqueue(ExitApp);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        // 只有显式退出或用户关闭了“留在托盘”时，窗口真正关闭才会到这里。
        if (_isExiting || !CloseToTrayEnabled)
        {
            _isExiting = true;
            _ = CompleteWindowClosedAsync();
        }
    }

    private async Task CompleteWindowClosedAsync()
    {
        try
        {
            await StopAgentProgressAsync();
            if (WebDavAutoSync is { } sync)
                await sync.StopAsync();
            await StopProgressChecksAsync();
            if (_inspirationWindow is { } inspirationWindow)
                await inspirationWindow.CloseForApplicationExitAsync();
        }
        catch (Exception exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception);
        }
        finally
        {
            _inspirationWindow = null;
            _quotaSource?.Dispose();
            DisposeTrayIcon();
            _singleInstance?.Dispose();
            _singleInstance = null;
            _ = StopGatewayAsync();
        }
    }

    private async Task StopProgressChecksAsync()
    {
        try
        {
            await _progressChecks.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            WriteDiagnosticLog(GatewayLogEvent.BackendShutdownFailure, exception, nameof(ProgressCheckController));
        }
        finally
        {
            var window = _inspirationWindow;
            if (window is not null)
            {
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_inspirationWindow, window))
                        window.NotifyProgressChecksStopped();
                });
            }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconEx(string fileName, int iconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, int nIcons);

    [DllImport("user32.dll")]
    internal static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, int type);

    [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int SetPreferredAppMode(int mode);
}
