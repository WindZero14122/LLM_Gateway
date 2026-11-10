using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private WebDavSyncCoordinator? _syncCoordinator;

    private async Task LoadWebDavSyncAsync()
    {
        if (_syncCoordinator is null)
        {
            var syncRepo = new SqliteSyncRepository(_dataDirectories);
            _syncCoordinator = new WebDavSyncCoordinator(syncRepo, _dataDirectories, _secretProtector);
        }

        await WebDavSyncSettingsPanel.InitializeAsync(_syncCoordinator, _secretProtector, _repository);
    }
}
