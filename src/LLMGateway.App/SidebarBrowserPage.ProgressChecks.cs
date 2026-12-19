using System.Globalization;
using LLMGateway.Server.ProgressChecks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace LLMGateway.App;

public sealed partial class SidebarBrowserPage : ISidebarBrowserProgressHost
{
    private readonly Dictionary<string, long> _tabDocumentGenerations = new(StringComparer.Ordinal);
    private SidebarProgressCheckCoordinator? _progressCheckCoordinator;
    private Func<SidebarWindowProgressState>? _windowStateProvider;
    private DispatcherQueueTimer? _progressCheckSyncTimer;
    private Button? _stopProgressCheckButton;
    private bool _progressCheckDialogOpen;

    internal void ConfigureProgressChecks(
        ProgressCheckController controller,
        Func<SidebarWindowProgressState> windowStateProvider)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(windowStateProvider);

        _windowStateProvider = windowStateProvider;
        _progressCheckCoordinator = new SidebarProgressCheckCoordinator(
            new ProgressCheckControllerBridge(controller),
            this,
            VerifiedLiveDotRoomAdapter.Instance);
        UpdateProgressCheckMenuState();
    }

    internal void NotifySidebarHidden(string reason)
        => _progressCheckCoordinator?.OnSidebarHiddenOrClosed(reason);

    internal void NotifyPaneActiveChanged(bool isBrowserPaneActive)
    {
        var paneChanged = _isPaneActive != isBrowserPaneActive;
        _isPaneActive = isBrowserPaneActive;
        if (paneChanged)
        {
            foreach (var (id, webView) in _webViews)
                UpdateWebViewMemoryTarget(id, webView);
        }
        if (!isBrowserPaneActive && ToolbarPopup.IsOpen)
        {
            _openActionFlyout?.Hide();
            _tabsFlyout.Hide();
        }
        ApplyToolbarVisibility(_toolbarState.IsExpanded);
        if (!isBrowserPaneActive)
        {
            _progressCheckCoordinator?.SyncExternalState();
            UpdateProgressCheckSyncTimer();
        }
    }

    internal void NotifyExternalProgressChecksStopped()
    {
        _progressCheckCoordinator?.SyncExternalState();
        UpdateProgressCheckMenuState();
        UpdateProgressCheckSyncTimer();
    }

    private void AddProgressCheckActions()
    {
        AddBrowserAction("\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u2026", (_, _) => _ = OpenProgressCheckDialogAsync());
        _stopProgressCheckButton = AddBrowserAction("\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6", (_, _) => _ = StopProgressCheckFromMenuAsync());
        UpdateProgressCheckMenuState();
    }

    private void UpdateProgressCheckMenuState()
    {
        var state = _progressCheckCoordinator?.State ?? SidebarProgressCheckState.Stopped;
        if (_stopProgressCheckButton is not { } button)
        {
            return;
        }

        button.Visibility = state == SidebarProgressCheckState.Stopped ? Visibility.Collapsed : Visibility.Visible;
        button.IsEnabled = state == SidebarProgressCheckState.Armed;
        button.Content = state == SidebarProgressCheckState.Stopping
            ? "\u6b63\u5728\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u2026"
            : "\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6";
        RebuildBrowserActionsLayout();
    }

    private void ShutdownProgressChecks()
    {
        if (_progressCheckSyncTimer is not null)
        {
            _progressCheckSyncTimer.Stop();
            _progressCheckSyncTimer.Tick -= ProgressCheckSyncTimer_Tick;
            _progressCheckSyncTimer = null;
        }

        _progressCheckCoordinator?.OnSidebarHiddenOrClosed("browser_shutdown");
        _tabDocumentGenerations.Clear();
    }

    private long IncrementDocumentGeneration(string tabId)
    {
        var next = _tabDocumentGenerations.TryGetValue(tabId, out var current) ? current + 1 : 1;
        _tabDocumentGenerations[tabId] = next;
        return next;
    }

    private void NotifyProgressCheckWebViewReleased(WebView2 webView)
        => _progressCheckCoordinator?.OnWebViewReleased(webView);

    private void UpdateProgressCheckSyncTimer()
    {
        if (_closed || _progressCheckCoordinator is null)
        {
            _progressCheckSyncTimer?.Stop();
            return;
        }

        if (_progressCheckCoordinator.State == SidebarProgressCheckState.Stopped)
        {
            _progressCheckSyncTimer?.Stop();
            return;
        }

        if (_progressCheckSyncTimer is null)
        {
            _progressCheckSyncTimer = DispatcherQueue.CreateTimer();
            _progressCheckSyncTimer.Interval = TimeSpan.FromSeconds(1);
            _progressCheckSyncTimer.IsRepeating = true;
            _progressCheckSyncTimer.Tick += ProgressCheckSyncTimer_Tick;
        }

        if (!_progressCheckSyncTimer.IsRunning)
        {
            _progressCheckSyncTimer.Start();
        }
    }

    private void ProgressCheckSyncTimer_Tick(DispatcherQueueTimer sender, object args) => UiAsyncEventGuard.RunSafe(() =>
    {
        if (_closed || _progressCheckCoordinator is null)
        {
            sender.Stop();
            return;
        }

        _progressCheckCoordinator.SyncExternalState(((ISidebarBrowserProgressHost)this).CaptureSnapshot());
        UpdateProgressCheckMenuState();
        if (_progressCheckCoordinator.State == SidebarProgressCheckState.Stopped)
        {
            sender.Stop();
        }
    }, nameof(ProgressCheckSyncTimer_Tick));

    private static bool NeedsProgressPreflightRetry(string code)
        => code is "tab_loading" or "document_not_ready" or "webview_unavailable";

    private async Task OpenProgressCheckDialogAsync()
    {
        if (_closed || _progressCheckCoordinator is null || _progressCheckDialogOpen)
        {
            return;
        }

        _progressCheckDialogOpen = true;
        try
        {
            var preflight = await _progressCheckCoordinator.PreflightAsync();
            if (_closed)
            {
                return;
            }

            var status = _progressCheckCoordinator.Status;
            var stateText = status.State switch
            {
                SidebarProgressCheckState.Armed => "\u5df2\u542f\u7528",
                SidebarProgressCheckState.Stopping => "\u6b63\u5728\u505c\u6b62\uff08\u7b49\u5f85\u5f53\u524d\u6267\u884c\u5b8c\u6210\uff09",
                _ => "\u5df2\u505c\u6b62"
            };

            var targetText = status.TargetSummary
                ?? (SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(preflight.Snapshot.ActiveTabUrl, out var parsedRoute, out _)
                    ? $"{preflight.Snapshot.ActiveTabTitle ?? "\u5f53\u524d\u6807\u7b7e\u9875"} ({parsedRoute.Origin}/dots/...)"
                    : string.IsNullOrWhiteSpace(preflight.Snapshot.ActiveTabUrl)
                        ? "\u672a\u6253\u5f00\u7f51\u9875"
                        : (preflight.Snapshot.ActiveTabTitle ?? "\u5f53\u524d\u6807\u7b7e\u9875"));

            var stateBlock = new TextBlock
            {
                Text = $"\u5f53\u524d\u72b6\u6001\uff1a{stateText}",
                TextWrapping = TextWrapping.Wrap
            };
            var targetBlock = new TextBlock
            {
                Text = $"\u76ee\u6807\u6807\u7b7e\u9875\uff1a{targetText}",
                TextWrapping = TextWrapping.Wrap
            };
            var messageBlock = new TextBlock
            {
                Text = $"\u56fa\u5b9a\u53d1\u9001\u6d88\u606f\uff1a{SidebarProgressCheckRoutePolicy.ExactMessage}",
                TextWrapping = TextWrapping.Wrap
            };
            var preflightBlock = new TextBlock
            {
                Text = $"\u9884\u68c0\u7ed3\u679c\uff1a{preflight.Summary}",
                TextWrapping = TextWrapping.Wrap
            };
            var intervalBox = new NumberBox
            {
                Header = "\u68c0\u67e5\u95f4\u9694\uff08\u5206\u949f\uff09",
                Value = status.IntervalMinutes > 0
                    ? status.IntervalMinutes
                    : SidebarProgressCheckRoutePolicy.DefaultIntervalMinutes,
                Minimum = SidebarProgressCheckRoutePolicy.MinimumIntervalMinutes,
                Maximum = SidebarProgressCheckRoutePolicy.MaximumIntervalMinutes,
                SmallChange = 1,
                LargeChange = 5,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                IsEnabled = preflight.CanArm && status.State == SidebarProgressCheckState.Stopped
            };

            var lastStatusBlock = new TextBlock
            {
                Text = SidebarProgressCheckCoordinator.FormatLastStatus(status),
                TextWrapping = TextWrapping.Wrap
            };
            var retryButton = new Button
            {
                Content = "\u91cd\u65b0\u9884\u68c0",
                Visibility = !preflight.CanArm && status.State == SidebarProgressCheckState.Stopped
                    ? Visibility.Visible
                    : Visibility.Collapsed
            };

            const string dotsPage = "https://chatgpt.com/dots";
            var openDotsButton = new Button
            {
                Content = "打开 Dots",
                Visibility = status.State == SidebarProgressCheckState.Stopped
                    ? Visibility.Visible : Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(openDotsButton, "ProgressCheckOpenDots");
            ToolTipService.SetToolTip(openDotsButton, "在侧边栏浏览器的新标签页打开 Dots，不会启用定时检查。");

            var panel = new StackPanel
            {
                Spacing = 10,
                Children = { stateBlock, targetBlock, messageBlock, preflightBlock, lastStatusBlock, intervalBox, retryButton, openDotsButton }
            };

            var dialog = new ContentDialog
            {
                Title = "\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6",
                Content = panel,
                PrimaryButtonText = "\u542f\u7528",
                IsPrimaryButtonEnabled = preflight.CanArm && status.State == SidebarProgressCheckState.Stopped,
                SecondaryButtonText = status.State == SidebarProgressCheckState.Armed ? "\u505c\u6b62" : string.Empty,
                CloseButtonText = "\u5173\u95ed",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };

            using var refreshLifetime = new CancellationTokenSource();
            var refreshing = false;
            var openDotsRequested = false;
            void OnOpenDots(object sender, RoutedEventArgs args)
            {
                if (_closed || openDotsRequested ||
                    _progressCheckCoordinator.State != SidebarProgressCheckState.Stopped)
                    return;
                openDotsRequested = true;
                openDotsButton.IsEnabled = false;
                refreshLifetime.Cancel();
                dialog.Hide();
            }
            async void OnRetry(object sender, RoutedEventArgs args) => await RefreshPreflightAsync();
            async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
            {
                if (NeedsProgressPreflightRetry(preflight.Code) && status.State == SidebarProgressCheckState.Stopped)
                    await RefreshPreflightAsync();
            }

            async Task RefreshPreflightAsync()
            {
                if (refreshing || refreshLifetime.IsCancellationRequested || _closed)
                    return;
                refreshing = true;
                retryButton.IsEnabled = false;
                dialog.IsPrimaryButtonEnabled = false;
                intervalBox.IsEnabled = false;
                var cancellation = refreshLifetime.Token;
                try
                {
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    do
                    {
                        preflightBlock.Text = "\u6b63\u5728\u91cd\u65b0\u9884\u68c0\u2026";
                        preflight = await _progressCheckCoordinator.PreflightAsync(cancellation)
                            .WaitAsync(TimeSpan.FromSeconds(4), cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        preflightBlock.Text = $"\u9884\u68c0\u7ed3\u679c\uff1a{preflight.Summary}";
                        var tabTitle = preflight.Snapshot.ActiveTabTitle ?? "\u5f53\u524d\u6807\u7b7e\u9875";
                        targetBlock.Text = $"\u76ee\u6807\u6807\u7b7e\u9875\uff1a{tabTitle}";
                        if (!NeedsProgressPreflightRetry(preflight.Code) || started.Elapsed >= TimeSpan.FromSeconds(12))
                            break;
                        await Task.Delay(450, cancellation);
                    } while (!_closed);

                    var canArm = !_closed && preflight.CanArm &&
                        _progressCheckCoordinator.State == SidebarProgressCheckState.Stopped;
                    dialog.IsPrimaryButtonEnabled = canArm;
                    intervalBox.IsEnabled = canArm;
                    retryButton.Visibility = canArm ? Visibility.Collapsed : Visibility.Visible;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    // Closing the dialog leaves the timer unarmed.
                }
                catch (Exception)
                {
                    if (!cancellation.IsCancellationRequested && !_closed)
                    {
                        preflightBlock.Text = "\u9884\u68c0\u672a\u5b8c\u6210\uff0c\u8bf7\u91cd\u8bd5\u3002";
                        retryButton.Visibility = Visibility.Visible;
                    }
                }
                finally
                {
                    refreshing = false;
                    if (!cancellation.IsCancellationRequested && !_closed)
                        retryButton.IsEnabled = true;
                }
            }

            retryButton.Click += OnRetry;
            openDotsButton.Click += OnOpenDots;
            dialog.Opened += OnOpened;
            ContentDialogResult result;
            try
            {
                result = await ShowBrowserDialogAsync(dialog);
            }
            finally
            {
                refreshLifetime.Cancel();
                retryButton.Click -= OnRetry;
                openDotsButton.Click -= OnOpenDots;
                dialog.Opened -= OnOpened;
            }
            if (_closed)
            {
                return;
            }

            if (openDotsRequested)
            {
                if (_progressCheckCoordinator.State == SidebarProgressCheckState.Stopped)
                    CreateTab(dotsPage, "Dots");
                return;
            }

            if (result == ContentDialogResult.Secondary)
            {
                var stoppedState = await _progressCheckCoordinator.StopAsync("user_stopped");
                ShowStatus(SidebarProgressCheckCoordinator.FormatStopMessage(stoppedState), isError: false);
                return;
            }

            if (result != ContentDialogResult.Primary)
            {
                return;
            }

            if (!preflight.CanArm || preflight.CandidateTarget is null)
            {
                ShowStatus(preflight.Summary, isError: true);
                return;
            }

            var rawMinutes = double.IsFinite(intervalBox.Value)
                ? (int)Math.Round(intervalBox.Value, MidpointRounding.AwayFromZero)
                : -1;
            var armOutcome = await _progressCheckCoordinator.TryArmAsync(rawMinutes, preflight.CandidateTarget);
            ShowStatus(armOutcome.Message, isError: !armOutcome.Armed);
        }
        catch (Exception)
        {
            if (!_closed)
            {
                ShowStatus("\u65e0\u6cd5\u6253\u5f00\u6216\u66f4\u65b0\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002", isError: true);
            }
        }
        finally
        {
            _progressCheckDialogOpen = false;
            UpdateProgressCheckMenuState();
            UpdateProgressCheckSyncTimer();
        }
    }

    private async Task StopProgressCheckFromMenuAsync()
    {
        if (_closed || _progressCheckCoordinator is null)
        {
            return;
        }

        try
        {
            var stoppedState = await _progressCheckCoordinator.StopAsync("user_stopped");
            if (!_closed)
            {
                ShowStatus(SidebarProgressCheckCoordinator.FormatStopMessage(stoppedState), isError: false);
            }
        }
        catch (Exception)
        {
            if (!_closed)
            {
                ShowStatus("\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u5931\u8d25\u3002", isError: true);
            }
        }
        finally
        {
            UpdateProgressCheckMenuState();
            UpdateProgressCheckSyncTimer();
        }
    }

    Task<T> ISidebarBrowserProgressHost.RunOnUiThreadAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DispatcherQueue.HasThreadAccess)
        {
            return Task.FromResult(action());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                tcs.TrySetResult(action());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetCanceled(cancellationToken);
        }

        return tcs.Task;
    }

    Task ISidebarBrowserProgressHost.RunOnUiThreadAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DispatcherQueue.HasThreadAccess)
        {
            return action();
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                await action();
                tcs.TrySetResult();
            }
            catch (OperationCanceledException ex)
            {
                tcs.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, nameof(ISidebarBrowserProgressHost.RunOnUiThreadAsync), ex => tcs.TrySetException(ex))))
        {
            tcs.TrySetCanceled(cancellationToken);
        }

        return tcs.Task;
    }

    SidebarBrowserTargetSnapshot ISidebarBrowserProgressHost.CaptureSnapshot()
    {
        var windowState = _windowStateProvider?.Invoke() ?? new SidebarWindowProgressState(
            IsOpen: false,
            IsVisible: false,
            IsMinimized: false,
            IsForeground: false,
            IsBrowserPaneActive: false,
            IsProjectPickerOpen: false,
            IsGatewayRunning: false,
            IsMcpEnabled: false,
            HasEnabledLocalApiKey: false);

        var activeTab = _tabs.ActiveTab;
        WebView2? webView = null;
        CoreWebView2? core = null;
        long generation = 0;
        if (activeTab is not null)
        {
            _tabDocumentGenerations.TryGetValue(activeTab.Id, out generation);
            if (_webViews.TryGetValue(activeTab.Id, out webView))
            {
                core = webView.CoreWebView2;
            }
        }

        var liveUrl = core is not null && SidebarBrowserAddress.IsWebAddress(core.Source)
            ? core.Source
            : activeTab?.Url;

        var blockingOverlay = windowState.IsProjectPickerOpen ||
                              FindBar.Visibility == Visibility.Visible ||
                              _openActionFlyout is not null ||
                              _tabsFlyout.IsOpen;
        var toolbarPopupOpen = ToolbarPopup.IsOpen;
        var activeModalOpen = _pendingBrowserDialogs > 0 ||
                              windowState.IsModalDialogOpen ||
                              GatewayDialog.HasActiveDialog(XamlRoot) ||
                              HasOpenModalDialogPopup(XamlRoot);

        return new SidebarBrowserTargetSnapshot(
            IsSidebarOpen: !_closed && windowState.IsOpen,
            IsSidebarVisible: !_closed && windowState.IsVisible && Visibility == Visibility.Visible,
            IsSidebarMinimized: windowState.IsMinimized,
            IsSidebarForeground: windowState.IsForeground,
            IsBrowserPaneActive: windowState.IsBrowserPaneActive,
            IsBlockingOverlayOpen: blockingOverlay,
            IsGatewayRunning: windowState.IsGatewayRunning,
            IsMcpEnabled: windowState.IsMcpEnabled,
            HasEnabledLocalApiKey: windowState.HasEnabledLocalApiKey,
            ActiveTabId: activeTab?.Id,
            ActiveTabTitle: activeTab?.Title,
            ActiveTabUrl: liveUrl,
            IsActiveTabLoading: activeTab is not null && _loadingTabs.Contains(activeTab.Id),
            WebViewToken: webView,
            CoreWebViewToken: core,
            DocumentGeneration: generation,
            IsToolbarPopupOpen: toolbarPopupOpen,
            IsActiveModalOpen: activeModalOpen);
    }

    private bool HasOpenModalDialogPopup(XamlRoot? xamlRoot)
    {
        if (xamlRoot is null)
        {
            return false;
        }

        foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (!popup.IsOpen || ReferenceEquals(popup, ToolbarPopup))
            {
                continue;
            }

            if (popup.Child is ContentDialog ||
                (popup.Child is DependencyObject child && FindVisualChild<ContentDialog>(child) is not null))
            {
                return true;
            }
        }

        return false;
    }

    Task<string> ISidebarBrowserProgressHost.LaunchExecuteScriptAsync(
        object webViewToken,
        object coreWebViewToken,
        string script)
    {
        if (_closed ||
            _tabs.ActiveTab is not { } activeTab ||
            !_webViews.TryGetValue(activeTab.Id, out var webView) ||
            !ReferenceEquals(webView, webViewToken) ||
            webView.CoreWebView2 is not { } core ||
            !ReferenceEquals(core, coreWebViewToken))
        {
            throw new InvalidOperationException("Target WebView2 instance is no longer active.");
        }

        // Launch immediately and return the WinRT ExecuteScriptAsync task without canceling the wait.
        return core.ExecuteScriptAsync(script).AsTask();
    }

    void ISidebarBrowserProgressHost.OnStatusChanged(SidebarProgressCheckStatusSnapshot status)
    {
        if (_closed)
        {
            return;
        }

        void Apply()
        {
            if (_closed)
            {
                return;
            }
            UpdateProgressCheckMenuState();
            UpdateProgressCheckSyncTimer();
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Apply);
        }
    }
}
