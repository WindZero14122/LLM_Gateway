using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure.Diagnostics;
using LLMGateway.Server;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private IDiagnosticStore? _diagnosticStore;

    private async Task LoadDiagnosticsAsync()
    {
        if (_diagnosticStore is null)
        {
            _diagnosticStore = new FileDiagnosticStore(_dataDirectories);
            DiagnosticsSettingsPanel.RecordsCleared += (_, _) => DiagnosticsLookupPanel.InvalidateReport();
        }
        var enabled = string.Equals(await _repository.GetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey), "true", StringComparison.Ordinal);
        await DiagnosticsSettingsPanel.InitializeAsync(_diagnosticStore, true, enabled, async value =>
        {
            await _repository.SetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey, value ? "true" : "false");
            await AfterSaveAsync();
        });
        await DiagnosticsLookupPanel.InitializeAsync(_diagnosticStore, false, enabled);
    }
}
