using System.Text.Json;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

/// <summary>Runs the real compiled SkillsPage against process-local disposable profile data.</summary>
public partial class App : Application
{
    private readonly List<string> _checks = [];
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
    private Window? _window;
    private string _report = string.Empty;
    internal IntPtr MainWindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(_window!);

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

            for (var round = 0; round < 3; round++)
            {
                ResetFixturesForRound();
                frame.Navigate(typeof(SkillsPage));
                var page = (SkillsPage)frame.Content;
                var grid = Control<GridView>(page, "SkillsGrid");
                await UntilAsync(() => grid.Items.Count == 4, "技能卡片网格加载");
                Check(Control<TextBlock>(page, "SkillCountText").Text == "4", "标题数量胶囊");

                // Verify multi-column rendering (wide 1500px and medium ~720px)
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

                // Search & Empty state reset
                var search = Control<TextBox>(page, "SearchBox");
                search.Text = "Alpha";
                await UntilAsync(() => grid.Items.Count == 1, "搜索匹配");
                search.Text = "no-match";
                await UntilAsync(() => grid.Items.Count == 0 && Control<Border>(page, "CatalogEmptyPanel").Visibility == Visibility.Visible, "无匹配空状态显示");
                search.Text = string.Empty;
                await UntilAsync(() => grid.Items.Count == 4 && Control<Border>(page, "CatalogEmptyPanel").Visibility == Visibility.Collapsed, "清除搜索恢复网格");

                // SelectorBar filters
                var filterBar = Control<SelectorBar>(page, "FilterBar");
                filterBar.SelectedItem = Control<SelectorBarItem>(page, "FilterDisabledItem");
                await UntilAsync(() => grid.Items.Count == 1 && ((SkillCardViewModel)grid.Items[0]).Item.Name == "beta", "已禁用筛选");
                filterBar.SelectedItem = Control<SelectorBarItem>(page, "FilterAttentionItem");
                await UntilAsync(() => grid.Items.Count == 2 && grid.Items.Cast<SkillCardViewModel>().All(card => !card.Item.IsValid), "存在问题筛选");
                filterBar.SelectedItem = Control<SelectorBarItem>(page, "FilterAllItem");
                await page.RefreshAsync();
                Check(grid.Items.Count == 4, "刷新列表");

                // Level 1 -> Level 2 drill-down (alpha)
                var alphaCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.Item.Name == "alpha");
                await page.OpenSkillDetailAsync(alphaCard.Item);
                await UntilAsync(() => Control<Grid>(page, "DetailView").Visibility == Visibility.Visible &&
                                       Control<Grid>(page, "CatalogView").Visibility == Visibility.Collapsed, "钻取进入技能详情");
                Check(Control<TextBlock>(page, "SkillTitleText").Text == "alpha" &&
                    Control<TextBlock>(page, "SkillDescriptionText").Text == "Alpha test skill." &&
                    Control<TextBlock>(page, "SkillVersionText").Text == "v1.2.3",
                    "详情页标题、完整说明与版本徽章");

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

                // Toggle Codex enablement in DetailView and verify config.toml preservation
                await page.NavigateBackToCatalogAsync();
                var betaCard = grid.Items.Cast<SkillCardViewModel>().Single(card => card.Item.Name == "beta");
                await page.OpenSkillDetailAsync(betaCard.Item);
                await UntilAsync(() => Control<TextBlock>(page, "SkillTitleText").Text == "beta", "钻取待启用技能");
                var toggle = Control<ToggleSwitch>(page, "CodexEnablementSwitch");
                toggle.IsOn = true;
                await UntilAsync(() => Control<TextBlock>(page, "CodexStatusText").Text.StartsWith("已在 Codex 配置中启用", StringComparison.Ordinal) && toggle.IsEnabled, "启用写入与状态回显");
                toggle.IsOn = false;
                await UntilAsync(() => Control<TextBlock>(page, "CodexStatusText").Text.StartsWith("已在 Codex 配置中禁用", StringComparison.Ordinal) && toggle.IsEnabled, "禁用写入与状态回显");
                var config = File.ReadAllText(Path.Combine(_root, "codex-home", "config.toml"));
                Check(config.Contains("model = 'keep'", StringComparison.Ordinal) &&
                    CodexSkillConfigEditor.Inspect(config, betaCard.Item.DirectoryPath).Status == CodexSkillEnablementStatus.Disabled,
                    "启停保留无关配置");

                // Narrow window responsive switch check
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(620, 780));
                await UntilAsync(() => Control<Grid>(page, "CompactResourceBar").Visibility == Visibility.Visible &&
                                       Control<Border>(page, "FilesSidebarCard").Visibility == Visibility.Collapsed, "窄窗口切换紧凑文件选择器");
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 960));
                await UntilAsync(() => Control<Border>(page, "FilesSidebarCard").Visibility == Visibility.Visible, "恢复宽窗口显示侧边文件树");

                frame.Content = new TextBlock { Text = "离开技能页" };
            }
            Finish(null);
        }
        catch (Exception exception) { Finish(exception); }
    }

    private void CreateFixture()
    {
        var profile = Path.Combine(_root, "profile");
        var codexHome = Path.Combine(_root, "codex-home");
        var skills = Path.Combine(profile, ".agents", "skills");
        Directory.CreateDirectory(codexHome);
        foreach (var name in new[] { "alpha", "beta", "broken", "malformed" })
            Directory.CreateDirectory(Path.Combine(skills, name));
        Directory.CreateDirectory(Path.Combine(skills, "alpha", "references"));
        File.WriteAllText(Path.Combine(skills, "alpha", "guide.txt"), "Fixture resource");
        File.WriteAllText(Path.Combine(skills, "alpha", "script.ps1"), "Write-Output 'fixture'");
        File.WriteAllText(Path.Combine(skills, "alpha", "sample.pdf"), "PDF fixture placeholder");
        File.WriteAllText(Path.Combine(skills, "alpha", "references", "notes.md"), "# Notes\n");
        File.WriteAllText(Path.Combine(skills, "beta", "SKILL.md"), "---\nname: beta\ndescription: Beta test skill.\n---\n");
        ResetFixturesForRound();
        Environment.SetEnvironmentVariable("USERPROFILE", profile);
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
    }

    private void ResetFixturesForRound()
    {
        var skills = Path.Combine(_root, "profile", ".agents", "skills");
        var codexHome = Path.Combine(_root, "codex-home");
        File.WriteAllText(Path.Combine(skills, "alpha", "SKILL.md"),
            "---\nname: alpha\ndescription: Alpha test skill.\nversion: 1.2.3\n---\n# Alpha fixture\n");
        File.WriteAllText(Path.Combine(skills, "malformed", "SKILL.md"),
            "---\nname: malformed\n---\n# Missing description\n");
        var manifest = Path.Combine(skills, "beta", "SKILL.md");
        File.WriteAllText(Path.Combine(codexHome, "config.toml"),
            $"model = 'keep'\n[[skills.config]]\npath = {JsonSerializer.Serialize(manifest)}\nenabled = false\n");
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

    private void Finish(Exception? error)
    {
        File.WriteAllText(_report, JsonSerializer.Serialize(new { Passed = error is null, Checks = _checks, Error = error?.ToString(), FixtureRoot = _root }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 1);
    }
}
