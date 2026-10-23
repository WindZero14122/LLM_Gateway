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
                ? new Windows.Graphics.SizeInt32(1120, 760)
                : new Windows.Graphics.SizeInt32(1500, 960));
            _window.Activate();
            if (interactive)
            {
                frame.Navigate(typeof(SkillsPage));
                return;
            }

            for (var round = 0; round < 3; round++)
            {
                ResetAlphaManifest();
                frame.Navigate(typeof(SkillsPage));
                var page = (SkillsPage)frame.Content;
                var list = Control<ListView>(page, "SkillsList");
                await UntilAsync(() => list.Items.Count == 3, "技能列表加载");
                Check(Control<TextBlock>(page, "SkillCountText").Text == "3", "标题数量徽章");
                var search = Control<TextBox>(page, "SearchBox");
                var filter = Control<ComboBox>(page, "FilterCombo");
                search.Text = "Alpha";
                await UntilAsync(() => list.Items.Count == 1, "搜索匹配");
                search.Text = "no-match";
                await UntilAsync(() => list.Items.Count == 0, "空搜索结果");
                search.Text = string.Empty;
                await UntilAsync(() => list.Items.Count == 3, "清除搜索");
                filter.SelectedIndex = 2;
                await UntilAsync(() => list.Items.Count == 1 && ((SkillListItem)list.Items[0]).Name == "beta", "禁用筛选");
                filter.SelectedIndex = 3;
                await UntilAsync(() => list.Items.Count == 1 && !((SkillListItem)list.Items[0]).IsValid, "损坏条目筛选");
                filter.SelectedIndex = 0;
                await page.RefreshAsync();
                Check(list.Items.Count == 3, "刷新列表");
                var alpha = list.Items.Cast<SkillListItem>().Single(item => item.Name == "alpha");
                list.SelectedItem = alpha;
                var resources = Control<ComboBox>(page, "ResourceSelector");
                await UntilAsync(() => resources.Items.Count == 4, "详情顶部文件选择器");
                Check(Control<Border>(page, "DetailsCard").Visibility == Visibility.Visible, "详情卡片显示");
                Check(Control<TextBlock>(page, "SkillTitleText").Text == "alpha" &&
                    Control<TextBlock>(page, "SkillDescriptionText").Text == "Alpha test skill." &&
                    Control<TextBlock>(page, "SkillVersionText").Text == "v1.2.3",
                    $"Front matter 标题、说明与版本徽章 (title={Control<TextBlock>(page, "SkillTitleText").Text}, description={Control<TextBlock>(page, "SkillDescriptionText").Text}, version={Control<TextBlock>(page, "SkillVersionText").Text})");
                var presentation = SkillMarkdownPresentation.Parse("alpha", File.ReadAllText(Path.Combine(_root, "profile", ".agents", "skills", "alpha", "SKILL.md")));
                Check(!presentation.Body.Contains("name: alpha", StringComparison.Ordinal) &&
                    !presentation.Body.Contains("version: 1.2.3", StringComparison.Ordinal) &&
                    presentation.Body.Contains("# Alpha fixture", StringComparison.Ordinal), "预览正文剥离 YAML front matter");
                resources.SelectedItem = resources.Items.Cast<SkillFileEntry>().Single(item => item.Name == "guide.txt");
                await UntilAsync(() => Control<TextBox>(page, "PreviewTextBox").Text == "Fixture resource", "文本预览");
                resources.SelectedItem = resources.Items.Cast<SkillFileEntry>().Single(item => item.Name == "sample.pdf");
                await UntilAsync(() => Control<Button>(page, "OpenResourceButton").Visibility == Visibility.Visible, "外部打开需按钮");
                resources.SelectedItem = resources.Items.Cast<SkillFileEntry>().Single(item => item.Name == "script.ps1");
                await UntilAsync(() => Control<TextBox>(page, "PreviewTextBox").Text == "Write-Output 'fixture'", "脚本只读预览");
                Check(Control<Button>(page, "OpenResourceButton").Visibility == Visibility.Collapsed, "脚本禁止外部打开");
                Control<TextBox>(page, "EditorTextBox").Text = "---\nname: alpha\ndescription: Alpha saved fixture.\n---\n# Saved through real page\n";
                Check(await page.SaveCurrentManifestAsync(), "页面保存");
                Check(list.SelectedItem is SkillListItem { Name: "alpha" } &&
                    Control<Border>(page, "DetailsCard").Visibility == Visibility.Visible, "保存保留选择与详情");
                var beta = list.Items.Cast<SkillListItem>().Single(item => item.Name == "beta");
                list.SelectedItem = beta;
                await UntilAsync(() => Control<TextBlock>(page, "SkillTitleText").Text == "beta", "切换待启用技能");
                var toggle = Control<ToggleSwitch>(page, "CodexEnablementSwitch");
                toggle.IsOn = true;
                await UntilAsync(() => Control<TextBlock>(page, "CodexStatusText").Text.StartsWith("已在 Codex 配置中启用", StringComparison.Ordinal) && toggle.IsEnabled, "启用写入与状态回显");
                toggle.IsOn = false;
                await UntilAsync(() => Control<TextBlock>(page, "CodexStatusText").Text.StartsWith("已在 Codex 配置中禁用", StringComparison.Ordinal) && toggle.IsEnabled, "禁用写入与状态回显");
                var config = File.ReadAllText(Path.Combine(_root, "codex-home", "config.toml"));
                Check(config.Contains("model = 'keep'", StringComparison.Ordinal) &&
                    CodexSkillConfigEditor.Inspect(config, beta.DirectoryPath).Status == CodexSkillEnablementStatus.Disabled,
                    "启停保留无关配置");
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
        foreach (var name in new[] { "alpha", "beta", "broken" }) Directory.CreateDirectory(Path.Combine(skills, name));
        File.WriteAllText(Path.Combine(skills, "alpha", "SKILL.md"), "---\nname: alpha\ndescription: Alpha test skill.\nversion: 1.2.3\n---\n# Alpha fixture\n");
        File.WriteAllText(Path.Combine(skills, "alpha", "guide.txt"), "Fixture resource");
        File.WriteAllText(Path.Combine(skills, "alpha", "script.ps1"), "Write-Output 'fixture'");
        File.WriteAllText(Path.Combine(skills, "alpha", "sample.pdf"), "PDF fixture placeholder");
        File.WriteAllText(Path.Combine(skills, "beta", "SKILL.md"), "---\nname: beta\ndescription: Beta test skill.\n---\n");
        var manifest = Path.Combine(skills, "beta", "SKILL.md");
        File.WriteAllText(Path.Combine(codexHome, "config.toml"), $"model = 'keep'\n[[skills.config]]\npath = {JsonSerializer.Serialize(manifest)}\nenabled = false\n");
        Environment.SetEnvironmentVariable("USERPROFILE", profile);
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
    }

    private void ResetAlphaManifest() => File.WriteAllText(
        Path.Combine(_root, "profile", ".agents", "skills", "alpha", "SKILL.md"),
        "---\nname: alpha\ndescription: Alpha test skill.\nversion: 1.2.3\n---\n# Alpha fixture\n");

    private static T Control<T>(FrameworkElement page, string name) where T : class =>
        page.FindName(name) as T ?? throw new InvalidOperationException($"Missing control: {name}");

    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name + "失败");
        _checks.Add(name);
    }

    private async Task UntilAsync(Func<bool> condition, string name)
    {
        for (var attempt = 0; attempt < 100; attempt++)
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
