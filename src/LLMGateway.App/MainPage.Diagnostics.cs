using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure.Diagnostics;
using LLMGateway.Server;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private IDiagnosticStore? _diagnosticStore;
    private bool _diagnosticsSettingsEventsWired;
    private bool? _diagnosticsLookupEnabled;

    private IDiagnosticStore GetDiagnosticStore() => _diagnosticStore ??= new FileDiagnosticStore(_dataDirectories);

    private async Task<bool> ReadDiagnosticsEnabledAsync()
        => string.Equals(await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey),
            "true", StringComparison.Ordinal);

    private async Task LoadDiagnosticsAsync()
    {
        var store = GetDiagnosticStore();
        if (!_diagnosticsSettingsEventsWired)
        {
            DiagnosticsSettingsPanel.RecordsCleared += (_, _) =>
            {
                if (LogsSectionState.IsLoaded)
                    DiagnosticsLookupPanel?.InvalidateReport();
            };
            _diagnosticsSettingsEventsWired = true;
        }

        var enabled = await ReadDiagnosticsEnabledAsync();
        await DiagnosticsSettingsPanel.InitializeAsync(store, true, enabled, async value =>
        {
            await _repository.SetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey, value ? "true" : "false");
            await AfterSaveAsync();
            await LoadDiagnosticsLookupAsync();
        });

        await LoadDiagnosticsLookupAsync(enabled);
    }

    private async Task LoadDiagnosticsLookupAsync(bool? enabled = null)
    {
        if (!LogsSectionState.IsLoaded || DiagnosticsLookupPanel is not { } panel)
            return;

        var current = enabled ?? await ReadDiagnosticsEnabledAsync();
        if (_diagnosticsLookupEnabled == current)
            return;

        await panel.InitializeAsync(GetDiagnosticStore(), false, current);
        _diagnosticsLookupEnabled = current;
    }
}
