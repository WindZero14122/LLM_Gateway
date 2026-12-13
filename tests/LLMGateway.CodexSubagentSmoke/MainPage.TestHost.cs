using LLMGateway.App.Controls;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

/// <summary>Dependency shell for linked production subagent handlers and UI state.</summary>
public sealed partial class MainPage
{
    private readonly SqliteGatewayConfigurationRepository _repository;
    private readonly CodexIntegrationManager _codexIntegrationManager;
    private readonly IDataDirectoryProvider _dataDirectories;
    private static readonly HttpClient SharedHttpClient = new();
    private StoredGatewaySnapshot? _snapshot;
    private bool _codexIntegrationBusy;
    private bool _savingCodexUnifiedContext;
    private bool _codexUnifiedContextLoaded = true;
    private bool _savingCodexConnectionMode;
    private bool _savingCodexModelOrder;
    private bool CanEditCodexConnectionMode => !CodexSyncState.IsBlocked();

    private Button CodexIntegrationApplyButton => CodexConnectionView.CodexIntegrationApplyButton;
    private Button CodexCatalogSyncButton => CodexConnectionView.CodexCatalogSyncButton;
    private TextBlock CodexIntegrationStatusText => CodexConnectionView.CodexIntegrationStatusText;
    private ToggleSwitch CodexUnifiedContextSwitch => CodexConnectionView.CodexUnifiedContextSwitch;
    private ComboBox CodexUnifiedContextComboBox => CodexConnectionView.CodexUnifiedContextComboBox;
    private ComboBox CodexNativeSubagentModelComboBox => CodexConnectionView.CodexNativeSubagentModelComboBox;
    private ComboBox CodexNativeSubagentReasoningEffortComboBox => CodexConnectionView.CodexNativeSubagentReasoningEffortComboBox;
    private ComboBox CodexSubagentModeComboBox => CodexConnectionView.CodexSubagentModeComboBox;
    private ComboBox CodexSubagentModelComboBox => CodexConnectionView.CodexSubagentModelComboBox;
    private ComboBox CodexSubagentReasoningEffortComboBox => CodexConnectionView.CodexSubagentReasoningEffortComboBox;
    private TextBlock CodexSubagentStatusText => CodexConnectionView.CodexSubagentStatusText;
    private Button CodexSubagentApplyButton => CodexConnectionView.CodexSubagentApplyButton;

    public CodexConnectionPanel CodexConnectionView { get; }
    public List<(string Title, string Detail, Exception? Error)> Messages { get; } = [];

    public MainPage(
        CodexConnectionPanel panel,
        SqliteGatewayConfigurationRepository repository,
        IDataDirectoryProvider dataDirectories,
        string profileDirectory)
    {
        CodexConnectionView = panel;
        _repository = repository;
        _dataDirectories = dataDirectories;
        _codexIntegrationManager = new CodexIntegrationManager(() => profileDirectory);
        CodexNativeSubagentModelComboBox.SelectionChanged += CodexNativeSubagentModelComboBox_SelectionChanged;
        CodexNativeSubagentReasoningEffortComboBox.SelectionChanged += CodexNativeSubagentReasoningEffortComboBox_SelectionChanged;
        CodexNativeContextComboBox.SelectionChanged += CodexNativeContextComboBox_SelectionChanged;
        CodexSubagentModeComboBox.SelectionChanged += CodexSubagentModeComboBox_SelectionChanged;
        CodexSubagentModelComboBox.SelectionChanged += CodexSubagentModelComboBox_SelectionChanged;
        CodexSubagentReasoningEffortComboBox.SelectionChanged += CodexSubagentReasoningEffortComboBox_SelectionChanged;
        _subagentAutoSaveTimer.Tick += SubagentAutoSaveTimer_Tick;
        CodexSubagentApplyButton.Click += CodexSubagentApplyButton_Click;
        CodexNativeContextApplyButton.Click += CodexNativeContextApplyButton_Click;
        CodexNativeContextRemoveButton.Click += CodexNativeContextRemoveButton_Click;
        CodexUnifiedContextSwitch.IsEnabled = true;
        CodexUnifiedContextSwitch.IsOn = false;
        SetCodexIntegrationBusy(false);
    }

    public async Task InitializeForTestAsync()
    {
        _snapshot = await _repository.LoadAsync();
        await LoadCodexNativeContextAsync();
        await InitializeCodexSubagentSettingsAsync();
        _nativeSubagentModels =
        [
            new CodexNativeModel("gpt-6-luna", "GPT-6 Luna", ["low", "medium", "high"]),
            new CodexNativeModel("gpt-6-sol", "GPT-6 Sol", ["medium", "high"])
        ];
        _nativeSubagentCatalogLoaded = true;
        PopulateSubagentModelComboBox();
        await RefreshCodexSubagentStatusAsync();
    }

    private ComboBox CodexNativeContextComboBox => CodexConnectionView.CodexNativeContextComboBox;
    private TextBlock CodexNativeContextStatusText => CodexConnectionView.CodexNativeContextStatusText;
    private Button CodexNativeContextApplyButton => CodexConnectionView.CodexNativeContextApplyButton;
    private Button CodexNativeContextRemoveButton => CodexConnectionView.CodexNativeContextRemoveButton;

    public void SetNativeSubagentCatalogForTestAsync(params CodexNativeModel[] models)
    {
        _nativeSubagentModels = models;
        _nativeSubagentCatalogLoaded = true;
    }

    public string ModelComboStateForTest() =>
        $"count={CodexSubagentModelComboBox.Items.Count};loaded={_nativeSubagentCatalogLoaded};models={_nativeSubagentModels.Count};mode={_subagentMode};config={_codexIntegrationManager.GetStatus().ConfigStatus};subagent={_codexIntegrationManager.GetSubagentStatus().ConfigStatus};error={SubagentConfiguration.LoadError?.GetType().Name ?? "none"};message={SubagentConfiguration.LoadError?.Message ?? "none"};choices={string.Join(" | ", CodexSubagentModelComboBox.Items.Cast<ComboBoxItem>().Select(static item => item.Content?.ToString() ?? "null"))}";

    public async Task RefreshSnapshotAndModelListForTestAsync()
    {
        _snapshot = await _repository.LoadAsync();
        await RefreshCodexSubagentModelListIfLoadedAsync();
    }

    public IReadOnlyList<CodexSubagentModelCandidate> ApprovedStatisticsRows { get; set; } = [];
    private Task<IReadOnlyList<CodexSubagentModelCandidate>> GetStatisticsSubagentModelsAsync(
        StoredGatewaySnapshot snapshot) => Task.FromResult(ApprovedStatisticsRows);

    public CodexSubagentOptions ReadChoiceForTest() => ReadCodexSubagentSelection();
    public void SetBusyForTest(bool busy) => SetCodexIntegrationBusy(busy);
    public void SetSavingModeForTest(bool saving)
    {
        _savingCodexConnectionMode = saving;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
    }
    public void SetSavingContextForTest(bool saving) => _savingCodexUnifiedContext = saving;
    public void SetSavingOrderForTest(bool saving)
    {
        _savingCodexModelOrder = saving;
        SetCodexIntegrationBusy(_codexIntegrationBusy);
    }
    public void InvokeSaveHandlerForTest() => CodexSubagentApplyButton_Click(CodexSubagentApplyButton, new Microsoft.UI.Xaml.RoutedEventArgs());
    public Task FlushAutoSaveForTestAsync() => FlushCodexSubagentAutoSaveAsync();
    public bool AutoSaveFailedForTest => _subagentAutoSaveFailed;
    public string AutoSaveStateForTest =>
        $"pending={_subagentAutoSavePending};failed={_subagentAutoSaveFailed};busy={_codexIntegrationBusy};loading={_loadingSubagentSettings};status={CodexSubagentStatusText.Text};message={string.Join(" | ", Messages.Select(static item => item.Title + ": " + item.Detail))}";
    public void ShowAutoSaveFailureForTest()
    {
        _subagentAutoSaveFailed = true;
        CodexSubagentStatusText.Text = "子代理配置未能自动保存；请检查模型目录与配置后重试。";
        UpdateCodexSubagentAvailability();
    }
    public async Task RejectGatewayModelSaveWhileDisconnectedForTestAsync()
    {
        var settingBefore = await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        var configPath = _codexIntegrationManager.GetStatus().ConfigPath;
        var configBefore = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        var rejected = false;
        try
        {
            await SubagentConfiguration.SaveAsync(SubagentConfiguration.Options with
            {
                FollowMainAgent = false,
                ModelFollowsMain = false,
                ReasoningFollowsMain = false,
                TargetExposedModelId = "fixture-exposed-a",
                TargetProviderModelId = "fixture-direct-model",
                TargetPublicModelId = "fixture-model-a",
                ReasoningEffort = "high",
                ModelSource = CodexSubagentModelSource.Gateway,
            });
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }

        if (!rejected)
            throw new InvalidOperationException("Disconnected Gateway-model save was not rejected.");
        if (settingBefore != await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey) ||
            configBefore != (File.Exists(configPath) ? File.ReadAllText(configPath) : null))
            throw new InvalidOperationException("Rejected disconnected model save changed persisted state.");
        Messages.Add(("未连接网关模型已拒绝", "配置和数据库保持不变。", null));
    }
    public bool IsBusyForTest => _codexIntegrationBusy;
    public CodexIntegrationStatus IntegrationStatusForTest() => _codexIntegrationManager.GetStatus();
    public CodexSubagentOptions SavedOptionsForTest => SubagentConfiguration.Options;

    public async Task ConnectForTestAsync(string catalogJson)
    {
        var choice = ReadCodexSubagentSelection(forGatewayConnection: true);
        await SubagentConfiguration.ApplyIntegrationAsync("dpapi:v1:AQIDBA==", catalogJson, 8317, connect: true, requested: choice);
        RefreshCodexConnectionBadge();
        SetCodexIntegrationBusy(false);
    }

    public async Task RefreshIntegrationForTestAsync(string catalogJson)
    {
        await SubagentConfiguration.ApplyIntegrationAsync("dpapi:v1:AQIDBA==", catalogJson, 8317, connect: false);
        RefreshCodexConnectionBadge();
        SetCodexIntegrationBusy(false);
    }

    public async Task RestoreForTestAsync()
    {
        await SubagentConfiguration.RestoreAsync();
        SetCodexIntegrationBusy(false);
    }

    private void ShowAsyncEventFailure(Exception error) =>
        Messages.Add(("UI event failure", error.GetType().Name, error));

    // Model reordering is exercised separately by CodexConnectionSmoke.
    private void UpdateCodexModelOrderButtons() { }

    private Task ShowMessageAsync(string title, string detail, Exception? error)
    {
        Messages.Add((title, detail, error));
        return Task.CompletedTask;
    }
}
