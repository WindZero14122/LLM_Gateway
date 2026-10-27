using LLMGateway.App.Controls;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

/// <summary>Dependency shell for linked production subagent handlers and UI state.</summary>
public sealed partial class MainPage
{
    private readonly SqliteGatewayConfigurationRepository _repository;
    private readonly CodexIntegrationManager _codexIntegrationManager;
    private StoredGatewaySnapshot? _snapshot;
    private bool _codexIntegrationBusy;
    private bool _savingCodexUnifiedContext;
    private bool _codexUnifiedContextLoaded = true;

    private Button CodexIntegrationApplyButton => CodexConnectionView.CodexIntegrationApplyButton;
    private Button CodexIntegrationRestoreButton => CodexConnectionView.CodexIntegrationRestoreButton;
    private TextBlock CodexIntegrationStatusText => CodexConnectionView.CodexIntegrationStatusText;
    private ToggleSwitch CodexUnifiedContextSwitch => CodexConnectionView.CodexUnifiedContextSwitch;
    private ComboBox CodexUnifiedContextComboBox => CodexConnectionView.CodexUnifiedContextComboBox;
    private ComboBox CodexSubagentModelComboBox => CodexConnectionView.CodexSubagentModelComboBox;
    private ComboBox CodexSubagentReasoningEffortComboBox => CodexConnectionView.CodexSubagentReasoningEffortComboBox;
    private TextBlock CodexSubagentStatusText => CodexConnectionView.CodexSubagentStatusText;
    private Button CodexSubagentApplyButton => CodexConnectionView.CodexSubagentApplyButton;

    public CodexConnectionPanel CodexConnectionView { get; }
    public List<(string Title, string Detail, Exception? Error)> Messages { get; } = [];

    public MainPage(CodexConnectionPanel panel, SqliteGatewayConfigurationRepository repository, string profileDirectory)
    {
        CodexConnectionView = panel;
        _repository = repository;
        _codexIntegrationManager = new CodexIntegrationManager(() => profileDirectory);
        CodexSubagentModelComboBox.SelectionChanged += CodexSubagentModelComboBox_SelectionChanged;
        CodexSubagentApplyButton.Click += CodexSubagentApplyButton_Click;
        CodexUnifiedContextSwitch.IsEnabled = true;
        CodexUnifiedContextSwitch.IsOn = false;
        SetCodexIntegrationBusy(false);
    }

    public async Task InitializeForTestAsync()
    {
        _snapshot = await _repository.LoadAsync();
        await InitializeCodexSubagentSettingsAsync();
    }

    public async Task RefreshSnapshotAndModelListForTestAsync()
    {
        _snapshot = await _repository.LoadAsync();
        RefreshCodexSubagentModelListIfLoaded();
    }

    public CodexSubagentOptions ReadChoiceForTest() => ReadCodexSubagentSelection();
    public void SetBusyForTest(bool busy) => SetCodexIntegrationBusy(busy);
    public void SetSavingContextForTest(bool saving) => _savingCodexUnifiedContext = saving;
    public void InvokeSaveHandlerForTest() => CodexSubagentApplyButton_Click(CodexSubagentApplyButton, new Microsoft.UI.Xaml.RoutedEventArgs());
    public bool IsBusyForTest => _codexIntegrationBusy;
    public CodexIntegrationStatus IntegrationStatusForTest() => _codexIntegrationManager.GetStatus();
    public CodexSubagentOptions SavedOptionsForTest => SubagentConfiguration.Options;

    public async Task ConnectForTestAsync(string catalogJson)
    {
        var choice = ReadCodexSubagentSelection();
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

    private Task ShowMessageAsync(string title, string detail, Exception? error)
    {
        Messages.Add((title, detail, error));
        return Task.CompletedTask;
    }
}
