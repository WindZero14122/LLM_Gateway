using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Core.Inspirations;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace LLMGateway.App;

public sealed partial class InspirationWindow : Window
{
    private const string BoundsSettingKey = "Inspiration.WindowBounds";
    private const string PinSettingKey = "Inspiration.AlwaysOnTop";
    private const string SelectedProjectSettingKey = "Inspiration.SelectedProjectId";
    private SqliteGatewayConfigurationRepository? _settingsRepository;
    private SqliteInspirationProjectRepository? _projectRepository;
    private ISidebarPageNavigation _navigationPage;
    private readonly IProjectScopeAwarePage _projectScopePage;
    private readonly ObservableCollection<ProjectPickerCard> _projectCards = new();
    private readonly Dictionary<string, (DateTime StartedAtUtc, Button Button, DispatcherQueueTimer Timer)> _deleteConfirmations = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? _projectPickerCloseTimer;
    private bool _pointerOverProjectMenuButton;
    private bool _pointerOverProjectMenu;
    private bool _allowClose;
    private bool _costTabSelected;
    private long _projectMenuRequestVersion;
    private bool _windowClosed;

    public ObservableCollection<ProjectPickerCard> ProjectCards => _projectCards;

    public InspirationWindow()
    {
        InitializeComponent();
        _navigationPage = PageContent;
        _projectScopePage = PageContent;
        PageContent.PageLevelChanged += level =>
        {
            if (!_costTabSelected) OnPageLevelChanged(level);
        };
        PageContent.MergeSelectionStateChanged += _ =>
        {
            // The cancel button only applies to the primary inspiration list;
            // nested views (merge result, archive, editor) keep the back arrow.
            if (!_costTabSelected) UpdateNavigationButtonState();
        };
        OnPageLevelChanged(_navigationPage.PageLevel);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowTitleBar);
        UpdateProjectIdentity(null);
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = true;
        presenter.IsAlwaysOnTop = false;
        AppWindow.SetPresenter(presenter);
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

        var directories = new LocalAppDataDirectoryProvider();
        _settingsRepository = new SqliteGatewayConfigurationRepository(directories);
        var inspirationRepository = new SqliteInspirationRepository(directories);
        _projectRepository = new SqliteInspirationProjectRepository(directories);
        PageContent.Initialize(inspirationRepository, _projectRepository, directories);
        CostPageContent.Initialize(
            new SidebarCostDataSource(directories, static () =>
                Application.Current is App app ? (app.GatewayRunning, app.GatewayPort) : (false, 8317)));
        Activated += (_, _) => UpdateCostActivation();
        AppWindow.Changed += (_, _) => UpdateCostActivation();
        Closed += (_, _) =>
        {
            _windowClosed = true;
            CostPageContent.Shutdown();
        };
        PageContent.AlwaysOnTopChanged += value =>
        {
            if (AppWindow.Presenter is OverlappedPresenter currentPresenter)
                currentPresenter.IsAlwaysOnTop = value;
            _ = _settingsRepository.SetAppSettingAsync(PinSettingKey, value ? "true" : "false");
        };
        _ = RestoreWindowSettingsAsync();
    }

    public InspirationPage Page => PageContent;

    public void Reveal()
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ShowWindow(handle, 5 /* SW_SHOW */);
        ShowWindow(handle, 9 /* SW_RESTORE */);
        Activate();
        UpdateCostActivation();
        if (!_costTabSelected) PageContent.Refresh();
    }

    public void CloseForApplicationExit()
    {
        _allowClose = true;
        CostPageContent.Shutdown();
        _ = PersistWindowSettingsAsync();
        Close();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        CostPageContent.SetActive(false);
        if (_allowClose) return;
        args.Cancel = true;
        _ = PersistWindowSettingsAsync();
        ShowWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), 0 /* SW_HIDE */);
    }

    private void InspirationTabButton_Click(object sender, RoutedEventArgs e) => SelectCostTab(false);
    private void CostTabButton_Click(object sender, RoutedEventArgs e) => SelectCostTab(true);

    private void SelectCostTab(bool selected)
    {
        HideProjectPicker();
        _costTabSelected = selected;
        InspirationTabButton.IsChecked = !selected;
        CostTabButton.IsChecked = selected;
        PageContent.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        CostPageContent.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        _navigationPage = selected ? CostPageContent : PageContent;
        OnPageLevelChanged(_navigationPage.PageLevel);
        UpdateCostActivation();
        if (!selected) PageContent.Refresh();
    }

    private void UpdateCostActivation()
    {
        var visible = !_windowClosed && !_allowClose && AppWindow.IsVisible &&
                      !IsIconic(WinRT.Interop.WindowNative.GetWindowHandle(this));
        CostPageContent.SetActive(_costTabSelected && visible);
    }

    private async Task RestoreWindowSettingsAsync()
    {
        try
        {
            await _settingsRepository!.InitializeAsync();
            await _projectRepository!.InitializeAsync();
            var projects = await _projectRepository.ListAsync();
            var selectedProjectId = await _settingsRepository.GetAppSettingAsync(SelectedProjectSettingKey);
            var selectedProject = projects.FirstOrDefault(project =>
                string.Equals(project.Id, selectedProjectId, StringComparison.Ordinal));
            if (selectedProject is null)
            {
                await _projectScopePage.SwitchProjectScopeAsync(InspirationWorkspace.Local);
                UpdateProjectIdentity(null);
            }
            else
            {
                await _projectScopePage.SwitchProjectScopeAsync(InspirationWorkspace.ForProject(selectedProject.Id));
                UpdateSelectedProjectLabel(selectedProject);
            }

            var saved = await _settingsRepository.GetAppSettingAsync(BoundsSettingKey);
            var pin = await _settingsRepository.GetAppSettingAsync(PinSettingKey);
            var pinEnabled = bool.TryParse(pin, out var configuredPin) && configuredPin;
            if (AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.IsAlwaysOnTop = pinEnabled;
            PageContent.SetAlwaysOnTop(pinEnabled);
            if (string.IsNullOrWhiteSpace(saved)) return;
            var bounds = JsonSerializer.Deserialize<WindowBounds>(saved);
            if (bounds is null) return;

            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is null) return;
            var work = area.WorkArea;
            var scale = PageContent.XamlRoot?.RasterizationScale ?? 1.0;
            var minimumWidth = Math.Min((int)Math.Ceiling(320 * scale), work.Width);
            var minimumHeight = Math.Min((int)Math.Ceiling(480 * scale), work.Height);
            var width = Math.Clamp(bounds.Width, minimumWidth, Math.Max(minimumWidth, work.Width));
            var height = Math.Clamp(bounds.Height, minimumHeight, Math.Max(minimumHeight, work.Height));
            var x = Math.Clamp(bounds.X, work.X, Math.Max(work.X, work.X + work.Width - width));
            var y = Math.Clamp(bounds.Y, work.Y, Math.Max(work.Y, work.Y + work.Height - height));
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        catch
        {
            // Bad or stale window preferences must never prevent the sidebar from opening.
        }
    }

    private async Task PersistWindowSettingsAsync()
    {
        try
        {
            if (_settingsRepository is null) return;
            await _settingsRepository.InitializeAsync();
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            var json = JsonSerializer.Serialize(new WindowBounds(position.X, position.Y, size.Width, size.Height));
            await _settingsRepository.SetAppSettingAsync(BoundsSettingKey, json);
        }
        catch
        {
            // Saving a window preference is best-effort; it is not user content.
        }
    }

    private void ApplyPreferredMinimumSize(OverlappedPresenter presenter)
    {
        var scale = PageContent.XamlRoot?.RasterizationScale ?? 1.0;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(320 * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(480 * scale);
    }

    private async void PageNavigationButton_Click(object sender, RoutedEventArgs e)
    {
        if (HeaderAction == SidebarHeaderAction.Back)
        {
            HideProjectPicker();
            await _navigationPage.NavigateToPrimaryPageAsync();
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
        _navigationPage.PageLevel, ReferenceEquals(_navigationPage, PageContent), PageContent.IsMergeSelectionActive);

    private void UpdateNavigationButtonState()
    {
        if (PageNavigationIcon is null || PageNavigationButton is null) return;
        string label;
        if (HeaderAction == SidebarHeaderAction.Back)
        {
            label = "返回一级页面";
            PageNavigationIcon.Glyph = "\uE72B";
        }
        else if (HeaderAction == SidebarHeaderAction.CancelSelection)
        {
            label = "取消选择状态";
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

            var project = await _projectRepository!.CreateAsync(folder.Name, folder.Path);
            await RefreshProjectCardsAsync();
            await SelectProjectAsync(project);
        }
        catch (Exception exception)
        {
            await ShowProjectErrorAsync("添加项目失败", exception.Message);
        }
    }

    private async void SelectProjectButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not InspirationProject project) return;
        HideProjectPicker();
        await SelectProjectAsync(project);
    }

    private async void SelectUnboundProjectButton_Click(object sender, RoutedEventArgs e)
    {
        HideProjectPicker();
        if (!await _projectScopePage.SwitchProjectScopeAsync(InspirationWorkspace.Local)) return;
        await _settingsRepository!.SetAppSettingAsync(SelectedProjectSettingKey, InspirationWorkspace.Local);
        UpdateProjectIdentity(null);
    }

    private async Task SelectProjectAsync(InspirationProject project)
    {
        var workspaceId = InspirationWorkspace.ForProject(project.Id);
        if (!await _projectScopePage.SwitchProjectScopeAsync(workspaceId)) return;
        await _settingsRepository!.SetAppSettingAsync(SelectedProjectSettingKey, project.Id);
        UpdateSelectedProjectLabel(project);
        HideProjectPicker();
    }

    private void UpdateSelectedProjectLabel(InspirationProject project)
    {
        UpdateProjectIdentity(project.Name);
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
                !await _projectScopePage.SwitchProjectScopeAsync(InspirationWorkspace.Local))
                return;
            if (removesCurrentProject)
            {
                await _settingsRepository!.SetAppSettingAsync(SelectedProjectSettingKey, InspirationWorkspace.Local);
                UpdateProjectIdentity(null);
            }

            var deletion = await _projectRepository.DeleteAndArchiveAsync(project.Id);
            if (!deletion.ProjectDeleted)
            {
                await ShowProjectErrorAsync("项目已不存在", "刷新项目列表后重试。");
                return;
            }

            PageContent.ClearAutoReviewTracking(deletion.ArchivedItemIds);
            if (removesCurrentProject)
                await PageContent.ShowArchiveForWorkspaceAsync(InspirationWorkspace.Local);
            else
                PageContent.Refresh();

            if (removesCurrentProject)
                UpdateProjectIdentity(null);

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

    private sealed record WindowBounds(int X, int Y, int Width, int Height);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);
}

public sealed class ProjectPickerCard
{
    public InspirationProject Project { get; set; } = null!;
    public string Name => Project.Name;
    public string PathSummary => Directory.Exists(Project.FolderPath)
        ? Project.FolderPath
        : "目录不可用 · " + Project.FolderPath;

    public ProjectPickerCard() { }

    public ProjectPickerCard(InspirationProject project) => Project = project;
}
