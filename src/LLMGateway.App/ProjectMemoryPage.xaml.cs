using LLMGateway.Core.ProjectContext;
using LLMGateway.Server.ProjectContext;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

internal sealed class ProjectMemorySmokeAccess
{
    public static ProjectMemoryPage Create(IProjectMemoryPageHost host) => new(host);
}

public sealed partial class ProjectMemoryPage : Page
{
    private const double WideLayoutBreakpoint = 760;
    private const double ShortViewportThreshold = 420;
    private const int PageSize = 50;
    private readonly IProjectMemoryPageHost _host;
    private readonly ProjectMemorySearchDebouncer _searchDebouncer = new();
    private string? _projectRootHint;
    private readonly List<ProjectMemoryListItem> _allItems = new();
    private bool _loaded;
    private bool _isBusy = true;
    private bool _hasLoadedMemories;
    private bool _listLoadFailed;
    private bool _subscribed;
    private bool _updatingSelectors;
    private int _loadVersion;
    private int _workspaceVersion;
    private int _visibleLimit = PageSize;
    private int _loadedLimit = PageSize;
    private bool _allLoaded;
    private bool _dialogOpen;
    private ContentDialog? _activeDialog;
    private bool _responsiveLayoutScheduled;
    private bool? _compactApplied;
    private bool? _stackedApplied;
    private bool? _hasItemsApplied;
    private bool? _hasLoadedMemoriesApplied;
    private bool? _busyApplied;
    private bool? _loadFailedApplied;
    private bool? _shortViewportApplied;
    private double _availableHeightApplied = -1;
    private IReadOnlyList<ContextProject> _projects = Array.Empty<ContextProject>();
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
    }

    private void Page_Loaded(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_subscribed) return;
        _subscribed = true;
        if (Application.Current is IProjectMemoryGatewayStatus status)
            status.GatewayStatusChanged += OnGatewayStatusChanged;
        if (string.IsNullOrEmpty(ProjectCombo.Header as string))
            ProjectCombo.Header = "项目";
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

    private void ContentShell_SizeChanged(object sender, SizeChangedEventArgs e) => RequestResponsiveLayout();

    private void ContentScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e) => RequestResponsiveLayout();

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
        if (!_loaded || ContentShell.ActualWidth <= 0 || ContentScrollViewer.ActualHeight <= 0)
            return;
        try
        {
            var availableHeight = ContentScrollViewer.ActualHeight;
            var compact = ContentShell.ActualWidth < WideLayoutBreakpoint;
            var stacked = compact || availableHeight < ShortViewportThreshold;
            var hasItems = _hasLoadedMemories && _allItems.Count > 0;
            var shortViewport = availableHeight < ShortViewportThreshold;
            if (_compactApplied == compact && _stackedApplied == stacked && _hasItemsApplied == hasItems && _shortViewportApplied == shortViewport &&
                _hasLoadedMemoriesApplied == _hasLoadedMemories && _busyApplied == _isBusy && _loadFailedApplied == _listLoadFailed &&
                Math.Abs(_availableHeightApplied - availableHeight) < 1)
                return;

            FilterGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            FilterGrid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            FilterGrid.ColumnDefinitions[2].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            FilterGrid.RowDefinitions[0].Height = GridLength.Auto;
            FilterGrid.RowDefinitions[1].Height = compact ? GridLength.Auto : new GridLength(0);
            FilterGrid.RowDefinitions[2].Height = compact ? GridLength.Auto : new GridLength(0);
            Grid.SetRow(WorkspaceCombo, compact ? 1 : 0);
            Grid.SetColumn(WorkspaceCombo, compact ? 0 : 1);
            Grid.SetRow(SearchBox, compact ? 2 : 0);
            Grid.SetColumn(SearchBox, compact ? 0 : 2);

            ContentGrid.ColumnDefinitions[0].Width = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(330);
            ContentGrid.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumnSpan(ListCard, 1);
            Grid.SetColumnSpan(EmptyStatePanel, stacked ? 1 : 2);
            Grid.SetColumnSpan(LoadingStatePanel, stacked ? 1 : 2);
            Grid.SetColumnSpan(FailureStatePanel, stacked ? 1 : 2);
            Grid.SetColumnSpan(DetailsCard, 1);
            Grid.SetRow(DetailsCard, stacked ? 1 : 0);
            Grid.SetColumn(DetailsCard, stacked ? 0 : 1);
            ContentGrid.RowDefinitions[0].Height = hasItems && !stacked
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto;
            ContentGrid.RowDefinitions[1].Height = hasItems && stacked
                ? GridLength.Auto
                : new GridLength(0);
            ContentGrid.Height = hasItems && !stacked ? availableHeight : double.NaN;
            DetailsCard.MaxHeight = stacked && hasItems
                ? shortViewport ? 260 : 520
                : double.PositiveInfinity;
            EmptyStatePanel.Visibility = !_hasLoadedMemories || hasItems || _listLoadFailed
                ? Visibility.Collapsed
                : Visibility.Visible;
            LoadingStatePanel.Visibility = !_hasLoadedMemories && _isBusy
                ? Visibility.Visible
                : Visibility.Collapsed;
            FailureStatePanel.Visibility = !_hasLoadedMemories && !_isBusy && _listLoadFailed
                ? Visibility.Visible
                : Visibility.Collapsed;
            ListCard.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            DetailsCard.Visibility = hasItems && MemoriesList.SelectedItem is ProjectMemoryListItem
                ? Visibility.Visible
                : Visibility.Collapsed;
            _compactApplied = compact;
            _stackedApplied = stacked;
            _hasItemsApplied = hasItems;
            _hasLoadedMemoriesApplied = _hasLoadedMemories;
            _busyApplied = _isBusy;
            _loadFailedApplied = _listLoadFailed;
            _shortViewportApplied = shortViewport;
            _availableHeightApplied = availableHeight;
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
                MarkInitialLoadFailed();
                ShowStatus("网关未运行，启动网关后才能查看或编辑项目记忆。", InfoBarSeverity.Warning);
            }

        }, "ProjectMemoryPage.InitialLoad", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error)));
    }

    private async Task InitializeAsync()
    {
        var version = ++_loadVersion;
        ++_workspaceVersion;
        if (!_loaded) return;
        if (!_host.IsAvailable)
        {
            MarkInitialLoadFailed();
            ShowStatus("网关未运行，启动网关后才能查看或编辑项目记忆。", InfoBarSeverity.Warning);
            SetBusy(false);
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _host.ListProjectsAsync(CancellationToken.None);
            if (version != _loadVersion || !_loaded) return;
            if (!result.Success)
            {
                MarkInitialLoadFailed();
                ShowStatus(result.Error ?? "读取项目失败。", InfoBarSeverity.Error);
                return;
            }

            var selectedProjectId = (ProjectCombo.SelectedItem as ProjectOption)?.Project.Id;
            _projects = result.Projects;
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
            await LoadWorkspacesAndMemoriesAsync();
        }
        catch (Exception exception)
        {
            if (version == _loadVersion && _loaded)
            {
                MarkInitialLoadFailed();
                ShowStatus("读取项目记忆失败：" + exception.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (version == _loadVersion && _loaded) SetBusy(false);
        }
    }

    private async Task LoadWorkspacesAndMemoriesAsync()
    {
        var version = ++_workspaceVersion;
        _loadedLimit = PageSize;
        _visibleLimit = PageSize;
        _allLoaded = false;
        if (ProjectCombo.SelectedItem is not ProjectOption projectOption)
        {
            _workspaces = Array.Empty<ContextWorkspace>();
            WorkspaceCombo.ItemsSource = Array.Empty<WorkspaceOption>();
            SetMemories(Array.Empty<ContextMemoryItem>());
            return;
        }

        var workspaceResult = await _host.ListWorkspacesAsync(projectOption.Project.Id, CancellationToken.None);
        if (version != _workspaceVersion || !_loaded) return;
        if (!workspaceResult.Success)
        {
            MarkInitialLoadFailed();
            ShowStatus(workspaceResult.Error ?? "读取工作区失败。", InfoBarSeverity.Error);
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
        await LoadMemoriesAsync();
    }

    private async Task LoadMemoriesAsync(
        string? searchText = null,
        int? expectedSearchVersion = null,
        CancellationToken cancellationToken = default)
    {
        if (ProjectCombo.SelectedItem is not ProjectOption projectOption)
            return;

        var version = ++_loadVersion;
        var searchVersion = expectedSearchVersion ?? _searchDebouncer.CurrentVersion;
        var workspaceOption = WorkspaceCombo.SelectedItem as WorkspaceOption ?? WorkspaceOption.All;
        var selectedWorkspace = workspaceOption.Workspace;
        var workspaceId = selectedWorkspace?.Id;
        var query = searchText ?? SearchBox.Text?.Trim();
        SetBusy(true);
        try
        {
            var result = await _host.ListMemoriesAsync(
                projectOption.Project.Id,
                workspaceId,
                string.IsNullOrWhiteSpace(query) ? null : query,
                workspaceOption.IncludeWorkspaceMemories,
                Math.Max(_loadedLimit, PageSize),
                cancellationToken);
            if (version != _loadVersion || !_loaded || !_searchDebouncer.IsCurrent(searchVersion)) return;
            if (!result.Success)
            {
                MarkInitialLoadFailed();
                ShowStatus(result.Error ?? "读取记忆失败。", InfoBarSeverity.Error);
                return;
            }
            _loadedLimit = Math.Max(_loadedLimit, result.Memories.Count);
            _allLoaded = result.Memories.Count < _loadedLimit;
            SetMemories(result.Memories);
            UpdateCountLabel();
        }
        catch (Exception exception)
        {
            if (version == _loadVersion && _searchDebouncer.IsCurrent(searchVersion))
            {
                MarkInitialLoadFailed();
                ShowStatus("读取记忆失败：" + exception.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (version == _loadVersion && _loaded) SetBusy(false);
        }
    }

    private void SetMemories(IReadOnlyList<ContextMemoryItem> items)
    {
        _hasLoadedMemories = true;
        _listLoadFailed = false;
        _allItems.Clear();
        _allItems.AddRange(items.Select(item => new ProjectMemoryListItem(item, _workspaces)));
        _visibleLimit = Math.Max(PageSize, _visibleLimit);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var visible = _allItems.Take(_visibleLimit).ToArray();
        MemoriesList.ItemsSource = visible;
        UpdateCountLabel();
        var noProjects = _projects.Count == 0;
        var hasProjectsWithoutWorkspace = !noProjects && _workspaces.Count == 0;
        CreateProjectButton.Visibility = noProjects ? Visibility.Visible : Visibility.Collapsed;
        NewMemoryButton.Visibility = noProjects ? Visibility.Collapsed : Visibility.Visible;
        EmptyStatePanel.Visibility = _allItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateText.Visibility = _allItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateHintText.Visibility = Visibility.Visible;
        if (noProjects)
        {
            EmptyStateText.Text = "还没有项目";
            EmptyStateHintText.Text = "创建项目并关联工作区目录后，就可以记录项目规范和工作记忆。";
            EmptyCreateProjectButton.Visibility = Visibility.Visible;
        }
        else
        {
            if (hasProjectsWithoutWorkspace)
            {
                EmptyStateText.Text = "项目还没有绑定工作区";
                EmptyStateHintText.Text = "绑定工作区后，新会话才能直接读取当前项目的上下文。";
                EmptyCreateProjectButton.Content = "绑定工作区";
                EmptyCreateProjectButton.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyStateText.Text = _allItems.Count == 0 ? "当前范围还没有记忆。" : "没有匹配的记忆。";
                EmptyStateHintText.Text = _allItems.Count == 0
                    ? "点击“新增”即可记录项目规范或工作记忆。"
                    : "调整搜索内容或工作区范围后再试。";
                EmptyCreateProjectButton.Content = "创建项目并绑定工作区";
                EmptyCreateProjectButton.Visibility = Visibility.Collapsed;
            }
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
        var selectedId = (MemoriesList.SelectedItem as ProjectMemoryListItem)?.Memory.Id;
        var next = visible.FirstOrDefault(item => item.Memory.Id == selectedId) ?? visible[0];
        MemoriesList.SelectedItem = next;
        ShowDetails(next);
        RequestResponsiveLayout();
    }

    private void UpdateCountLabel()
    {
        var visibleCount = Math.Min(_visibleLimit, _allItems.Count);
        MemoryCountText.Text = _allLoaded && visibleCount == _allItems.Count
            ? _allItems.Count.ToString()
            : $"{visibleCount}+";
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
            await LoadMemoriesAsync();
        }
    }, nameof(LoadMoreButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await LoadMemoriesAsync();
    }, nameof(RefreshButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private async Task CreateProjectAsync()
    {
        if (_dialogOpen)
            return;
        var fileName = new TextBox
        {
            Name = "NewProjectNameInput",
            Header = "项目名称",
            PlaceholderText = "例如：LLM Gateway",
            Text = "LLM Gateway"
        };
        AutomationProperties.SetAutomationId(fileName, "NewProjectNameInput");
        var path = new TextBox
        {
            Name = "NewProjectPathInput",
            Header = "工作区目录",
            PlaceholderText = "选择项目根目录",
            IsReadOnly = true
        };
        path.Text = _projectRootHint ?? string.Empty;
        AutomationProperties.SetAutomationId(path, "NewProjectPathInput");
        var pick = new Button { Content = "选择目录" };
        AutomationProperties.SetAutomationId(pick, "NewProjectPickFolderButton");
        pick.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
            picker.FileTypeFilter.Add("*");
            if (Application.Current is not IProjectMemoryWindowHost app) return;
            var handleMember = ((object)app).GetType().GetProperty(
                "MainWindowHandle",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (handleMember?.GetValue(app) is not IntPtr handle || handle == IntPtr.Zero) return;
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
                path.Text = folder.Path;

        }, "ProjectMemoryPage.SelectWorkspaceFolder", _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));
        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(fileName);
        panel.Children.Add(path);
        panel.Children.Add(pick);
        panel.Children.Add(new TextBlock
        {
            Text = "创建后会关联当前工作区，方便新会话直接读取项目上下文。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.68
        });
        var dialog = new ContentDialog
        {
            Title = "创建项目",
            Content = panel,
            PrimaryButtonText = "创建",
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
        if (string.IsNullOrWhiteSpace(fileName.Text))
        {
            ShowStatus("项目名称不能为空。", InfoBarSeverity.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(path.Text) || !Directory.Exists(path.Text))
        {
            ShowStatus("请选择存在且可访问的工作区目录。", InfoBarSeverity.Warning);
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _host.CreateProjectAsync(fileName.Text, path.Text, null, CancellationToken.None);
            if (!result.Success || result.Project is null)
            {
                ShowStatus(result.Error ?? "创建项目失败。", InfoBarSeverity.Error);
                return;
            }
            ShowStatus("项目已创建并绑定工作区。", InfoBarSeverity.Success);
            await InitializeAsync();
        }
        catch (Exception exception)
        {
            ShowStatus("创建项目失败：" + exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CreateProjectButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await CreateProjectAsync();
    }, nameof(CreateProjectButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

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

        SetBusy(true);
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
            SetBusy(false);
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
        SetBusy(true);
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
            SetBusy(false);
        }
    }, nameof(ForgetMemoryButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        LoadingRing.IsActive = busy;
        LoadingRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LoadingText.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        NewMemoryButton.IsEnabled = !busy;
        CreateProjectButton.IsEnabled = !busy;
        EmptyCreateProjectButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        ProjectCombo.IsEnabled = !busy;
        WorkspaceCombo.IsEnabled = !busy;
        SearchBox.IsEnabled = !busy;
        MemoriesList.IsEnabled = !busy;
        ForgetMemoryButton.IsEnabled = !busy;
        RequestResponsiveLayout();
    }

    private void MarkInitialLoadFailed()
    {
        if (_hasLoadedMemories)
            return;
        _listLoadFailed = true;
        RequestResponsiveLayout();
    }

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusBar.Title = severity == InfoBarSeverity.Error ? "项目记忆出错" : "项目记忆";
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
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
