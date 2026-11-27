using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Core.Inspirations;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using System.Collections.ObjectModel;
using System.IO;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace LLMGateway.App;

public sealed partial class InspirationWindow : Window
{
    internal const string BoundsSettingKey = "Inspiration.WindowBounds";
    private const string PinSettingKey = "Inspiration.AlwaysOnTop";
    private const string SelectedProjectSettingKey = "Inspiration.SelectedProjectId";
    private SqliteGatewayConfigurationRepository? _settingsRepository;
    private SqliteInspirationProjectRepository? _projectRepository;
    private ProjectCatalogSynchronizer? _catalogSynchronizer;
    private ISidebarPageNavigation? _navigationPage;
    private readonly IProjectScopeAwarePage _projectScopePage;
    private readonly ObservableCollection<ProjectPickerCard> _projectCards = new();
    private readonly Dictionary<string, (DateTime StartedAtUtc, Button Button, DispatcherQueueTimer Timer)> _deleteConfirmations = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? _projectPickerCloseTimer;
    private bool _pointerOverProjectMenuButton;
    private bool _pointerOverProjectMenu;
    private bool _allowClose;
    private SidebarTab _selectedTab = SidebarTab.Inspiration;
    private bool _projectChangeInFlight;
    private Task _initializationTask = Task.CompletedTask;
    private long _projectMenuRequestVersion;
    private bool _windowClosed;
    private bool _layoutLocked;
    private bool _initialWindowSettingsRestored;
    private bool _restoringWindowSettings;
    private bool _applyingLayoutLock;
    private bool _layoutLockSaveInFlight;
    private SidebarWindowBounds _committedBounds = new();
    private readonly InputNonClientPointerSource? _nonClientPointerSource;
    private readonly SidebarWindowGeometryGuard _geometryGuard;
    private readonly SemaphoreSlim _layoutPersistenceLock = new(1, 1);
    private readonly DispatcherQueueTimer _boundsDebounceTimer;

    public ObservableCollection<ProjectPickerCard> ProjectCards => _projectCards;

    public InspirationWindow()
    {
        InitializeComponent();
        _navigationPage = PageContent;
        _projectScopePage = PageContent;
        PageContent.PageLevelChanged += level =>
        {
            if (_selectedTab == SidebarTab.Inspiration) OnPageLevelChanged(level);
        };
        PageContent.MergeSelectionStateChanged += _ =>
        {
            // The cancel button only applies to the primary inspiration list;
            // nested views (merge result, archive, editor) keep the back arrow.
            if (_selectedTab == SidebarTab.Inspiration) UpdateNavigationButtonState();
        };
        FilesPageContent.PageLevelChanged += level =>
        {
            if (_selectedTab == SidebarTab.Files) OnPageLevelChanged(level);
        };
        FilesPageContent.ProjectMenuRequested += () =>
        {
            if (HeaderAction == SidebarHeaderAction.ProjectMenu) _ = OpenProjectPickerFromPageAsync();
        };
        OnPageLevelChanged(_navigationPage.PageLevel);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowTitleBar);
        UpdateProjectIdentity(null);
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = true;
        presenter.IsAlwaysOnTop = false;
        AppWindow.SetPresenter(presenter);
        _nonClientPointerSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _nonClientPointerSource.WindowRectChanging += NonClientPointerSource_WindowRectChanging;
        _geometryGuard = new SidebarWindowGeometryGuard(
            WinRT.Interop.WindowNative.GetWindowHandle(this));
        ApplyPreferredMinimumSize(presenter);
        PageContent.Loaded += (_, _) => ApplyPreferredMinimumSize(presenter);
        ContentHost.SizeChanged += (_, _) => UpdateProjectPickerLayout();
        _projectPickerCloseTimer = DispatcherQueue.CreateTimer();
        _projectPickerCloseTimer.Interval = TimeSpan.FromMilliseconds(300);
        _projectPickerCloseTimer.IsRepeating = false;
        _projectPickerCloseTimer.Tick += (_, _) =>
        {
            _projectPickerCloseTimer.Stop();
            if (!_pointerOverProjectMenuButton && !_pointerOverProjectMenu && ProjectPickerPopup.Visibility == Visibility.Visible)
                HideProjectPicker();
        };
        AppWindow.Resize(new SizeInt32(520, 760));
        AppWindow.Closing += OnClosing;

        var directories = GatewayDataDirectories.Default;
        BrowserPageContent.Initialize(directories.GetFilePath("sidebar-browser"));
        _settingsRepository = new SqliteGatewayConfigurationRepository(directories);
        var inspirationRepository = new SqliteInspirationRepository(directories);
        _projectRepository = new SqliteInspirationProjectRepository(directories);
        _catalogSynchronizer = new ProjectCatalogSynchronizer(directories, _settingsRepository);
        PageContent.Initialize(inspirationRepository, _projectRepository, directories);
        FilesPageContent.Initialize(new LocalProjectFileSource(), new ProjectFileShellService());
        ISidebarCostDataSource costDataSource = new SidebarCostDataSource(directories, static () =>
            Application.Current is App app ? (app.GatewayRunning, app.GatewayPort) : (false, 8317));
        CostPageContent.Initialize(costDataSource);
        Activated += (_, _) => UpdatePageActivation();
        _boundsDebounceTimer = DispatcherQueue.CreateTimer();
        _boundsDebounceTimer.Interval = TimeSpan.FromMilliseconds(500);
        _boundsDebounceTimer.IsRepeating = false;
        _boundsDebounceTimer.Tick += (_, _) =>
        {
            _boundsDebounceTimer.Stop();
            if (_initialWindowSettingsRestored && !_layoutLocked)
                _ = PersistWindowSettingsAsync();
        };
        AppWindow.Changed += OnAppWindowChanged;
        Closed += (_, _) =>
        {
            _windowClosed = true;
            _boundsDebounceTimer.Stop();
            if (_nonClientPointerSource is not null)
                _nonClientPointerSource.WindowRectChanging -= NonClientPointerSource_WindowRectChanging;
            _geometryGuard.Dispose();
            CostPageContent.Shutdown();
            FilesPageContent.Shutdown();
            BrowserPageContent.Shutdown();
            TerminalPageContent.Shutdown();
            FilesPageContent.SetActive(false);
        };
        PageContent.AlwaysOnTopChanged += value =>
        {
            if (AppWindow.Presenter is OverlappedPresenter currentPresenter)
                currentPresenter.IsAlwaysOnTop = value;
            _ = _settingsRepository.SetAppSettingAsync(PinSettingKey, value ? "true" : "false");
        };
        _initializationTask = InitializeWindowAsync();
    }

    public InspirationPage Page => PageContent;

    public async Task RevealAsync()
    {
        try
        {
            await _initializationTask;
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog("Sidebar layout restore failed: " + exception);
        }

        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ShowWindow(handle, 5 /* SW_SHOW */);
        ShowWindow(handle, 9 /* SW_RESTORE */);
        Activate();
        UpdatePageActivation();
        if (_selectedTab == SidebarTab.Inspiration) PageContent.Refresh();
    }

    private async Task InitializeWindowAsync()
    {
        await RestoreWindowSettingsAsync();
        await RestoreQuotaVisibilityAsync();
    }

    internal async Task ApplyQuotaVisibilityAsync(SidebarQuotaVisibilitySettings visibility)
    {
        await _initializationTask;
        await CostPageContent.SetQuotaVisibilityAsync(visibility);
    }

    public async Task CloseForApplicationExitAsync()
    {
        _allowClose = true;
        CostPageContent.Shutdown();
        FilesPageContent.Shutdown();
        await PersistWindowSettingsAsync();
        Close();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        CostPageContent.SetActive(false);
        FilesPageContent.SetActive(false);
        if (_allowClose) return;
        args.Cancel = true;
        _ = PersistWindowSettingsAsync();
        ShowWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), 0 /* SW_HIDE */);
    }

    private void InspirationTabButton_Click(object sender, RoutedEventArgs e) => SelectTab(SidebarTab.Inspiration);
    private void FilesTabButton_Click(object sender, RoutedEventArgs e) => SelectTab(SidebarTab.Files);
    private void CostTabButton_Click(object sender, RoutedEventArgs e) => SelectTab(SidebarTab.Cost);
    private void BrowserTabButton_Click(object sender, RoutedEventArgs e) => SelectTab(SidebarTab.Browser);
    private void TerminalTabButton_Click(object sender, RoutedEventArgs e) => SelectTab(SidebarTab.Terminal);

    private void SelectTab(SidebarTab tab)
    {
        HideProjectPicker();
        _selectedTab = tab;
        InspirationTabButton.IsChecked = tab == SidebarTab.Inspiration;
        FilesTabButton.IsChecked = tab == SidebarTab.Files;
        CostTabButton.IsChecked = tab == SidebarTab.Cost;
        BrowserTabButton.IsChecked = tab == SidebarTab.Browser;
        TerminalTabButton.IsChecked = tab == SidebarTab.Terminal;
        PageContent.Visibility = tab == SidebarTab.Inspiration ? Visibility.Visible : Visibility.Collapsed;
        FilesPageContent.Visibility = tab == SidebarTab.Files ? Visibility.Visible : Visibility.Collapsed;
        CostPageContent.Visibility = tab == SidebarTab.Cost ? Visibility.Visible : Visibility.Collapsed;
        BrowserPageContent.Visibility = tab == SidebarTab.Browser ? Visibility.Visible : Visibility.Collapsed;
        TerminalPageContent.Visibility = tab == SidebarTab.Terminal ? Visibility.Visible : Visibility.Collapsed;
        _navigationPage = tab switch
        {
            SidebarTab.Files => FilesPageContent,
            SidebarTab.Cost => CostPageContent,
            SidebarTab.Inspiration => PageContent,
            _ => null
        };
        OnPageLevelChanged(_navigationPage?.PageLevel ?? SidebarPageLevel.Primary);
        UpdatePageActivation();
        if (tab == SidebarTab.Inspiration) PageContent.Refresh();
    }

    private void UpdatePageActivation()
    {
        var visible = !_windowClosed && !_allowClose && AppWindow.IsVisible &&
                      !IsIconic(WinRT.Interop.WindowNative.GetWindowHandle(this));
        CostPageContent.SetActive(_selectedTab == SidebarTab.Cost && visible);
        FilesPageContent.SetActive(_selectedTab == SidebarTab.Files && visible);
    }

    private async Task RestoreWindowSettingsAsync()
    {
        try
        {
            _restoringWindowSettings = true;
            await _settingsRepository!.InitializeAsync();
            await _projectRepository!.InitializeAsync();
            if (_catalogSynchronizer is not null)
                await _catalogSynchronizer.SynchronizeAllAsync(Environment.MachineName);
            var projects = await _projectRepository.ListAsync();
            var selectedProjectId = await _settingsRepository.GetAppSettingAsync(SelectedProjectSettingKey);
            var selectedProject = projects.FirstOrDefault(project =>
                string.Equals(project.Id, selectedProjectId, StringComparison.Ordinal));
            await TrySelectProjectAsync(selectedProject, persistSelection: false, waitForInitialization: false);

            var saved = await _settingsRepository.GetAppSettingAsync(BoundsSettingKey);
            var pin = await _settingsRepository.GetAppSettingAsync(PinSettingKey);
            var pinEnabled = bool.TryParse(pin, out var configuredPin) && configuredPin;
            if (AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.IsAlwaysOnTop = pinEnabled;
            PageContent.SetAlwaysOnTop(pinEnabled);
            var bounds = SidebarWindowLayout.ParseBounds(saved);
            if (bounds is not null)
                RestoreWindowBounds(bounds);
            SetLayoutLocked(bounds?.Locked == true);
        }
        catch
        {
            // Bad or stale window preferences must never prevent the sidebar from opening.
        }
        finally
        {
            _initialWindowSettingsRestored = true;
            _restoringWindowSettings = false;
        }
    }

    private async Task RestoreQuotaVisibilityAsync()
    {
        if (_settingsRepository is null) return;
        try
        {
            var values = await _settingsRepository.GetAppSettingsAsync(
                [
                    SidebarQuotaVisibilitySettings.OpenAiOAuthSettingKey,
                    SidebarQuotaVisibilitySettings.GoogleOAuthSettingKey
                ]);
            var visibility = SidebarQuotaVisibilitySettings.FromStoredValues(
                values[SidebarQuotaVisibilitySettings.OpenAiOAuthSettingKey],
                values[SidebarQuotaVisibilitySettings.GoogleOAuthSettingKey]);
            await CostPageContent.SetQuotaVisibilityAsync(visibility);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog("Sidebar quota visibility restore failed: " + exception);
        }
    }

    private void RestoreWindowBounds(SidebarWindowBounds bounds)
    {
        var area = DisplayArea.GetFromPoint(
            new PointInt32(bounds.X, bounds.Y),
            DisplayAreaFallback.Nearest);
        if (area is null) return;
        var work = area.WorkArea;
        var (x, y, width, height) = SidebarWindowLayout.ClampBounds(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            work.X,
            work.Y,
            work.Width,
            work.Height);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        _committedBounds = bounds with { X = x, Y = y, Width = width, Height = height };
    }

    private async Task<bool> PersistWindowSettingsAsync()
    {
        SidebarWindowBounds snapshot;
        try
        {
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            snapshot = _committedBounds with
            {
                X = position.X,
                Y = position.Y,
                Width = size.Width,
                Height = size.Height,
                Locked = _layoutLocked
            };
            _committedBounds = snapshot;
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog("Sidebar window bounds capture failed: " + exception);
            return false;
        }

        try
        {
            if (_settingsRepository is null) return false;
            await _settingsRepository.InitializeAsync();
            await _layoutPersistenceLock.WaitAsync();
            try
            {
                await _settingsRepository.SetAppSettingAsync(
                    BoundsSettingKey,
                    SidebarWindowLayout.SerializeBounds(snapshot));
                return true;
            }
            finally
            {
                _layoutPersistenceLock.Release();
            }
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog("Sidebar window bounds save failed: " + exception);
            return false;
        }
    }

    private void NonClientPointerSource_WindowRectChanging(
        InputNonClientPointerSource sender,
        WindowRectChangingEventArgs args)
    {
        if (!SidebarWindowLayout.ShouldBlockGeometryMessage(
                _layoutLocked && !_restoringWindowSettings && !_applyingLayoutLock,
                SidebarWindowGeometryGuard.WindowPosChanging))
            return;
        args.AllowRectChange = false;
    }

    private void ApplyPreferredMinimumSize(OverlappedPresenter presenter)
    {
        var scale = PageContent.XamlRoot?.RasterizationScale ?? 1.0;
        if (_layoutLocked) return;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(320 * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(480 * scale);
    }

    private async void LayoutLockButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialWindowSettingsRestored || _restoringWindowSettings || _layoutLockSaveInFlight) return;
        _layoutLockSaveInFlight = true;
        LayoutLockButton.IsEnabled = false;
        var previousLocked = _layoutLocked;
        var requestedLocked = LayoutLockButton.IsChecked == true;
        try
        {
            SetLayoutLocked(requestedLocked);
            _boundsDebounceTimer.Stop();
            if (await PersistWindowSettingsAsync()) return;

            SetLayoutLocked(previousLocked);
            await ShowLayoutLockFailureAsync();
        }
        catch (Exception exception)
        {
            SetLayoutLocked(previousLocked);
            await ShowLayoutLockFailureAsync(exception);
        }
        finally
        {
            LayoutLockButton.IsEnabled = true;
            _layoutLockSaveInFlight = false;
        }
    }

    private void SetLayoutLocked(bool locked)
    {
        if (_applyingLayoutLock) return;
        _applyingLayoutLock = true;
        try
        {
            if (AppWindow.Presenter is not OverlappedPresenter presenter) return;

            presenter.IsResizable = !locked;
            presenter.IsMaximizable = !locked;
            _geometryGuard.IsLocked = locked;
            _layoutLocked = locked;
            if (locked)
            {
                presenter.PreferredMinimumWidth = null;
                presenter.PreferredMinimumHeight = null;
                presenter.PreferredMaximumWidth = null;
                presenter.PreferredMaximumHeight = null;
            }
            else
            {
                ApplyPreferredMinimumSize(presenter);
            }

            _committedBounds = _committedBounds with
            {
                X = AppWindow.Position.X,
                Y = AppWindow.Position.Y,
                Width = AppWindow.Size.Width,
                Height = AppWindow.Size.Height,
                Locked = locked
            };
            LayoutLockButton.IsChecked = locked;
            ToolTipService.SetToolTip(LayoutLockButton, SidebarWindowLayout.GetLockToolTip(locked));
            AutomationProperties.SetName(LayoutLockButton, SidebarWindowLayout.GetLockAutomationName(locked));
        }
        finally
        {
            _applyingLayoutLock = false;
        }
    }

    private async void PageNavigationButton_Click(object sender, RoutedEventArgs e)
    {
        if (HeaderAction == SidebarHeaderAction.Back)
        {
            HideProjectPicker();
            if (_navigationPage is { } page) await page.NavigateToPrimaryPageAsync();
            return;
        }

        if (HeaderAction == SidebarHeaderAction.CancelSelection)
        {
            HideProjectPicker();
            PageContent.CancelMergeSelection();
            return;
        }

        if (ProjectPickerPopup.Visibility == Visibility.Visible)
        {
            HideProjectPicker();
            return;
        }

        var requestVersion = ++_projectMenuRequestVersion;
        if (await RefreshProjectCardsAsync())
        {
            // Entering merge-selection mode while the list loads must not re-open the menu.
            if (SidebarHeaderState.CanOpenProjectMenu(HeaderAction, requestVersion, _projectMenuRequestVersion))
                ShowProjectPicker();
        }
    }

    private async Task OpenProjectPickerFromPageAsync()
    {
        var requestVersion = ++_projectMenuRequestVersion;
        if (await RefreshProjectCardsAsync())
        {
            if (SidebarHeaderState.CanOpenProjectMenu(HeaderAction, requestVersion, _projectMenuRequestVersion))
                ShowProjectPicker();
        }
    }

    private async void ProjectMenuButton_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (HeaderAction != SidebarHeaderAction.ProjectMenu)
        {
            _pointerOverProjectMenuButton = false;
            return;
        }

        _pointerOverProjectMenuButton = true;
        _projectPickerCloseTimer?.Stop();
        var requestVersion = ++_projectMenuRequestVersion;
        if (await RefreshProjectCardsAsync())
        {
            UpdateProjectPickerLayout();
            if (_pointerOverProjectMenuButton && SidebarHeaderState.CanOpenProjectMenu(HeaderAction, requestVersion, _projectMenuRequestVersion))
                ShowProjectPicker();
        }
    }

    private void ProjectMenuButton_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _pointerOverProjectMenuButton = false;
        ScheduleProjectPickerClose();
    }

    private void ProjectPickerBorder_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _pointerOverProjectMenu = true;
        _projectPickerCloseTimer?.Stop();
    }

    private void ProjectPickerBorder_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _pointerOverProjectMenu = false;
        ScheduleProjectPickerClose();
    }

    private void ScheduleProjectPickerClose()
    {
        if (_pointerOverProjectMenuButton || _pointerOverProjectMenu || ProjectPickerPopup.Visibility != Visibility.Visible)
            return;
        _projectPickerCloseTimer?.Stop();
        _projectPickerCloseTimer?.Start();
    }

    private void ShowProjectPicker()
    {
        if (HeaderAction != SidebarHeaderAction.ProjectMenu) return;
        UpdateProjectPickerLayout();
        ProjectPickerPopup.Visibility = Visibility.Visible;
    }

    private void HideProjectPicker()
    {
        ++_projectMenuRequestVersion;
        _projectPickerCloseTimer?.Stop();
        _pointerOverProjectMenuButton = false;
        _pointerOverProjectMenu = false;
        ProjectPickerPopup.Visibility = Visibility.Collapsed;
    }

    private void UpdateProjectPickerLayout()
    {
        if (ContentHost.ActualWidth <= 0) return;
        // The menu is triggered by the trailing header button but remains full-width
        // within the content area instead of being squeezed to that button's X position.
        ProjectPickerBorder.Margin = new Thickness(8, 8, 8, 0);
    }

    private void OnPageLevelChanged(SidebarPageLevel pageLevel)
    {
        var isPrimary = pageLevel == SidebarPageLevel.Primary;
        if (!isPrimary)
            HideProjectPicker();
        UpdateNavigationButtonState();
    }

    private SidebarHeaderAction HeaderAction => SidebarHeaderState.Resolve(
        _navigationPage?.PageLevel ?? SidebarPageLevel.Primary,
        _selectedTab == SidebarTab.Inspiration, PageContent.IsMergeSelectionActive);

    private void UpdateNavigationButtonState()
    {
        if (PageNavigationIcon is null || PageNavigationButton is null) return;
        string label;
        if (HeaderAction == SidebarHeaderAction.Back)
        {
            label = "返回";
            PageNavigationIcon.Glyph = "\uE72B";
        }
        else if (HeaderAction == SidebarHeaderAction.CancelSelection)
        {
            label = "取消选择";
            PageNavigationIcon.Glyph = "\uE711";
            HideProjectPicker();
        }
        else
        {
            label = "打开项目菜单";
            PageNavigationIcon.Glyph = "\uE700";
        }
        ToolTipService.SetToolTip(PageNavigationButton, label);
        AutomationProperties.SetName(PageNavigationButton, label);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        UpdatePageActivation();
        if (!_windowClosed && !_allowClose && !_restoringWindowSettings && AppWindow.IsVisible &&
            (args.DidPositionChange || args.DidSizeChange))
        {
            _boundsDebounceTimer.Stop();
            if (!_layoutLocked) _boundsDebounceTimer.Start();
        }
    }

    public async Task ApplyCustomDimensionsAsync(int widthDip, int heightDip)
    {
        await _initializationTask;
        if (_layoutLocked)
            throw new SidebarLayoutLockedException();
        var scale = PageContent.XamlRoot?.RasterizationScale ?? 1.0;
        var (targetW, targetH) = SidebarWindowLayout.ScaleAndClampSize(widthDip, heightDip, scale);
        AppWindow.Resize(new SizeInt32(targetW, targetH));
        _committedBounds = _committedBounds with
        {
            X = AppWindow.Position.X,
            Y = AppWindow.Position.Y,
            Width = targetW,
            Height = targetH,
            Locked = false
        };
        await PersistWindowSettingsAsync();
    }

    private async Task ShowLayoutLockFailureAsync(Exception? exception = null)
    {
        var message = exception is null
            ? "无法保存布局锁定状态，当前仍可调整窗口。请检查数据目录权限后重试。"
            : "无法保存布局锁定状态，当前仍可调整窗口。请检查数据目录权限后重试。\n\n" + exception.Message;
        await ShowProjectErrorAsync("无法保存布局锁定", message);
    }

    private void OpenMainWindowButton_Click(object sender, RoutedEventArgs e)
    {
        HideProjectPicker();
        if (Application.Current is App app)
            app.ShowMainWindow();
    }

    private async Task<bool> RefreshProjectCardsAsync()
    {
        try
        {
            if (_projectRepository is null) return false;
            var projects = await _projectRepository.ListAsync();
            _projectCards.Clear();
            foreach (var project in projects)
                _projectCards.Add(new ProjectPickerCard(project));
            return true;
        }
        catch (Exception exception)
        {
            await ShowProjectErrorAsync("读取项目列表失败", exception.Message);
            return false;
        }
    }

    private async void AddProjectButton_Click(object sender, RoutedEventArgs e)
    {
        HideProjectPicker();
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            LLMGateway.Core.Inspirations.InspirationProject project;
            if (_catalogSynchronizer is not null)
            {
                var created = await _catalogSynchronizer.CreateProjectAsync(
                    folder.Name, folder.Path, Environment.MachineName);
                project = (await _projectRepository!.ListAsync())
                    .First(item => item.Id == created.InspirationProjectId);
            }
            else
            {
                project = await _projectRepository!.CreateAsync(folder.Name, folder.Path);
            }
            await RefreshProjectCardsAsync();
            await TrySelectProjectAsync(project, persistSelection: true);
        }
        catch (Exception exception)
        {
            await ShowProjectErrorAsync("添加项目失败", exception.Message);
        }
    }

    private async void BindProjectFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not InspirationProject project || _projectRepository is null) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            LLMGateway.Core.Inspirations.InspirationProject bound;
            if (_catalogSynchronizer is not null)
            {
                await _catalogSynchronizer.SynchronizeWorkspaceAsync(project.Id, Environment.MachineName, folder.Path);
                bound = (await _projectRepository.ListAsync())
                    .First(item => item.Id == project.Id);
            }
            else
            {
                bound = await _projectRepository.BindFolderAsync(project.Id, folder.Path);
            }
            await RefreshProjectCardsAsync();
            if (string.Equals(_projectScopePage.CurrentProjectScopeId, InspirationWorkspace.ForProject(project.Id), StringComparison.Ordinal))
            {
                await TrySelectProjectAsync(bound, persistSelection: false);
            }
        }
        catch (Exception exception)
        {
            await ShowProjectErrorAsync("绑定项目文件夹失败", exception.Message);
        }
    }

    private async void SelectProjectButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not InspirationProject project) return;
        HideProjectPicker();
        await TrySelectProjectAsync(project, persistSelection: true);
    }

    private async void SelectUnboundProjectButton_Click(object sender, RoutedEventArgs e)
    {
        HideProjectPicker();
        await TrySelectProjectAsync(null, persistSelection: true);
    }

    private async Task<bool> TrySelectProjectAsync(
        InspirationProject? project,
        bool persistSelection,
        bool waitForInitialization = true)
    {
        if (waitForInitialization)
        {
            try
            {
                await _initializationTask;
            }
            catch
            {
                // Initialization failures must not block later explicit project choices.
            }
        }

        if (_projectChangeInFlight) return false;
        _projectChangeInFlight = true;
        try
        {
            var scopeId = project is null ? InspirationWorkspace.Local : InspirationWorkspace.ForProject(project.Id);
            var switchResult = await PageContent.SwitchProjectScopeTrackedAsync(scopeId);
            if (!switchResult.Succeeded)
            {
                if (switchResult.RevealInspirationPage) SelectTab(SidebarTab.Inspiration);
                if (!string.IsNullOrWhiteSpace(switchResult.Message))
                    ShowSidebarMessage(switchResult.Message!, InfoBarSeverity.Warning);
                return false;
            }

            FilesPageContent.SetProject(project);
            TerminalPageContent.SetProject(project);
            UpdateProjectIdentity(project?.Name);
            HideProjectPicker();

            if (!persistSelection) return true;
            return await PersistSelectedProjectAsync(project?.Id ?? InspirationWorkspace.Local);
        }
        catch (Exception exception)
        {
            ShowSidebarMessage("切换项目失败：" + exception.Message, InfoBarSeverity.Error);
            return false;
        }
        finally
        {
            _projectChangeInFlight = false;
        }
    }

    private async Task<bool> PersistSelectedProjectAsync(string selectionId)
    {
        try
        {
            await _settingsRepository!.SetAppSettingAsync(SelectedProjectSettingKey, selectionId);
            return true;
        }
        catch (Exception exception)
        {
            ShowSidebarMessage("项目已切换，但未能记住本次选择：" + exception.Message, InfoBarSeverity.Warning);
            return false;
        }
    }

    private void ShowSidebarMessage(string message, InfoBarSeverity severity)
    {
        // The window owns no separate banner; reuse the visible page status surface
        // and fall back to the shared project dialog on the other tabs.
        if (_selectedTab == SidebarTab.Files) FilesPageContent.ShowTransientStatus(message, severity);
        else if (severity == InfoBarSeverity.Error || severity == InfoBarSeverity.Warning)
            _ = ShowProjectErrorAsync("项目", message);
    }

    private void UpdateProjectIdentity(string? projectName)
    {
        var titleProjectName = string.IsNullOrWhiteSpace(projectName) ? "未绑定" : projectName.Trim();
        var title = $"侧边栏-{titleProjectName}";
        AppWindow.Title = title;
        WindowTitleBar.Title = title;
    }

    private async void DeleteProjectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not InspirationProject project || _projectRepository is null)
            return;

        var now = DateTime.UtcNow;
        if (!_deleteConfirmations.TryGetValue(project.Id, out var confirmation) ||
            now - confirmation.StartedAtUtc > TimeSpan.FromSeconds(1.5))
        {
            ArmDeleteConfirmation(project.Id, button, now);
            return;
        }

        confirmation.Timer.Stop();
        _deleteConfirmations.Remove(project.Id);
        button.Content = "删除";
        button.IsEnabled = false;
        HideProjectPicker();
        try
        {
            var workspaceId = InspirationWorkspace.ForProject(project.Id);
            var removesCurrentProject = string.Equals(
                _projectScopePage.CurrentProjectScopeId,
                workspaceId,
                StringComparison.Ordinal);
            if (removesCurrentProject &&
                !await TrySelectProjectAsync(null, persistSelection: true))
                return;

            var deletion = _catalogSynchronizer is null
                ? await DeleteSidebarProjectOnlyAsync(project.Id)
                : await DeleteSidebarProjectAndContextAsync(project.Id);
            if (!deletion.ProjectDeleted)
            {
                await ShowProjectErrorAsync("找不到该项目", "请刷新项目列表后重试。");
                return;
            }

            PageContent.ClearAutoReviewTracking(deletion.ArchivedItemIds);
            if (removesCurrentProject)
                await PageContent.ShowArchiveForWorkspaceAsync(InspirationWorkspace.Local);
            else
                PageContent.Refresh();

            await RefreshProjectCardsAsync();
        }
        catch (Exception exception)
        {
            await ShowProjectErrorAsync("删除项目失败", exception.Message);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void ArmDeleteConfirmation(string projectId, Button button, DateTime startedAtUtc)
    {
        if (_deleteConfirmations.Remove(projectId, out var previous))
        {
            previous.Timer.Stop();
            previous.Button.Content = "删除";
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1.5);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (_deleteConfirmations.Remove(projectId, out var armed))
                armed.Button.Content = "删除";
            timer.Stop();
        };
        _deleteConfirmations[projectId] = (startedAtUtc, button, timer);
        button.Content = "确认";
        timer.Start();
    }

    private async Task<LLMGateway.Core.Inspirations.InspirationProjectDeletionResult> DeleteSidebarProjectAndContextAsync(string projectId)
    {
        return _catalogSynchronizer is null
            ? await _projectRepository!.DeleteAndArchiveAsync(projectId)
            : await _catalogSynchronizer.DeleteSidebarProjectAsync(projectId);
    }

    private async Task<LLMGateway.Core.Inspirations.InspirationProjectDeletionResult> DeleteSidebarProjectOnlyAsync(string projectId) =>
        await _projectRepository!.DeleteAndArchiveAsync(projectId);

    private async Task ShowProjectErrorAsync(string title, string message)
    {
        try
        {
            HideProjectPicker();
            await new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = PageContent.XamlRoot
            }.ShowAsync();
        }
        catch
        {
            // Project picker failures must not tear down the inspiration window.
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);
}

public sealed class SidebarLayoutLockedException : InvalidOperationException
{
    public SidebarLayoutLockedException()
        : base("侧边栏布局已锁定，请先解除锁定再调整尺寸。")
    {
    }
}

public sealed class ProjectPickerCard
{
    public InspirationProject Project { get; set; } = null!;
    public string Name => Project.Name;
    public string FolderActionLabel => IsUnbound ? "绑定" : "更换";
    public string FolderActionAccessibleName => IsUnbound
        ? $"为项目 {Project.Name} 绑定本地文件夹"
        : $"为项目 {Project.Name} 更换本地文件夹";
    public string PathSummary => IsUnbound
        ? "未绑定文件夹 · 灵感已同步"
        : Directory.Exists(Project.FolderPath) ? Project.FolderPath : "找不到文件夹 · " + Project.FolderPath;

    private bool IsUnbound => string.IsNullOrWhiteSpace(Project.FolderPath) ||
        Project.FolderPath.StartsWith("unbound://", StringComparison.OrdinalIgnoreCase);

    public ProjectPickerCard() { }

    public ProjectPickerCard(InspirationProject project) => Project = project;
}
