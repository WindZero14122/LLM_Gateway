using LLMGateway.Core.Inspirations;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Server.ProjectContext;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

internal sealed class ProjectMemorySmokeAccess
{
    public static ProjectMemoryPage Create(IProjectMemoryPageHost host) => new(host);
}

public sealed partial class ProjectMemoryPage : Page
{
    private const double WideLayoutBreakpoint = 760;
    private const double SmallProjectActionsBreakpoint = 400;
    private const int MaxPreviewFolders = 2;
    private const int PageSize = 50;
    private readonly IProjectMemoryPageHost _host;
    private readonly ProjectMemorySearchDebouncer _searchDebouncer = new();
    private string? _projectRootHint;
    private readonly List<ProjectMemoryListItem> _allItems = new();
    private bool _loaded;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _statusToastTimer;
    private bool _isProjectBusy = true;
    private bool _hasLoadedProjects;
    private bool _projectLoadFailed;
    private bool _isMemoryLoading;
    private bool _memoryLoadFailed;
    private string? _loadedMemoriesProjectId;
    private bool _subscribed;
    private bool _updatingSelectors;
    private int _projectLoadVersion;
    private int _loadVersion;
    private int _workspaceVersion;
    private int _visibleLimit = PageSize;
    private int _loadedLimit = PageSize;
    private bool _allLoaded;
    private bool _dialogOpen;
    private ContentDialog? _activeDialog;
    private bool _responsiveLayoutScheduled;
    private bool? _compactApplied;
    private bool? _smallActionsApplied;
    private bool? _hasProjectsApplied;
    private bool? _hasSelectedProjectApplied;
    private bool? _hasLoadedProjectsApplied;
    private bool? _projectLoadFailedApplied;
    private bool? _isProjectBusyApplied;
    private bool? _isMemoryLoadingApplied;
    private bool? _memoryLoadFailedApplied;
    private bool? _memoriesMatchProjectApplied;
    private bool? _hasItemsApplied;
    private IReadOnlyList<ContextProject> _projects = Array.Empty<ContextProject>();
    private IReadOnlyList<InspirationProject> _catalogProjects = Array.Empty<InspirationProject>();
    private IReadOnlyList<ContextWorkspace> _workspaces = Array.Empty<ContextWorkspace>();

    internal ContentDialog? ActiveDialog => _activeDialog;

    public ProjectMemoryPage() : this(new EmbeddedGatewayProjectMemoryHost())
    {
    }

    internal void SetProjectRootHint(string? rootPath) => _projectRootHint = rootPath;

    internal ProjectMemoryPage(IProjectMemoryPageHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        InitializeComponent();
        MemoriesList.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(MemoriesList_PointerWheelChanged), true);
    }

    private void MemoriesList_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(MemoriesList).Properties;
        if (properties.IsHorizontalMouseWheel || e.KeyModifiers != 0) return;
        if (TryChainMemoryWheel(e.OriginalSource as DependencyObject, properties.MouseWheelDelta))
            e.Handled = true;
    }

    // WinUI scroll chaining covers touch, not inertial mouse-wheel input.
    // Resolve the current list viewport without holding on to recycled item containers.
    internal bool TryChainMemoryWheel(DependencyObject? source, int delta)
    {
        if (delta == 0 || ContentScrollViewer.ScrollableHeight <= 0) return false;
        for (var node = source; node is not null && node != MemoriesList; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer inner) continue;
            if (delta > 0 ? inner.VerticalOffset > 0.5 : inner.VerticalOffset < inner.ScrollableHeight - 0.5)
                return false;

            var page = ContentScrollViewer;
            var target = Math.Clamp(page.VerticalOffset - delta * 48.0 / 120.0, 0, page.ScrollableHeight);
            return target != page.VerticalOffset && page.ChangeView(null, target, null, disableAnimation: true);
        }
        return false;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_subscribed) return;
        _subscribed = true;
        if (Application.Current is IProjectMemoryGatewayStatus status)
            status.GatewayStatusChanged += OnGatewayStatusChanged;
        _loaded = true;
        RequestResponsiveLayout();
        await InitializeAsync();
    }, nameof(Page_Loaded), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    public async Task RefreshAsync()
    {
        if (!_loaded) return;
        await InitializeAsync();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        HideStatusToast();
        _loadVersion++;
        _searchDebouncer.Cancel();
        if (_subscribed && Application.Current is IProjectMemoryGatewayStatus status)
            status.GatewayStatusChanged -= OnGatewayStatusChanged;
        _subscribed = false;
    }

    private void PageRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RequestResponsiveLayout();
    }

    private void RequestResponsiveLayout()
    {
        if (!_loaded)
            return;
        if (_responsiveLayoutScheduled)
            return;
        _responsiveLayoutScheduled = true;
        if (!DispatcherQueue.TryEnqueue(CommitResponsiveLayout))
            _responsiveLayoutScheduled = false;
    }

    private void CommitResponsiveLayout()
    {
        _responsiveLayoutScheduled = false;
        if (!_loaded || PageRoot.ActualWidth <= 0)
            return;
        try
        {
            var compact = PageRoot.ActualWidth < WideLayoutBreakpoint;
            var smallActions = PageRoot.ActualWidth < SmallProjectActionsBreakpoint;
            var hasProjects = _projects.Count > 0;
            var selectedProjectId = (ProjectCombo.SelectedItem as ProjectOption)?.Project.Id;
            var showPageLoading = !_hasLoadedProjects && _isProjectBusy;
            var showPageFailure = !_hasLoadedProjects && !_isProjectBusy && _projectLoadFailed;
            var hasSelectedProject = _hasLoadedProjects && !_projectLoadFailed && hasProjects && !string.IsNullOrWhiteSpace(selectedProjectId);
            var showNoProjects = _hasLoadedProjects && !_projectLoadFailed && !hasProjects;
            var memoriesMatchProject = hasSelectedProject && string.Equals(_loadedMemoriesProjectId, selectedProjectId, StringComparison.Ordinal);
            var hasItems = memoriesMatchProject && !_memoryLoadFailed && _allItems.Count > 0;
            var showMemoryLoading = hasSelectedProject && _isMemoryLoading && !hasItems;
            var showMemoryFailure = hasSelectedProject && !_isMemoryLoading && _memoryLoadFailed;
            var showMemoryEmpty = hasSelectedProject && !_isMemoryLoading && !_memoryLoadFailed && memoriesMatchProject && !hasItems;
            if (_compactApplied == compact &&
                _smallActionsApplied == smallActions &&
                _hasProjectsApplied == hasProjects &&
                _hasSelectedProjectApplied == hasSelectedProject &&
                _hasLoadedProjectsApplied == _hasLoadedProjects &&
                _projectLoadFailedApplied == _projectLoadFailed &&
                _isProjectBusyApplied == _isProjectBusy &&
                _isMemoryLoadingApplied == _isMemoryLoading &&
                _memoryLoadFailedApplied == _memoryLoadFailed &&
                _memoriesMatchProjectApplied == memoriesMatchProject &&
                _hasItemsApplied == hasItems)
                return;

            HeaderGrid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : GridLength.Auto;
            HeaderGrid.RowDefinitions[1].Height = compact ? GridLength.Auto : new GridLength(0);
            Grid.SetRow(HeaderActionsGrid, compact ? 1 : 0);
            Grid.SetColumn(HeaderActionsGrid, compact ? 0 : 1);
            HeaderActionsGrid.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            ProjectCombo.MinWidth = compact ? 0 : 180;
            ProjectCombo.MaxWidth = compact ? double.PositiveInfinity : 260;

            LoadingStatePanel.Visibility = showPageLoading ? Visibility.Visible : Visibility.Collapsed;
            FailureStatePanel.Visibility = showPageFailure ? Visibility.Visible : Visibility.Collapsed;
            NoProjectsCard.Visibility = showNoProjects ? Visibility.Visible : Visibility.Collapsed;
            ProjectSummaryCard.Visibility = hasSelectedProject ? Visibility.Visible : Visibility.Collapsed;
            MemorySectionCard.Visibility = hasSelectedProject ? Visibility.Visible : Visibility.Collapsed;
            NewMemoryButton.Visibility = hasSelectedProject ? Visibility.Visible : Visibility.Collapsed;

            // Keep both actions on the title line. Move the badge, never the actions.
            Grid.SetColumn(ProjectSummaryBadge, smallActions ? 0 : 2);
            Grid.SetColumnSpan(ProjectSummaryBadge, smallActions ? 4 : 1);
            Grid.SetRow(ProjectSummaryBadge, smallActions ? 1 : 0);
            ProjectSummaryFoldersOverflowPanel.Orientation = smallActions ? Orientation.Vertical : Orientation.Horizontal;
            EditProjectButton.Padding = ArchiveProjectButton.Padding =
                new Thickness(smallActions ? 6 : 12, 0, smallActions ? 6 : 12, 0);

            FilterGrid.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(330);
            FilterGrid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            FilterGrid.RowDefinitions[0].Height = GridLength.Auto;
            FilterGrid.RowDefinitions[1].Height = compact ? GridLength.Auto : new GridLength(0);
            Grid.SetRow(WorkspaceCombo, 0);
            Grid.SetColumn(WorkspaceCombo, 0);
            Grid.SetRow(SearchBox, compact ? 1 : 0);
            Grid.SetColumn(SearchBox, compact ? 0 : 1);

            ContentGrid.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(330);
            ContentGrid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumnSpan(ListCard, 1);
            Grid.SetColumnSpan(EmptyStatePanel, compact ? 1 : 2);
            Grid.SetColumnSpan(MemoryLoadingPanel, compact ? 1 : 2);
            Grid.SetColumnSpan(MemoryFailurePanel, compact ? 1 : 2);
            Grid.SetColumnSpan(DetailsCard, 1);
            Grid.SetRow(DetailsCard, compact ? 1 : 0);
            Grid.SetColumn(DetailsCard, compact ? 0 : 1);
            MemoryLoadingPanel.Visibility = showMemoryLoading ? Visibility.Visible : Visibility.Collapsed;
            MemorySectionLoadingRing.IsActive = showMemoryLoading;
            MemoryFailurePanel.Visibility = showMemoryFailure ? Visibility.Visible : Visibility.Collapsed;
            EmptyStatePanel.Visibility = showMemoryEmpty ? Visibility.Visible : Visibility.Collapsed;
            ListCard.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            DetailsCard.Visibility = hasItems && MemoriesList.SelectedItem is ProjectMemoryListItem
                ? Visibility.Visible
                : Visibility.Collapsed;
            UpdateControlEnabledStates();
            _compactApplied = compact;
            _smallActionsApplied = smallActions;
            _hasProjectsApplied = hasProjects;
            _hasSelectedProjectApplied = hasSelectedProject;
            _hasLoadedProjectsApplied = _hasLoadedProjects;
            _projectLoadFailedApplied = _projectLoadFailed;
            _isProjectBusyApplied = _isProjectBusy;
            _isMemoryLoadingApplied = _isMemoryLoading;
            _memoryLoadFailedApplied = _memoryLoadFailed;
            _memoriesMatchProjectApplied = memoriesMatchProject;
            _hasItemsApplied = hasItems;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"项目记忆响应式布局调整失败: {exception.Message}");
        }
    }

    private void OnGatewayStatusChanged()
    {
        if (!_loaded) return;
        DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            if ((Application.Current as IProjectMemoryGatewayStatus)?.GatewayRunning == true)
                await InitializeAsync();
            else
            {
                MarkProjectLoadFailed();
                ShowStatus("网关未运行，启动网关后才能查看或编辑项目记忆。", InfoBarSeverity.Warning);
            }

        }, "ProjectMemoryPage.InitialLoad", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error)));
    }

    private async Task InitializeAsync(string? preferredProjectId = null)
    {
        var projectVersion = ++_projectLoadVersion;
        ++_loadVersion;
        ++_workspaceVersion;
        if (!_loaded) return;
        if (!_host.IsAvailable)
        {
            MarkProjectLoadFailed();
            ShowStatus("网关未运行，启动网关后才能查看或编辑项目记忆。", InfoBarSeverity.Warning);
            SetProjectBusy(false);
            return;
        }

        var projectsLoaded = false;
        SetProjectBusy(true);
        try
        {
            var result = await _host.ListProjectsAsync(CancellationToken.None);
            if (projectVersion != _projectLoadVersion || !_loaded) return;
            if (!result.Success)
            {
                MarkProjectLoadFailed();
                ShowStatus(result.Error ?? "读取项目失败。", InfoBarSeverity.Error);
                return;
            }

            var catalogResult = await _host.ListCatalogProjectsAsync(CancellationToken.None);
            if (projectVersion != _projectLoadVersion || !_loaded) return;
            _catalogProjects = catalogResult.Success ? catalogResult.Projects : Array.Empty<InspirationProject>();

            var selectedProjectId = preferredProjectId ?? (ProjectCombo.SelectedItem as ProjectOption)?.Project.Id;
            _projects = result.Projects;
            _hasLoadedProjects = true;
            _projectLoadFailed = false;
            _updatingSelectors = true;
            try
            {
                ProjectCombo.ItemsSource = _projects.Select(project => new ProjectOption(project)).ToArray();
                ProjectCombo.SelectedItem = ProjectCombo.Items
                    .OfType<ProjectOption>()
                    .FirstOrDefault(option => option.Project.Id == selectedProjectId) ??
                    ProjectCombo.Items.OfType<ProjectOption>().FirstOrDefault();
            }
            finally
            {
                _updatingSelectors = false;
            }
            var activeProjectId = (ProjectCombo.SelectedItem as ProjectOption)?.Project.Id;
            if (!string.Equals(_loadedMemoriesProjectId, activeProjectId, StringComparison.Ordinal))
                ClearMemoriesForProjectSwitch(clearWorkspaces: true);
            UpdateProjectSummaryCard();
            projectsLoaded = true;
        }
        catch (Exception exception)
        {
            if (projectVersion == _projectLoadVersion && _loaded)
            {
                MarkProjectLoadFailed();
                ShowStatus("读取项目列表失败：" + exception.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (projectVersion == _projectLoadVersion && _loaded) SetProjectBusy(false);
        }

        if (projectsLoaded && projectVersion == _projectLoadVersion && _loaded)
            await LoadWorkspacesAndMemoriesAsync();
    }

    private async Task LoadWorkspacesAndMemoriesAsync()
    {
        var version = ++_workspaceVersion;
        _loadVersion++;
        _loadedLimit = PageSize;
        _visibleLimit = PageSize;
        _allLoaded = false;
        if (ProjectCombo.SelectedItem is not ProjectOption projectOption)
        {
            _workspaces = Array.Empty<ContextWorkspace>();
            _updatingSelectors = true;
            try
            {
                WorkspaceCombo.ItemsSource = Array.Empty<WorkspaceOption>();
            }
            finally
            {
                _updatingSelectors = false;
            }
            ClearMemoriesForProjectSwitch(clearWorkspaces: false);
            SetMemoryBusy(false);
            return;
        }

        var activeProjectId = projectOption.Project.Id;
        SetMemoryBusy(true);
        try
        {
            var workspaceResult = await _host.ListWorkspacesAsync(activeProjectId, CancellationToken.None);
            if (version != _workspaceVersion || !_loaded || !IsSelectedProject(activeProjectId)) return;
            if (!workspaceResult.Success)
            {
                MarkMemoryLoadFailed(activeProjectId, workspaceResult.Error ?? "读取工作区失败。");
                return;
            }

            var selectedWorkspaceOption = WorkspaceCombo.SelectedItem as WorkspaceOption;
            var selectedWorkspaceId = selectedWorkspaceOption?.Workspace?.Id;
            _workspaces = workspaceResult.Workspaces;
            var options = new List<WorkspaceOption> { WorkspaceOption.All, WorkspaceOption.Shared };
            options.AddRange(_workspaces.Select(workspace => new WorkspaceOption(workspace)));
            _updatingSelectors = true;
            try
            {
                WorkspaceCombo.ItemsSource = options;
                WorkspaceCombo.SelectedItem = selectedWorkspaceOption switch
                {
                    { Workspace: not null } => options.FirstOrDefault(option => option.Workspace?.Id == selectedWorkspaceId) ?? WorkspaceOption.All,
                    { IncludeWorkspaceMemories: false } => WorkspaceOption.Shared,
                    _ => WorkspaceOption.All
                };
            }
            finally
            {
                _updatingSelectors = false;
            }
            UpdateProjectSummaryCard();
            await LoadMemoriesAsync();
        }
        catch (Exception exception)
        {
            if (version == _workspaceVersion && _loaded && IsSelectedProject(activeProjectId))
            {
                MarkMemoryLoadFailed(activeProjectId, "读取工作区失败：" + exception.Message);
            }
        }
        finally
        {
            if (version == _workspaceVersion && _loaded) SetMemoryBusy(false);
        }
    }

    private async Task LoadMemoriesAsync(
        string? searchText = null,
        int? expectedSearchVersion = null,
        CancellationToken cancellationToken = default)
    {
        if (ProjectCombo.SelectedItem is not ProjectOption projectOption)
            return;

        var activeProjectId = projectOption.Project.Id;
        var version = ++_loadVersion;
        var searchVersion = expectedSearchVersion ?? _searchDebouncer.CurrentVersion;
        var workspaceOption = WorkspaceCombo.SelectedItem as WorkspaceOption ?? WorkspaceOption.All;
        var selectedWorkspace = workspaceOption.Workspace;
        var workspaceId = selectedWorkspace?.Id;
        var query = searchText ?? SearchBox.Text?.Trim();
        _memoryLoadFailed = false;
        SetMemoryBusy(true);
        try
        {
            var result = await _host.ListMemoriesAsync(
                activeProjectId,
                workspaceId,
                string.IsNullOrWhiteSpace(query) ? null : query,
                workspaceOption.IncludeWorkspaceMemories,
                Math.Max(_loadedLimit, PageSize),
                cancellationToken);
            if (version != _loadVersion || !_loaded || !_searchDebouncer.IsCurrent(searchVersion) || !IsSelectedProject(activeProjectId)) return;
            if (!result.Success)
            {
                MarkMemoryLoadFailed(activeProjectId, result.Error ?? "读取记忆失败。");
                return;
            }
            _loadedLimit = Math.Max(_loadedLimit, result.Memories.Count);
            _allLoaded = result.Memories.Count < _loadedLimit;
            SetMemories(activeProjectId, result.Memories);
            UpdateCountLabel();
        }
        catch (Exception exception)
        {
            if (version == _loadVersion && _loaded && _searchDebouncer.IsCurrent(searchVersion) && IsSelectedProject(activeProjectId))
            {
                MarkMemoryLoadFailed(activeProjectId, "读取记忆失败：" + exception.Message);
            }
        }
        finally
        {
            if (version == _loadVersion && _loaded) SetMemoryBusy(false);
        }
    }

    private bool IsSelectedProject(string projectId) =>
        string.Equals((ProjectCombo.SelectedItem as ProjectOption)?.Project.Id, projectId, StringComparison.Ordinal);

    private void ClearMemoriesForProjectSwitch(bool clearWorkspaces)
    {
        _allItems.Clear();
        _loadedMemoriesProjectId = null;
        _memoryLoadFailed = false;
        _allLoaded = false;
        _loadedLimit = PageSize;
        _visibleLimit = PageSize;
        MemoriesList.ItemsSource = Array.Empty<ProjectMemoryListItem>();
        ClearDetails();
        if (clearWorkspaces)
        {
            _workspaces = Array.Empty<ContextWorkspace>();
            _updatingSelectors = true;
            try
            {
                WorkspaceCombo.ItemsSource = Array.Empty<WorkspaceOption>();
            }
            finally
            {
                _updatingSelectors = false;
            }
        }
        UpdateCountLabel();
        RequestResponsiveLayout();
    }

    private void SetMemories(string projectId, IReadOnlyList<ContextMemoryItem> items)
    {
        if (!IsSelectedProject(projectId))
            return;
        _loadedMemoriesProjectId = projectId;
        _memoryLoadFailed = false;
        _allItems.Clear();
        _allItems.AddRange(items.Select(item => new ProjectMemoryListItem(item, _workspaces)));
        _visibleLimit = Math.Max(PageSize, _visibleLimit);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var selectedId = (MemoriesList.SelectedItem as ProjectMemoryListItem)?.Memory.Id;
        var visible = _allItems.Take(_visibleLimit).ToArray();
        MemoriesList.ItemsSource = visible;
        UpdateCountLabel();
        var noProjects = _projects.Count == 0;
        var hasProjectsWithoutWorkspace = !noProjects && _workspaces.Count == 0;
        var hasSearchQuery = !string.IsNullOrWhiteSpace(SearchBox.Text);
        CreateProjectButton.Visibility = Visibility.Visible;
        NewMemoryButton.Visibility = noProjects ? Visibility.Collapsed : Visibility.Visible;

        if (noProjects)
        {
            EmptyStateActionButton.Tag = null;
        }
        else if (hasSearchQuery && _allItems.Count == 0)
        {
            EmptyStateIcon.Glyph = "\uE721";
            EmptyStateText.Text = "没有找到匹配的记忆";
            EmptyStateHintText.Text = "未找到与当前关键词匹配的记忆，可清空搜索或切换工作区范围。";
            EmptyStateActionButton.Content = "清空搜索";
            EmptyStateActionButton.Tag = "clear-search";
            EmptyStateActionButton.Visibility = Visibility.Visible;
        }
        else if (hasProjectsWithoutWorkspace && _allItems.Count == 0)
        {
            EmptyStateIcon.Glyph = "\uE8F4";
            EmptyStateText.Text = "项目还没有绑定工作区";
            EmptyStateHintText.Text = "绑定工作区后，新会话才能直接读取当前项目的上下文；也可先记录项目共享记忆。";
            if (SelectedCatalogProject is not null)
            {
                EmptyStateActionButton.Content = "绑定工作区";
                EmptyStateActionButton.Tag = "bind-workspace";
            }
            else
            {
                EmptyStateActionButton.Content = "新增记忆";
                EmptyStateActionButton.Tag = "new-memory";
            }
            EmptyStateActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyStateIcon.Glyph = "\uE82D";
            EmptyStateText.Text = "当前范围还没有记忆";
            EmptyStateHintText.Text = "点击“新增记忆”即可记录项目规范、架构约束或工作区上下文。";
            EmptyStateActionButton.Content = "新增记忆";
            EmptyStateActionButton.Tag = "new-memory";
            EmptyStateActionButton.Visibility = Visibility.Visible;
        }

        LoadMoreButton.Visibility = !_allLoaded || _allItems.Count > visible.Length
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (visible.Length == 0)
        {
            ClearDetails();
            RequestResponsiveLayout();
            return;
        }
        var next = visible.FirstOrDefault(item => item.Memory.Id == selectedId) ?? visible[0];
        MemoriesList.SelectedItem = next;
        ShowDetails(next);
        RequestResponsiveLayout();
    }

    private void UpdateCountLabel()
    {
        var selectedProjectId = (ProjectCombo.SelectedItem as ProjectOption)?.Project.Id;
        var hasMatchingMemories = !string.IsNullOrWhiteSpace(selectedProjectId) &&
                                  string.Equals(_loadedMemoriesProjectId, selectedProjectId, StringComparison.Ordinal);
        if (!hasMatchingMemories || _memoryLoadFailed)
        {
            MemoryCountBadge.Visibility = Visibility.Collapsed;
            MemoryCountText.Text = string.Empty;
            return;
        }
        var visibleCount = Math.Min(_visibleLimit, _allItems.Count);
        MemoryCountText.Text = _allLoaded && visibleCount == _allItems.Count
            ? _allItems.Count.ToString()
            : $"{visibleCount}+";
        MemoryCountBadge.Visibility = Visibility.Visible;
    }

    private void ShowDetails(ProjectMemoryListItem item)
    {
        DetailsCard.Visibility = Visibility.Visible;
        MemoryScopeText.Text = item.ScopeLabel;
        MemoryMetadataText.Text = $"{item.WorkspaceLabel} · {item.CreatedLabel} · {(item.Memory.EmbeddingDimensions > 0 ? $"向量 {item.Memory.EmbeddingDimensions} 维" : "仅关键词")}";
        TagsList.ItemsSource = item.Tags;
        MemoryContentText.Text = item.Content;
        MemoryFooterText.Text = $"ID: {item.Memory.Id} · 更新时间：{item.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        RequestResponsiveLayout();
    }

    private void ClearDetails()
    {
        DetailsCard.Visibility = Visibility.Collapsed;
        MemoryScopeText.Text = string.Empty;
        MemoryMetadataText.Text = string.Empty;
        MemoryContentText.Text = string.Empty;
        MemoryFooterText.Text = string.Empty;
        TagsList.ItemsSource = null;
        RequestResponsiveLayout();
    }

    private void ProjectCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingSelectors) return;
        _searchDebouncer.Cancel();
        ClearMemoriesForProjectSwitch(clearWorkspaces: true);
        UpdateProjectSummaryCard();
        await LoadWorkspacesAndMemoriesAsync();
    }, nameof(ProjectCombo_SelectionChanged), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void WorkspaceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_updatingSelectors) return;
        _loadedLimit = PageSize;
        _visibleLimit = PageSize;
        await LoadMemoriesAsync();
    }, nameof(WorkspaceCombo_SelectionChanged), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _visibleLimit = PageSize;
        _loadedLimit = PageSize;
        _allLoaded = false;
        ApplyFilter();
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        await _searchDebouncer.DebounceAsync(query,
            (latestQuery, searchVersion, cancellationToken) =>
                LoadMemoriesAsync(latestQuery, searchVersion, cancellationToken));
    }, nameof(SearchBox_TextChanged), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void MemoriesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MemoriesList.SelectedItem is ProjectMemoryListItem item)
            ShowDetails(item);
    }

    private void LoadMoreButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_visibleLimit < _allItems.Count)
        {
            _visibleLimit += PageSize;
            ApplyFilter();
            return;
        }
        if (!_allLoaded)
        {
            _loadedLimit += PageSize;
            _visibleLimit = _loadedLimit;
            await LoadMemoriesAsync();
        }
    }, nameof(LoadMoreButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await InitializeAsync();
    }, nameof(RefreshButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void MemoryRetryButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await LoadWorkspacesAndMemoriesAsync();
    }, nameof(MemoryRetryButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private InspirationProject? SelectedCatalogProject
    {
        get
        {
            var projectId = (ProjectCombo.SelectedItem as ProjectOption)?.Project.Id;
            return string.IsNullOrWhiteSpace(projectId)
                ? null
                : _catalogProjects.FirstOrDefault(project => string.Equals(project.Id, projectId, StringComparison.Ordinal));
        }
    }

    private void UpdateProjectSummaryCard()
    {
        var selectedProject = (ProjectCombo.SelectedItem as ProjectOption)?.Project;
        var catalogProject = SelectedCatalogProject;
        if (selectedProject is null && catalogProject is null)
        {
            ProjectSummaryNameText.Text = string.Empty;
            ProjectSummaryCountText.Text = string.Empty;
            ProjectSummaryFoldersList.ItemsSource = null;
            ProjectSummaryFoldersList.Visibility = Visibility.Collapsed;
            ProjectSummaryFoldersText.Text = string.Empty;
            ProjectSummaryFoldersText.Visibility = Visibility.Collapsed;
            EditProjectButton.Visibility = Visibility.Collapsed;
            ArchiveProjectButton.Visibility = Visibility.Collapsed;
            RequestResponsiveLayout();
            return;
        }

        var hasCatalogRecord = catalogProject is not null;
        EditProjectButton.Visibility = hasCatalogRecord ? Visibility.Visible : Visibility.Collapsed;
        ArchiveProjectButton.Visibility = hasCatalogRecord ? Visibility.Visible : Visibility.Collapsed;

        ProjectSummaryNameText.Text = catalogProject?.Name ?? selectedProject!.Name;
        ToolTipService.SetToolTip(ProjectSummaryNameText, ProjectSummaryNameText.Text);

        var folderPaths = hasCatalogRecord
            ? ProjectCatalogEditorState.GetBoundFolders(catalogProject).Select(folder => folder.FolderPath).ToArray()
            : _workspaces.Select(workspace => workspace.RootPath).ToArray();

        ProjectSummaryCountText.Text = folderPaths.Length == 0 ? "未绑定文件夹" : $"{folderPaths.Length} 个文件夹";
        if (folderPaths.Length == 0)
        {
            ProjectSummaryFoldersList.ItemsSource = null;
            ProjectSummaryFoldersList.Visibility = Visibility.Collapsed;
            ProjectSummaryFoldersOverflowText.Text = string.Empty;
            ProjectSummaryFoldersOverflowPanel.Visibility = Visibility.Collapsed;
            ProjectSummaryFoldersText.Text = "当前未绑定本地文件夹（仅保留项目记录与记忆）。";
            ProjectSummaryFoldersText.Visibility = Visibility.Visible;
        }
        else
        {
            ProjectSummaryFoldersList.ItemsSource = folderPaths
                .Take(MaxPreviewFolders)
                .Select((path, index) => new ProjectSummaryFolderItem(index, path, Directory.Exists(path)))
                .ToArray();
            ProjectSummaryFoldersList.Visibility = Visibility.Visible;
            var extraCount = Math.Max(0, folderPaths.Length - MaxPreviewFolders);
            if (extraCount > 0)
            {
                ProjectSummaryFoldersOverflowText.Text = $"还有 {extraCount} 个绑定文件夹";
                ProjectSummaryViewAllFoldersButton.Visibility = hasCatalogRecord ? Visibility.Visible : Visibility.Collapsed;
                ProjectSummaryFoldersOverflowPanel.Visibility = Visibility.Visible;
            }
            else
            {
                ProjectSummaryFoldersOverflowText.Text = string.Empty;
                ProjectSummaryFoldersOverflowPanel.Visibility = Visibility.Collapsed;
            }
            ProjectSummaryFoldersText.Text = string.Empty;
            ProjectSummaryFoldersText.Visibility = Visibility.Collapsed;
        }

        RequestResponsiveLayout();
    }

    private async Task<string?> PickFolderPathAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
        picker.FileTypeFilter.Add("*");
        if (Application.Current is not IProjectMemoryWindowHost app) return null;
        var handleMember = ((object)app).GetType().GetProperty(
            "MainWindowHandle",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (handleMember?.GetValue(app) is not IntPtr handle || handle == IntPtr.Zero) return null;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private async Task ShowProjectEditorDialogAsync(InspirationProject? existing)
    {
        if (_dialogOpen)
            return;

        var isCreate = existing is null;
        var draft = isCreate
            ? ProjectCatalogEditorState.FromNew(initialFolderPath: _projectRootHint)
            : ProjectCatalogEditorState.FromExisting(existing!);
        var initialExistingKeys = isCreate
            ? new HashSet<string>(StringComparer.Ordinal)
            : ProjectCatalogEditorState.GetBoundFolders(existing)
                .Select(folder => ProjectCatalogEditorState.NormalizeFolderKey(folder.FolderPath))
                .ToHashSet(StringComparer.Ordinal);

        var dialogErrorBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = false,
            Severity = InfoBarSeverity.Error,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetLiveSetting(dialogErrorBar, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);

        void ShowDialogError(string message)
        {
            dialogErrorBar.Message = message;
            dialogErrorBar.IsOpen = true;
            dialogErrorBar.Visibility = Visibility.Visible;
        }

        void ClearDialogError()
        {
            dialogErrorBar.IsOpen = false;
            dialogErrorBar.Visibility = Visibility.Collapsed;
            dialogErrorBar.Message = string.Empty;
        }

        var nameInput = new TextBox
        {
            Name = "NewProjectNameInput",
            Header = "项目名称",
            PlaceholderText = "例如：LLM Gateway",
            Text = isCreate ? "LLM Gateway" : draft.Name,
            MaxLength = ProjectCatalogEditorState.MaxNameLength
        };
        AutomationProperties.SetAutomationId(nameInput, "NewProjectNameInput");

        var pathInput = new TextBox
        {
            Name = "NewProjectPathInput",
            PlaceholderText = "选择或输入本地文件夹绝对路径",
            Text = isCreate ? (_projectRootHint ?? string.Empty) : string.Empty
        };
        AutomationProperties.SetAutomationId(pathInput, "NewProjectPathInput");

        var pickButton = new Button { Content = "浏览…" };
        AutomationProperties.SetAutomationId(pickButton, "NewProjectPickFolderButton");
        AutomationProperties.SetName(pickButton, "浏览本地文件夹");

        var addFolderButton = new Button { Content = "添加" };
        AutomationProperties.SetAutomationId(addFolderButton, "ProjectAddFolderButton");
        AutomationProperties.SetName(addFolderButton, "添加文件夹到项目");

        var addFolderRow = new Grid { ColumnSpacing = 6 };
        addFolderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addFolderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        addFolderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pathInput, 0);
        Grid.SetColumn(pickButton, 1);
        Grid.SetColumn(addFolderButton, 2);
        addFolderRow.Children.Add(pathInput);
        addFolderRow.Children.Add(pickButton);
        addFolderRow.Children.Add(addFolderButton);

        var folderRowsPanel = new StackPanel { Spacing = 8 };
        var folderScroll = new ScrollViewer
        {
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = folderRowsPanel
        };

        bool TryValidateNewFolderInput(string rawPath, out string? error)
        {
            var trimmed = rawPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed))
            {
                error = "文件夹路径必须是完整的绝对路径。";
                return false;
            }

            var fullPath = Path.GetFullPath(trimmed);
            if (!Directory.Exists(fullPath))
            {
                error = "找不到该文件夹，或没有访问权限：" + fullPath;
                return false;
            }

            var probe = ProjectPathPolicy.ResolveForEnumeration(fullPath, string.Empty);
            if (!probe.Allowed)
            {
                error = probe.Message ?? "无法使用该工作区文件夹。";
                return false;
            }

            error = null;
            return true;
        }

        void RebuildFolderList()
        {
            folderRowsPanel.Children.Clear();
            if (draft.Folders.Count == 0)
            {
                folderRowsPanel.Children.Add(new TextBlock
                {
                    Text = isCreate
                        ? "尚未添加文件夹。请至少绑定一个本地文件夹。"
                        : "当前未绑定本地文件夹，保存后仅保留项目记录与记忆。",
                    Opacity = 0.68,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            for (var i = 0; i < draft.Folders.Count; i++)
            {
                var index = i;
                var folder = draft.Folders[i];
                var isPrimary = i == 0;
                var exists = Directory.Exists(folder.FolderPath);

                var rowCard = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1)
                };
                if (Application.Current.Resources.TryGetValue("CardBackgroundFillColorSecondaryBrush", out var bg) &&
                    bg is Microsoft.UI.Xaml.Media.Brush bgBrush)
                    rowCard.Background = bgBrush;
                if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var stroke) &&
                    stroke is Microsoft.UI.Xaml.Media.Brush strokeBrush)
                    rowCard.BorderBrush = strokeBrush;
                ContentCard.SetIsSurface(rowCard, true);

                var rowStack = new StackPanel { Spacing = 6 };
                var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var badgeText = isPrimary ? "主目录" : $"#{i + 1}";
                var badge = new Border
                {
                    Padding = new Thickness(6, 1, 6, 1),
                    CornerRadius = new CornerRadius(4),
                    Child = new TextBlock { Text = badgeText, FontSize = 11 }
                };
                if (Application.Current.Resources.TryGetValue("LayerFillColorDefaultBrush", out var layerBg) &&
                    layerBg is Microsoft.UI.Xaml.Media.Brush layerBrush)
                    badge.Background = layerBrush;
                headerRow.Children.Add(badge);

                if (!exists)
                {
                    headerRow.Children.Add(new TextBlock
                    {
                        Text = "目录不存在",
                        FontSize = 11,
                        Opacity = 0.78,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                var pathLabel = new TextBlock
                {
                    Text = folder.FolderPath,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 12
                };
                ToolTipService.SetToolTip(pathLabel, folder.FolderPath);

                var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                if (!isPrimary)
                {
                    var primaryButton = new Button { Content = "设为主目录", Padding = new Thickness(8, 3, 8, 3), MinHeight = 28 };
                    AutomationProperties.SetName(primaryButton, $"将 {folder.FolderPath} 设为主目录");
                    primaryButton.Click += (_, _) =>
                    {
                        ClearDialogError();
                        draft.TrySetPrimary(index);
                        RebuildFolderList();
                    };
                    actionsRow.Children.Add(primaryButton);

                    var upButton = new Button { Content = "上移", Padding = new Thickness(8, 3, 8, 3), MinHeight = 28 };
                    AutomationProperties.SetName(upButton, $"上移 {folder.FolderPath}");
                    upButton.Click += (_, _) =>
                    {
                        ClearDialogError();
                        draft.TryMoveUp(index);
                        RebuildFolderList();
                    };
                    actionsRow.Children.Add(upButton);
                }

                if (index < draft.Folders.Count - 1)
                {
                    var downButton = new Button { Content = "下移", Padding = new Thickness(8, 3, 8, 3), MinHeight = 28 };
                    AutomationProperties.SetName(downButton, $"下移 {folder.FolderPath}");
                    downButton.Click += (_, _) =>
                    {
                        ClearDialogError();
                        draft.TryMoveDown(index);
                        RebuildFolderList();
                    };
                    actionsRow.Children.Add(downButton);
                }

                var replaceButton = new Button { Content = "更换", Padding = new Thickness(8, 3, 8, 3), MinHeight = 28 };
                AutomationProperties.SetName(replaceButton, $"更换文件夹 {folder.FolderPath}");
                replaceButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
                {
                    var picked = await PickFolderPathAsync();
                    if (string.IsNullOrWhiteSpace(picked)) return;
                    if (!TryValidateNewFolderInput(picked, out var diskError))
                    {
                        ShowDialogError(diskError!);
                        return;
                    }
                    if (!draft.TryReplaceFolder(index, picked, out var replaceError))
                    {
                        ShowDialogError(replaceError!);
                        return;
                    }
                    ClearDialogError();
                    RebuildFolderList();
                }, "ProjectMemoryPage.ReplaceProjectFolder", _ => ShowDialogError("无法更换文件夹，请重试。"));
                actionsRow.Children.Add(replaceButton);

                var unbindButton = new Button { Content = "解绑", Padding = new Thickness(8, 3, 8, 3), MinHeight = 28 };
                AutomationProperties.SetName(unbindButton, $"解绑文件夹 {folder.FolderPath}");
                unbindButton.Click += (_, _) =>
                {
                    ClearDialogError();
                    draft.TryUnbindFolder(index);
                    RebuildFolderList();
                };
                actionsRow.Children.Add(unbindButton);

                rowStack.Children.Add(headerRow);
                rowStack.Children.Add(pathLabel);
                rowStack.Children.Add(actionsRow);
                rowCard.Child = rowStack;
                folderRowsPanel.Children.Add(rowCard);
            }
        }

        void TryAddFromInput(bool clearOnSuccess)
        {
            var raw = pathInput.Text;
            if (string.IsNullOrWhiteSpace(raw))
            {
                ShowDialogError("请输入或选择要绑定的文件夹路径。");
                return;
            }
            if (!TryValidateNewFolderInput(raw, out var diskError))
            {
                ShowDialogError(diskError!);
                return;
            }
            if (!draft.TryAddFolder(raw, out var addError))
            {
                ShowDialogError(addError!);
                return;
            }
            ClearDialogError();
            if (clearOnSuccess) pathInput.Text = string.Empty;
            RebuildFolderList();
        }

        pickButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            var picked = await PickFolderPathAsync();
            if (string.IsNullOrWhiteSpace(picked)) return;
            pathInput.Text = picked;
            if (isCreate && draft.Folders.Count == 0 &&
                (string.IsNullOrWhiteSpace(nameInput.Text) || string.Equals(nameInput.Text.Trim(), "LLM Gateway", StringComparison.Ordinal)))
            {
                var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(picked));
                if (!string.IsNullOrWhiteSpace(leaf)) nameInput.Text = leaf;
            }
            TryAddFromInput(clearOnSuccess: true);
        }, "ProjectMemoryPage.SelectWorkspaceFolder", _ => ShowDialogError("无法选择文件夹，请重试。"));

        addFolderButton.Click += (_, _) => TryAddFromInput(clearOnSuccess: true);

        RebuildFolderList();

        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(dialogErrorBar);
        panel.Children.Add(nameInput);
        panel.Children.Add(new TextBlock { Text = "工作区文件夹（首项为主目录，供终端默认启动使用）", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(addFolderRow);
        panel.Children.Add(folderScroll);
        panel.Children.Add(new TextBlock
        {
            Text = "仅更新 Gateway 数据库记录，不会创建、移动或删除磁盘上的实际文件夹。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.68
        });

        var dialog = new ContentDialog
        {
            Title = isCreate ? "创建项目" : "编辑项目",
            Content = panel,
            PrimaryButtonText = isCreate ? "创建" : "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            draft.SetName(nameInput.Text);
            if (!string.IsNullOrWhiteSpace(pathInput.Text))
            {
                var key = Path.IsPathFullyQualified(pathInput.Text.Trim())
                    ? ProjectCatalogEditorState.NormalizeFolderKey(pathInput.Text)
                    : null;
                var alreadyAdded = key is not null && draft.Folders.Any(item =>
                    string.Equals(ProjectCatalogEditorState.NormalizeFolderKey(item.FolderPath), key, StringComparison.Ordinal));
                if (!alreadyAdded)
                {
                    if (!draft.TryAddFolder(pathInput.Text, out var addError))
                    {
                        args.Cancel = true;
                        ShowDialogError(addError!);
                        return;
                    }
                    pathInput.Text = string.Empty;
                    RebuildFolderList();
                }
            }

            if (!draft.Validate(out var validationError))
            {
                args.Cancel = true;
                ShowDialogError(validationError!);
                return;
            }

            foreach (var folder in draft.Folders)
            {
                var key = ProjectCatalogEditorState.NormalizeFolderKey(folder.FolderPath);
                if (initialExistingKeys.Contains(key))
                    continue;
                if (!TryValidateNewFolderInput(folder.FolderPath, out var diskError))
                {
                    args.Cancel = true;
                    ShowDialogError(diskError!);
                    return;
                }
            }

            ClearDialogError();
        };

        _activeDialog = dialog;
        _dialogOpen = true;
        ContentDialogResult dialogResult;
        try
        {
            dialogResult = await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _dialogOpen = false;
            _activeDialog = null;
        }
        if (dialogResult != ContentDialogResult.Primary)
            return;

        SetProjectBusy(true);
        try
        {
            if (isCreate)
            {
                var result = await _host.CreateCatalogProjectAsync(
                    draft.Name,
                    draft.BuildCreatePaths(),
                    CancellationToken.None);
                if (!result.Success || string.IsNullOrWhiteSpace(result.ProjectId))
                {
                    ShowStatus(result.Error ?? "创建项目失败。", InfoBarSeverity.Error);
                    return;
                }
                ShowStatus("项目已创建并绑定工作区。", InfoBarSeverity.Success);
                if (Application.Current is IProjectMemoryWindowHost windowHost)
                    await windowHost.NotifySidebarProjectsChangedAsync();
                await InitializeAsync(preferredProjectId: result.ProjectId);
            }
            else
            {
                var result = await _host.UpdateCatalogProjectAsync(
                    draft.ProjectId!,
                    draft.ExpectedRevision,
                    draft.Name,
                    draft.BuildUpdateEdits(),
                    CancellationToken.None);
                if (!result.Success || result.Project is null)
                {
                    ShowStatus(result.Error ?? "保存项目失败。", result.IsConflict ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
                    if (result.IsConflict)
                        await InitializeAsync(preferredProjectId: existing!.Id);
                    return;
                }
                ShowStatus("项目设置已保存。", InfoBarSeverity.Success);
                if (Application.Current is IProjectMemoryWindowHost windowHost)
                    await windowHost.NotifySidebarProjectsChangedAsync();
                await InitializeAsync(preferredProjectId: result.Project.Id);
            }
        }
        catch (Exception exception)
        {
            ShowStatus((isCreate ? "创建项目失败：" : "保存项目失败：") + exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetProjectBusy(false);
        }
    }

    private void CreateProjectButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await ShowProjectEditorDialogAsync(null);
    }, nameof(CreateProjectButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void EmptyCreateProjectButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var current = SelectedCatalogProject;
        if (current is not null && ProjectCatalogEditorState.GetBoundFolders(current).Count == 0)
            await ShowProjectEditorDialogAsync(current);
        else
            await ShowProjectEditorDialogAsync(null);
    }, nameof(EmptyCreateProjectButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void EmptyStateActionButton_Click(object sender, RoutedEventArgs e)
    {
        switch (EmptyStateActionButton.Tag as string)
        {
            case "clear-search":
                SearchBox.Text = string.Empty;
                SearchBox.Focus(FocusState.Programmatic);
                break;
            case "bind-workspace":
                EmptyCreateProjectButton_Click(sender, e);
                break;
            default:
                NewMemoryButton_Click(sender, e);
                break;
        }
    }

    private void EditProjectButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var current = SelectedCatalogProject;
        if (current is null)
        {
            ShowStatus("当前项目暂无可编辑的目录记录，请刷新后重试。", InfoBarSeverity.Warning);
            return;
        }
        await ShowProjectEditorDialogAsync(current);
    }, nameof(EditProjectButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ArchiveProjectButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_dialogOpen)
            return;
        var current = SelectedCatalogProject;
        if (current is null)
        {
            ShowStatus("找不到要归档的项目，请刷新后重试。", InfoBarSeverity.Warning);
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "归档项目？",
            Content = $"确定要归档项目“{current.Name}”吗？\n\n归档后会从侧边栏隐藏该项目，并归档其关联灵感与项目记忆记录；此操作仅修改 Gateway 数据库，不会删除或改动磁盘上的任何本地文件夹。",
            PrimaryButtonText = "归档项目",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        _activeDialog = dialog;
        _dialogOpen = true;
        ContentDialogResult dialogResult;
        try
        {
            dialogResult = await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _dialogOpen = false;
            _activeDialog = null;
        }
        if (dialogResult != ContentDialogResult.Primary)
            return;

        SetProjectBusy(true);
        try
        {
            var result = await _host.ArchiveCatalogProjectAsync(current.Id, CancellationToken.None);
            if (!result.Success)
            {
                ShowStatus(result.Error ?? "归档项目失败。", InfoBarSeverity.Error);
                return;
            }
            ShowStatus("项目已归档，本地文件夹未受影响。", InfoBarSeverity.Success);
            if (Application.Current is IProjectMemoryWindowHost windowHost)
                await windowHost.NotifySidebarProjectsChangedAsync(current.Id, result.ArchivedItemIds);
            await InitializeAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("归档项目失败：" + exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetProjectBusy(false);
        }
    }, nameof(ArchiveProjectButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void NewMemoryButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_dialogOpen)
            return;
        if (ProjectCombo.SelectedItem is not ProjectOption projectOption)
        {
            ShowStatus("请先选择一个项目。", InfoBarSeverity.Warning);
            return;
        }

        var content = new TextBox
        {
            Name = "MemoryContentInput",
            Header = "记忆内容",
            PlaceholderText = "写下项目规范、架构要求或当前工作决定",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 140,
            MaxLength = ProjectContextConstants.MaxMemoryContentBytes
        };
        AutomationProperties.SetAutomationId(content, "MemoryContentInput");
        var tags = new TextBox
        {
            Name = "MemoryTagsInput",
            Header = "标签（用逗号分隔）",
            PlaceholderText = "development-standard, architecture"
        };
        AutomationProperties.SetAutomationId(tags, "MemoryTagsInput");
        var developmentStandard = new CheckBox
        {
            Name = "MemoryDevelopmentStandardCheckBox",
            Content = "设为开发规范（新会话开始时自动加载）",
            IsChecked = false
        };
        AutomationProperties.SetAutomationId(developmentStandard, "MemoryDevelopmentStandardCheckBox");
        var scope = new ComboBox { Header = "可见范围", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(scope, "MemoryScopeCombo");
        scope.Items.Add(new ScopeOption("project", "项目共享（所有工作区可见）"));
        scope.Items.Add(new ScopeOption("workspace", "仅当前工作区"));
        scope.SelectedIndex = 0;
        var workspace = new ComboBox { Header = "工作区（选择“仅当前工作区”时必填）", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(workspace, "MemoryDialogWorkspaceCombo");
        var workspaceOptions = _workspaces.Select(item => new WorkspaceOption(item)).ToArray();
        workspace.ItemsSource = workspaceOptions;
        workspace.SelectedIndex = workspaceOptions.Length > 0 ? 0 : -1;
        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(content);
        panel.Children.Add(tags);
        panel.Children.Add(developmentStandard);
        panel.Children.Add(scope);
        panel.Children.Add(workspace);
        var dialog = new ContentDialog
        {
            Title = "新增项目记忆",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        _activeDialog = dialog;
        _dialogOpen = true;
        ContentDialogResult dialogResult;
        try
        {
            dialogResult = await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _dialogOpen = false;
            _activeDialog = null;
        }
        if (dialogResult != ContentDialogResult.Primary)
            return;

        if (string.IsNullOrWhiteSpace(content.Text))
        {
            ShowStatus("记忆内容不能为空。", InfoBarSeverity.Warning);
            return;
        }
        var scopeValue = (scope.SelectedItem as ScopeOption)?.Value ?? "project";
        var workspaceId = scopeValue == "workspace" ? (workspace.SelectedItem as WorkspaceOption)?.Workspace?.Id : null;
        if (developmentStandard.IsChecked == true && scopeValue != "project")
        {
            ShowStatus("开发规范必须设为“项目共享”，才能在新会话启动时自动加载。", InfoBarSeverity.Warning);
            return;
        }
        if (scopeValue == "workspace" && string.IsNullOrWhiteSpace(workspaceId))
        {
            ShowStatus("请选择工作区。", InfoBarSeverity.Warning);
            return;
        }

        SetMemoryBusy(true);
        try
        {
            var result = await _host.StoreMemoryAsync(
                projectOption.Project.Id,
                content.Text,
                scopeValue,
                workspaceId,
                BuildTags(tags.Text, developmentStandard.IsChecked == true, scopeValue),
                CancellationToken.None);
            if (!result.Success)
            {
                ShowStatus(result.Error ?? "保存记忆失败。", InfoBarSeverity.Error);
                return;
            }
            ShowStatus(result.Warning is null ? "记忆已保存。" : "记忆已保存，但暂时无法生成向量索引：" + result.Warning, result.Warning is null ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            await LoadMemoriesAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("保存记忆失败：" + exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetMemoryBusy(false);
        }
    }, nameof(NewMemoryButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void ForgetMemoryButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_dialogOpen)
            return;
        if (MemoriesList.SelectedItem is not ProjectMemoryListItem item ||
            ProjectCombo.SelectedItem is not ProjectOption projectOption)
            return;
        var dialog = new ContentDialog
        {
            Title = "归档这条记忆？",
            Content = "归档后不再用于搜索和展示，但历史记录会保留。\n\n" + item.ContentPreview,
            PrimaryButtonText = "归档",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        _activeDialog = dialog;
        _dialogOpen = true;
        ContentDialogResult dialogResult;
        try
        {
            dialogResult = await GatewayDialog.ShowAsync(dialog);
        }
        finally
        {
            _dialogOpen = false;
            _activeDialog = null;
        }
        if (dialogResult != ContentDialogResult.Primary)
            return;
        SetMemoryBusy(true);
        try
        {
            var result = await _host.ForgetMemoryAsync(projectOption.Project.Id, item.Memory.Id, CancellationToken.None);
            if (!result.Success)
            {
                ShowStatus(result.Error ?? "归档失败。", InfoBarSeverity.Error);
                return;
            }
            ShowStatus("记忆已归档。", InfoBarSeverity.Success);
            await LoadMemoriesAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("归档失败：" + exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetMemoryBusy(false);
        }
    }, nameof(ForgetMemoryButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void SetProjectBusy(bool busy)
    {
        _isProjectBusy = busy;
        UpdateControlEnabledStates();
        RequestResponsiveLayout();
    }

    private void SetMemoryBusy(bool busy)
    {
        _isMemoryLoading = busy;
        UpdateControlEnabledStates();
        RequestResponsiveLayout();
    }

    private void UpdateControlEnabledStates()
    {
        var projectBusy = _isProjectBusy;
        var memoryBusy = _isProjectBusy || _isMemoryLoading;
        var hasMatchingItems = _allItems.Count > 0 &&
                               string.Equals(_loadedMemoriesProjectId, (ProjectCombo.SelectedItem as ProjectOption)?.Project.Id, StringComparison.Ordinal);

        LoadingRing.IsActive = _isMemoryLoading && hasMatchingItems;
        LoadingRing.Visibility = _isMemoryLoading && hasMatchingItems ? Visibility.Visible : Visibility.Collapsed;
        LoadingText.Visibility = _isMemoryLoading && hasMatchingItems ? Visibility.Visible : Visibility.Collapsed;

        CreateProjectButton.IsEnabled = !projectBusy;
        EmptyCreateProjectButton.IsEnabled = !projectBusy;
        EditProjectButton.IsEnabled = !projectBusy;
        ArchiveProjectButton.IsEnabled = !projectBusy;
        ProjectSummaryViewAllFoldersButton.IsEnabled = !projectBusy;
        ProjectCombo.IsEnabled = !projectBusy && _projects.Count > 0;
        RefreshButton.IsEnabled = !memoryBusy;

        NewMemoryButton.IsEnabled = !memoryBusy;
        EmptyStateActionButton.IsEnabled = !memoryBusy;
        MemoryRetryButton.IsEnabled = !memoryBusy;
        WorkspaceCombo.IsEnabled = !memoryBusy;
        SearchBox.IsEnabled = !memoryBusy;
        MemoriesList.IsEnabled = !memoryBusy;
        ForgetMemoryButton.IsEnabled = !memoryBusy;
    }

    private void MarkProjectLoadFailed()
    {
        if (_hasLoadedProjects)
            return;
        _projectLoadFailed = true;
        RequestResponsiveLayout();
    }

    private void MarkMemoryLoadFailed(string projectId, string message)
    {
        if (!IsSelectedProject(projectId))
            return;
        _allItems.Clear();
        _loadedMemoriesProjectId = null;
        _memoryLoadFailed = true;
        MemoriesList.ItemsSource = Array.Empty<ProjectMemoryListItem>();
        ClearDetails();
        MemoryFailureDetailText.Text = string.IsNullOrWhiteSpace(message)
            ? "请检查网关状态后重试。"
            : message;
        UpdateCountLabel();
        RequestResponsiveLayout();
    }

    internal void ShowStatus(string message, InfoBarSeverity severity)
    {
        if (!_loaded) return;
        StopStatusToastTimer();
        StatusBar.Title = severity == InfoBarSeverity.Error ? "项目记忆出错" : "项目记忆";
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        ProjectMemoryStatusToastSurface.Visibility = Visibility.Visible;
        StatusBar.IsOpen = true;

        // Keep warnings and failures readable until dismissed or leaving the page.
        if (severity != InfoBarSeverity.Success && severity != InfoBarSeverity.Informational) return;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(severity == InfoBarSeverity.Success ? 4 : 6);
        timer.IsRepeating = false;
        timer.Tick += (sender, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            if (ReferenceEquals(_statusToastTimer, sender)) HideStatusToast();
        }, "ProjectMemoryPage.StatusToastTimer");
        _statusToastTimer = timer;
        timer.Start();
    }

    private void StatusBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!sender.IsOpen) HideStatusToast();
    }

    private void HideStatusToast()
    {
        StopStatusToastTimer();
        ProjectMemoryStatusToastSurface.Visibility = Visibility.Collapsed;
        if (StatusBar.IsOpen) StatusBar.IsOpen = false;
    }

    private void StopStatusToastTimer()
    {
        _statusToastTimer?.Stop();
        _statusToastTimer = null;
    }

    private static string[] SplitTags(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string[] BuildTags(string? value, bool developmentStandard, string scope)
    {
        var tags = SplitTags(value);
        if (!developmentStandard) return tags;
        return tags.Append(ProjectContextConstants.CoreStandardTag)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private sealed record ProjectOption(ContextProject Project)
    {
        public override string ToString() => Project.Name;
    }

    private sealed class WorkspaceOption
    {
        public WorkspaceOption(ContextWorkspace workspace) : this(workspace, true) { }
        private WorkspaceOption(ContextWorkspace? workspace, bool includeWorkspaceMemories)
        {
            Workspace = workspace;
            IncludeWorkspaceMemories = includeWorkspaceMemories;
        }
        public static WorkspaceOption All { get; } = new(null, true);
        public static WorkspaceOption Shared { get; } = new(null, false);
        public ContextWorkspace? Workspace { get; }
        public bool IncludeWorkspaceMemories { get; }
        public override string ToString() => Workspace is not null
            ? Workspace.RootPath
            : IncludeWorkspaceMemories ? "所有工作区（项目共享 + 工作区私有）" : "仅项目共享";
    }

    private sealed record ScopeOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }
}

public sealed class ProjectMemoryListItem
{
    public ProjectMemoryListItem(ContextMemoryItem memory, IReadOnlyList<ContextWorkspace> workspaces)
    {
        Memory = memory;
        Tags = memory.Tags;
        Content = memory.Content;
        var previewLength = Math.Min(memory.Content.Length, 220);
        if (previewLength < memory.Content.Length && char.IsHighSurrogate(memory.Content[previewLength - 1]))
            previewLength--;
        ContentPreview = memory.Content[..previewLength] + (previewLength < memory.Content.Length ? "..." : string.Empty);
        ScopeLabel = memory.WorkspaceId is null ? "项目共享" : "工作区";
        WorkspaceLabel = memory.WorkspaceId is null
            ? "所有工作区"
            : workspaces.FirstOrDefault(item => item.Id == memory.WorkspaceId)?.RootPath ?? memory.WorkspaceId;
        CreatedLabel = memory.CreatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm");
        TagsLabel = memory.Tags.Count == 0 ? "无标签" : string.Join(" · ", memory.Tags);
        UpdatedAt = memory.UpdatedAtUtc;
    }

    public ContextMemoryItem Memory { get; }
    public IReadOnlyList<string> Tags { get; }
    public string Content { get; }
    public string ContentPreview { get; }
    public string ScopeLabel { get; }
    public string WorkspaceLabel { get; }
    public string CreatedLabel { get; }
    public string TagsLabel { get; }
    public DateTime UpdatedAt { get; }
}

public sealed class ProjectSummaryFolderItem
{
    public ProjectSummaryFolderItem(int index, string folderPath, bool exists)
    {
        BadgeLabel = index == 0 ? "主目录" : $"#{index + 1}";
        FolderPath = folderPath;
        StatusText = exists ? string.Empty : "目录不存在";
        StatusVisibility = exists ? Visibility.Collapsed : Visibility.Visible;
    }

    public string BadgeLabel { get; }
    public string FolderPath { get; }
    public string StatusText { get; }
    public Visibility StatusVisibility { get; }
}
