using System.Globalization;

namespace LLMGateway.App;

internal sealed class SidebarProgressCheckCoordinator
{
    private readonly ISidebarProgressCheckController _controller;
    private readonly ISidebarBrowserProgressHost _host;
    private readonly ISidebarDotRoomAdapter _roomAdapter;
    private readonly object _sync = new();

    private PinnedSidebarProgressTarget? _pinnedTarget;
    private int _intervalMinutes = SidebarProgressCheckRoutePolicy.DefaultIntervalMinutes;
    private long _armGeneration;
    private SidebarProgressCheckStatusSnapshot _status = new(
        SidebarProgressCheckState.Stopped,
        SidebarProgressCheckRoutePolicy.DefaultIntervalMinutes,
        null,
        null,
        null,
        null);

    public SidebarProgressCheckCoordinator(
        ISidebarProgressCheckController controller,
        ISidebarBrowserProgressHost host,
        ISidebarDotRoomAdapter? roomAdapter = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _roomAdapter = roomAdapter ?? VerifiedLiveDotRoomAdapter.Instance;
    }

    public SidebarProgressCheckState State => _controller.State;

    public PinnedSidebarProgressTarget? PinnedTarget
    {
        get
        {
            lock (_sync)
            {
                return _pinnedTarget;
            }
        }
    }

    public SidebarProgressCheckStatusSnapshot Status
    {
        get
        {
            SidebarProgressCheckStatusSnapshot snapshot;
            lock (_sync)
            {
                snapshot = _status;
            }

            // Read _controller.State outside _sync to preserve lock ordering (_controller -> _sync).
            var state = _controller.State;
            return snapshot with { State = state };
        }
    }

    public async Task<SidebarProgressCheckPreflightResult> PreflightAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await _host.RunOnUiThreadAsync(() => _host.CaptureSnapshot(), cancellationToken);
        if (!TryValidateDesktopSnapshot(
                snapshot,
                requireFocusAndForeground: false,
                requireLiveOverlayClear: false,
                out var desktopCode,
                out var desktopReason,
                out var route))
        {
            return new SidebarProgressCheckPreflightResult(
                CanArm: false,
                IsDryRunOnly: !_roomAdapter.IsProductionReady,
                Code: desktopCode,
                Summary: desktopReason,
                Snapshot: snapshot,
                CandidateTarget: null);
        }

        if (!_roomAdapter.IsProductionReady || _roomAdapter.TryGetSpec() is not { } spec)
        {
            var unavailableReason = _roomAdapter.UnavailableReason ??
                "\u5c1a\u672a\u9a8c\u8bc1\u771f\u5b9e Dot \u623f\u95f4\u9002\u914d\u5668\uff0c\u751f\u4ea7\u542f\u7528\u4e0d\u53ef\u7528\u3002";
            return new SidebarProgressCheckPreflightResult(
                CanArm: false,
                IsDryRunOnly: true,
                Code: "room_adapter_unverified",
                Summary: unavailableReason,
                Snapshot: snapshot,
                CandidateTarget: null);
        }

        if (snapshot.WebViewToken is null || snapshot.CoreWebViewToken is null || string.IsNullOrWhiteSpace(snapshot.ActiveTabId))
        {
            return new SidebarProgressCheckPreflightResult(
                CanArm: false,
                IsDryRunOnly: false,
                Code: "webview_unavailable",
                Summary: "\u5f53\u524d\u6807\u7b7e\u9875 WebView2 \u5c1a\u672a\u5c31\u7eea\u3002",
                Snapshot: snapshot,
                CandidateTarget: null);
        }

        var script = SidebarProgressCheckScript.BuildPreflightScript(spec, route!);
        string rawResult;
        try
        {
            rawResult = await await _host.RunOnUiThreadAsync(
                () => _host.LaunchExecuteScriptAsync(snapshot.WebViewToken, snapshot.CoreWebViewToken, script),
                cancellationToken);
        }
        catch (Exception)
        {
            return new SidebarProgressCheckPreflightResult(
                CanArm: false,
                IsDryRunOnly: false,
                Code: "preflight_script_failed",
                Summary: "\u9875\u9762\u9884\u68c0\u811a\u672c\u6267\u884c\u5931\u8d25\u3002",
                Snapshot: snapshot,
                CandidateTarget: null);
        }

        var parsed = SidebarProgressCheckScript.ParseScriptResult(rawResult);
        if (!parsed.Ok || string.IsNullOrWhiteSpace(parsed.RoomMarker) || parsed.TimeOrigin is null || parsed.ArticleCount <= 0)
        {
            return new SidebarProgressCheckPreflightResult(
                CanArm: false,
                IsDryRunOnly: false,
                Code: parsed.Code,
                Summary: FormatScriptFailureMessage(parsed.Code),
                Snapshot: snapshot,
                CandidateTarget: null);
        }

        var postSnapshot = await _host.RunOnUiThreadAsync(() => _host.CaptureSnapshot(), cancellationToken);
        if (!SnapshotsMatchForPin(snapshot, postSnapshot))
        {
            return new SidebarProgressCheckPreflightResult(
                CanArm: false,
                IsDryRunOnly: false,
                Code: "target_changed_during_preflight",
                Summary: "\u9884\u68c0\u671f\u95f4\u6807\u7b7e\u9875\u6216\u9875\u9762\u5df2\u53d8\u5316\uff0c\u8bf7\u91cd\u8bd5\u3002",
                Snapshot: postSnapshot,
                CandidateTarget: null);
        }

        var target = new PinnedSidebarProgressTarget(
            postSnapshot.ActiveTabId!,
            postSnapshot.ActiveTabTitle ?? "\u5f53\u524d Dot \u4f1a\u8bdd",
            postSnapshot.WebViewToken!,
            postSnapshot.CoreWebViewToken!,
            postSnapshot.DocumentGeneration,
            route!,
            parsed.TimeOrigin.Value,
            parsed.RoomMarker);

        return new SidebarProgressCheckPreflightResult(
            CanArm: true,
            IsDryRunOnly: false,
            Code: "preflight_ok",
            Summary: string.Format(
                CultureInfo.InvariantCulture,
                "\u5df2\u901a\u8fc7\u9884\u68c0\uff08\u5df2\u9a8c\u8bc1\u5f53\u524d Dot \u623f\u95f4\u8eab\u4efd\uff0c\u5171 {0} \u6761\u4e00\u81f4\u6d88\u606f\uff09\u3002",
                parsed.ArticleCount),
            Snapshot: postSnapshot,
            CandidateTarget: target);
    }

    public async Task<(bool Armed, string Code, string Message)> TryArmAsync(
        int intervalMinutes,
        PinnedSidebarProgressTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!_roomAdapter.IsProductionReady || _roomAdapter.TryGetSpec() is null)
        {
            var reason = _roomAdapter.UnavailableReason ??
                "\u5c1a\u672a\u9a8c\u8bc1\u771f\u5b9e Dot \u623f\u95f4\u9002\u914d\u5668\uff0c\u65e0\u6cd5\u542f\u7528\u3002";
            PublishStatus("room_adapter_unverified", reason);
            return (false, "room_adapter_unverified", reason);
        }

        if (!SidebarProgressCheckRoutePolicy.TryValidateIntervalMinutes(intervalMinutes, out var interval, out var intervalError))
        {
            return (false, "invalid_interval", intervalError);
        }

        var snapshot = await _host.RunOnUiThreadAsync(() => _host.CaptureSnapshot(), cancellationToken);
        if (!snapshot.IsGatewayRunning)
        {
            const string msg = "\u672c\u5730\u7f51\u5173\u672a\u8fd0\u884c\uff0c\u65e0\u6cd5\u901a\u8fc7 MCP \u505c\u6b62\uff0c\u5df2\u7981\u7528\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            return (false, "gateway_not_running", msg);
        }

        if (!snapshot.IsMcpEnabled)
        {
            const string msg = "\u672c\u5730 MCP \u670d\u52a1\u672a\u542f\u7528\uff0c\u65e0\u6cd5\u901a\u8fc7 MCP \u505c\u6b62\uff0c\u5df2\u7981\u7528\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            return (false, "mcp_disabled", msg);
        }

        if (!snapshot.HasEnabledLocalApiKey)
        {
            const string msg = "\u672a\u542f\u7528\u53ef\u7528\u7684 Local API Key\uff0c\u65e0\u6cd5\u901a\u8fc7\u53d7\u9274\u6743\u7684\u672c\u5730 MCP \u505c\u6b62\uff0c\u5df2\u7981\u7528\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            return (false, "local_api_key_unavailable", msg);
        }

        if (!MatchesPinnedTarget(snapshot, target))
        {
            const string msg = "\u76ee\u6807\u6807\u7b7e\u9875\u6216\u6587\u6863\u5df2\u53d8\u5316\uff0c\u8bf7\u91cd\u65b0\u9884\u68c0\u540e\u542f\u7528\u3002";
            return (false, "target_changed", msg);
        }

        long generation;
        lock (_sync)
        {
            generation = ++_armGeneration;
            _pinnedTarget = target;
            _intervalMinutes = intervalMinutes;
        }

        var armed = _controller.TryArm(interval, (lease, attemptCt) => ExecuteAttemptAsync(generation, lease, attemptCt));
        if (!armed)
        {
            lock (_sync)
            {
                if (_armGeneration == generation)
                {
                    _pinnedTarget = null;
                }
            }
            const string busyMsg = "\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u5f53\u524d\u5df2\u5728\u8fd0\u884c\u6216\u6b63\u5728\u505c\u6b62\u3002";
            return (false, "already_armed", busyMsg);
        }

        bool invalidatedDuringArm;
        lock (_sync)
        {
            invalidatedDuringArm = _armGeneration != generation || !ReferenceEquals(_pinnedTarget, target);
        }

        if (invalidatedDuringArm)
        {
            var stoppedState = await _controller.StopAsync(CancellationToken.None).ConfigureAwait(false);
            var stopMessage = FormatStopMessage(stoppedState);
            PublishStatus("invalidated_while_arming", stopMessage, stoppedState);
            return (false, "invalidated_while_arming", stopMessage);
        }

        var message = string.Format(
            CultureInfo.InvariantCulture,
            "\u5df2\u542f\u7528\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\uff0c\u6bcf {0} \u5206\u949f\u89e6\u53d1\u53d1\u9001\u201c{1}\u201d\u3002",
            intervalMinutes,
            SidebarProgressCheckRoutePolicy.ExactMessage);
        PublishStatus("armed", message, SidebarProgressCheckState.Armed);
        return (true, "armed", message);
    }

    public async Task<SidebarProgressCheckState> StopAsync(
        string reason = "user_stopped",
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            _armGeneration++;
            _pinnedTarget = null;
        }

        var state = await _controller.StopAsync(cancellationToken).ConfigureAwait(false);
        PublishStatus(reason, FormatStopMessage(state), state);
        return state;
    }

    public void RequestStop(string reason)
    {
        bool hadPinned;
        lock (_sync)
        {
            hadPinned = _pinnedTarget is not null;
            _armGeneration++;
            _pinnedTarget = null;
        }

        // Read controller state outside _sync to avoid lock inversion with controller gate.
        var controllerState = _controller.State;
        if (!hadPinned && controllerState == SidebarProgressCheckState.Stopped)
        {
            return;
        }

        PublishStatus(reason, FormatStopReason(reason, SidebarProgressCheckState.Stopping), SidebarProgressCheckState.Stopping);
        _ = Task.Run(async () =>
        {
            try
            {
                var finalState = await _controller.StopAsync(CancellationToken.None).ConfigureAwait(false);
                PublishStatus(reason, FormatStopReason(reason, finalState), finalState);
            }
            catch
            {
                // Best-effort stop; never allow background exception escape.
            }
        });
    }

    public void OnSidebarHiddenOrClosed(string reason) => RequestStop(reason);

    public void OnTabActivated(string? activeTabId)
    {
        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            pinned = _pinnedTarget;
        }

        if (pinned is not null && !string.Equals(pinned.TabId, activeTabId, StringComparison.Ordinal))
        {
            RequestStop("tab_switched");
        }
    }

    public void OnTabClosed(string tabId)
    {
        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            pinned = _pinnedTarget;
        }

        if (pinned is not null && string.Equals(pinned.TabId, tabId, StringComparison.Ordinal))
        {
            RequestStop("tab_closed");
        }
    }

    public void OnTabsReset() => RequestStop("tabs_reset");

    public void OnNavigationStarting(string tabId)
    {
        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            pinned = _pinnedTarget;
        }

        if (pinned is not null && string.Equals(pinned.TabId, tabId, StringComparison.Ordinal))
        {
            RequestStop("navigation_started");
        }
    }

    public void OnNavigationCompleted(string tabId, bool isSuccess, string? url)
    {
        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            pinned = _pinnedTarget;
        }

        if (pinned is null || !string.Equals(pinned.TabId, tabId, StringComparison.Ordinal))
        {
            return;
        }

        if (!isSuccess ||
            !SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(url, out var route, out _) ||
            !string.Equals(route.CanonicalRouteUrl, pinned.Route.CanonicalRouteUrl, StringComparison.Ordinal))
        {
            RequestStop("navigation_completed_changed");
        }
    }

    public void OnSourceChanged(string tabId, string? url)
    {
        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            pinned = _pinnedTarget;
        }

        if (pinned is null || !string.Equals(pinned.TabId, tabId, StringComparison.Ordinal))
        {
            return;
        }

        if (!SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(url, out var route, out _) ||
            !string.Equals(route.CanonicalRouteUrl, pinned.Route.CanonicalRouteUrl, StringComparison.Ordinal))
        {
            RequestStop("route_changed");
        }
    }

    public void OnWebViewProcessFailed(string tabId, object webViewToken)
    {
        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            pinned = _pinnedTarget;
        }

        if (pinned is not null &&
            (string.Equals(pinned.TabId, tabId, StringComparison.Ordinal) || ReferenceEquals(pinned.WebViewToken, webViewToken)))
        {
            RequestStop("webview_process_failed");
        }
    }

    public void OnWebViewReleased(object webViewToken)
    {
        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            pinned = _pinnedTarget;
        }

        if (pinned is not null && ReferenceEquals(pinned.WebViewToken, webViewToken))
        {
            RequestStop("webview_released");
        }
    }

    public void SyncExternalState(SidebarBrowserTargetSnapshot? liveSnapshot = null)
    {
        // Read controller state outside _sync to preserve lock ordering.
        var state = _controller.State;
        if (state == SidebarProgressCheckState.Armed)
        {
            if (liveSnapshot is not null)
            {
                if (!liveSnapshot.IsGatewayRunning)
                {
                    RequestStop("gateway_not_running");
                }
                else if (!liveSnapshot.IsMcpEnabled)
                {
                    RequestStop("mcp_disabled");
                }
                else if (!liveSnapshot.HasEnabledLocalApiKey)
                {
                    RequestStop("local_api_key_unavailable");
                }
            }
            return;
        }

        var changed = false;
        lock (_sync)
        {
            if (_pinnedTarget is not null || _status.State != state)
            {
                _armGeneration++;
                _pinnedTarget = null;
                changed = true;
            }
        }

        if (changed)
        {
            PublishStatus(
                state == SidebarProgressCheckState.Stopped ? "external_stopped" : "external_stopping",
                FormatStopMessage(state),
                state);
        }
    }

    internal async Task ExecuteAttemptAsync(
        long generation,
        ISidebarProgressCheckLease lease,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || !_roomAdapter.IsProductionReady || _roomAdapter.TryGetSpec() is not { } spec)
        {
            return;
        }

        PinnedSidebarProgressTarget? pinned;
        lock (_sync)
        {
            if (_armGeneration != generation || _pinnedTarget is null)
            {
                return;
            }
            pinned = _pinnedTarget;
        }

        try
        {
            await _host.RunOnUiThreadAsync(async () =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                lock (_sync)
                {
                    if (_armGeneration != generation || !ReferenceEquals(_pinnedTarget, pinned))
                    {
                        return;
                    }
                }

                var snapshot = _host.CaptureSnapshot();
                if (!EvaluateAttemptSnapshot(snapshot, pinned, out var skipCode, out var skipReason, out var hardInvalidation))
                {
                    if (hardInvalidation)
                    {
                        RequestStop(skipCode);
                    }
                    else
                    {
                        PublishStatus(skipCode, skipReason);
                    }
                    return;
                }

                var attemptId = Guid.NewGuid().ToString("N");
                Task<string>? scriptTask = null;
                string? preLaunchCode = null;
                string? preLaunchReason = null;
                var preLaunchHard = false;

                var begun = await lease.TryBeginAsync(message =>
                {
                    if (!string.Equals(message, SidebarProgressCheckRoutePolicy.ExactMessage, StringComparison.Ordinal))
                    {
                        preLaunchCode = "unexpected_message";
                        preLaunchReason = "\u53d1\u9001\u6d88\u606f\u4e0d\u5339\u914d\uff0c\u5df2\u505c\u6b62\u3002";
                        preLaunchHard = true;
                        return Task.CompletedTask;
                    }

                    lock (_sync)
                    {
                        if (_armGeneration != generation || !ReferenceEquals(_pinnedTarget, pinned))
                        {
                            return Task.CompletedTask;
                        }
                    }

                    var liveSnapshot = _host.CaptureSnapshot();
                    if (!EvaluateAttemptSnapshot(liveSnapshot, pinned, out var liveCode, out var liveReason, out var liveHard))
                    {
                        preLaunchCode = liveCode;
                        preLaunchReason = liveReason;
                        preLaunchHard = liveHard;
                        return Task.CompletedTask;
                    }

                    // Keep the lease in flight until the browser insertion and any deferred
                    // click or cleanup have actually settled.
                    scriptTask = ExecuteBrowserAttemptAsync();
                    return scriptTask;
                });

                if (preLaunchCode is not null)
                {
                    if (preLaunchHard)
                    {
                        RequestStop(preLaunchCode);
                    }
                    else
                    {
                        PublishStatus(preLaunchCode, preLaunchReason ?? preLaunchCode);
                    }
                    return;
                }

                if (!begun || scriptTask is null)
                {
                    return;
                }

                async Task<string> ExecuteBrowserAttemptAsync()
                {
                    Task<string> Launch(string mode)
                        => _host.LaunchExecuteScriptAsync(pinned.WebViewToken, pinned.CoreWebViewToken,
                            SidebarProgressCheckScript.BuildSendScript(spec, pinned, attemptId, mode));

                    var first = await Launch("send");
                    var parsedFirst = SidebarProgressCheckScript.ParseScriptResult(first);
                    if (!parsedFirst.Ok || parsedFirst.Code != "send_pending")
                        return first;

                    try
                    {
                        // Yield the renderer event turn and give the composer time to enable Send.
                        await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
                        Task<string>? finish = null;
                        var current = _host.CaptureSnapshot();
                        if (EvaluateAttemptSnapshot(current, pinned, out _, out _, out _) &&
                            await lease.TryContinueAsync(() =>
                            {
                                lock (_sync)
                                {
                                    if (_armGeneration != generation || !ReferenceEquals(_pinnedTarget, pinned))
                                        return Task.CompletedTask;
                                }

                                if (!EvaluateAttemptSnapshot(_host.CaptureSnapshot(), pinned, out _, out _, out _))
                                    return Task.CompletedTask;

                                finish = Launch("finish");
                                return finish;
                            }) && finish is not null)
                            return await finish;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Stop has revoked the deferred click; only cleanup is allowed below.
                    }

                    return await Launch("abort");
                }

                string rawResult;
                try
                {
                    rawResult = await scriptTask;
                }
                catch (Exception)
                {
                    PublishStatus("execute_script_failed", "\u9875\u9762\u6267\u884c\u5931\u8d25\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002");
                    return;
                }

                var parsed = SidebarProgressCheckScript.ParseScriptResult(rawResult);
                if (parsed.Ok && parsed.Code == "send_triggered")
                {
                    bool stillArmed;
                    lock (_sync)
                    {
                        stillArmed = _armGeneration == generation && ReferenceEquals(_pinnedTarget, pinned);
                    }

                    if (stillArmed)
                    {
                        PublishStatus(
                            "send_triggered",
                            $"\u5df2\u89e6\u53d1\u53d1\u9001\u201c{SidebarProgressCheckRoutePolicy.ExactMessage}\u201d\uff08\u4ec5\u786e\u8ba4\u5df2\u70b9\u51fb\u53d1\u9001\u6309\u94ae\uff09\u3002",
                            SidebarProgressCheckState.Armed);
                    }
                    else
                    {
                        var currentState = _controller.State;
                        PublishStatus("send_triggered_while_stopping", FormatStopMessage(currentState), currentState);
                    }
                }
                else if (parsed.HardInvalidation)
                {
                    RequestStop(parsed.Code);
                }
                else
                {
                    PublishStatus(parsed.Code, FormatScriptFailureMessage(parsed.Code));
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // StopAsync canceled before TryBeginAsync.
        }
        catch (Exception)
        {
            PublishStatus("attempt_error", "\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u5c1d\u8bd5\u5931\u8d25\u3002");
        }
    }

    internal static string FormatLastStatus(SidebarProgressCheckStatusSnapshot status)
    {
        if (status.LastUpdatedAt is not { } when || string.IsNullOrWhiteSpace(status.LastMessage))
            return "\u6700\u8fd1\u72b6\u6001\uff1a\u5c1a\u65e0\u8bb0\u5f55\u3002";

        var time = when.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return $"\u6700\u8fd1\u72b6\u6001\uff08{time}\uff09\uff1a{status.LastMessage}";
    }

    private static string FormatStopReason(string reason, SidebarProgressCheckState state)
    {
        var detail = reason switch
        {
            "tab_switched" or "tab_closed" or "tabs_reset" => "\u76ee\u6807\u6807\u7b7e\u9875\u5df2\u5207\u6362\u6216\u5173\u95ed\u3002",
            "navigation_started" or "navigation_completed_changed" or "route_changed" => "\u76ee\u6807\u754c\u9762\u53d1\u751f\u5bfc\u822a\u6216\u5730\u5740\u53d8\u5316\u3002",
            "sidebar_closing" or "sidebar_hidden" or "app_exiting" or "browser_shutdown" => "\u4fa7\u8fb9\u680f\u5df2\u9690\u85cf\u6216\u5173\u95ed\u3002",
            "webview_process_failed" or "webview_released" => "\u76ee\u6807\u7f51\u9875\u5df2\u4e0d\u53ef\u7528\u3002",
            "gateway_not_running" or "mcp_disabled" or "local_api_key_unavailable" => "\u672c\u673a\u7f51\u5173\u6216 MCP \u505c\u6b62\u901a\u9053\u4e0d\u53ef\u7528\u3002",
            "post_insert_undo_failed_manual_check" or "post_insert_unknown_residue" or "post_insert_user_edit" or "room_id_mismatch" or "document_changed" =>
                FormatScriptFailureMessage(reason),
            _ => string.Empty
        };
        return FormatStopMessage(state) + detail;
    }

    internal static string FormatStopMessage(SidebarProgressCheckState state) => state switch
    {
        SidebarProgressCheckState.Stopped => "\u5df2\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002",
        SidebarProgressCheckState.Stopping => "\u6b63\u5728\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\uff0c\u7b49\u5f85\u5f53\u524d\u6267\u884c\u5b8c\u6210\u3002",
        SidebarProgressCheckState.Armed => "\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u4ecd\u5728\u8fd0\u884c\u3002",
        _ => "\u5df2\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002"
    };

    private static bool TryValidateDesktopSnapshot(
        SidebarBrowserTargetSnapshot snapshot,
        bool requireFocusAndForeground,
        bool requireLiveOverlayClear,
        out string code,
        out string reason,
        out ParsedDotChatRoute? route)
    {
        route = null;
        if (!snapshot.IsGatewayRunning)
        {
            code = "gateway_not_running";
            reason = "\u672c\u5730\u7f51\u5173\u672a\u8fd0\u884c\uff0c\u65e0\u6cd5\u901a\u8fc7 MCP \u505c\u6b62\uff0c\u5df2\u7981\u7528\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            return false;
        }

        if (!snapshot.IsMcpEnabled)
        {
            code = "mcp_disabled";
            reason = "\u672c\u5730 MCP \u670d\u52a1\u672a\u542f\u7528\uff0c\u65e0\u6cd5\u901a\u8fc7 MCP \u505c\u6b62\uff0c\u5df2\u7981\u7528\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            return false;
        }

        if (!snapshot.HasEnabledLocalApiKey)
        {
            code = "local_api_key_unavailable";
            reason = "\u672a\u542f\u7528\u53ef\u7528\u7684 Local API Key\uff0c\u65e0\u6cd5\u901a\u8fc7\u53d7\u9274\u6743\u7684\u672c\u5730 MCP \u505c\u6b62\uff0c\u5df2\u7981\u7528\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            return false;
        }

        if (!snapshot.IsSidebarOpen || !snapshot.IsSidebarVisible)
        {
            code = "sidebar_not_visible";
            reason = "\u4fa7\u8fb9\u680f\u7a97\u53e3\u672a\u663e\u793a\u3002";
            return false;
        }

        if (snapshot.IsSidebarMinimized)
        {
            code = "sidebar_minimized";
            reason = "\u4fa7\u8fb9\u680f\u7a97\u53e3\u5df2\u6700\u5c0f\u5316\u3002";
            return false;
        }

        if (requireFocusAndForeground && !snapshot.IsSidebarForeground)
        {
            code = "sidebar_not_foreground";
            reason = "\u4fa7\u8fb9\u680f\u4e0d\u5728\u524d\u53f0\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002";
            return false;
        }

        if (!snapshot.IsBrowserPaneActive)
        {
            code = "browser_pane_inactive";
            reason = "\u4fa7\u8fb9\u680f\u5f53\u524d\u672a\u5207\u6362\u5230\u6d4f\u89c8\u5668\u9762\u677f\u3002";
            return false;
        }

        if (snapshot.IsBlockingOverlayOpen)
        {
            code = "blocking_overlay_open";
            reason = "\u4fa7\u8fb9\u680f\u5b58\u5728\u906e\u6321\u5f39\u7a97\u6216\u67e5\u627e\u680f\u3002";
            return false;
        }

        if (requireLiveOverlayClear && snapshot.IsActiveModalOpen)
        {
            code = "modal_overlay_open";
            reason = "\u5e94\u7528\u5185\u5bf9\u8bdd\u6846\u5904\u4e8e\u6253\u5f00\u72b6\u6001\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002";
            return false;
        }

        if (requireLiveOverlayClear && snapshot.IsToolbarPopupOpen)
        {
            code = "toolbar_overlay_open";
            reason = "\u6d4f\u89c8\u5668\u5de5\u5177\u680f\u5904\u4e8e\u5c55\u5f00\u72b6\u6001\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002";
            return false;
        }

        if (snapshot.IsActiveTabLoading)
        {
            code = "tab_loading";
            reason = "\u76ee\u6807\u6807\u7b7e\u9875\u6b63\u5728\u52a0\u8f7d\u4e2d\u3002";
            return false;
        }

        if (!SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(snapshot.ActiveTabUrl, out route, out reason))
        {
            code = "invalid_dot_route";
            return false;
        }

        code = "ok";
        reason = string.Empty;
        return true;
    }

    private static bool EvaluateAttemptSnapshot(
        SidebarBrowserTargetSnapshot snapshot,
        PinnedSidebarProgressTarget pinned,
        out string code,
        out string reason,
        out bool hardInvalidation)
        => EvaluateTargetSnapshot(
            snapshot,
            pinned,
            requireFocusAndForeground: true,
            requireLiveOverlayClear: true,
            out code,
            out reason,
            out hardInvalidation);

    private static bool EvaluateTargetSnapshot(
        SidebarBrowserTargetSnapshot snapshot,
        PinnedSidebarProgressTarget pinned,
        bool requireFocusAndForeground,
        bool requireLiveOverlayClear,
        out string code,
        out string reason,
        out bool hardInvalidation)
    {
        if (!snapshot.IsGatewayRunning)
        {
            code = "gateway_not_running";
            reason = "\u672c\u5730\u7f51\u5173\u5df2\u505c\u6b62\uff0c\u5df2\u81ea\u52a8\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            hardInvalidation = true;
            return false;
        }

        if (!snapshot.IsMcpEnabled)
        {
            code = "mcp_disabled";
            reason = "\u672c\u5730 MCP \u670d\u52a1\u5df2\u5173\u95ed\uff0c\u5df2\u81ea\u52a8\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            hardInvalidation = true;
            return false;
        }

        if (!snapshot.HasEnabledLocalApiKey)
        {
            code = "local_api_key_unavailable";
            reason = "\u672a\u542f\u7528\u53ef\u7528\u7684 Local API Key\uff0c\u5df2\u81ea\u52a8\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\u8fdb\u5ea6\u3002";
            hardInvalidation = true;
            return false;
        }

        if (!snapshot.IsSidebarOpen || !snapshot.IsSidebarVisible)
        {
            code = "sidebar_hidden_or_closed";
            reason = "\u4fa7\u8fb9\u680f\u5df2\u5173\u95ed\u6216\u9690\u85cf\u3002";
            hardInvalidation = true;
            return false;
        }

        if (!string.Equals(snapshot.ActiveTabId, pinned.TabId, StringComparison.Ordinal))
        {
            code = "tab_switched";
            reason = "\u5f53\u524d\u6d3b\u52a8\u6807\u7b7e\u9875\u5df2\u5207\u6362\u3002";
            hardInvalidation = true;
            return false;
        }

        if (!ReferenceEquals(snapshot.WebViewToken, pinned.WebViewToken) ||
            !ReferenceEquals(snapshot.CoreWebViewToken, pinned.CoreWebViewToken))
        {
            code = "webview_instance_changed";
            reason = "WebView2 \u5b9e\u4f8b\u5f15\u7528\u5df2\u53d8\u5316\u3002";
            hardInvalidation = true;
            return false;
        }

        if (snapshot.DocumentGeneration != pinned.DocumentGeneration)
        {
            code = "document_navigation_changed";
            reason = "\u9875\u9762\u5df2\u53d1\u751f\u5bfc\u822a\u6216\u91cd\u8f7d\u3002";
            hardInvalidation = true;
            return false;
        }

        if (!SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(snapshot.ActiveTabUrl, out var route, out _) ||
            !string.Equals(route.CanonicalRouteUrl, pinned.Route.CanonicalRouteUrl, StringComparison.Ordinal))
        {
            code = "route_changed";
            reason = "Dot \u4f1a\u8bdd\u8def\u7531\u5df2\u53d8\u5316\u3002";
            hardInvalidation = true;
            return false;
        }

        hardInvalidation = false;
        return TryValidateDesktopSnapshot(
            snapshot,
            requireFocusAndForeground,
            requireLiveOverlayClear,
            out code,
            out reason,
            out _);
    }

    private static bool SnapshotsMatchForPin(SidebarBrowserTargetSnapshot a, SidebarBrowserTargetSnapshot b)
        => string.Equals(a.ActiveTabId, b.ActiveTabId, StringComparison.Ordinal) &&
           ReferenceEquals(a.WebViewToken, b.WebViewToken) &&
           ReferenceEquals(a.CoreWebViewToken, b.CoreWebViewToken) &&
           a.DocumentGeneration == b.DocumentGeneration &&
           string.Equals(a.ActiveTabUrl, b.ActiveTabUrl, StringComparison.Ordinal) &&
           a.IsGatewayRunning == b.IsGatewayRunning &&
           a.IsMcpEnabled == b.IsMcpEnabled &&
           a.HasEnabledLocalApiKey == b.HasEnabledLocalApiKey;

    private static bool MatchesPinnedTarget(SidebarBrowserTargetSnapshot snapshot, PinnedSidebarProgressTarget target)
        => EvaluateTargetSnapshot(
            snapshot,
            target,
            requireFocusAndForeground: false,
            requireLiveOverlayClear: false,
            out _,
            out _,
            out _);

    private void PublishStatus(string code, string message, SidebarProgressCheckState? observedState = null)
    {
        // Always read _controller.State outside _sync to avoid lock inversion.
        var state = observedState ?? _controller.State;
        SidebarProgressCheckStatusSnapshot next;
        lock (_sync)
        {
            // Keep raw Dot/Room IDs out of status snapshots and any log/UI surfaces.
            var summary = _pinnedTarget is { } p
                ? $"{p.TabTitle} ({p.Route.Origin}/dots/...)"
                : null;
            next = new SidebarProgressCheckStatusSnapshot(
                state,
                _intervalMinutes,
                summary,
                code,
                message,
                DateTimeOffset.UtcNow);
            _status = next;
        }

        _host.OnStatusChanged(next);
    }

    private static string FormatScriptFailureMessage(string code) => code switch
    {
        "route_mismatch" => "\u9875\u9762\u8def\u7531\u4e0e\u5df2\u914d\u5bf9\u7684 Dot \u4f1a\u8bdd\u4e0d\u4e00\u81f4\u3002",
        "document_changed" => "\u9875\u9762\u6587\u6863\u5df2\u91cd\u65b0\u52a0\u8f7d\u3002",
        "document_hidden" => "\u9875\u9762\u5f53\u524d\u4e0d\u53ef\u89c1\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "document_not_focused" => "\u9875\u9762\u672a\u83b7\u5f97\u7126\u70b9\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "main_scope_missing" or "main_scope_changed" => "\u672a\u627e\u5230\u4e0e\u8f93\u5165\u533a\u5173\u8054\u7684\u4e3b\u5bf9\u8bdd\u533a\u57df\uff08main\uff09\u3002",
        "room_articles_missing" => "\u4e3b\u5bf9\u8bdd\u533a\u57df\u4e2d\u6ca1\u6709\u53ef\u9a8c\u8bc1\u7684 Dot \u6d88\u606f\u8bb0\u5f55\uff0c\u65e0\u6cd5\u786e\u8ba4\u623f\u95f4\u8eab\u4efd\u3002",
        "room_article_unrecognized" => "\u5b58\u5728\u65e0\u6cd5\u8bc6\u522b\u683c\u5f0f\u7684\u6d88\u606f\u6807\u8bc6\uff0c\u5df2\u62d2\u7edd\u64cd\u4f5c\u3002",
        "room_id_conflict" => "\u4e3b\u5bf9\u8bdd\u533a\u57df\u5b58\u5728\u51b2\u7a81\u7684\u623f\u95f4\u6807\u8bc6\uff0c\u5df2\u505c\u6b62\u3002",
        "room_id_mismatch" => "\u68c0\u6d4b\u5230 Dot \u623f\u95f4\u8eab\u4efd\u4e0e\u5df2\u914d\u5bf9\u76ee\u6807\u4e0d\u4e00\u81f4\uff0c\u5df2\u505c\u6b62\u3002",
        "streaming_active" => "\u5f53\u524d\u6b63\u5728\u751f\u6210\u6216\u6d41\u5f0f\u8f93\u51fa\u4e2d\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "attachments_present" or "attachments_scope_missing" or "attachments_scope_ambiguous" or "attachments_scope_changed" =>
            "\u8f93\u5165\u533a\u5b58\u5728\u9644\u4ef6\u6216\u9644\u4ef6\u5bb9\u5668\u5f02\u5e38\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "draft_present" => "\u8f93\u5165\u6846\u5b58\u5728\u672a\u53d1\u9001\u8349\u7a3f\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "submit_already_enabled" => "\u7a7a\u767d\u72b6\u6001\u4e0b\u53d1\u9001\u6309\u94ae\u5df2\u5904\u4e8e\u53ef\u7528\u72b6\u6001\uff0c\u53ef\u80fd\u5b58\u5728\u672a\u8bc6\u522b\u5f85\u53d1\u9001\u5185\u5bb9\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "selection_not_in_editor" => "\u8f93\u5165\u6846\u9009\u533a\u672a\u5904\u4e8e\u5f53\u524d\u7a7a\u767d\u7f16\u8f91\u5668\u5185\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "native_edit_unavailable" or "native_insert_rejected" => "\u6d4f\u89c8\u5668\u539f\u751f\u8f93\u5165\u4e0d\u53ef\u7528\u6216\u88ab\u9875\u9762\u62d2\u7edd\uff0c\u672a\u4fee\u6539\u9875\u9762\u5185\u5bb9\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "post_insert_submit_disabled" => "\u586b\u5165\u540e\u53d1\u9001\u6309\u94ae\u4ecd\u4e0d\u53ef\u7528\uff0c\u5df2\u64a4\u56de\u672c\u8f6e\u8f93\u5165\u3002",
        "post_insert_user_edit" => "\u7b49\u5f85\u53d1\u9001\u65f6\u8f93\u5165\u6846\u6709\u65b0\u7f16\u8f91\uff0c\u672a\u8986\u76d6\uff0c\u5df2\u505c\u6b62\u3002",
        "post_insert_unknown_residue" => "\u8f93\u5165\u6846\u51fa\u73b0\u975e\u9884\u671f\u6b8b\u7559\u5185\u5bb9\uff0c\u672a\u8986\u76d6\u5e76\u5df2\u81ea\u52a8\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\uff0c\u8bf7\u624b\u52a8\u68c0\u67e5\u8f93\u5165\u6846\u3002",
        "post_insert_undo_failed_manual_check" => "\u53d1\u9001\u672a\u89e6\u53d1\u4e14\u65e0\u6cd5\u81ea\u52a8\u64a4\u56de\u8f93\u5165\uff0c\u5df2\u81ea\u52a8\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\uff0c\u8bf7\u624b\u52a8\u68c0\u67e5\u8f93\u5165\u6846\u3002",
        "post_insert_editor_changed" or "post_insert_composer_changed" or "post_insert_composer_body_changed" =>
            "\u8f93\u5165\u540e\u9875\u9762\u7f16\u8f91\u5668\u5df2\u66ff\u6362\u6216\u5931\u6548\uff0c\u672a\u6267\u884c\u64a4\u56de\u5e76\u5df2\u81ea\u52a8\u505c\u6b62\u5b9a\u65f6\u68c0\u67e5\uff0c\u8bf7\u624b\u52a8\u68c0\u67e5\u8f93\u5165\u6846\u3002",
        "composition_active" => "\u6b63\u5728\u4f7f\u7528\u8f93\u5165\u6cd5\u7ec4\u5b57\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "document_not_focused" or "editor_not_focused" => "\u8f93\u5165\u6846\u672a\u83b7\u5f97\u7126\u70b9\uff0c\u5df2\u8df3\u8fc7\u672c\u8f6e\u3002",
        "editor_unknown_type" or "editor_missing" or "editor_ambiguous" or "editor_unavailable" or "composer_body_missing" or "composer_body_ambiguous" or "composer_body_unavailable" =>
            "\u672a\u627e\u5230\u552f\u4e00\u53ef\u7528\u7684 Dot \u8f93\u5165\u6846\u3002",
        "submit_missing" or "submit_ambiguous" or "submit_not_visible" or "submit_disabled" or "trailing_controls_missing" or "trailing_controls_ambiguous" or "trailing_controls_unavailable" =>
            "\u53d1\u9001\u6309\u94ae\u4e0d\u53ef\u7528\u6216\u4e0d\u552f\u4e00\u3002",
        _ => $"\u9875\u9762\u68c0\u67e5\u672a\u901a\u8fc7\uff08{code}\uff09\u3002"
    };
}
