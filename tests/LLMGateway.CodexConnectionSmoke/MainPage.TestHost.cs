using LLMGateway.App.Controls;
using LLMGateway.Core;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

/// <summary>
/// Test-only dependency shell for the linked production MainPage.CodexContextWindow.cs.
/// Load, save, rollback and revision checks are compiled from production, not reimplemented.
/// This is deliberately not the production Page or its integration/database implementation.
/// </summary>
public sealed partial class MainPage
{
    private readonly CodexConnectionPanel _panel;
    private readonly ContextSettingsFixtureRepository _repository;
    private readonly ContextSettingsFixtureIntegration _codexIntegrationManager = new();
    private bool _codexIntegrationBusy;
    private CodexCatalogSyncState CodexSyncState => new(_codexIntegrationBusy, false, _savingCodexUnifiedContext, false, false);
    private ToggleSwitch CodexUnifiedContextSwitch => _panel.CodexUnifiedContextSwitch;
    private ComboBox CodexUnifiedContextComboBox => _panel.CodexUnifiedContextComboBox;
    private TextBlock CodexUnifiedContextStatusText => _panel.CodexUnifiedContextStatusText;

    public MainPage(CodexConnectionPanel panel, ContextSettingsFixtureRepository repository)
    {
        _panel = panel;
        _repository = repository;
        SetCodexIntegrationBusy(false);
    }

    public CodexContextWindowSettings SavedSettings => _savedCodexUnifiedContext;
    public bool IsSaving => _savingCodexUnifiedContext;
    public int ReloadCount { get; private set; }
    public int CatalogSyncRequestCount { get; private set; }
    public int CatalogSyncCount { get; private set; }
    public Exception? NextCatalogSyncError { get; set; }
    public ContextSettingsFixtureGate? NextCatalogSyncGate { get; set; }
    public CodexCatalogSyncOutcome NextCatalogSyncOutcome { get; set; } = CodexCatalogSyncOutcome.SynchronizedAwaitingRestart;
    public List<(string Title, string Detail, Exception Error)> Messages { get; } = [];

    // These wrappers enter the real private methods. No copy of persistence policy lives here.
    public Task LoadSettingsForTestAsync() => LoadCodexUnifiedContextSettingAsync();
    public Task SaveCurrentSelectionForTestAsync() => SaveCodexUnifiedContextAsync();

    public Task SaveSettingsForTestAsync(bool enabled, int tokens)
    {
        CodexUnifiedContextSwitch.IsOn = enabled;
        CodexUnifiedContextComboBox.SelectedItem = CodexUnifiedContextComboBox.Items.Cast<ComboBoxItem>()
            .Single(item => Equals(item.Tag, tokens));
        return SaveCodexUnifiedContextAsync();
    }

    public void SetIntegrationAppliedForTest(bool applied) => _codexIntegrationManager.IsApplied = applied;

    // Dependency ports: these stand in for unrelated MainPage members and perform no I/O.
    private void SetCodexIntegrationBusy(bool busy)
    {
        _codexIntegrationBusy = busy;
        CodexUnifiedContextSwitch.IsEnabled = _codexUnifiedContextLoaded && !busy && !_savingCodexUnifiedContext;
        CodexUnifiedContextComboBox.IsEnabled = _codexUnifiedContextLoaded && !busy && !_savingCodexUnifiedContext && CodexUnifiedContextSwitch.IsOn;
    }

    private Task ReloadAsync()
    {
        ReloadCount++;
        return LoadCodexUnifiedContextSettingAsync();
    }

    private async Task<CodexCatalogSyncOutcome> RefreshCodexCatalogAfterModelSaveAsync(
        CodexCatalogSyncOrigin origin = CodexCatalogSyncOrigin.Normal)
    {
        if (CodexSyncState.IsBlocked(origin)) return CodexCatalogSyncOutcome.Busy;
        CatalogSyncRequestCount++;
        if (!_codexIntegrationManager.IsApplied) return CodexCatalogSyncOutcome.NotConnected;
        CatalogSyncCount++;
        if (NextCatalogSyncGate is { } gate)
        {
            NextCatalogSyncGate = null;
            await gate.WaitAsync();
        }
        if (NextCatalogSyncError is { } error)
        {
            NextCatalogSyncError = null;
            throw error;
        }
        var outcome = NextCatalogSyncOutcome;
        NextCatalogSyncOutcome = CodexCatalogSyncOutcome.SynchronizedAwaitingRestart;
        return outcome;
    }

    private void ShowAsyncEventFailure(Exception error) =>
        Messages.Add(("UI event failure", error.GetType().Name, error));

    private Task ShowMessageAsync(string title, string detail, Exception error)
    {
        Messages.Add((title, detail, error));
        return Task.CompletedTask;
    }
}

public sealed class ContextSettingsFixtureIntegration
{
    public bool IsApplied { get; set; }
    public ContextSettingsFixtureStatus GetStatus() => new(IsApplied);
}

public sealed record ContextSettingsFixtureStatus(bool IsApplied);

/// <summary>One-shot asynchronous hold, released explicitly by the test on the UI thread.</summary>
public sealed class ContextSettingsFixtureGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => _entered.Task;
    public void Release() => _release.TrySetResult();
    public Task WaitAsync()
    {
        _entered.TrySetResult();
        return _release.Task;
    }
}

/// <summary>Memory-only batch repository with deterministic stale reads and delayed/failing writes.</summary>
public sealed class ContextSettingsFixtureRepository
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
    public ContextSettingsFixtureGate? NextReadGate { get; set; }
    public ContextSettingsFixtureGate? NextWriteGate { get; set; }
    public Exception? NextWriteError { get; set; }
    public List<string[]> ReadKeys { get; } = [];
    public List<IReadOnlyDictionary<string, string>> WriteAttempts { get; } = [];
    public List<IReadOnlyDictionary<string, string>> CommittedWrites { get; } = [];

    public CodexContextWindowSettings PersistedSettings => CodexContextWindowSettings.FromSettings(_values);

    public async Task<IReadOnlyDictionary<string, string?>> GetAppSettingsAsync(IEnumerable<string> keys)
    {
        var requestedKeys = keys.ToArray();
        ReadKeys.Add(requestedKeys);
        // Capture before awaiting. Releasing this read after a save really returns old data.
        var snapshot = requestedKeys.ToDictionary(key => key,
            key => _values.TryGetValue(key, out var value) ? value : null, StringComparer.Ordinal);
        if (NextReadGate is { } gate)
        {
            NextReadGate = null;
            await gate.WaitAsync();
        }
        return snapshot;
    }

    public async Task SetAppSettingsAsync(IReadOnlyDictionary<string, string> values)
    {
        var batch = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        WriteAttempts.Add(batch);
        if (NextWriteGate is { } gate)
        {
            NextWriteGate = null;
            await gate.WaitAsync();
        }
        if (NextWriteError is { } error)
        {
            NextWriteError = null;
            throw error;
        }
        foreach (var pair in batch) _values[pair.Key] = pair.Value;
        CommittedWrites.Add(batch);
    }
}
