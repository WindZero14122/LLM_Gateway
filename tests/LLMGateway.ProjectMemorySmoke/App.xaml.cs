using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.ProjectContext;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LLMGateway.ProjectMemorySmoke;

public partial class ProjectMemorySmokeApp : Application, LLMGateway.App.IProjectMemoryGatewayStatus, LLMGateway.App.IEmbeddedGatewayServicesProvider
{
    private readonly List<string> _checks = [];
    private readonly List<string> _screenshots = [];
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"), "project");
    private Window? _window;
    private bool _completed;
    private string _report = string.Empty;
    private string _stage = "created";

    public bool GatewayRunning => true;
    public event Action? GatewayStatusChanged { add { } remove { } }
    public IServiceProvider? GetEmbeddedGatewayServices() => null;

    public ProjectMemorySmokeApp()
    {
        InitializeComponent();
        UnhandledException += (_, args) => {
            WriteStageMarker("unhandled: " + args.Exception);
            Finish(args.Exception);
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (!_completed && !string.IsNullOrEmpty(_report))
                Finish(new InvalidOperationException("The smoke host exited before completing its checks."));
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var interactive = string.Equals(
            Environment.GetEnvironmentVariable("LLMGATEWAY_PROJECT_MEMORY_SMOKE_INTERACTIVE"),
            "1",
            StringComparison.Ordinal);
        _report = Environment.GetEnvironmentVariable("LLMGATEWAY_PROJECT_MEMORY_SMOKE_REPORT")
            ?? Path.Combine(AppContext.BaseDirectory, "last-result.json");
        WriteStageMarker("on-launched");
        try
        {
            TryWriteProgressReport("fixture-start");
            Directory.CreateDirectory(_root);
            var directories = new LocalAppDataDirectoryProvider("data", _root);
            var config = new SqliteGatewayConfigurationRepository(directories);
            await config.InitializeAsync();
            TryWriteProgressReport("database-ready");
            var repository = new SqliteProjectContextRepository(directories);
            var embedder = new FixtureEmbedder();
            var management = new ProjectMemoryManagementService(repository, embedder);

            var seedExistingProject = !string.Equals(
                Environment.GetEnvironmentVariable("LLMGATEWAY_PROJECT_MEMORY_SMOKE_EMPTY"),
                "1",
                StringComparison.Ordinal);
            ContextProject? seededProject = seedExistingProject
                ? await repository.CreateProjectAsync("GUI acceptance project")
                : null;
            if (seedExistingProject)
            {
            var project = seededProject!;
            var workspaceA = await repository.RegisterWorkspaceAsync(project.Id, Environment.MachineName, Path.Combine(_root, "workspace-a"));
            var workspaceB = await repository.RegisterWorkspaceAsync(project.Id, Environment.MachineName, Path.Combine(_root, "workspace-b"));
            await management.StoreMemoryAsync(project.Id, "Project shared architecture standard", "project", null, [ProjectContextConstants.CoreStandardTag]);
            await management.StoreMemoryAsync(project.Id, "Workspace A private acceptance note", "workspace", workspaceA.Id, ["temporary"]);
            await management.StoreMemoryAsync(project.Id, "Workspace B private acceptance note " + new string('x', 8000), "workspace", workspaceB.Id, ["temporary"]);
            }
            TryWriteProgressReport("fixtures-ready");

            var host = new FixtureHost(repository, management);
            var page = LLMGateway.App.ProjectMemorySmokeAccess.Create(host);
            page.SetProjectRootHint(_projectRoot);
            var root = new Grid();
            root.RequestedTheme = ElementTheme.Dark;
            var mainScroll = new ScrollViewer
            {
                Name = "MainScrollViewer",
                Content = new TextBlock { Text = "Main application scroll area" },
                Visibility = Visibility.Collapsed
            };
            var memorySection = new Grid
            {
                Name = "ProjectMemorySection",
                Padding = new Thickness(28, 20, 28, 0),
                Background = Application.Current.Resources.TryGetValue("SolidBackgroundFillColorBaseBrush", out var surfaceBrush) &&
                             surfaceBrush is Microsoft.UI.Xaml.Media.Brush themeBrush
                    ? themeBrush
                    : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x20, 0x20, 0x20)),
                Visibility = Visibility.Visible
            };
            memorySection.SizeChanged += (_, e) => memorySection.Padding = e.NewSize.Width >= 900
                ? new Thickness(28, 20, 28, 0) : new Thickness(16, 14, 16, 0);
            var frame = new Frame { Name = "ProjectMemoryFrame" };
            frame.Content = page;
            memorySection.Children.Add(frame);
            root.Children.Add(mainScroll);
            root.Children.Add(memorySection);
            _window = new Window { Title = "LLM Gateway project memory acceptance (isolated)", Content = root };
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1200, 900));
            _window.Activate();
            if (interactive)
            {
                TryWriteProgressReport("interactive-ready");
                return;
            }

            await UntilAsync(() => page.XamlRoot is not null, "窗口载入");
            TryWriteProgressReport("window-loaded");
            TryWriteProgressReport("before-controls");
            var projectCombo = Control<ComboBox>(page, "ProjectCombo");
            var workspaceCombo = Control<ComboBox>(page, "WorkspaceCombo");
            var search = Control<TextBox>(page, "SearchBox");
            var headerActionsGrid = Control<Grid>(page, "HeaderActionsGrid");
            var createProjectButton = Control<Button>(page, "CreateProjectButton");
            var newButton = Control<Button>(page, "NewMemoryButton");
            var refreshButton = Control<Button>(page, "RefreshButton");
            var projectSummaryCard = Control<Border>(page, "ProjectSummaryCard");
            var projectSummaryName = Control<TextBlock>(page, "ProjectSummaryNameText");
            var projectSummaryCount = Control<TextBlock>(page, "ProjectSummaryCountText");
            var projectSummaryFoldersList = Control<ItemsControl>(page, "ProjectSummaryFoldersList");
            var projectSummaryOverflowPanel = Control<StackPanel>(page, "ProjectSummaryFoldersOverflowPanel");
            var projectSummaryOverflowText = Control<TextBlock>(page, "ProjectSummaryFoldersOverflowText");
            var projectSummaryViewAllButton = Control<HyperlinkButton>(page, "ProjectSummaryViewAllFoldersButton");
            var editProjectButton = Control<Button>(page, "EditProjectButton");
            var archiveProjectButton = Control<Button>(page, "ArchiveProjectButton");
            var noProjectsCard = Control<Border>(page, "NoProjectsCard");
            var noProjectsTitle = Control<TextBlock>(page, "NoProjectsTitleText");
            var failureStatePanel = Control<StackPanel>(page, "FailureStatePanel");
            var memorySectionCard = Control<Border>(page, "MemorySectionCard");
            var memoryLoadingPanel = Control<StackPanel>(page, "MemoryLoadingPanel");
            var memoryFailurePanel = Control<StackPanel>(page, "MemoryFailurePanel");
            var memoryRetryButton = Control<Button>(page, "MemoryRetryButton");
            var emptyStateActionButton = Control<Button>(page, "EmptyStateActionButton");
            var list = Control<ListView>(page, "MemoriesList");
            var details = Control<Border>(page, "DetailsCard");
            var memoryCountBadge = Control<Border>(page, "MemoryCountBadge");
            var count = Control<TextBlock>(page, "MemoryCountText");
            var content = Control<TextBlock>(page, "MemoryContentText");
            var contentShell = Control<Grid>(page, "ContentShell");
            var contentGrid = Control<Grid>(page, "ContentGrid");
            var emptyPanel = Control<StackPanel>(page, "EmptyStatePanel");
            var listCard = Control<Border>(page, "ListCard");
            var contentScroll = Control<ScrollViewer>(page, "ContentScrollViewer");
            var footer = Control<TextBlock>(page, "MemoryFooterText");

            double Top(FrameworkElement element) => element.TransformToVisual(page).TransformPoint(new(0, 0)).Y;
            double Left(FrameworkElement element) => element.TransformToVisual(page).TransformPoint(new(0, 0)).X;

            void CheckSummary(string label)
            {
                var right = Left(projectSummaryCard) + projectSummaryCard.ActualWidth;
                Check(Math.Abs(right - Left(memorySectionCard) - memorySectionCard.ActualWidth) < 1 &&
                      Math.Abs(Left(projectSummaryCard) - Left(memorySectionCard)) < 1 &&
                      Math.Abs(Top(projectSummaryName) + projectSummaryName.ActualHeight / 2 -
                               (Top(editProjectButton) + editProjectButton.ActualHeight / 2)) <= 1 &&
                      Math.Abs(Top(editProjectButton) - Top(archiveProjectButton)) < 1 &&
                      projectSummaryName.ActualWidth > 0 &&
                      Left(projectSummaryName) + projectSummaryName.ActualWidth <= Left(editProjectButton) &&
                      Left(editProjectButton) + editProjectButton.ActualWidth <= Left(archiveProjectButton) &&
                      Left(archiveProjectButton) + archiveProjectButton.ActualWidth <= right &&
                      right <= page.ActualWidth && Top(projectSummaryFoldersList) > Top(archiveProjectButton),
                    $"{label}项目卡与记忆卡两侧对齐，操作位于标题行右侧，路径在下方 ({projectSummaryCard.ActualWidth:F0} DIP)");
            }

            async Task CheckPageScrollAsync(string label)
            {
                await UntilAsync(() => contentScroll.ScrollableHeight > 0 && footer.ActualHeight > 0, $"{label}整页可滚动");
                var viewportBottom = contentScroll.TransformToVisual(root).TransformPoint(new(0, contentScroll.ActualHeight)).Y;
                Check(Math.Abs(viewportBottom - root.ActualHeight) < 1, $"{label}项目滚动视口延伸至窗口底部");
                contentScroll.ChangeView(null, 0, null, true);
                await UntilAsync(() => contentScroll.VerticalOffset < 0.5 && Top(projectCombo) > 0, $"{label}从页首测量");
                var controls = new FrameworkElement[] { projectCombo, projectSummaryCard, search };
                var starts = controls.Select(Top).ToArray();
                contentScroll.ChangeView(null, contentScroll.ScrollableHeight, null, true);
                await UntilAsync(() => Math.Abs(contentScroll.VerticalOffset - contentScroll.ScrollableHeight) < 1 &&
                    Top(footer) >= 0 && Top(footer) + footer.ActualHeight <= page.ActualHeight + 1,
                    $"{label}可完整看到正文末尾和更新时间");
                Check(Top(projectCombo) < 0 && Top(projectSummaryCard) < 0 &&
                      controls.Select((control, i) => starts[i] - Top(control)).All(distance =>
                          Math.Abs(distance - contentScroll.VerticalOffset) < 1.5),
                    $"{label}标题、项目操作和筛选与整页等距滚动（{contentScroll.VerticalOffset:F1} DIP）");
                await Capture(memorySection, label + "-bottom");
                contentScroll.ChangeView(null, 0, null, true);
                await UntilAsync(() => contentScroll.VerticalOffset == 0 && Top(projectCombo) > 0, $"{label}返回页首");
            }
            var status = Control<InfoBar>(page, "StatusBar");
            TryWriteProgressReport("controls-resolved");

            Check(mainScroll.Visibility == Visibility.Collapsed && memorySection.Visibility == Visibility.Visible,
                "项目记忆显示时共享主滚动区隐藏");

            if (!seedExistingProject)
            {
                var emptyCreate = Control<Button>(page, "EmptyCreateProjectButton");
                var emptyText = Control<TextBlock>(page, "EmptyStateText");
                await UntilAsync(() => noProjectsCard.Visibility == Visibility.Visible && noProjectsTitle.Text == "还没有项目",
                    "空库显示项目初始化引导卡片");
                Check(projectSummaryCard.Visibility == Visibility.Collapsed, "无项目时隐藏项目概览卡片");
                Check(memorySectionCard.Visibility == Visibility.Collapsed, "无项目时隐藏项目记忆区块");
                Check(newButton.Visibility == Visibility.Collapsed, "空库隐藏无项目的添加按钮");
                await UntilAsync(() => createProjectButton.ActualHeight > 0 && refreshButton.ActualHeight > 0,
                    "空库头部按钮完成视觉测量");
                Check(Math.Abs(createProjectButton.ActualHeight - 32) < 1.5 && Math.Abs(refreshButton.ActualHeight - 32) < 1.5,
                    $"空库头部按钮统一 32 DIP 高度 (create={createProjectButton.ActualHeight:F1}, refresh={refreshButton.ActualHeight:F1})");
                Check(Math.Abs(createProjectButton.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y -
                               refreshButton.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y) < 1,
                    "空库头部按钮垂直对齐");
                await Capture(memorySection, "no-projects");
                await UntilAsync(() => emptyCreate.Visibility == Visibility.Visible && emptyCreate.ActualHeight > 0, "空库显示创建项目入口");
                Invoke(emptyCreate);
                var createDialog = await UntilDialogAsync(page, "创建项目");
                var nameInput = Find<TextBox>(createDialog, "NewProjectNameInput") ?? throw new InvalidOperationException("Missing NewProjectNameInput");
                var pathInput = Find<TextBox>(createDialog, "NewProjectPathInput") ?? throw new InvalidOperationException("Missing NewProjectPathInput");
                nameInput.Text = "Created from empty page";
                pathInput.Text = _projectRoot;
                Directory.CreateDirectory(_projectRoot);
                InvokeDialogButton(createDialog, "PrimaryButton");
                await UntilAsync(() => projectCombo.Items.Count == 1 && workspaceCombo.Items.Count >= 3, "创建项目后选择器刷新");
                Check(projectCombo.Items.Cast<object>().Single().ToString() == "Created from empty page", "创建后的项目已选中");
                Check(workspaceCombo.Items.Count >= 3, "创建项目同时绑定工作区");
                await UntilAsync(() => noProjectsCard.Visibility == Visibility.Collapsed &&
                                       projectSummaryCard.Visibility == Visibility.Visible &&
                                       memorySectionCard.Visibility == Visibility.Visible &&
                                       newButton.Visibility == Visibility.Visible,
                    "创建项目后展示项目概览与记忆区块");
                await UntilAsync(() => emptyText.Text == "当前范围还没有记忆" && emptyPanel.Visibility == Visibility.Visible,
                    "新项目空记忆状态提示正确");
                Check(emptyStateActionButton.Visibility == Visibility.Visible && emptyStateActionButton.Content?.ToString() == "新增记忆",
                    "新项目空记忆态提供局部新增记忆入口");
                TryWriteProgressReport("empty-project-created");
            }

            await UntilAsync(() => projectCombo.Items.Count == 1 &&
                    (seedExistingProject ? workspaceCombo.Items.Count >= 4 : workspaceCombo.Items.Count >= 3),
                "项目与工作区选择器加载");
            TryWriteProgressReport("selectors-loaded");
            await UntilAsync(() =>
                    projectCombo.ActualHeight > 0 && workspaceCombo.ActualHeight > 0 && search.ActualHeight > 0 &&
                    createProjectButton.ActualHeight > 0 && newButton.ActualHeight > 0 && refreshButton.ActualHeight > 0,
                "页面控件完成视觉测量");
            Check(Math.Abs(createProjectButton.ActualHeight - 32) < 1.5 &&
                  Math.Abs(refreshButton.ActualHeight - 32) < 1.5 &&
                  Math.Abs(newButton.ActualHeight - 32) < 1.5,
                $"操作按钮统一 32 DIP 高度 (create={createProjectButton.ActualHeight:F1}, refresh={refreshButton.ActualHeight:F1}, memory={newButton.ActualHeight:F1})");
            Check(Math.Abs(createProjectButton.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y -
                           refreshButton.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y) < 1,
                "头部操作按钮垂直对齐");
            var projectTop = projectCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var summaryTop = projectSummaryCard.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var memorySectionTop = memorySectionCard.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            Check(projectSummaryCard.Visibility == Visibility.Visible &&
                  memorySectionCard.Visibility == Visibility.Visible &&
                  projectTop < summaryTop && summaryTop < memorySectionTop,
                $"页面结构自上而下为项目选择 -> 项目概览 -> 记忆区块 (header={projectTop:F1}, summary={summaryTop:F1}, memory={memorySectionTop:F1})");
            var workspaceTop = workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var searchTop = search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var resultsTop = contentShell.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var workspaceLeft = workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var searchLeft = search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            await UntilAsync(() => page.ActualWidth >= 760
                    ? Math.Abs(workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y -
                               search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y) < 1 &&
                      search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X >
                      workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X
                    : search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y >
                      workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y,
                "筛选区响应式布局完成");
            workspaceTop = workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            searchTop = search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            resultsTop = contentShell.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            workspaceLeft = workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            searchLeft = search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var filtersOrdered = page.ActualWidth >= 760
                ? Math.Abs(workspaceTop - searchTop) < 1 &&
                  workspaceLeft < searchLeft
                : workspaceTop < searchTop && searchTop + search.ActualHeight <= resultsTop + 1;
            Check(filtersOrdered,
                $"记忆筛选控件顺序和结果区位置正确 (page={page.ActualWidth:F1}, workspace={workspaceLeft:F1},{workspaceTop:F1}, search={searchLeft:F1},{searchTop:F1}+{search.ActualHeight:F1}, results={resultsTop:F1})");
            if (seedExistingProject)
            {
            try
            {
                await UntilAsync(() => list.Items.Count == 3 && count.Text == "3", "项目共享与全部工作区记忆加载");
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException($"项目共享与全部工作区记忆加载超时: list={list.Items.Count}, count={count.Text}, statusOpen={status.IsOpen}, status={status.Message}, detail={host.LastListDetail}", exception);
            }
            }
            TryWriteProgressReport("memories-loaded");
            var statusSurface = Control<Border>(page, "ProjectMemoryStatusToastSurface");
            var summaryTopBeforeToast = Top(projectSummaryCard);
            var scrollHeightBeforeToast = contentScroll.ExtentHeight;
            page.ShowStatus("项目记忆吐司验收", InfoBarSeverity.Success);
            await UntilAsync(() => status.IsOpen && statusSurface.ActualWidth > 0 &&
                Math.Abs(Left(statusSurface) + statusSurface.ActualWidth - page.ActualWidth + 24) < 1 &&
                Math.Abs(Top(statusSurface) + statusSurface.ActualHeight - page.ActualHeight + 20) < 1,
                "成功吐司固定在项目页右下角");
            Check(Math.Abs(Top(projectSummaryCard) - summaryTopBeforeToast) < 1 &&
                  Math.Abs(contentScroll.ExtentHeight - scrollHeightBeforeToast) < 1,
                "吐司不改变项目卡片位置或滚动范围");
            await UntilAsync(() => !status.IsOpen && statusSurface.Visibility == Visibility.Collapsed,
                "成功吐司自动收起");
            page.ShowStatus("项目记忆告警验收", InfoBarSeverity.Warning);
            await UntilAsync(() => status.IsOpen && status.Severity == InfoBarSeverity.Warning,
                "警告吐司保留严重性");
            status.IsOpen = false;
            await UntilAsync(() => statusSurface.Visibility == Visibility.Collapsed, "关闭后隐藏整个吐司");
            if (!seedExistingProject)
            {
                Check(projectCombo.Items.Count == 1, "空库项目没有遗留虚假选中项");
                Check(workspaceCombo.Items.Count >= 3, "空库工作区选择器显示已绑定目录");
                var createdProject = (LLMGateway.Core.ProjectContext.ContextProject)projectCombo.SelectedItem.GetType().GetProperty("Project")!.GetValue(projectCombo.SelectedItem)!;
                var activeWorkstreams = await repository.ListWorkstreamsAsync(createdProject.Id);
                Check(activeWorkstreams.Count == 1 && activeWorkstreams[0].Title == "Main Development", "空库项目创建默认聚焦工作");
                await UntilAsync(() => list.Items.Count == 0 && count.Text == "0", "新项目没有记忆时保持空列表");
                Check(details.Visibility == Visibility.Collapsed, "空项目未伪造详情");
                await UntilAsync(() => listCard.Visibility == Visibility.Collapsed && emptyPanel.Visibility == Visibility.Visible,
                    "新项目空态占用完整结果区域");
                Check(contentShell.ActualWidth > 0 && contentShell.ActualHeight > 0, "空项目内容区域完成布局");
                var emptyCenter = emptyPanel.TransformToVisual(contentGrid)
                    .TransformPoint(new Windows.Foundation.Point(emptyPanel.ActualWidth / 2, emptyPanel.ActualHeight / 2)).X;
                Check(Math.Abs(emptyCenter - contentGrid.ActualWidth / 2) < 2, "空态在完整内容宽度内居中");
                Check(contentScroll.ScrollableHeight < 1, "正常高度空态没有多余纵向滚动");
                await Capture(memorySection, "empty-created");
                Finish(null);
                return;
            }
            if (interactive)
            {
                await Task.Delay(TimeSpan.FromSeconds(90));
                Finish(null);
                return;
            }
            Check(Control<ItemsControl>(page, "ProjectSummaryFoldersList").Items.Count == 2 &&
                  editProjectButton.Visibility == Visibility.Visible &&
                  archiveProjectButton.Visibility == Visibility.Visible,
                "项目概览展示绑定目录清单与编辑归档操作");
            TryWriteProgressReport("initial-content-verified");
            Check(details.Visibility == Visibility.Visible, "详情默认选中首条");
            Check(content.Text.Length > 0, "详情内容可见");
            list.SelectedItem = list.Items.Cast<LLMGateway.App.ProjectMemoryListItem>()
                .First(item => item.Content.StartsWith("Workspace B private acceptance note", StringComparison.Ordinal));
            await UntilAsync(() => content.Text.Length > 7000 && content.ActualHeight > page.ActualHeight,
                "长正文自然展开并参与整页滚动");
            CheckSummary("宽窗口");
            await CheckPageScrollAsync("wide");
            Check(Control<Button>(page, "ForgetMemoryButton").ActualHeight > 0, "长正文不会挤走归档按钮");
            Check(contentShell.ActualWidth > 0 && contentShell.ActualHeight > 0, "内容区域完成布局");
            Check(contentGrid.ActualWidth > 0 && contentGrid.ActualHeight > 0, "记忆网格完成布局");
            WriteLayoutSnapshot(page, "initial", projectCombo, workspaceCombo, search, newButton, refreshButton, list, details, content);
            TryWriteProgressReport("opened");

            var sharedOption = workspaceCombo.Items.Cast<object>().First(item => item.ToString()!.StartsWith("仅项目共享", StringComparison.Ordinal));
            workspaceCombo.SelectedItem = sharedOption;
            await UntilAsync(() => list.Items.Count == 1, "仅项目共享筛选");
            Check(content.Text == "Project shared architecture standard", "共享详情正确");
            TryWriteProgressReport("opened");

            var allOption = workspaceCombo.Items.Cast<object>().First(item => item.ToString()!.StartsWith("所有工作区", StringComparison.Ordinal));
            workspaceCombo.SelectedItem = allOption;
            await UntilAsync(() => list.Items.Count == 3, "恢复全部记忆");
            search.Text = "architecture";
            await UntilAsync(() => list.Items.Count == 1, "服务端内容过滤");
            Check(content.Text == "Project shared architecture standard", "搜索结果详情正确");
            search.Text = "no-matching-memory-9d24";
            await UntilAsync(() => list.Items.Count == 0 && emptyPanel.Visibility == Visibility.Visible &&
                    listCard.Visibility == Visibility.Collapsed && details.Visibility == Visibility.Collapsed,
                "搜索无结果时切换为全宽空态");
            Check(Control<TextBlock>(page, "EmptyStateText").Text == "没有找到匹配的记忆" &&
                  emptyStateActionButton.Content?.ToString() == "清空搜索",
                "搜索无结果提示与清空搜索操作区分正确");
            Check(listCard.Visibility == Visibility.Collapsed && details.Visibility == Visibility.Collapsed,
                "搜索空态不保留列表或详情列");
            Check(contentScroll.ScrollableHeight < 1, "搜索空态没有多余纵向滚动");
            await Capture(memorySection, "search-empty");
            Invoke(emptyStateActionButton);
            await UntilAsync(() => string.IsNullOrEmpty(search.Text) && list.Items.Count == 3, "点击清空搜索恢复列表");
            await UntilAsync(() => list.SelectedItem is not null && details.Visibility == Visibility.Visible,
                "搜索恢复后选中记忆并恢复详情");
            TryWriteProgressReport("filters-verified");

            await ExerciseNewMemoryDialogAsync(page, projectCombo, list, count);
            TryWriteProgressReport("create-verified");
            await ExerciseArchiveDialogAsync(page, list, count);
            TryWriteProgressReport("archive-verified");

            await Capture(memorySection, "wide");
            WriteLayoutSnapshot(page, "wide", projectCombo, workspaceCombo, search, newButton, refreshButton, list, details, content);
            TryWriteProgressReport("wide-captured");
            var callsBeforeResize = host.ListMemoryCalls;
            var selectedMemoryId = (list.SelectedItem as LLMGateway.App.ProjectMemoryListItem)?.Memory.Id;
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 900));
            await UntilAsync(() => page.ActualWidth < 760, "窄窗口布局生效");
            await UntilAsync(() => search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y >
                    workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y,
                "窄窗口筛选区纵向重排");
            await Capture(memorySection, "compact");
            TryWriteProgressReport("compact-captured");
            var headerActionsRight = headerActionsGrid.TransformToVisual(page)
                .TransformPoint(new Windows.Foundation.Point(headerActionsGrid.ActualWidth, 0)).X;
            Check(headerActionsRight <= page.ActualWidth + 1 &&
                  createProjectButton.ActualHeight > 0 &&
                  refreshButton.ActualHeight > 0,
                $"窄窗口头部操作区未横向溢出 (right={headerActionsRight:F1}, page={page.ActualWidth:F1})");
            Check(Control<Grid>(page, "ContentGrid").ActualWidth > 0, "窄窗口内容区有界");
            var compactDetailsTop = details.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            Check(compactDetailsTop >= 0, "窄窗口详情位于页面流内");
            var detailsRight = details.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(details.ActualWidth, 0)).X;
            Check(detailsRight <= page.ActualWidth + 1, "窄窗口详情未横向溢出");
            var compactListTop = list.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var compactListBottom = list.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, list.ActualHeight)).Y;
            Check(compactListTop > 0 && compactListBottom > compactListTop, "窄窗口记忆列表实际可见");
            CheckSummary("窄窗口");
            await CheckPageScrollAsync("compact");
            Check(host.ListMemoryCalls == callsBeforeResize &&
                  (list.SelectedItem as LLMGateway.App.ProjectMemoryListItem)?.Memory.Id == selectedMemoryId &&
                  string.IsNullOrEmpty(search.Text), "窗口缩放不重载、不清空搜索或改变当前选择");

            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1200, 900));
            await UntilAsync(() => page.ActualWidth >= 760, "恢复宽窗口布局");
            await UntilAsync(() => Math.Abs(workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y -
                    search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y) < 1 &&
                    search.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X >
                    workspaceCombo.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).X,
                "宽窗口筛选区横向恢复");
            var detailsTop = details.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            Check(details.ActualHeight > 260, "宽窗口详情区域具有可读高度");
            Check(content.ActualHeight > 0 && content.ActualWidth > 0, "宽窗口记忆正文完成测量");
            Check(detailsTop >= 0, "宽窗口详情位于页面流内");
            var detailsBorderTop = details.TransformToVisual(Control<Grid>(page, "ContentGrid")).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var listRight = listCard.TransformToVisual(Control<Grid>(page, "ContentGrid"))
                .TransformPoint(new Windows.Foundation.Point(listCard.ActualWidth, 0)).X;
            var detailsLeft = details.TransformToVisual(Control<Grid>(page, "ContentGrid"))
                .TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var scopeTop = Control<TextBlock>(page, "MemoryScopeText").TransformToVisual(details).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var contentTop = content.TransformToVisual(details).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            Check(detailsBorderTop <= 1 && scopeTop >= 0 && scopeTop < 80 && contentTop > scopeTop && contentTop < details.ActualHeight,
                "宽窗口详情内容从顶部显示");
            Check(listRight <= detailsLeft + 1 && details.ActualWidth > 400, "宽窗口列表和详情分列且没有重叠");
            await Capture(memorySection, "wide-final");
            TryWriteProgressReport("wide-final-captured");

            var secondProject = await repository.CreateProjectAsync("Many-folders synthetic project");
            for (var folderIndex = 1; folderIndex <= 8; folderIndex++)
                await repository.RegisterWorkspaceAsync(secondProject.Id, Environment.MachineName, Path.Combine(_root, $"many-folder-{folderIndex}"));
            await management.StoreMemoryAsync(secondProject.Id, "Second project scoped memory", "project", null, [ProjectContextConstants.CoreStandardTag]);

            Invoke(refreshButton);
            await UntilAsync(() => projectCombo.Items.Count == 2, "刷新后加载多目录合成项目");
            var project1Option = projectCombo.Items.Cast<object>().First(item => item.ToString() == "GUI acceptance project");
            var project2Option = projectCombo.Items.Cast<object>().First(item => item.ToString() == "Many-folders synthetic project");

            var statusSeverityBeforeFailure = status.Severity;
            var statusMessageBeforeFailure = status.Message;
            host.FailListMemoriesForProjectId = secondProject.Id;
            projectCombo.SelectedItem = project2Option;
            await UntilAsync(() => memoryFailurePanel.Visibility == Visibility.Visible, "记忆失败仅展示局部失败态与重试");
            Check(projectSummaryCard.Visibility == Visibility.Visible &&
                  projectSummaryName.Text == "Many-folders synthetic project" &&
                  editProjectButton.IsEnabled &&
                  archiveProjectButton.IsEnabled &&
                  failureStatePanel.Visibility == Visibility.Collapsed &&
                  list.Items.Count == 0 &&
                  listCard.Visibility == Visibility.Collapsed &&
                  details.Visibility == Visibility.Collapsed &&
                  memoryCountBadge.Visibility == Visibility.Collapsed &&
                  status.Severity == statusSeverityBeforeFailure &&
                  status.Message == statusMessageBeforeFailure,
                "记忆读取失败时保留项目概览且仅在记忆区块报错、隐藏计数并保留原有通知");
            await Capture(memorySection, "memory-failure-scoped");

            host.FailListMemoriesForProjectId = null;
            Invoke(memoryRetryButton);
            await UntilAsync(() => list.Items.Count == 1 &&
                                   memoryCountBadge.Visibility == Visibility.Visible &&
                                   count.Text == "1" &&
                                   content.Text == "Second project scoped memory" &&
                                   memoryFailurePanel.Visibility == Visibility.Collapsed &&
                                   status.Severity == statusSeverityBeforeFailure,
                "局部重试按钮恢复当前项目记忆及计数且不残留全局错误");

            var loadingGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.NextListMemoriesGate = loadingGate;
            projectCombo.SelectedItem = project1Option;
            await UntilAsync(() => memoryLoadingPanel.Visibility == Visibility.Visible, "切换项目时展示局部读取中且不阻塞项目概览");
            Check(projectSummaryCard.Visibility == Visibility.Visible &&
                  projectSummaryName.Text == "GUI acceptance project" &&
                  editProjectButton.IsEnabled &&
                  list.Items.Count == 0 &&
                  listCard.Visibility == Visibility.Collapsed &&
                  details.Visibility == Visibility.Collapsed &&
                  memoryCountBadge.Visibility == Visibility.Collapsed,
                "切换项目读取期间不显示上一项目的过期记忆且隐藏计数");
            loadingGate.TrySetResult(true);
            await UntilAsync(() => list.Items.Count == 3 &&
                                   memoryCountBadge.Visibility == Visibility.Visible &&
                                   count.Text == "3" &&
                                   memoryLoadingPanel.Visibility == Visibility.Collapsed,
                "切换项目读取完成后恢复目标项目记忆及计数");

            projectCombo.SelectedItem = project2Option;
            await UntilAsync(() => list.Items.Count == 1 && count.Text == "1" &&
                                   projectSummaryName.Text == "Many-folders synthetic project",
                "切换到 8 个绑定目录的合成项目");
            Check(projectSummaryCount.Text == "8 个文件夹" &&
                  projectSummaryFoldersList.Items.Count == 2 &&
                  projectSummaryOverflowPanel.Visibility == Visibility.Visible &&
                  projectSummaryOverflowText.Text.Contains("6", StringComparison.Ordinal) &&
                  projectSummaryViewAllButton.Visibility == Visibility.Visible &&
                  projectSummaryViewAllButton.IsEnabled,
                "多绑定目录在概览中仅预览 2 项并提示剩余数量及编辑项目入口");
            Check(projectSummaryCard.ActualHeight < 220 && newButton.ActualHeight > 0 && contentShell.ActualHeight > 180,
                $"宽窗口多目录概览有界且记忆区可达 (summaryH={projectSummaryCard.ActualHeight:F1}, contentH={contentShell.ActualHeight:F1})");

            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 900));
            await UntilAsync(() => page.ActualWidth < 760, "多目录窄窗口布局生效");
            await UntilAsync(() => projectSummaryCard.ActualHeight < 260 && newButton.ActualHeight > 0 && contentShell.ActualHeight > 120,
                "窄窗口多目录概览有界且记忆操作与滚动区可达");
            await Capture(memorySection, "compact-many-folders");
            CheckSummary("多目录");
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(436, 500));
            await UntilAsync(() => page.ActualWidth < 400 && page.ActualHeight < 500 &&
                                  editProjectButton.Padding.Left == 6, "极窄矮窗口操作紧凑排列");
            await Capture(memorySection, "short-many-folders");
            CheckSummary("极窄矮窗口");
            await CheckPageScrollAsync("short");

            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1200, 900));
            await UntilAsync(() => page.ActualWidth >= 760, "多目录测试后恢复宽窗口");
            Invoke(editProjectButton);
            (await UntilDialogAsync(page, "编辑项目")).Hide();
            await UntilAsync(() => page.ActiveDialog is null, "点击编辑项目可进入并取消");
            Invoke(archiveProjectButton);
            (await UntilDialogAsync(page, "归档项目？")).Hide();
            await UntilAsync(() => page.ActiveDialog is null && projectCombo.Items.Count == 2, "点击归档项目可取消且保留项目");

            for (var i = 0; i < 50; i++)
                await management.StoreMemoryAsync(secondProject.Id, $"Pagination fixture {i:D2}", "project", null, []);
            Invoke(refreshButton);
            var more = Control<Button>(page, "LoadMoreButton");
            await UntilAsync(() => list.Items.Count == 50 && more.Visibility == Visibility.Visible, "多页记忆可加载下一页");
            list.SelectedIndex = 1;
            var selected = content.Text;
            Invoke(more);
            await UntilAsync(() => list.Items.Count == 51 && more.Visibility == Visibility.Collapsed && content.Text == selected,
                "单次加载更多显示末页且保留当前选中记忆");
            var listViewer = Find<ScrollViewer>(list, "ScrollViewer") ?? throw new InvalidOperationException("Missing list viewport");
            await UntilAsync(() => listViewer.ScrollableHeight > 0 && listViewer.IsVerticalScrollChainingEnabled &&
                                  list.ActualHeight <= 341 && list.ContainerFromIndex(50) is null,
                "长记忆选择器保持有限高度、虚拟化和滚动衔接");
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 720));
            await UntilAsync(() => page.ActualWidth < 760 && contentScroll.ScrollableHeight > 160, "多页记忆窄窗口可整页滚动");
            contentScroll.ChangeView(null, contentScroll.ScrollableHeight - 96, null, true);
            await UntilAsync(() => contentScroll.VerticalOffset > 0 && Top(list) < page.ActualHeight, "记忆选择器滚入视口");
            list.ScrollIntoView(list.Items[50]);
            await UntilAsync(() => list.ContainerFromIndex(50) is not null && listViewer.VerticalOffset > 0, "末项可达");
            listViewer.ChangeView(null, listViewer.ScrollableHeight, null, true);
            await UntilAsync(() => listViewer.ScrollableHeight - listViewer.VerticalOffset < 0.5, "列表滚至末尾");
            var beforeDown = contentScroll.VerticalOffset;
            Check(!page.TryChainMemoryWheel(list.ContainerFromIndex(50), 120) &&
                   page.TryChainMemoryWheel(list.ContainerFromIndex(50), -120), "列表底部仅下滚交给整页");
            await UntilAsync(() => contentScroll.VerticalOffset > beforeDown, "底部继续向下滚动页面");
            list.ScrollIntoView(list.Items[0]);
            await UntilAsync(() => listViewer.VerticalOffset < 0.5 && list.ContainerFromIndex(0) is not null, "长记忆选择器可回到首项");
            var beforeUp = contentScroll.VerticalOffset;
            Check(!page.TryChainMemoryWheel(list.ContainerFromIndex(0), -120) &&
                   page.TryChainMemoryWheel(list.ContainerFromIndex(0), 120), "列表顶部仅上滚交给整页");
            await UntilAsync(() => contentScroll.VerticalOffset < beforeUp, "顶部继续向上滚动页面");

            memorySection.Visibility = Visibility.Collapsed;
            var skillsSection = new Grid { Visibility = Visibility.Visible };
            root.Children.Add(skillsSection);
            Check(mainScroll.Visibility == Visibility.Collapsed && memorySection.Visibility == Visibility.Collapsed,
                "技能独立区域激活时共享滚动区保持隐藏");
            root.Children.Remove(skillsSection);
            mainScroll.Visibility = Visibility.Visible;
            Check(memorySection.Visibility == Visibility.Collapsed && mainScroll.Visibility == Visibility.Visible,
                "返回常规页面时共享滚动区恢复");
            memorySection.Visibility = Visibility.Visible;
            mainScroll.Visibility = Visibility.Collapsed;
            Finish(null);
        }
        catch (Exception exception)
        {
            Finish(exception);
        }
    }

    private static T Control<T>(FrameworkElement page, string name) where T : class =>
        page.FindName(name) as T ?? throw new InvalidOperationException($"Missing control: {name}");

    private async Task ExerciseNewMemoryDialogAsync(FrameworkElement page, ComboBox projectCombo, ListView list, TextBlock count)
    {
        Check(projectCombo.SelectedItem is not null, "新增前项目已选择");
        Invoke(Control<Button>(page, "NewMemoryButton"));
        var dialog = await UntilDialogAsync(page, "新增项目记忆");
        var input = Find<TextBox>(dialog, "MemoryContentInput") ?? throw new InvalidOperationException("Missing MemoryContentInput");
        var tags = Find<TextBox>(dialog, "MemoryTagsInput") ?? throw new InvalidOperationException("Missing MemoryTagsInput");
        var standard = Find<CheckBox>(dialog, "MemoryDevelopmentStandardCheckBox") ?? throw new InvalidOperationException("Missing MemoryDevelopmentStandardCheckBox");
        input.Text = "GUI created current focus";
        tags.Text = "focus";
        standard.IsChecked = true;
        InvokeDialogButton(dialog, "PrimaryButton");
        await UntilAsync(() => list.Items.Count == 4 && count.Text == "4", "新增记忆后列表刷新");
            list.SelectedItem = list.Items.Cast<LLMGateway.App.ProjectMemoryListItem>().First(item => item.Content == "GUI created current focus");
        await UntilAsync(() => Control<TextBlock>(page, "MemoryContentText").Text == "GUI created current focus", "新增记忆详情可见");
    }

    private async Task ExerciseArchiveDialogAsync(FrameworkElement page, ListView list, TextBlock count)
    {
        list.SelectedItem = list.Items.Cast<LLMGateway.App.ProjectMemoryListItem>().First(item => item.Content == "GUI created current focus");
        Invoke(Control<Button>(page, "ForgetMemoryButton"));
        var dialog = await UntilDialogAsync(page, "归档这条记忆？");
        InvokeDialogButton(dialog, "PrimaryButton");
        await UntilAsync(() => list.Items.Count == 3 && count.Text == "3", "归档记忆后列表刷新");
    }

    private static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static void InvokeDialogButton(ContentDialog dialog, string name) =>
        Invoke(Find<Button>(dialog, name) ?? throw new InvalidOperationException("Missing dialog button: " + name));

    private async Task<ContentDialog> UntilDialogAsync(FrameworkElement page, string title)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var dialog = (page as LLMGateway.App.ProjectMemoryPage)?.ActiveDialog;
            if (dialog?.Title?.ToString() == title && dialog.IsLoaded &&
                Find<Button>(dialog, "PrimaryButton") is not null)
            {
                return dialog;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException("ContentDialog 未出现：" + title);
    }

    private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        return FindWithDepth<T>(root, name, 0);
    }

    private static T? FindWithDepth<T>(DependencyObject root, string name, int depth) where T : FrameworkElement
    {
        if (depth > 32) return null;
        if (root is T element && element.Name == name) return element;
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindWithDepth<T>(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index), name, depth + 1);
            if (found is not null) return found;
        }
        return null;
    }

    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name + "失败");
        _checks.Add(name);
    }

    private async Task UntilAsync(Func<bool> condition, string name)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (condition()) { _checks.Add(name); return; }
            await Task.Delay(50);
        }
        throw new TimeoutException(name + "超时");
    }

    private async Task Capture(FrameworkElement content, string label)
    {
        await Task.Delay(100);
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(content);
        var pixels = await bitmap.GetPixelsAsync();
        var data = new byte[pixels.Length];
        using (var reader = DataReader.FromBuffer(pixels)) reader.ReadBytes(data);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, data);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var output = new DataReader(stream.GetInputStreamAt(0));
        await output.LoadAsync((uint)stream.Size);
        var bytes = new byte[(int)stream.Size];
        output.ReadBytes(bytes);
        var path = Path.Combine(Path.GetDirectoryName(_report)!, Path.GetFileNameWithoutExtension(_report) + "-" + label + ".png");
        await File.WriteAllBytesAsync(path, bytes);
        _screenshots.Add(path);
    }

    private static void WriteLayoutSnapshot(
        FrameworkElement page,
        string label,
        params FrameworkElement[] elements)
    {
        string Describe(FrameworkElement element)
        {
            var point = element.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0));
            return $"{element.Name}: x={point.X:F1}, y={point.Y:F1}, w={element.ActualWidth:F1}, h={element.ActualHeight:F1}, " +
                   $"vis={element.Visibility}, opacity={element.Opacity:F1}, z={Microsoft.UI.Xaml.Controls.Canvas.GetZIndex(element)}";
        }

        var lines = new List<string>
        {
            $"page: w={page.ActualWidth:F1}, h={page.ActualHeight:F1}, clip={page.Clip}",
            Describe(elements[0]),
            Describe(elements[1]),
            Describe(elements[2]),
            Describe(elements[3]),
            Describe(elements[4]),
            Describe(elements[5]),
            Describe(elements[6]),
            Describe(elements[7])
        };
        File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, $"layout-{label}.txt"), lines);
    }

    private void Finish(Exception? error)
    {
        if (_completed || string.IsNullOrEmpty(_report)) return;
        _stage = error is null ? "finished" : "failed";
        File.WriteAllText(_report, JsonSerializer.Serialize(new
        {
            Passed = error is null,
            Stage = _stage,
            Checks = _checks,
            Screenshots = _screenshots,
            Error = error?.ToString(),
            FixtureRoot = _root
        }, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "last-stage.txt"), "finished");
        _completed = true;
        _window?.Close();
    }

    private void TryWriteProgressReport(string stage)
    {
        if (string.IsNullOrEmpty(_report)) return;
        _stage = stage;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
            File.WriteAllText(_report, JsonSerializer.Serialize(new
            {
                Passed = false,
                Stage = _stage,
                Checks = _checks,
                Screenshots = _screenshots,
                Error = (string?)null,
                FixtureRoot = _root
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    private void WriteStageMarker(string stage)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "last-stage.txt"), stage + Environment.NewLine + Environment.StackTrace);
        }
        catch
        {
        }
    }

    private sealed class FixtureEmbedder : IProjectContextEmbedder
    {
        public Task<(float[]? Embedding, string? ModelKey, string? Warning)> GenerateAsync(
            string text, CancellationToken cancellationToken = default) =>
            Task.FromResult<(float[]?, string?, string?)>(([1f, 0f, 0f], "fixture/model", null));
    }

    private sealed class FixtureHost(
        IProjectContextRepository repository,
        ProjectMemoryManagementService management) : LLMGateway.App.IProjectMemoryPageHost
    {
        public bool IsAvailable => true;
        public string LastListDetail { get; private set; } = "not called";
        public int ListMemoryCalls { get; private set; }
        public string? FailListMemoriesForProjectId { get; set; }
        public TaskCompletionSource<bool>? NextListMemoriesGate { get; set; }

        public async Task<LLMGateway.App.ProjectMemoryProjectsResult> ListProjectsAsync(CancellationToken cancellationToken) =>
            LLMGateway.App.ProjectMemoryProjectsResult.Ok(await repository.ListProjectsAsync(cancellationToken: cancellationToken).ConfigureAwait(false));

        public async Task<LLMGateway.App.ProjectCatalogListResult> ListCatalogProjectsAsync(CancellationToken cancellationToken)
        {
            var projects = await repository.ListProjectsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var list = new List<LLMGateway.Core.Inspirations.InspirationProject>(projects.Count);
            for (var i = 0; i < projects.Count; i++)
            {
                var project = projects[i];
                var workspaces = await repository.ListWorkspacesAsync(project.Id, cancellationToken).ConfigureAwait(false);
                var folders = workspaces
                    .Select(ws => new LLMGateway.Core.Inspirations.InspirationProjectFolder(ws.Id, ws.RootPath))
                    .ToArray();
                var primaryPath = folders.FirstOrDefault()?.FolderPath ?? string.Empty;
                list.Add(new LLMGateway.Core.Inspirations.InspirationProject(
                    project.Id,
                    project.Name,
                    primaryPath,
                    project.CreatedAtUtc,
                    i)
                {
                    CatalogRevision = 1,
                    Folders = folders
                });
            }
            return LLMGateway.App.ProjectCatalogListResult.Ok(list);
        }

        public async Task<LLMGateway.App.ProjectMemoryProjectResult> CreateProjectAsync(
            string name,
            string rootPath,
            string? inspirationProjectId,
            CancellationToken cancellationToken)
        {
            var (project, workstream, error) = await management.CreateProjectAsync(
                name, rootPath, Environment.MachineName, inspirationProjectId, cancellationToken).ConfigureAwait(false);
            return error is null && project is not null && workstream is not null
                ? LLMGateway.App.ProjectMemoryProjectResult.Ok(project, workstream)
                : LLMGateway.App.ProjectMemoryProjectResult.Failed(error?.Message ?? "创建项目失败。");
        }

        public async Task<LLMGateway.App.ProjectMemoryWorkspacesResult> ListWorkspacesAsync(string projectId, CancellationToken cancellationToken) =>
            LLMGateway.App.ProjectMemoryWorkspacesResult.Ok(await repository.ListWorkspacesAsync(projectId, cancellationToken).ConfigureAwait(false));

        public async Task<LLMGateway.App.ProjectMemoryListResult> ListMemoriesAsync(
            string projectId, string? workspaceId, string? query, bool includeWorkspaceMemories,
            int limit, CancellationToken cancellationToken)
        {
            ListMemoryCalls++;
            var gate = NextListMemoriesGate;
            if (gate is not null)
            {
                NextListMemoriesGate = null;
                await gate.Task.ConfigureAwait(false);
            }
            if (string.Equals(FailListMemoriesForProjectId, projectId, StringComparison.Ordinal))
            {
                LastListDetail = $"injected-failure project={projectId}";
                return LLMGateway.App.ProjectMemoryListResult.Failed("模拟记忆服务暂时不可用");
            }
            var (response, error) = await management.ListMemoriesAsync(
                projectId, workspaceId, query, includeWorkspaceMemories, limit, cancellationToken).ConfigureAwait(false);
            LastListDetail = $"workspace={workspaceId ?? "<null>"}, include={includeWorkspaceMemories}, query={query ?? "<null>"}, count={response?.Memories.Count ?? -1}, error={error?.Code ?? "none>"}";
            return error is null && response is not null
                ? LLMGateway.App.ProjectMemoryListResult.Ok(response.Memories)
                : LLMGateway.App.ProjectMemoryListResult.Failed(error?.Message ?? "读取项目记忆失败。");
        }

        public async Task<LLMGateway.App.ProjectMemoryStoreResult> StoreMemoryAsync(
            string projectId, string content, string scope, string? workspaceId,
            string[] tags, CancellationToken cancellationToken)
        {
            var (response, error) = await management.StoreMemoryAsync(
                projectId, content, scope, workspaceId, tags, cancellationToken).ConfigureAwait(false);
            return error is null && response is not null
                ? LLMGateway.App.ProjectMemoryStoreResult.Ok(response.Warning)
                : LLMGateway.App.ProjectMemoryStoreResult.Failed(error?.Message ?? "保存项目记忆失败。");
        }

        public async Task<LLMGateway.App.ProjectMemoryForgetResult> ForgetMemoryAsync(
            string projectId, string memoryId, CancellationToken cancellationToken)
        {
            var (forgotten, error) = await management.ForgetMemoryAsync(projectId, memoryId, cancellationToken).ConfigureAwait(false);
            return error is null && forgotten
                ? LLMGateway.App.ProjectMemoryForgetResult.Ok()
                : LLMGateway.App.ProjectMemoryForgetResult.Failed(error?.Message ?? "归档项目记忆失败。");
        }
    }
}
