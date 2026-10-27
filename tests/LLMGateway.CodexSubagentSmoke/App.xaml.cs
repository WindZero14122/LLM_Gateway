using System.Text.Json;
using LLMGateway.App.Controls;
using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.CodexSubagentSmoke;

public partial class App : Application
{
    private readonly List<string> _checks = [];
    private Window? _window;
    private string _report = Path.Combine(AppContext.BaseDirectory, "last-result.json");
    private bool _finished;

    private const string PublicA = "fixture-model-a";
    private const string PublicB = "fixture-model-b";
    private const string StableA = "exposed-fixture-a";
    private const string StableB = "exposed-fixture-b";

    private static string CatalogJson => JsonSerializer.Serialize(new
    {
        models = new[]
        {
            new { slug = CodexModelIdAlias.ToCatalogSlug(PublicA, StableA), display_name = "Model A" },
            new { slug = CodexModelIdAlias.ToCatalogSlug(PublicB, StableB), display_name = "Model B" }
        }
    });

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => Finish(args.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        _report = Path.GetFullPath(Argument(arguments, "--report") ?? _report);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string? fixtureRoot = null;
        Exception? failure = null;
        try
        {
            fixtureRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.CodexSubagentSmoke", Guid.NewGuid().ToString("N"));
            var profile = Path.Combine(fixtureRoot, "codex-profile");
            Directory.CreateDirectory(profile);
            var directories = new LocalAppDataDirectoryProvider("CodexSubagentSmoke", Path.Combine(fixtureRoot, "gateway-data"));
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync(timeout.Token);
            await repository.UpsertExposedModelAsync(new StoredExposedModel(StableA, PublicA, "Model A", "Direct", null, null, true, 0), timeout.Token);
            await repository.UpsertExposedModelAsync(new StoredExposedModel(StableB, PublicB, "Model B", "Direct", null, null, true, 1), timeout.Token);

            var panel = new CodexConnectionPanel();
            _window = new Window
            {
                Title = "Codex subagent configuration acceptance (isolated)",
                Content = new Border
                {
                    Padding = new Thickness(24),
                    Child = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                    Style = (Style)Resources["WindowRootStyle"]
                }
            };
            var host = new MainPage(panel, repository, profile);
            _window.Activate();
            await UntilAsync(() => panel.IsLoaded && panel.XamlRoot is not null, "真实连接面板载入");
            await host.InitializeForTestAsync();
            await UntilAsync(() => panel.CodexSubagentModelComboBox.Items.Count >= 3, "SQLite目录模型载入");

            SelectModel(panel, "Model A");
            SelectEffort(panel, "high");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            var saved = await ReadOptionsAsync(repository);
            Check(saved.TargetExposedModelId == StableA && saved.ReasoningEffort == "high" && !saved.Enabled,
                "未连接保存只写SQLite explicit模型与high");
            Check(!File.Exists(Path.Combine(profile, "config.toml")), "未连接保存不写Codex配置");

            SelectModel(panel, "跟随主代理");
            Check(!panel.CodexSubagentReasoningEffortComboBox.IsEnabled, "跟随主代理禁用思考强度选择");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            saved = await ReadOptionsAsync(repository);
            Check(saved.FollowMainAgent && saved.ReasoningEffort is null, "跟随主代理在思考框禁用时仍可保存");

            SelectModel(panel, "Model B");
            SelectEffort(panel, "medium");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            await host.ConnectForTestAsync(CatalogJson);
            CheckManagedSelection(profile, PublicB, StableB, "medium", "真实协调器连接同时写入Model B medium");
            saved = await ReadOptionsAsync(repository);
            Check(saved.Enabled && saved.TargetExposedModelId == StableB, "连接后稳定模型ID保存到SQLite");

            SelectModel(panel, "Model A");
            SelectEffort(panel, "low");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            CheckManagedSelection(profile, PublicA, StableA, "low", "已连接保存更新config与SQLite");

            await host.RestoreForTestAsync();
            Check(!host.IntegrationStatusForTest().IsApplied, "整体Restore还原Codex主配置");
            saved = await ReadOptionsAsync(repository);
            Check(!saved.Enabled && saved.TargetExposedModelId == StableA && saved.ReasoningEffort == "low",
                "Restore保留子代理偏好供再次连接");
            await host.ConnectForTestAsync(CatalogJson);
            CheckManagedSelection(profile, PublicA, StableA, "low", "再次连接沿用Restore保留的模型与思考强度");

            SelectModel(panel, "Model B");
            SelectEffort(panel, "high");
            await host.RefreshIntegrationForTestAsync(CatalogJson);
            CheckManagedSelection(profile, PublicA, StableA, "low", "自动刷新使用saved偏好而非未保存draft");
            Check(SelectedModel(panel).StartsWith("Model B", StringComparison.Ordinal), "自动刷新保留界面draft供用户保存");

            SelectModel(panel, "Model A");
            SelectEffort(panel, "high");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            await repository.DeleteExposedModelAsync(StableA, timeout.Token);
            await host.RefreshSnapshotAndModelListForTestAsync();
            Check(SelectedModel(panel).StartsWith("不可用：", StringComparison.Ordinal), "目录删除已选模型时显示不可用而不回退");

            SelectModel(panel, "Model B");
            SelectEffort(panel, "medium");
            host.SetBusyForTest(true);
            Check(!panel.CodexIntegrationApplyButton.IsEnabled && !panel.CodexIntegrationRestoreButton.IsEnabled &&
                !panel.CodexSubagentApplyButton.IsEnabled && !panel.CodexSubagentModelComboBox.IsEnabled &&
                !panel.CodexSubagentReasoningEffortComboBox.IsEnabled, "共同busy锁禁用连接、恢复、保存与选择器");
            host.SetBusyForTest(false);

            var before = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, timeout.Token);
            host.SetSavingContextForTest(true);
            host.InvokeSaveHandlerForTest();
            host.SetSavingContextForTest(false);
            var after = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, timeout.Token);
            Check(before == after, "上下文保存锁阻止重复子代理保存");

        }
        catch (Exception exception) { failure = exception; }
        finally
        {
            try { CleanupFixture(fixtureRoot); }
            catch (Exception exception) { failure ??= exception; }
        }
        Finish(failure);
    }

    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string SelectedModel(CodexConnectionPanel panel)
        => ((ComboBoxItem)panel.CodexSubagentModelComboBox.SelectedItem).Content?.ToString() ?? string.Empty;

    private static void SelectModel(CodexConnectionPanel panel, string label)
    {
        var item = panel.CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>()
            .SingleOrDefault(candidate => candidate.Content?.ToString()?.StartsWith(label, StringComparison.Ordinal) == true)
            ?? throw new InvalidOperationException($"Model choice '{label}' not found.");
        panel.CodexSubagentModelComboBox.SelectedItem = item;
    }

    private static void SelectEffort(CodexConnectionPanel panel, string value)
    {
        var item = panel.CodexSubagentReasoningEffortComboBox.Items.Cast<ComboBoxItem>()
            .Single(candidate => string.Equals(candidate.Tag?.ToString(), value, StringComparison.Ordinal));
        panel.CodexSubagentReasoningEffortComboBox.SelectedItem = item;
    }

    private async Task InvokeSaveAndWaitAsync(CodexConnectionPanel panel, MainPage host, SqliteGatewayConfigurationRepository repository)
    {
        var before = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        ((IInvokeProvider)new ButtonAutomationPeer(panel.CodexSubagentApplyButton).GetPattern(PatternInterface.Invoke)).Invoke();
        await UntilAsync(async () => !host.IsBusyForTest &&
            !string.Equals(before, await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey), StringComparison.Ordinal),
            "UIA Invoke进入真实保存handler并写入SQLite");
    }

    private async Task<CodexSubagentOptions> ReadOptionsAsync(SqliteGatewayConfigurationRepository repository)
    {
        var json = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        return JsonSerializer.Deserialize<CodexSubagentOptions>(json ?? "null")
            ?? throw new InvalidOperationException("No saved subagent preferences were found.");
    }

    private void CheckManagedSelection(string profile, string publicId, string stableId, string effort, string name)
    {
        var path = Path.Combine(profile, "config.toml");
        if (!File.Exists(path)) throw new InvalidOperationException("Expected isolated Codex config.toml.");
        var inspection = CodexSubagentConfigEditor.Inspect(File.ReadAllText(path));
        Check(inspection.Status == CodexSubagentConfigStatus.Applied &&
            inspection.ManagedModelSlug == CodexModelIdAlias.ToCatalogSlug(publicId, stableId) &&
            inspection.ManagedReasoningEffort == effort, name);
    }

    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name + "失败");
        _checks.Add(name);
    }

    private async Task UntilAsync(Func<bool> condition, string name)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition()) { _checks.Add(name); return; }
            await Task.Delay(25);
        }
        throw new TimeoutException(name + "超时");
    }

    private async Task UntilAsync(Func<Task<bool>> condition, string name)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await condition()) { _checks.Add(name); return; }
            await Task.Delay(25);
        }
        throw new TimeoutException(name + "超时");
    }

    private void Finish(Exception? error)
    {
        if (_finished) return;
        _finished = true;
        Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
        File.WriteAllText(_report, JsonSerializer.Serialize(new
        {
            Passed = error is null,
            Checks = _checks,
            Error = error?.ToString(),
            Scope = "Linked production CodexConnectionPanel, MainPage.CodexSubagents handlers, UI state, coordinator, manager and real SQLite repository. Temporary profile/database only; no user Codex files, gateway process, network, or upstream."
        }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 1);
    }

    private static void CleanupFixture(string? path)
    {
        if (path is null) return;
        var tempRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "LLMGateway.CodexSubagentSmoke"));
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(tempRoot, fullPath);
        if (Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative is "." or ".." || !Guid.TryParseExact(Path.GetFileName(fullPath), "N", out _))
            throw new InvalidOperationException("Refusing to remove a fixture outside its unique temporary directory.");
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(fullPath)) Directory.Delete(fullPath, recursive: true);
    }
}
