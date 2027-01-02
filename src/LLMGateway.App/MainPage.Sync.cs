using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private WebDavSyncCoordinator? _syncCoordinator;
    private DispatcherQueueTimer? _webDavSyncStatusToastTimer;

    private async Task LoadWebDavSyncAsync()
    {
        var autoSync = _startGatewayOnLoad ? ((App)Application.Current).WebDavAutoSync : null;
        _syncCoordinator ??= autoSync?.Coordinator ??
            new WebDavSyncCoordinator(new SqliteSyncRepository(_dataDirectories), _dataDirectories, _secretProtector);

        WebDavSyncSettingsPanel.ExternalAutoSyncManaged = autoSync is not null;
        WebDavSyncSettingsPanel.AutoSyncSettingsChanged -= WebDavSyncSettingsPanel_AutoSyncSettingsChanged;
        WebDavSyncSettingsPanel.AutoSyncSettingsChanged += WebDavSyncSettingsPanel_AutoSyncSettingsChanged;
        WebDavSyncSettingsPanel.StatusToastRequested -= WebDavSyncSettingsPanel_StatusToastRequested;
        WebDavSyncSettingsPanel.StatusToastRequested += WebDavSyncSettingsPanel_StatusToastRequested;
        WebDavSyncSettingsPanel.StatusToastDismissRequested -= WebDavSyncSettingsPanel_StatusToastDismissRequested;
        WebDavSyncSettingsPanel.StatusToastDismissRequested += WebDavSyncSettingsPanel_StatusToastDismissRequested;
        await WebDavSyncSettingsPanel.InitializeAsync(_syncCoordinator, _secretProtector, _repository);
    }

    private void WebDavSyncSettingsPanel_AutoSyncSettingsChanged(object? sender, EventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_startGatewayOnLoad && ((App)Application.Current).WebDavAutoSync is { } autoSync)
            await autoSync.RefreshScheduleAsync();
    }, nameof(WebDavSyncSettingsPanel_AutoSyncSettingsChanged), ShowAsyncEventFailure);

    private void WebDavSyncSettingsPanel_StatusToastRequested(string message, InfoBarSeverity severity)
        => ShowWebDavSyncStatusToast(message, severity);

    private void WebDavSyncSettingsPanel_StatusToastDismissRequested(object? sender, EventArgs e)
        => HideWebDavSyncStatusToast();

    private void ShowWebDavSyncStatusToast(string message, InfoBarSeverity severity)
    {
        if (WebDavSyncStatusToastSurface is null || WebDavSyncStatusInfoBar is null)
            return;

        _webDavSyncStatusToastTimer?.Stop();
        WebDavSyncStatusInfoBar.Severity = severity;
        WebDavSyncStatusInfoBar.Title = string.Empty;
        WebDavSyncStatusInfoBar.Message = message;
        if (_latestWindowAppearanceState is { } state)
        {
            MaterialSurface.Apply(WebDavSyncStatusToastSurface, state, floating: true);
            LiquidGlassSurface.SetLensSource(WebDavSyncStatusToastSurface, _lensSource);
        }
        WebDavSyncStatusToastSurface.Visibility = Visibility.Visible;
        WebDavSyncStatusInfoBar.IsOpen = true;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(severity is InfoBarSeverity.Success or InfoBarSeverity.Informational ? 4 : 8);
        timer.IsRepeating = false;
        timer.Tick += (sender, _) => UiAsyncEventGuard.RunSafe(() =>
        {
            if (ReferenceEquals(_webDavSyncStatusToastTimer, sender)) HideWebDavSyncStatusToast();
        }, "MainPage.Sync.StatusToastTimer", ShowAsyncEventFailure);
        _webDavSyncStatusToastTimer = timer;
        timer.Start();
    }

    private void WebDavSyncStatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!sender.IsOpen) HideWebDavSyncStatusToast();
    }

    private void HideWebDavSyncStatusToast()
    {
        _webDavSyncStatusToastTimer?.Stop();
        _webDavSyncStatusToastTimer = null;
        if (WebDavSyncStatusToastSurface is not null)
            WebDavSyncStatusToastSurface.Visibility = Visibility.Collapsed;
        if (WebDavSyncStatusInfoBar is { IsOpen: true })
            WebDavSyncStatusInfoBar.IsOpen = false;
    }
}
