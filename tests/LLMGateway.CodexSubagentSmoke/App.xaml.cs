using System.Text.Json;
using LLMGateway.App.Controls;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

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
    private const string DirectProviderId = "fixture-direct-provider";
    private const string DirectModelId = "fixture-direct-model";
    private const string RaceModelAId = "fixture-race-a";
    private const string RaceModelBId = "fixture-race-b";
    private const string RacePoolId = "fixture-race-pool";

    private static string CatalogJson => JsonSerializer.Serialize(new
    {
        models = new[]
        {
            new { slug = "gpt-6-luna", display_name = "GPT-6 Luna", supported_reasoning_levels = new[] { new { effort = "medium" } } },
            new { slug = "gpt-6-sol", display_name = "GPT-6 Sol", supported_reasoning_levels = new[] { new { effort = "medium" } } },
            new { slug = CodexModelIdAlias.ToCatalogSlug(PublicA, StableA), display_name = "Model A", supported_reasoning_levels = new[] { new { effort = "low" }, new { effort = "high" } } },
            new { slug = CodexModelIdAlias.ToCatalogSlug(PublicB, StableB), display_name = "Model B", supported_reasoning_levels = new[] { new { effort = "low" }, new { effort = "medium" }, new { effort = "high" } } }
        }
    });

    // The isolated smoke has no sidebar or production diagnostic sink.
    internal void PublishCodexConnectionState(MainPage source) { }
    internal static void WriteDiagnosticLog(Server.Logging.GatewayLogEvent kind, Exception? error, string? component = null) =>
        System.Diagnostics.Trace.WriteLine($"{kind} {component}: {error?.GetType().Name}");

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
            var fixtureKey = new WindowsDpapiSecretProtector().Protect("fixture-api-key");
            var capabilities = GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(
                Capability.TextGeneration, Capability.ToolCalling, Capability.Reasoning));
            await repository.UpsertProviderAsync(new StoredProvider(
                DirectProviderId, "Direct Provider", "https://example.invalid/v1", fixtureKey, true, 0), timeout.Token);
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                DirectModelId, DirectProviderId, "fixture-direct-upstream", "Direct Upstream",
                capabilities, true, 0,
                ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(
                    [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High])), timeout.Token);
            await repository.UpsertProviderAsync(new StoredProvider(
                RaceModelAId, "Race A Provider", "https://example.invalid/v1", fixtureKey, true, 1), timeout.Token);
            await repository.UpsertProviderAsync(new StoredProvider(
                RaceModelBId, "Race B Provider", "https://example.invalid/v1", fixtureKey, true, 2), timeout.Token);
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                RaceModelAId, RaceModelAId, "race-a-upstream", "Race A", capabilities, true, 1,
                ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(
                    [ReasoningEffort.Medium, ReasoningEffort.High])), timeout.Token);
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                RaceModelBId, RaceModelBId, "race-b-upstream", "Race B", capabilities, true, 2,
                ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(
                    [ReasoningEffort.Medium, ReasoningEffort.High])), timeout.Token);
            await repository.SaveRacePoolAsync(
                new StoredRacePool(RacePoolId, "Race Pool", false,
                [
                    new StoredRacePoolMember("fixture-race-a-member", RacePoolId, RaceModelAId, 0, true),
                    new StoredRacePoolMember("fixture-race-b-member", RacePoolId, RaceModelBId, 1, true),
                ]),
                new StoredExposedModel("fixture-race-exposed", "fixture-race-pool", "Race Pool", "Race",
                    null, null, true, 2, RacePoolId), timeout.Token);
            await repository.UpsertExposedModelAsync(
                new StoredExposedModel(StableA, PublicA, "Model A", "Direct", DirectModelId, null, true, 0),
                timeout.Token);
            await repository.UpsertExposedModelAsync(
                new StoredExposedModel(StableB, PublicB, "Model B", "Direct", DirectModelId, null, true, 1),
                timeout.Token);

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
            var host = new MainPage(panel, repository, directories, profile);
            _window.Activate();
            await UntilAsync(() => panel.IsLoaded && panel.XamlRoot is not null, "真实连接面板载入");
            await host.InitializeForTestAsync();
            host.SetBusyForTest(false);
            Check(Equals(panel.CodexIntegrationApplyButton.Content, "连接") && panel.CodexIntegrationApplyButton.IsEnabled &&
                panel.CodexCatalogSyncButton.Visibility == Visibility.Collapsed, "未连接时只有连接操作");
            SelectMode(panel, "custom");
            await UntilAsync(() => panel.CodexNativeSubagentModelComboBox.Items.Count >= 2,
                "第一方模型目录载入: " + host.ModelComboStateForTest());

            Check(panel.CodexNativeSubagentModelComboBox.Items.Cast<ComboBoxItem>().Any(item =>
                item.Content?.ToString()?.Contains("OpenAI/GPT-6 Luna", StringComparison.Ordinal) == true),
                "未连接时原生子代理下拉菜单包含第一方模型");
            Check(panel.CodexNativeSubagentModelComboBox.Items.Cast<ComboBoxItem>().All(item =>
                item.Content?.ToString()?.Contains("Direct Upstream", StringComparison.Ordinal) != true &&
                item.Content?.ToString()?.Contains("Race Pool", StringComparison.Ordinal) != true),
                "未连接时原生子代理下拉菜单只能选择第一方模型");

            SelectMode(panel, "follow-model");
            await host.FlushAutoSaveForTestAsync();
            await UntilAsync(() => !host.IsBusyForTest, "仅模型追随自动保存完成");
            Check(!panel.CodexSubagentModelComboBox.IsEnabled && panel.CodexSubagentReasoningEffortComboBox.IsEnabled,
                "仅模型追随模式锁定模型但允许自定义思考强度");
            Check(SelectedModel(panel).Contains("跟随主代理模型", StringComparison.Ordinal), "仅模型追随模式显示主代理模型");
            SelectEffort(panel, "high");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            var saved = await ReadOptionsAsync(repository);
            Check(saved.EffectiveModelFollowsMain && !saved.EffectiveReasoningFollowsMain && saved.ReasoningEffort == "high",
                "仅模型追随模式保存自定义思考强度");
            CheckManagedShape(profile, modelFollowsMain: true, reasoningFollowsMain: false, effort: "high",
                "未连接仅模型追随原生写入并省略model");

            SelectMode(panel, "custom");
            SelectModel(panel, "GPT-6 Luna");
            SelectEffort(panel, "auto");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            saved = await ReadOptionsAsync(repository);
            Check(!saved.EffectiveModelFollowsMain && saved.ModelSource == CodexSubagentModelSource.Native && saved.ReasoningEffort is null,
                "自定义第一方模型允许省略思考强度并使用模型默认");
            CheckManagedShape(profile, modelFollowsMain: false, reasoningFollowsMain: false, effort: null,
                "未连接自定义第一方模型可写model而省略effort");

            SelectMode(panel, "follow-all");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            saved = await ReadOptionsAsync(repository);
            Check(saved.EffectiveModelFollowsMain && saved.EffectiveReasoningFollowsMain, "所有配置追随主代理统一保存");
            CheckManagedShape(profile, modelFollowsMain: true, reasoningFollowsMain: true, effort: null,
                "所有配置追随模式同时省略model和effort");

            SelectMode(panel, "custom");
            await host.FlushAutoSaveForTestAsync();
            await UntilAsync(() => !host.IsBusyForTest, "自定义模式切换自动保存完成");
            await host.RejectGatewayModelSaveWhileDisconnectedForTestAsync();

            SelectModel(panel, "GPT-6 Luna");
            SelectEffort(panel, "medium");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            CheckManagedSelection(profile, "gpt-6-luna", "gpt-6-luna", "medium",
                "未连接保存第一方模型会直接写入原生agents配置", isNative: true);

            await host.ConnectForTestAsync(CatalogJson);
            Check(Equals(panel.CodexIntegrationApplyButton.Content, "恢复") && panel.CodexIntegrationApplyButton.IsEnabled &&
                panel.CodexCatalogSyncButton.Visibility == Visibility.Visible && panel.CodexCatalogSyncButton.IsEnabled,
                "已连接主操作是恢复，模型目录可单独重试同步");
            host.SetSavingModeForTest(true);
            Check(!panel.CodexIntegrationApplyButton.IsEnabled && !panel.CodexCatalogSyncButton.IsEnabled &&
                !panel.CodexExternalModeButton.IsEnabled && !panel.CodexStatisticsModeButton.IsEnabled &&
                !panel.CodexUnifiedContextSwitch.IsEnabled && !panel.CodexSubagentModeComboBox.IsEnabled,
                "保存连接模式期间不可重复操作");
            host.SetSavingModeForTest(false);
            host.SetSavingOrderForTest(true);
            Check(!panel.CodexCatalogSyncButton.IsEnabled && !panel.CodexStatisticsModeButton.IsEnabled &&
                !panel.CodexUnifiedContextSwitch.IsEnabled && !panel.CodexSubagentModeComboBox.IsEnabled,
                "模型排序保存期间禁用模式、同步、上下文与子代理编辑");
            host.SetSavingOrderForTest(false);
            Check(panel.CodexUnifiedContextSwitch.IsEnabled && panel.CodexSubagentModeComboBox.IsEnabled &&
                panel.CodexCatalogSyncButton.IsEnabled, "保存完成后重新允许操作");
            var catalogPath = host.IntegrationStatusForTest().CatalogPath;
            File.Move(catalogPath, catalogPath + ".hold");
            try
            {
                host.SetBusyForTest(false);
                Check(panel.CodexIntegrationApplyButton.IsEnabled && Equals(panel.CodexIntegrationApplyButton.Content, "恢复") &&
                    !panel.CodexCatalogSyncButton.IsEnabled && panel.ConnectionStateText.Text == "需要修复",
                    "目录缺失时只允许恢复，不重新写入");
            }
            finally
            {
                File.Move(catalogPath + ".hold", catalogPath);
                host.SetBusyForTest(false);
            }
            await host.RefreshSnapshotAndModelListForTestAsync();
            CheckSubagentChoicesInclude(panel);
            Check(panel.CodexSubagentApplyButton.Visibility == Visibility.Collapsed,
                "自动保存成功时隐藏手动保存按钮");
            saved = await ReadOptionsAsync(repository);
            Check(saved.Enabled && saved.ModelSource == CodexSubagentModelSource.Native &&
                saved.TargetPublicModelId == "gpt-6-luna", "连接沿用第一方模型偏好并保存到SQLite");

            SelectModel(panel, "Model A");
            SelectEffort(panel, "high");
            host.SetSavingModeForTest(true);
            await host.FlushAutoSaveForTestAsync();
            Check((await ReadOptionsAsync(repository)).Revision == saved.Revision &&
                !host.IsBusyForTest, "模式切换中已经排队的子代理保存等待锁释放");
            host.SetSavingModeForTest(false);
            await InvokeSaveAndWaitAsync(panel, host, repository);
            CheckManagedSelection(profile, PublicA, StableA, "high", "已连接保存网关Model A高思考并更新config与SQLite");

            panel.CodexNativeSubagentModelComboBox.SelectedIndex = 0;
            SelectModel(panel, "Model B");
            SelectEffort(panel, "medium");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            CheckManagedSelection(profile, PublicB, StableB, "medium", "原生下拉跟随主代理时自定义网关子代理正常保存不被覆盖");

            SelectModel(panel, "Model A");
            SelectEffort(panel, "high");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            CheckManagedSelection(profile, PublicA, StableA, "high", "切回Model A以供后续Restore测试");

            await host.RestoreForTestAsync();
            Check(Equals(panel.CodexIntegrationApplyButton.Content, "连接") &&
                panel.CodexCatalogSyncButton.Visibility == Visibility.Collapsed, "恢复后切回连接");
            Check(!host.IntegrationStatusForTest().IsApplied, "整体Restore还原Codex主配置");
            saved = await ReadOptionsAsync(repository);
            Check(!saved.Enabled && saved.TargetExposedModelId == StableA && saved.ReasoningEffort == "high",
                "Restore保留子代理偏好供再次连接");
            await host.ConnectForTestAsync(CatalogJson);
            CheckManagedSelection(profile, PublicA, StableA, "high", "再次连接沿用Restore保留的模型与思考强度");

            SelectModel(panel, "Model B");
            SelectEffort(panel, "high");
            await host.RefreshIntegrationForTestAsync(CatalogJson);
            CheckManagedSelection(profile, PublicA, StableA, "high", "自动刷新使用saved偏好而非未保存draft");
            Check(SelectedModel(panel).Contains("Model B", StringComparison.Ordinal), "自动刷新保留界面draft供用户保存");

            SelectModel(panel, "Model A");
            SelectEffort(panel, "high");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            var rapidBefore = await ReadOptionsAsync(repository);
            SelectModel(panel, "Model B");
            SelectEffort(panel, "medium");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            var rapidSaved = await ReadOptionsAsync(repository);
            Check(rapidBefore.TargetExposedModelId != rapidSaved.TargetExposedModelId &&
                rapidSaved.TargetExposedModelId == StableB && rapidSaved.ReasoningEffort == "medium",
                "连续快速修改只自动保存最终模型与思考强度");

            SelectModel(panel, "Model A");
            SelectEffort(panel, "high");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            await repository.DeleteExposedModelAsync(StableA, timeout.Token);
            await host.RefreshSnapshotAndModelListForTestAsync();
            Check(SelectedModel(panel).StartsWith("不可用：", StringComparison.Ordinal), "目录删除已选模型时显示不可用而不回退");
            Check((await ReadOptionsAsync(repository)).TargetExposedModelId == StableA,
                "目录刷新未覆盖当前已保存的模型选择");

            SelectModel(panel, "Model B");
            SelectEffort(panel, "medium");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            host.ShowAutoSaveFailureForTest();
            Check(panel.CodexSubagentApplyButton.Visibility == Visibility.Visible && host.AutoSaveFailedForTest,
                "自动保存失败显示内联重试按钮而非阻塞对话框");


            var before = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, timeout.Token);
            host.SetSavingContextForTest(true);
            host.InvokeSaveHandlerForTest();
            host.SetSavingContextForTest(false);
            var after = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, timeout.Token);
            Check(before == after, "上下文保存锁阻止重复子代理保存");
            host.SetSavingModeForTest(true);
            host.InvokeSaveHandlerForTest();
            host.SetSavingModeForTest(false);
            Check(before == await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, timeout.Token),
                "切换模式时阻止并发子代理保存");
            // Only the account projection is a fixture; exercise the real dropdown,
            // unavailable-selection handling, coordinator, SQLite and profile writes.
            await repository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics", timeout.Token);
            host.ApprovedStatisticsRows =
            [
                new("统计 GPT", "gpt-6-sol", "gpt-6-sol", CodexSubagentCandidateKind.GatewayDirect,
                    null, "fixture-statistics-model", [ReasoningEffort.Medium])
            ];
            await host.RefreshSnapshotAndModelListForTestAsync();
            var choices = panel.CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>().ToArray();
            Check(choices.Length == 2 && choices.Single(item => item.IsEnabled).Content?.ToString() == "统计 GPT" &&
                panel.CodexSubagentModelComboBox.SelectedItem is ComboBoxItem { IsEnabled: false } &&
                SelectedModel(panel).StartsWith("不可用：", StringComparison.Ordinal),
                "统计模式只允许选择已批准的 GPT，旧外接模型保留为只读不可用项");
            Check(before == await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, timeout.Token),
                "进入统计模式不覆盖原有子代理偏好");
            SelectModel(panel, "统计 GPT");
            SelectEffort(panel, "medium");
            await InvokeSaveAndWaitAsync(panel, host, repository);
            var selected = await ReadOptionsAsync(repository);
            Check(selected.TargetProviderModelId == "fixture-statistics-model" && selected.TargetPublicModelId == "gpt-6-sol" &&
                selected.TargetExposedModelId is null, "统计模式按供应商模型标识与实际目录 slug 保存");
            host.ApprovedStatisticsRows = [];
            await host.RefreshSnapshotAndModelListForTestAsync();
            Check(panel.CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>().All(item => !item.IsEnabled) &&
                SelectedModel(panel).StartsWith("不可用：", StringComparison.Ordinal),
                "统计模式账号失效时不回退普通模型或竞争池");
            await repository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "external", timeout.Token);
            await host.RefreshSnapshotAndModelListForTestAsync();
            Check(panel.CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>().Any(item =>
                item.IsEnabled && item.Content?.ToString()?.Contains("Model B", StringComparison.Ordinal) == true),
                "返回外接模式后重新显示普通模型");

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
        => ((ComboBoxItem)panel.CodexSubagentModelComboBox.SelectedItem)?.Content?.ToString()
           ?? ((ComboBoxItem)panel.CodexNativeSubagentModelComboBox.SelectedItem)?.Content?.ToString()
           ?? string.Empty;

    private static void SelectModel(CodexConnectionPanel panel, string label)
    {
        var nativeItem = panel.CodexNativeSubagentModelComboBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(candidate => candidate.Content?.ToString()?.Contains(label, StringComparison.Ordinal) == true);
        if (nativeItem is not null)
        {
            panel.CodexNativeSubagentModelComboBox.SelectedItem = nativeItem;
            return;
        }

        var gatewayItem = panel.CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(candidate => candidate.Content?.ToString()?.Contains(label, StringComparison.Ordinal) == true)
            ?? throw new InvalidOperationException($"Model choice '{label}' not found. Choices: " +
                string.Join(" | ", panel.CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>()
                    .Select(static candidate => candidate.Content?.ToString() ?? "null")));
        panel.CodexSubagentModelComboBox.SelectedItem = gatewayItem;
    }

    private static void SelectEffort(CodexConnectionPanel panel, string value)
    {
        var nativeItem = panel.CodexNativeSubagentReasoningEffortComboBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Tag?.ToString(), value, StringComparison.Ordinal));
        if (nativeItem is not null)
            panel.CodexNativeSubagentReasoningEffortComboBox.SelectedItem = nativeItem;

        var item = panel.CodexSubagentReasoningEffortComboBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Tag?.ToString(), value, StringComparison.Ordinal));
        if (item is not null)
            panel.CodexSubagentReasoningEffortComboBox.SelectedItem = item;
    }

    private static void SelectMode(CodexConnectionPanel panel, string mode)
    {
        var item = panel.CodexSubagentModeComboBox.Items.Cast<ComboBoxItem>()
            .Single(candidate => string.Equals(candidate.Tag?.ToString(), mode, StringComparison.Ordinal));
        panel.CodexSubagentModeComboBox.SelectedItem = item;
    }

    private void CheckManagedShape(string profile, bool modelFollowsMain, bool reasoningFollowsMain,
        string? effort, string name)
    {
        var path = Path.Combine(profile, "config.toml");
        var inspection = CodexSubagentConfigEditor.Inspect(File.ReadAllText(path));
        Check(inspection.Status == CodexSubagentConfigStatus.Applied &&
            inspection.ModelFollowsMain == modelFollowsMain &&
            inspection.ReasoningFollowsMain == reasoningFollowsMain &&
            string.Equals(inspection.ManagedReasoningEffort, effort, StringComparison.Ordinal), name);
    }

    private void CheckSubagentChoicesInclude(CodexConnectionPanel panel)
    {
        var nativeChoices = panel.CodexNativeSubagentModelComboBox.Items.Cast<ComboBoxItem>()
            .Select(static item => item.Content?.ToString() ?? string.Empty).ToArray();
        var gatewayChoices = panel.CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>()
            .Select(static item => item.Content?.ToString() ?? string.Empty).ToArray();
        if (!nativeChoices.Any(choice => choice.Contains("OpenAI/GPT-6 Luna", StringComparison.Ordinal)) ||
            !gatewayChoices.Any(choice => choice.Contains("Direct Upstream", StringComparison.Ordinal) || choice.Contains("Model A", StringComparison.Ordinal)) ||
            !gatewayChoices.Any(choice => choice.Contains("Race Pool", StringComparison.Ordinal)))
            throw new InvalidOperationException(
                "Subagent choices were incomplete: Native: " + string.Join(" | ", nativeChoices) + " Gateway: " + string.Join(" | ", gatewayChoices));
        _checks.Add("连接后原生与网关下拉菜单分别包含第一方模型与网关模型");
    }

    private async Task InvokeSaveAndWaitAsync(CodexConnectionPanel panel, MainPage host, SqliteGatewayConfigurationRepository repository)
    {
        var before = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        var configPath = host.IntegrationStatusForTest().ConfigPath;
        var configBefore = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        await host.FlushAutoSaveForTestAsync();
        await UntilAsync(async () => !host.IsBusyForTest &&
            (!string.Equals(before, await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey), StringComparison.Ordinal) ||
             !string.Equals(configBefore, File.Exists(configPath) ? File.ReadAllText(configPath) : null, StringComparison.Ordinal)),
            "选择变化自动写入SQLite与config.toml: " + host.AutoSaveStateForTest);
    }

    private async Task<CodexSubagentOptions> ReadOptionsAsync(SqliteGatewayConfigurationRepository repository)
    {
        var json = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        return JsonSerializer.Deserialize<CodexSubagentOptions>(json ?? "null")
            ?? throw new InvalidOperationException("No saved subagent preferences were found.");
    }

    private void CheckManagedSelection(string profile, string publicId, string stableId, string effort, string name,
        bool isNative = false)
    {
        var path = Path.Combine(profile, "config.toml");
        if (!File.Exists(path)) throw new InvalidOperationException("Expected isolated Codex config.toml.");
        var inspection = CodexSubagentConfigEditor.Inspect(File.ReadAllText(path));
        var expectedModel = isNative ? publicId : CodexModelIdAlias.ToCatalogSlug(publicId, stableId);
        Check(inspection.Status == CodexSubagentConfigStatus.Applied &&
            inspection.ManagedModelSlug == expectedModel &&
            inspection.ManagedReasoningEffort == effort,
            $"{name} (status={inspection.Status}; model={inspection.ManagedModelSlug ?? "null"}; expectedModel={expectedModel}; effort={inspection.ManagedReasoningEffort ?? "null"}; expectedEffort={effort})");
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
