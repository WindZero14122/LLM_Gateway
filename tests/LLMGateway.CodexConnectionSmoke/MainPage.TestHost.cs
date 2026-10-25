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
    private ToggleSwitch CodexUnifiedContextSwitch => _panel.CodexUnifiedContextSwitch;
    private ComboBox CodexUnifiedContextComboBox => _panel.CodexUnifiedContextComboBox;
    private TextBlock CodexUnifiedContextStatusText => _panel.CodexUnifiedContextStatusText;
    private ToggleSwitch CodexPortableContextSwitch => _panel.CodexPortableContextSwitch;
    private TextBlock CodexSessionTitlePrefixDescriptionText => _panel.CodexSessionTitlePrefixDescriptionText;
    private ToggleSwitch CodexSessionTitlePrefixSwitch => _panel.CodexSessionTitlePrefixSwitch;

    public MainPage(CodexConnectionPanel panel, ContextSettingsFixtureRepository repository)
    {
        _panel = panel;
        _repository = repository;
        _panel.CodexSessionTitlePrefixSwitch.Toggled += CodexSessionTitlePrefixSwitch_Toggled;
        SetCodexIntegrationBusy(false);
    }

    public CodexContextWindowSettings SavedSettings => _savedCodexUnifiedContext;
    public bool IsSaving => _savingCodexUnifiedContext;
    public bool IsSavingSessionTitle => _savingCodexSessionTitlePrefix;
    public int ReloadCount { get; private set; }
    public int ReloadRequestCount { get; private set; }
    public int CatalogSyncCount { get; private set; }
    public Exception? NextCatalogSyncError { get; set; }
    public ContextSettingsFixtureGate? NextCatalogSyncGate { get; set; }
    public List<(string Title, string Detail, Exception Error)> Messages { get; } = [];

    // These wrappers enter the real private methods. No copy of persistence policy lives here.
    public Task LoadSettingsForTestAsync() => LoadCodexUnifiedContextSettingAsync();
    public Task LoadTitleSettingForTestAsync() => LoadCodexSessionTitlePrefixSettingAsync();
    public void RefreshTitleAvailabilityForTest() => RefreshCodexSessionTitlePrefixAvailability();
    public Task SaveCurrentSelectionForTestAsync() => SaveCodexUnifiedContextAsync();

    public Task SaveSettingsForTestAsync(bool enabled, int tokens)
    {
        CodexUnifiedContextSwitch.IsOn = enabled;
        CodexUnifiedContextComboBox.SelectedItem = CodexUnifiedContextComboBox.Items.Cast<ComboBoxItem>()
            .Single(item => Equals(item.Tag, tokens));
        return SaveCodexUnifiedContextAsync();
    }

    public void SetIntegrationAppliedForTest(bool applied)
    {
        _codexIntegrationManager.ConfigStatus = applied ? CodexUserConfigStatus.Applied : CodexUserConfigStatus.NotApplied;
        _codexIntegrationManager.SupportFilesPresent = applied;
    }
    public void SetIntegrationForTest(CodexUserConfigStatus status, bool supportFilesPresent)
    {
        _codexIntegrationManager.ConfigStatus = status;
        _codexIntegrationManager.SupportFilesPresent = supportFilesPresent;
    }
    public void SetPortableContextForTest(bool enabled) => CodexPortableContextSwitch.IsOn = enabled;
    public void SaveCurrentTitleSelectionForTest() => CodexSessionTitlePrefixSwitch_Toggled(CodexSessionTitlePrefixSwitch, null!);
    public int TitleReloadCount { get; private set; }
    public int TitleGatewayReloadCount { get; private set; }

    private Task AfterSaveAsync()
    {
        TitleReloadCount++;
        TitleGatewayReloadCount++;
        return Task.CompletedTask;
    }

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

    private string? RequestGatewayReload() => "fixture-reload-" + ++ReloadRequestCount;

    private async Task RefreshCodexCatalogAfterModelSaveAsync(string? token)
    {
        if (token is null) throw new InvalidOperationException("Fixture reload token was not supplied.");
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
    }

    private Task ShowMessageAsync(string title, string detail, Exception error)
    {
        Messages.Add((title, detail, error));
        return Task.CompletedTask;
    }
}

public sealed class ContextSettingsFixtureIntegration
{
    public CodexUserConfigStatus ConfigStatus { get; set; }
    public bool SupportFilesPresent { get; set; }
    public bool IsApplied => ConfigStatus == CodexUserConfigStatus.Applied;
    public ContextSettingsFixtureStatus GetStatus() => new(ConfigStatus, SupportFilesPresent);
}

public sealed record ContextSettingsFixtureStatus(CodexUserConfigStatus ConfigStatus, bool SupportFilesPresent)
{
    public bool IsApplied => ConfigStatus == CodexUserConfigStatus.Applied;
}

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
    public int SingleKeyReads { get; private set; }
    public ContextSettingsFixtureGate? NextReadGate { get; set; }
    public ContextSettingsFixtureGate? NextWriteGate { get; set; }
    public Exception? NextWriteError { get; set; }
    public List<string[]> ReadKeys { get; } = [];
    public List<IReadOnlyDictionary<string, string>> WriteAttempts { get; } = [];
    public List<IReadOnlyDictionary<string, string>> CommittedWrites { get; } = [];

    public CodexContextWindowSettings PersistedSettings => CodexContextWindowSettings.FromSettings(_values);
    public string? PersistedValue(string key) => _values.TryGetValue(key, out var value) ? value : null;

    public void Seed(string key, string? value) => _values[key] = value;

    public Task<string?> GetAppSettingAsync(string key)
    {
        SingleKeyReads++;
        _values.TryGetValue(key, out var value);
        return Task.FromResult(value);
    }

    public async Task SetAppSettingAsync(string key, string value)
    {
        await SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value });
    }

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
