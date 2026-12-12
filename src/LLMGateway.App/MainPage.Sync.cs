using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.UI.Xaml;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private WebDavSyncCoordinator? _syncCoordinator;

    private async Task LoadWebDavSyncAsync()
    {
        var autoSync = _startGatewayOnLoad ? ((App)Application.Current).WebDavAutoSync : null;
        _syncCoordinator ??= autoSync?.Coordinator ??
            new WebDavSyncCoordinator(new SqliteSyncRepository(_dataDirectories), _dataDirectories, _secretProtector);

        WebDavSyncSettingsPanel.ExternalAutoSyncManaged = autoSync is not null;
        WebDavSyncSettingsPanel.AutoSyncSettingsChanged -= WebDavSyncSettingsPanel_AutoSyncSettingsChanged;
        WebDavSyncSettingsPanel.AutoSyncSettingsChanged += WebDavSyncSettingsPanel_AutoSyncSettingsChanged;
        await WebDavSyncSettingsPanel.InitializeAsync(_syncCoordinator, _secretProtector, _repository);
    }

    private void WebDavSyncSettingsPanel_AutoSyncSettingsChanged(object? sender, EventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_startGatewayOnLoad && ((App)Application.Current).WebDavAutoSync is { } autoSync)
            await autoSync.RefreshScheduleAsync();
    }, nameof(WebDavSyncSettingsPanel_AutoSyncSettingsChanged), ShowAsyncEventFailure);
}
