using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

/// <summary>Runs the real compiled SkillsPage against process-local disposable profile data.</summary>
public partial class App : Application
{
    private readonly List<string> _checks = [];
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
    private Window? _window;
    private string _report = string.Empty;
    internal IntPtr MainWindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(_window!);

    internal static void WriteDiagnosticLog(object eventKind, Exception? exception, string? component = null) =>
        Trace.WriteLine($"{eventKind} {component}: {exception}");

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => Finish(args.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        var reportIndex = Array.IndexOf(arguments, "--report");
        _report = reportIndex >= 0 && reportIndex + 1 < arguments.Length
            ? Path.GetFullPath(arguments[reportIndex + 1])
            : Path.Combine(AppContext.BaseDirectory, "last-result.json");
        var interactive = arguments.Contains("--interactive", StringComparer.Ordinal) || reportIndex < 0;
        try
        {
            CreateFixture();
            var frame = new Frame();
            _window = new Window { Title = "LLM Gateway skills UI acceptance (isolated profile)", Content = frame };
            _window.AppWindow.Resize(interactive
                ? new Windows.Graphics.SizeInt32(1280, 820)
                : new Windows.Graphics.SizeInt32(1500, 960));
            _window.Activate();
            if (interactive)
            {
                frame.Navigate(typeof(SkillsPage));
                return;
            }

            if (arguments.Contains("--catalog-hover", StringComparer.Ordinal))
            {
                frame.Navigate(typeof(SkillsPage));
                var page = (SkillsPage)frame.Content;
                var grid = Control<GridView>(page, "SkillsGrid");
                await UntilAsync(() => grid.ContainerFromIndex(0) is GridViewItem { IsLoaded: true }, "First skill card realized");
                var card = (GridViewItem)grid.ContainerFromIndex(0);
                foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
                {
                    page.RequestedTheme = theme;
                    await UntilAsync(() => card.ActualTheme == theme, $"Catalog follows {theme} theme");
                    var presenter = FindDescendant<Microsoft.UI.Xaml.Controls.Primitives.ListViewItemPresenter>(card, _ => true)
                        ?? throw new InvalidOperationException("Skill card has no item presenter.");
                    Check(presenter.PointerOverBackground is SolidColorBrush { Color.A: 0 } &&
                          presenter.PointerOverBorderBrush is null or SolidColorBrush { Color.A: 0 },
                          $"{theme}: no whole-card hover fill or rim");
                    Check(grid.IsItemClickEnabled && card.UseSystemFocusVisuals &&
                          presenter.PressedBackground is SolidColorBrush { Color.A: > 0 } &&
                          FindDescendant<Border>(card, ContentCard.GetIsSurface) is not null,
                          $"{theme}: skill cards retain item clicks, keyboard focus, press and material");
                    var pill = FindDescendant<Button>(card, button => button.IsEnabled);
                    Check(pill is not null && VisualStateManager.GoToState(pill, "PointerOver", false) &&
                          VisualStateManager.GoToState(pill, "Normal", false),
                          $"{theme}: harness button still supports its own hover state");
                }
                Finish(null);
                return;
            }

            if (arguments.Contains("--detail-responsive", StringComparer.Ordinal))
            {
                ResetFixturesForRound();
                frame.Navigate(typeof(SkillsPage));
                var page = (SkillsPage)frame.Content;
                var grid = Control<GridView>(page, "SkillsGrid");
                await UntilAsync(() => grid.Items.Count == 5, "Skill fixture loads");
                var card = grid.Items.Cast<SkillCardViewModel>().Single(item => item.Item.Name == "alpha");
                await page.OpenSkillDetailAsync(card.Item);
                await UntilAsync(() => Control<Grid>(page, "DetailView").Visibility == Visibility.Visible,
                    "Skill detail opens");
                await CheckResponsiveDetailAsync(frame, page);
                Finish(null);
                return;
            }

            if (arguments.Contains("--catalog-layout", StringComparer.Ordinal))
            {
                ResetFixturesForRound();
                frame.Navigate(typeof(SkillsPage));
                var page = (SkillsPage)frame.Content;
                var actions = Control<Grid>(page, "CatalogHeaderActions");
                var toolbar = Control<Grid>(page, "CatalogToolbarGrid");
                var grid = Control<GridView>(page, "SkillsGrid");
                await UntilAsync(() => grid.Items.Count == 5, "Catalog items load");
                Check(grid.Header is StackPanel scrollHeader && ReferenceEquals(scrollHeader, page.FindName("CatalogScrollHeader")),
                    "Complete title and filters are in the GridView's scrolling header");
                foreach (var width in new[] { 700d, 400d })
                {
                    frame.Width = width;
                    await UntilAsync(() => Math.Abs(Control<Grid>(page, "PageRoot").ActualWidth - width) < 1 &&
                        Grid.GetRow(actions) == (width < 540 ? 1 : 0), "Catalog responds to window width");
                    Check(toolbar.RowDefinitions.Count == 2 && page.FindName("CatalogHintText") is null &&
                          Grid.GetRow(Control<StackPanel>(page, "FilterControlsPanel")) == (width < 480 ? 1 : 0),
                          "Removed catalog hint leaves no row; narrow filters still wrap");
                    Check(new[] { "NewButton", "RefreshButton" }
                        .Select(name => Control<Button>(page, name))
                        .All(button => Math.Abs(button.ActualHeight - 34) < 1 &&
                            button.CornerRadius.Equals(new CornerRadius(6)) &&
                            button.BorderThickness.Equals(new Thickness(1))),
                          "New and refresh have matching height, radius, and stroke");
                    var newButton = Control<Button>(page, "NewButton");
                    var manageToggle = Control<ToggleButton>(page, "CatalogManageToggleButton");
                    Check(newButton.ActualWidth >= 100 &&
                          Math.Abs(manageToggle.ActualHeight - 34) < 1 &&
                          manageToggle.CornerRadius.Equals(new CornerRadius(6)) &&
                          manageToggle.BorderThickness.Equals(new Thickness(1)),
                          "New button avoids truncation and manage toggle matches header height");
                    var managePanel = Control<Border>(page, "CatalogManagePanel");
                    manageToggle.IsChecked = true;
                    await UntilAsync(() => managePanel.Visibility == Visibility.Visible, "Manage panel expands");
                    Check(new[] { "CopyRootButton", "OpenRootButton", "LibrarySettingsButton", "ImportButton" }
                        .Select(name => Control<Button>(page, name))
                        .All(button => button.CornerRadius.Equals(new CornerRadius(6))),
                          "Directory and import actions in manage panel share rounded corners");
                    manageToggle.IsChecked = false;
                    await UntilAsync(() => managePanel.Visibility == Visibility.Collapsed, "Manage panel collapses");
                    if (width < 540)
                    {
                        frame.Height = 340;
                        var header = Control<StackPanel>(page, "CatalogScrollHeader");
                        ScrollViewer? scroll = null;
                        await UntilAsync(() =>
                        {
                            var root = (FrameworkElement)VisualTreeHelper.GetChild(grid, 0);
                            scroll = root.FindName("ScrollViewer") as ScrollViewer;
                            return scroll is not null && scroll.ScrollableHeight > header.ActualHeight + 2;
                        }, "Catalog has one scroll viewport extending beyond the full header");
                        scroll!.ChangeView(null, header.ActualHeight + 4, null, disableAnimation: true);
                        await UntilAsync(() => header.TransformToVisual(scroll)
                            .TransformPoint(new Windows.Foundation.Point(0, header.ActualHeight)).Y <= 0,
                            "Title, actions, search and filters all scroll out above the viewport");
                        Control<TextBox>(page, "SearchBox").Text = "__no_matching_skill__";
                        await UntilAsync(() => grid.Items.Count == 0 &&
                            Control<Border>(page, "CatalogEmptyPanel").Visibility == Visibility.Visible &&
                            toolbar.ActualHeight > 0, "Filters remain available with zero results");
                    }
                }
                Finish(null);
                return;
            }


            for (var round = 0; round < 3; round++)
            {
                ResetFixturesForRound();
                frame.Navigate(typeof(SkillsPage));
                var page = (SkillsPage)frame.Content;
                var grid = Control<GridView>(page, "SkillsGrid");
                await UntilAsync(() => grid.Items.Count == 5, "技能卡片网格加载");
                Check(Control<TextBlock>(page, "SkillCountText").Text == "5", "标题数量胶囊");

                // Verify multi-column rendering (wide 1500px and medium ~740px)
                await UntilAsync(() =>
                {
                    grid.UpdateLayout();
                    if (grid.ContainerFromIndex(0) is not UIElement first ||
                        grid.ContainerFromIndex(1) is not UIElement second)
                        return false;
                    var p0 = first.TransformToVisual(grid).TransformPoint(new Windows.Foundation.Point(0, 0));
                    var p1 = second.TransformToVisual(grid).TransformPoint(new Windows.Foundation.Point(0, 0));
                    return p1.X > p0.X + 100;
                }, "宽窗口多列网格排布");

                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(740, 760));
                await UntilAsync(() =>
                {
                    grid.UpdateLayout();
                    if (grid.ContainerFromIndex(0) is not UIElement first ||
                        grid.ContainerFromIndex(1) is not UIElement second)
                        return false;
                    var p0 = first.TransformToVisual(grid).TransformPoint(new Windows.Foundation.Point(0, 0));
                    var p1 = second.TransformToVisual(grid).TransformPoint(new Windows.Foundation.Point(0, 0));
                    return p1.X > p0.X + 100 && Math.Abs(p1.Y - p0.Y) < 4;
                }, "中等窗口双列并排排布");
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 960));
                await UntilAsync(() => Control<SelectorBar>(page, "FilterBar").Visibility == Visibility.Visible, "恢复宽窗口筛选条");

                // Catalog-level Antigravity and DSH pill toggle without entering DetailView
                await UntilAsync(() =>
                {
                    grid.UpdateLayout();
                    return FindCardHarnessButton(grid, "alpha", "Antigravity") is not null &&
                           FindCardHarnessButton(grid, "alpha", "DSH") is not null;
                }, "卡片三端开关渲染");

                var alphaAgyPill = FindCardHarnessButton(grid, "alpha", "Antigravity")!;
                InvokeButton(alphaAgyPill);
                await UntilAsync(() =>
                    grid.Items.Cast<SkillCardViewModel>().Single(c => c.Item.Name == "alpha").Antigravity.IsEnabled == false &&
                    Control<Grid>(page, "CatalogView").Visibility == Visibility.Visible,
                    "卡片直切 Antigravity 禁用且不误触发详情跳转");

                var alphaDshPill = FindCardHarnessButton(grid, "alpha", "DSH")!;
                InvokeButton(alphaDshPill);
                await UntilAsync(() =>
                    grid.Items.Cast<SkillCardViewModel>().Single(c => c.Item.Name == "alpha").Dsh.IsEnabled == false,
                    "卡片直切 DSH 禁用");

                // Restore alpha to enabled so remaining checks have clean baseline
                InvokeButton(FindCardHarnessButton(grid, "alpha", "Antigravity")!);
                await UntilAsync(() =>
                    grid.Items.Cast<SkillCardViewModel>().Single(c => c.Item.Name == "alpha").Antigravity.IsEnabled == true,
                    "卡片恢复 Antigravity 启用");
                InvokeButton(FindCardHarnessButton(grid, "alpha", "DSH")!);
                await UntilAsync(() =>
                    grid.Items.Cast<SkillCardViewModel>().Single(c => c.Item.Name == "alpha").Dsh.IsEnabled == true,
                    "卡片恢复 DSH 启用");

                // Search & Empty state reset
                var search = Control<TextBox>(page, "SearchBox");
                search.Text = "Alpha";
                await UntilAsync(() => grid.Items.Count == 1, "搜索匹配");
                search.Text = "no-match";
                await UntilAsync(() => grid.Items.Count == 0 && Control<Border>(page, "CatalogEmptyPanel").Visibility == Visibility.Visible, "无匹配空状态显示");
                search.Text = string.Empty;
                await UntilAsync(() => grid.Items.Count == 5 && Control<Border>(page, "CatalogEmptyPanel").Visibility == Visibility.Collapsed, "清除搜索恢复网格");

                // SelectorBar + HarnessFilterCombo filters
                var filterBar = Control<SelectorBar>(page, "FilterBar");
                var harnessFilter = Control<ComboBox>(page, "HarnessFilterCombo");
                filterBar.SelectedItem = Control<SelectorBarItem>(page, "FilterDisabledItem");
                await UntilAsync(() => grid.Items.Count == 1 && ((SkillCardViewModel)grid.Items[0]).Item.Name == "beta", "已禁用筛选");
                harnessFilter.SelectedIndex = 1; // Codex
                await UntilAsync(() => grid.Items.Count == 1 && ((SkillCardViewModel)grid.Items[0]).Item.Name == "beta", "Codex 已禁用筛选");
                harnessFilter.SelectedIndex = 0; // All Harness
                filterBar.SelectedItem = Control<SelectorBarItem>(page, "FilterAttentionItem");
                await UntilAsync(() => grid.Items.Count == 3, "存在问题筛选含损坏与 DSH 覆盖项");
                filterBar.SelectedItem = Control<SelectorBarItem>(page, "FilterAllItem");
                await page.RefreshAsync();
                Check(grid.Items.Count == 5, "刷新列表");

                // Level 1 -> Level 2 drill-down (alpha)
                var alphaCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.Item.Name == "alpha");
                await page.OpenSkillDetailAsync(alphaCard.Item);
                await UntilAsync(() => Control<Grid>(page, "DetailView").Visibility == Visibility.Visible &&
                                       Control<Grid>(page, "CatalogView").Visibility == Visibility.Collapsed, "钻取进入技能详情");
                Check(Control<TextBlock>(page, "SkillTitleText").Text == "alpha" &&
                    Control<TextBlock>(page, "SkillDescriptionText").Text == "Alpha test skill." &&
                    Control<TextBlock>(page, "SkillVersionText").Text == "v1.2.3",
                    "详情页标题、完整说明与版本徽章");

                await CheckResponsiveDetailAsync(frame, page);

                var filesList = Control<ListView>(page, "FilesList");
                await UntilAsync(() => filesList.Items.Count >= 5, "详情文件树加载");
                var resourceRows = filesList.Items.Cast<SkillResourceItemViewModel>().ToArray();
                Check(resourceRows[0].Row.IsManifest && resourceRows[0].IsSelectable, "SKILL.md 置顶且可选");
                Check(resourceRows.Any(row => row.IsDirectory && !row.IsSelectable), "目录分组不可误选");

                var presentation = SkillMarkdownPresentation.Parse("alpha", File.ReadAllText(Path.Combine(_root, "profile", ".agents", "skills", "alpha", "SKILL.md")));
                Check(!presentation.Body.Contains("name: alpha", StringComparison.Ordinal) &&
                    !presentation.Body.Contains("version: 1.2.3", StringComparison.Ordinal) &&
                    presentation.Body.Contains("# Alpha fixture", StringComparison.Ordinal), "预览正文剥离 YAML front matter");

                // Preview resources & security boundary
                filesList.SelectedItem = resourceRows.Single(row => row.DisplayName == "guide.txt");
                await UntilAsync(() => Control<TextBlock>(page, "PreviewTextBlock").Text == "Fixture resource", "文本文件只读预览");

                filesList.SelectedItem = resourceRows.Single(row => row.DisplayName == "sample.pdf");
                await UntilAsync(() => Control<Button>(page, "OpenResourceButton").Visibility == Visibility.Visible, "非文本安全文件显示默认打开按钮");

                filesList.SelectedItem = resourceRows.Single(row => row.DisplayName == "script.ps1");
                await UntilAsync(() => Control<TextBlock>(page, "PreviewTextBlock").Text == "Write-Output 'fixture'", "脚本只读预览");
                Check(Control<Button>(page, "OpenResourceButton").Visibility == Visibility.Collapsed, "脚本禁止外部打开");

                // Edit & save while preserving DetailView
                page.EnterEditModeForAcceptance();
                await UntilAsync(() => Control<Border>(page, "EditWorkspace").Visibility == Visibility.Visible, "进入编辑模式");
                Control<TextBox>(page, "EditorTextBox").Text = "---\nname: alpha\ndescription: Alpha saved fixture.\n---\n# Saved through real page\n";
                Check(await page.SaveCurrentManifestAsync(), "页面保存 SKILL.md");
                Check(Control<Grid>(page, "DetailView").Visibility == Visibility.Visible &&
                    Control<TextBlock>(page, "SkillDescriptionText").Text == "Alpha saved fixture.",
                    "保存后保持详情页并更新说明");
                var statusToast = Control<InfoBar>(page, "StatusToast");
                var statusToastSurface = Control<Border>(page, "SkillsStatusToastSurface");
                var pageRoot = Control<Grid>(page, "PageRoot");
                Check(statusToastSurface.Visibility == Visibility.Visible &&
                    statusToast.IsOpen &&
                    statusToast.Severity == InfoBarSeverity.Success &&
                    statusToast.Message.Contains("SKILL.md 已保存", StringComparison.Ordinal),
                    "保存成功显示技能页吐司");
                statusToast.UpdateLayout();
                var toastBottomRight = statusToast.TransformToVisual(pageRoot).TransformPoint(
                    new Windows.Foundation.Point(statusToast.ActualWidth, statusToast.ActualHeight));
                var toastRightInset = pageRoot.ActualWidth - toastBottomRight.X;
                var toastBottomInset = pageRoot.ActualHeight - toastBottomRight.Y;
                Check(statusToast.HorizontalAlignment == HorizontalAlignment.Right &&
                    statusToast.VerticalAlignment == VerticalAlignment.Bottom &&
                    toastRightInset is >= 12 and <= 24 && toastBottomInset is >= 12 and <= 24,
                    "技能页吐司位于右下角");
                if (round == 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(2500));
                    Check(statusToast.IsOpen && statusToastSurface.Visibility == Visibility.Visible, "技能页吐司在 3 秒内保持显示");
                    await Task.Delay(TimeSpan.FromMilliseconds(800));
                    Check(!statusToast.IsOpen && statusToastSurface.Visibility == Visibility.Collapsed, "技能页吐司约 3 秒后自动消失");
                }

                // Navigate back to catalog, drill into malformed skill and repair it
                await page.NavigateBackToCatalogAsync();
                await UntilAsync(() => Control<Grid>(page, "CatalogView").Visibility == Visibility.Visible, "返回技能目录");
                var malformedCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.DirectoryName == "malformed");
                await page.OpenSkillDetailAsync(malformedCard.Item);
                await UntilAsync(() => Control<InfoBar>(page, "DetailDiagnosticBar").IsOpen, "损坏技能显示诊断横幅");
                Check(Control<Button>(page, "EditButton").IsEnabled, "YAML 损坏技能允许直接编辑修复");
                page.EnterEditModeForAcceptance();
                await UntilAsync(() => Control<TextBlock>(page, "EditorValidationText").Text.Contains("description", StringComparison.Ordinal), "编辑器实时校验错误提示");
                Control<TextBox>(page, "EditorTextBox").Text = "---\nname: malformed\ndescription: Repaired fixture.\n---\n# Repaired\n";
                Check(await page.SaveCurrentManifestAsync(), "修复并保存损坏技能");
                await UntilAsync(() => !Control<InfoBar>(page, "DetailDiagnosticBar").IsOpen, "修复后关闭诊断横幅");

                // Missing SKILL.md cannot enter edit mode
                await page.NavigateBackToCatalogAsync();
                var brokenCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.DirectoryName == "broken");
                await page.OpenSkillDetailAsync(brokenCard.Item);
                await UntilAsync(() => Control<InfoBar>(page, "DetailDiagnosticBar").IsOpen && !Control<Button>(page, "EditButton").IsEnabled, "缺失 SKILL.md 禁用编辑并提示");

                // DSH user-owned skill protects against toggling
                await page.NavigateBackToCatalogAsync();
                var shadowedCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.DirectoryName == "shadowed");
                await page.OpenSkillDetailAsync(shadowedCard.Item);
                await UntilAsync(() => Control<InfoBar>(page, "DetailDiagnosticBar").IsOpen && !Control<ToggleSwitch>(page, "DshEnablementSwitch").IsEnabled, "DSH 非托管覆盖保护禁用开关");

                // Toggle all 3 harnesses in DetailView (beta) and verify config files on disk
                await page.NavigateBackToCatalogAsync();
                var betaCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.Item.Name == "beta");
                await page.OpenSkillDetailAsync(betaCard.Item);
                await UntilAsync(() => Control<TextBlock>(page, "SkillTitleText").Text == "beta", "钻取待启用技能");

                var codexToggle = Control<ToggleSwitch>(page, "CodexEnablementSwitch");
                var codexConfigPath = Path.Combine(_root, "codex-home", "config.toml");
                File.WriteAllText(codexConfigPath,
                    $"model = 'keep'\n[[skills.config]]\npath = {JsonSerializer.Serialize(betaCard.Item.DirectoryPath)}\nenabled = false\n");
                await page.RefreshAsync();
                await UntilAsync(() => codexToggle.IsOn &&
                    Control<TextBlock>(page, "CodexStatusText").Text.Contains("忽略了旧目录路径", StringComparison.Ordinal) && codexToggle.IsEnabled,
                    "Codex 旧目录路径按实际可加载状态回显");
                codexToggle.IsOn = false;
                await UntilAsync(() => Control<TextBlock>(page, "CodexStatusText").Text.StartsWith("已在 Codex 配置中禁用", StringComparison.Ordinal) && codexToggle.IsEnabled, "Codex 禁用回显");
                var codexConfig = File.ReadAllText(codexConfigPath);
                var expectedManifestPath = JsonSerializer.Serialize(Path.Combine(betaCard.Item.DirectoryPath, "SKILL.md"));
                Check(codexConfig.Contains("model = 'keep'", StringComparison.Ordinal) &&
                    codexConfig.Contains("path = " + expectedManifestPath, StringComparison.Ordinal) &&
                    CodexSkillConfigEditor.Inspect(codexConfig, betaCard.Item.DirectoryPath).Status == CodexSkillEnablementStatus.Disabled,
                    "Codex 旧目录规则规范为 SKILL.md 路径并保留无关配置");
                codexToggle.IsOn = true;
                await UntilAsync(() => codexToggle.IsOn && codexToggle.IsEnabled &&
                    Control<TextBlock>(page, "CodexStatusText").Text.StartsWith("已在 Codex 配置中启用", StringComparison.Ordinal), "Codex 重新启用回显");

                var agyToggle = Control<ToggleSwitch>(page, "AntigravityEnablementSwitch");
                agyToggle.IsOn = false;
                await UntilAsync(() => Control<TextBlock>(page, "AntigravityStatusText").Text.Contains("exclude", StringComparison.Ordinal) && agyToggle.IsEnabled, "Antigravity 详情禁用回显");
                var skillsJson = File.ReadAllText(Path.Combine(_root, "profile", ".gemini", "config", "skills.json"));
                Check(skillsJson.Contains("\"inherits\": []", StringComparison.Ordinal) &&
                    skillsJson.Contains("beta", StringComparison.Ordinal),
                    "Antigravity skills.json 保留原有字段并排除技能");
                var skillsManifest = JsonSerializer.Deserialize<JsonElement>(skillsJson);
                Check(skillsManifest.GetProperty("exclude").EnumerateArray().Any(value => value.GetString() == "beta") &&
                      !skillsManifest.GetProperty("exclude").EnumerateArray().Any(value => value.GetString() == "alpha"),
                    "Antigravity 只排除目标技能并保留其他技能发现");
                agyToggle.IsOn = true;
                await UntilAsync(() => agyToggle.IsOn && agyToggle.IsEnabled && !Control<TextBlock>(page, "AntigravityStatusText").Text.Contains("exclude", StringComparison.Ordinal), "Antigravity 详情启用回显");

                // Migrate Antigravity from whole-directory junction to per-skill entries, toggle off, and restore.
                await page.NavigateBackToCatalogAsync();
                await UntilAsync(() => Control<Border>(page, "AntigravityModeSurface").Visibility == Visibility.Visible &&
                    Control<InfoBar>(page, "AntigravityModeBar").IsOpen &&
                    Equals(Control<Button>(page, "AntigravityModeActionButton").Content, "切换为逐技能映射") &&
                    Control<Button>(page, "AntigravityModeActionButton").IsEnabled, "Antigravity 整目录联接提示栏可见且操作按钮可用");
                await page.MigrateAntigravityToPerSkillAsync(skipConfirmation: true);
                var geminiSkillsPath = Path.Combine(_root, "profile", ".gemini", "config", "skills");
                Check(Directory.Exists(geminiSkillsPath) && (File.GetAttributes(geminiSkillsPath) & FileAttributes.ReparsePoint) == 0,
                    "迁移后 .gemini/config/skills 为空普通目录");
                await UntilAsync(() => Control<Border>(page, "AntigravityModeSurface").Visibility == Visibility.Visible &&
                    Control<InfoBar>(page, "AntigravityModeBar").IsOpen &&
                    Equals(Control<Button>(page, "AntigravityModeActionButton").Content, "恢复整目录联接") &&
                    Control<Button>(page, "AntigravityModeActionButton").IsEnabled, "切换后显示恢复整目录联接入口且按钮可用");
                var betaMigratedCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.Item.Name == "beta");
                await page.OpenSkillDetailAsync(betaMigratedCard.Item);
                await UntilAsync(() => Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsOn, "迁移后 beta 保持启用");
                Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsOn = false;
                await UntilAsync(() => !Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsOn &&
                    Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsEnabled &&
                    Control<TextBlock>(page, "AntigravityStatusText").Text.Contains("未加入 Antigravity", StringComparison.Ordinal), "逐技能模式下关闭 beta");
                var perSkillManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "profile", ".gemini", "config", "skills.json")))!.AsObject();
                Check(perSkillManifest["exclude"] is null &&
                      !perSkillManifest["entries"]!.AsArray().Any(node => node!["path"]!.GetValue<string>().EndsWith("\\beta", StringComparison.OrdinalIgnoreCase)),
                    "逐技能模式关闭时直接移除 entry 且不写 exclude");
                await page.NavigateBackToCatalogAsync();
                await page.RestoreAntigravityGlobalLinkAsync(skipConfirmation: true);
                Check((File.GetAttributes(geminiSkillsPath) & FileAttributes.ReparsePoint) != 0,
                    "一键恢复重新建立整目录联接");
                var restoredManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "profile", ".gemini", "config", "skills.json")))!.AsObject();
                Check(restoredManifest["exclude"]!.AsArray().Any(node => node!.GetValue<string>() == "beta"),
                    "恢复整目录联接时保留已关闭技能为 exclude");
                await page.OpenSkillDetailAsync(grid.Items.Cast<SkillCardViewModel>().Single(card => card.Item.Name == "beta").Item);
                await UntilAsync(() => !Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsOn &&
                    Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsEnabled &&
                    Control<TextBlock>(page, "AntigravityStatusText").Text.Contains("exclude", StringComparison.Ordinal), "恢复后 beta 仍显示已关闭");
                Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsOn = true;
                await UntilAsync(() => Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsOn &&
                    Control<ToggleSwitch>(page, "AntigravityEnablementSwitch").IsEnabled &&
                    !Control<TextBlock>(page, "AntigravityStatusText").Text.Contains("exclude", StringComparison.Ordinal), "恢复后重新启用 beta");

                var dshToggle = Control<ToggleSwitch>(page, "DshEnablementSwitch");
                await UntilAsync(() => dshToggle.IsEnabled && dshToggle.IsOn &&
                    Control<TextBlock>(page, "DshStatusText").Text.Contains("DSH 用户级共享技能", StringComparison.Ordinal),
                    "DSH 详情开关加载完成");
                Check(dshToggle.IsOn, "DSH 无禁用占位时默认启用");
                dshToggle.IsOn = false;
                await UntilAsync(() => !dshToggle.IsOn && dshToggle.IsEnabled && File.Exists(Path.Combine(_root, "dsh-home", "skills", "beta", "SKILL.md")), "DSH 详情创建禁用占位");
                dshToggle.IsOn = true;
                await UntilAsync(() => !Directory.Exists(Path.Combine(_root, "dsh-home", "skills", "beta")) && dshToggle.IsOn && dshToggle.IsEnabled, "DSH 详情启用清理占位");

                // Narrow window responsive switch check
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(620, 780));
                await UntilAsync(() => Control<Grid>(page, "CompactResourceBar").Visibility == Visibility.Visible &&
                                       Control<Border>(page, "FilesSidebarCard").Visibility == Visibility.Collapsed, "窄窗口切换紧凑文件选择器");
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 960));
                await UntilAsync(() => Control<Border>(page, "FilesSidebarCard").Visibility == Visibility.Visible, "恢复宽窗口显示侧边文件树");

                frame.Content = new TextBlock { Text = "离开技能页" };
            }
            await VerifyCustomLibraryAsync(frame);
            Finish(null);
        }
        catch (Exception exception) { Finish(exception); }
    }

    private async Task VerifyCustomLibraryAsync(Frame frame)
    {
        var profile = Path.Combine(_root, "custom-profile");
        var library = Path.Combine(_root, "custom-library");
        var codexHome = Path.Combine(_root, "custom-codex");
        var dshHome = Path.Combine(_root, "custom-dsh");
        Environment.SetEnvironmentVariable("USERPROFILE", profile);
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
        Environment.SetEnvironmentVariable("DSH_HOME", dshHome);
        var legacy = new LocalSkillStore();
        var source = Path.Combine(legacy.SkillRootPath, "portable");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(source, "SKILL.md"), "---\nname: portable\ndescription: Portable fixture.\n---\n");
        File.WriteAllText(Path.Combine(source, "reference.txt"), "Shared fixture resource");
        var coordinator = new SkillMappingCoordinator(new SkillLibrarySettingsStore(GatewayDataDirectories.Default), legacy,
            new CodexSkillConfigFileStore(), new AntigravitySkillConfigFileStore(), new DshSkillConfigFileStore());
        var plan = await coordinator.PreviewAsync(library);
        Check(plan.Moves.Length == 1 && plan.Mappings.Length == 2 && Directory.Exists(source), "自定义库预览不移动原文件");
        await coordinator.ApplyAsync(plan);
        frame.Navigate(typeof(SkillsPage));
        var page = (SkillsPage)frame.Content;
        var grid = Control<GridView>(page, "SkillsGrid");
        await UntilAsync(() => grid.Items.Count == 1 && Control<TextBlock>(page, "LibraryStateText").Text.Contains("自定义库"), "自定义库重载及模式提示");
        var card = (SkillCardViewModel)grid.Items[0];
        Check(card.Codex.IsEnabled && !card.Antigravity.IsEnabled && card.Dsh.IsEnabled, "迁移保持各端原有状态");
        Check(File.ReadAllText(Path.Combine(codexHome, "skills", "portable", "reference.txt")) == "Shared fixture resource" &&
              File.ReadAllText(Path.Combine(dshHome, "skills", "portable", "reference.txt")) == "Shared fixture resource", "两端联接读取同一份附属文件");
        await page.OpenSkillDetailAsync(card.Item);
        var codex = Control<ToggleSwitch>(page, "CodexEnablementSwitch");
        var antigravity = Control<ToggleSwitch>(page, "AntigravityEnablementSwitch");
        Check(Control<TextBlock>(page, "DshStatusText").Text.Contains("DSH 用户级自定义技能入口", StringComparison.Ordinal) &&
              Control<TextBlock>(page, "DshStatusText").Text.Contains("工作区 .dsh/skills", StringComparison.Ordinal),
            "自定义库 DSH 开关说明用户级作用范围");
        codex.IsOn = false;
        await UntilAsync(() => !Directory.Exists(Path.Combine(codexHome, "skills", "portable")) && codex.IsEnabled, "详情关闭 Codex 只移除 Codex 入口");
        Check(Directory.Exists(Path.Combine(dshHome, "skills", "portable")), "Codex 开关与 DSH 隔离");
        antigravity.IsOn = true;
        await UntilAsync(() => coordinator.Read().State.Mappings.Any(entry => entry.Harness == SkillHarnessKind.Antigravity) && antigravity.IsEnabled, "详情启用 Antigravity 只登记本体路径");
        await page.NavigateBackToCatalogAsync();
        await coordinator.RollbackAsync(coordinator.Read().Revision);
        await page.RefreshAsync();
        Check(File.ReadAllText(Path.Combine(source, "reference.txt")) == "Shared fixture resource" &&
              !Directory.Exists(Path.Combine(dshHome, "skills", "portable")) &&
              Control<TextBlock>(page, "LibraryStateText").Text == "旧共享目录模式", "回退恢复旧共享原件及模式");
    }

    private void CreateFixture()
    {
        var profile = Path.Combine(_root, "profile");
        var codexHome = Path.Combine(_root, "codex-home");
        var dshHome = Path.Combine(_root, "dsh-home");
        var skills = Path.Combine(profile, ".agents", "skills");
        var geminiConfig = Path.Combine(profile, ".gemini", "config");
        var geminiSkills = Path.Combine(geminiConfig, "skills");

        Directory.CreateDirectory(codexHome);
        Directory.CreateDirectory(Path.Combine(dshHome, "skills", "shadowed"));
        Directory.CreateDirectory(geminiConfig);
        foreach (var name in new[] { "alpha", "beta", "broken", "malformed", "shadowed" })
            Directory.CreateDirectory(Path.Combine(skills, name));

        // Link .gemini/config/skills -> .agents/skills via NTFS Junction so Antigravity matches real default layout.
        var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{geminiSkills}\" \"{skills}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        });
        mklink?.WaitForExit(5000);

        Directory.CreateDirectory(Path.Combine(skills, "alpha", "references"));
        File.WriteAllText(Path.Combine(skills, "alpha", "guide.txt"), "Fixture resource");
        File.WriteAllText(Path.Combine(skills, "alpha", "script.ps1"), "Write-Output 'fixture'");
        File.WriteAllText(Path.Combine(skills, "alpha", "sample.pdf"), "PDF fixture placeholder");
        File.WriteAllText(Path.Combine(skills, "alpha", "references", "notes.md"), "# Notes\n");
        File.WriteAllText(Path.Combine(skills, "beta", "SKILL.md"), "---\nname: beta\ndescription: Beta test skill.\n---\n");
        File.WriteAllText(Path.Combine(skills, "shadowed", "SKILL.md"), "---\nname: shadowed\ndescription: Shadowed in DSH.\n---\n");
        File.WriteAllText(Path.Combine(dshHome, "skills", "shadowed", "SKILL.md"), "---\nname: shadowed\ndescription: User DSH override.\n---\n# Custom DSH skill\n");

        ResetFixturesForRound();
        Environment.SetEnvironmentVariable("LLMGATEWAY_DATA_DIRECTORY", Path.Combine(_root, "gateway-data"));
        Environment.SetEnvironmentVariable("USERPROFILE", profile);
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
        Environment.SetEnvironmentVariable("DSH_HOME", dshHome);
        Environment.SetEnvironmentVariable("DSH_AGENTS_HOME", null);
    }

    private void ResetFixturesForRound()
    {
        var profile = Path.Combine(_root, "profile");
        var skills = Path.Combine(profile, ".agents", "skills");
        var codexHome = Path.Combine(_root, "codex-home");
        var dshHome = Path.Combine(_root, "dsh-home");
        File.WriteAllText(Path.Combine(skills, "alpha", "SKILL.md"),
            "---\nname: alpha\ndescription: Alpha test skill.\nversion: 1.2.3\n---\n# Alpha fixture\n");
        File.WriteAllText(Path.Combine(skills, "malformed", "SKILL.md"),
            "---\nname: malformed\n---\n# Missing description\n");
        var manifest = Path.Combine(skills, "beta", "SKILL.md");
        File.WriteAllText(Path.Combine(codexHome, "config.toml"),
            $"model = 'keep'\n[[skills.config]]\npath = {JsonSerializer.Serialize(manifest)}\nenabled = false\n");
        File.WriteAllText(Path.Combine(profile, ".gemini", "config", "skills.json"), "{\n  \"inherits\": []\n}\n");
        var betaDshStub = Path.Combine(dshHome, "skills", "beta");
        if (Directory.Exists(betaDshStub)) Directory.Delete(betaDshStub, recursive: true);
    }

    private static Button? FindCardHarnessButton(GridView grid, string skillName, string label)
    {
        for (var i = 0; i < grid.Items.Count; i++)
        {
            if (grid.Items[i] is not SkillCardViewModel card ||
                !string.Equals(card.Item.Name ?? card.DirectoryName, skillName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (grid.ContainerFromIndex(i) is not DependencyObject container) return null;
            return FindDescendant<Button>(container, button =>
                FindDescendant<TextBlock>(button, tb => string.Equals(tb.Text, label, StringComparison.Ordinal)) is not null);
        }
        return null;
    }

    private static void InvokeButton(Button button)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button);
        if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoker)
        {
            invoker.Invoke();
        }
        else
        {
            throw new InvalidOperationException("无法触发卡片 Harness 按钮。");
        }
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && predicate(typed)) return typed;
            var match = FindDescendant(child, predicate);
            if (match is not null) return match;
        }
        return null;
    }

    private static T Control<T>(FrameworkElement page, string name) where T : class =>
        page.FindName(name) as T ?? throw new InvalidOperationException($"Missing control: {name}");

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

    private async Task CheckResponsiveDetailAsync(Frame frame, SkillsPage page)
    {
        var detailTitle = Control<TextBlock>(page, "SkillTitleText");
        var detailHeader = Control<Grid>(page, "DetailBreadcrumbPanel");
        var detailActions = Control<StackPanel>(page, "DetailActionsPanel");
        var pageRoot = Control<Grid>(page, "PageRoot");
        var previousFrameWidth = frame.Width;
        var previousTitle = detailTitle.Text;
        try
        {
            detailTitle.Text = "a-very-long-skill-name-that-must-not-be-squeezed-by-the-badges " +
                "很长的技能标题用来验证窄窗口下整行换行";
            frame.Width = 440;
            await UntilAsync(() => Grid.GetColumnSpan(detailTitle) == 5 &&
                detailHeader.ActualWidth > 0 && detailTitle.ActualWidth >= 0.95 * detailHeader.ActualWidth &&
                detailTitle.ActualHeight >= 1.55 * detailTitle.FontSize, "Narrow detail gives the long title nearly the full row and wraps");
            Check(Grid.GetRow(detailTitle) == 1 &&
                detailTitle.TextWrapping == TextWrapping.Wrap &&
                Control<TextBlock>(page, "DetailBreadcrumbSeparator").Visibility == Visibility.Collapsed &&
                detailActions.Orientation == Orientation.Vertical, "Narrow title, badges and actions use separate rows");

            frame.Width = 1000;
            await UntilAsync(() => Grid.GetColumnSpan(detailTitle) == 1 &&
                detailActions.Orientation == Orientation.Horizontal, "Wide detail restores horizontal actions");
            Check(detailTitle.TextTrimming == TextTrimming.CharacterEllipsis &&
                Control<TextBlock>(page, "DetailBreadcrumbSeparator").Visibility == Visibility.Visible,
                "Wide detail restores breadcrumb and title trimming");
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException(
                $"{error.Message}: frame={frame.ActualWidth}, page={pageRoot.ActualWidth}, " +
                $"header={detailHeader.ActualWidth}, title={detailTitle.ActualWidth}, " +
                $"span={Grid.GetColumnSpan(detailTitle)}, alignment={detailTitle.HorizontalAlignment}", error);
        }
        finally
        {
            detailTitle.Text = previousTitle;
            frame.Width = previousFrameWidth;
        }
    }

    private void Finish(Exception? error)
    {
        File.WriteAllText(_report, JsonSerializer.Serialize(new { Passed = error is null, Checks = _checks, Error = error?.ToString(), FixtureRoot = _root }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 1);
    }
}
