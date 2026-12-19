using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Server.ProgressChecks;

namespace LLMGateway.Tests;

public sealed class SidebarProgressCheckTests
{
    private const string ValidDotUrl = "https://chatgpt.com/dots/synthetic-dot-42?tab=active";

    [Fact]
    public void Dots_shortcut_uses_new_tab_without_treating_the_landing_page_as_a_progress_target()
    {
        const string landing = "https://chatgpt.com/dots";
        Assert.False(SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(landing, out _, out _));
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarBrowserPage.ProgressChecks.cs"));
        Assert.Contains("ProgressCheckOpenDots", source, StringComparison.Ordinal);
        Assert.Contains("const string dotsPage = \"https://chatgpt.com/dots\";", source, StringComparison.Ordinal);
        var handler = source.IndexOf("void OnOpenDots(", StringComparison.Ordinal);
        var retry = source.IndexOf("async void OnRetry(", handler, StringComparison.Ordinal);
        Assert.Contains("refreshLifetime.Cancel()", source[handler..retry], StringComparison.Ordinal);
        Assert.Contains("dialog.Hide()", source[handler..retry], StringComparison.Ordinal);
        var branch = source.IndexOf("if (openDotsRequested)", retry, StringComparison.Ordinal);
        var secondary = source.IndexOf("if (result == ContentDialogResult.Secondary)", branch, StringComparison.Ordinal);
        Assert.Contains("CreateTab(dotsPage, \"Dots\")", source[branch..secondary], StringComparison.Ordinal);
        Assert.Contains("return;", source[branch..secondary], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://chatgpt.com/dots/abc123", "https://chatgpt.com/dots/abc123", "abc123")]
    [InlineData("https://CHATGPT.COM/dots/room_01?view=main#frag", "https://chatgpt.com/dots/room_01?view=main", "room_01")]
    [InlineData("https://chatgpt.com:443/dots/dot-7", "https://chatgpt.com/dots/dot-7", "dot-7")]
    public void Route_policy_accepts_strict_https_chatgpt_dot_routes(
        string input,
        string expectedCanonical,
        string expectedSegment)
    {
        Assert.True(SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(input, out var route, out var error));
        Assert.Equal(string.Empty, error);
        Assert.NotNull(route);
        Assert.Equal(expectedCanonical, route.CanonicalRouteUrl);
        Assert.Equal(expectedSegment, route.UrlSegment);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://chatgpt.com/dots/abc123")]
    [InlineData("https://chatgpt.com:8443/dots/abc123")]
    [InlineData("https://user:pass@chatgpt.com/dots/abc123")]
    [InlineData("https://evilchatgpt.com/dots/abc123")]
    [InlineData("https://sub.chatgpt.com/dots/abc123")]
    [InlineData("https://chatgpt.com/")]
    [InlineData("https://chatgpt.com/dots")]
    [InlineData("https://chatgpt.com/dots/")]
    [InlineData("https://chatgpt.com/dots/new")]
    [InlineData("https://chatgpt.com/dots/create")]
    [InlineData("https://chatgpt.com/dots/abc/extra")]
    [InlineData("https://chatgpt.com/c/abc123")]
    [InlineData("https://chatgpt.com/dots/abc\\def")]
    public void Route_policy_rejects_non_strict_or_non_dot_routes(string? input)
    {
        Assert.False(SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(input, out var route, out var error));
        Assert.Null(route);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public async Task Unverified_adapter_stays_dry_run_only_and_never_executes_or_arms()
    {
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl));
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, UnverifiedLiveDotRoomAdapter.Instance);

        var preflight = await coordinator.PreflightAsync();

        Assert.False(preflight.CanArm);
        Assert.True(preflight.IsDryRunOnly);
        Assert.Equal("room_adapter_unverified", preflight.Code);
        Assert.Empty(host.LaunchedScripts);
    }

    [Fact]
    public void Production_sources_use_fixed_verified_selectors_preserve_webview_security_and_never_leak_ids()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");

        var browserPage = File.ReadAllText(Path.Combine(appDir, "SidebarBrowserPage.xaml.cs"));
        Assert.Contains("core.Settings.AreHostObjectsAllowed = false;", browserPage, StringComparison.Ordinal);
        Assert.Contains("core.Settings.IsWebMessageEnabled = false;", browserPage, StringComparison.Ordinal);
        Assert.Contains("core.Settings.AreDevToolsEnabled = false;", browserPage, StringComparison.Ordinal);
        Assert.DoesNotContain("AddHostObjectToScript", browserPage, StringComparison.Ordinal);
        Assert.DoesNotContain("WebMessageReceived", browserPage, StringComparison.Ordinal);

        var contracts = File.ReadAllText(Path.Combine(appDir, "SidebarProgressCheckContracts.cs"));
        Assert.Contains("[data-codex-composer-root]", contracts, StringComparison.Ordinal);
        Assert.Contains("[data-composer-body]", contracts, StringComparison.Ordinal);
        Assert.Contains("div[contenteditable='true'][role='textbox'][data-composer-markdown]", contracts, StringComparison.Ordinal);
        Assert.Contains("[data-composer-attachments]", contracts, StringComparison.Ordinal);
        Assert.Contains("[data-composer-trailing-controls]", contracts, StringComparison.Ordinal);
        Assert.Contains("button[aria-label='Send']", contracts, StringComparison.Ordinal);
        Assert.Contains("article[data-message-id]", contracts, StringComparison.Ordinal);
        Assert.Contains("CalpicoMessage", contracts, StringComparison.Ordinal);

        var progressBridge = File.ReadAllText(Path.Combine(appDir, "SidebarBrowserPage.ProgressChecks.cs"));
        Assert.Contains("(_, _) => _ = OpenProgressCheckDialogAsync()", progressBridge, StringComparison.Ordinal);
        Assert.Contains("code is \"tab_loading\"", progressBridge, StringComparison.Ordinal);
        Assert.Contains("dialog.Opened += OnOpened;", progressBridge, StringComparison.Ordinal);
        Assert.Contains("result = await ShowBrowserDialogAsync(dialog);", progressBridge, StringComparison.Ordinal);
        Assert.Contains("refreshLifetime.Cancel();", progressBridge, StringComparison.Ordinal);
        Assert.Contains("_openActionFlyout is not null", progressBridge, StringComparison.Ordinal);
        Assert.Contains("ToolbarPopup.IsOpen", progressBridge, StringComparison.Ordinal);
        Assert.Contains("_pendingBrowserDialogs > 0", progressBridge, StringComparison.Ordinal);
        Assert.Contains("GatewayDialog.HasActiveDialog", progressBridge, StringComparison.Ordinal);
        Assert.Contains("HasOpenModalDialogPopup", progressBridge, StringComparison.Ordinal);
        Assert.Contains("IsToolbarPopupOpen: toolbarPopupOpen", progressBridge, StringComparison.Ordinal);
        Assert.Contains("IsActiveModalOpen: activeModalOpen", progressBridge, StringComparison.Ordinal);
        Assert.Contains("VerifiedLiveDotRoomAdapter.Instance", progressBridge, StringComparison.Ordinal);
        Assert.Contains("SidebarProgressCheckState.Stopping", progressBridge, StringComparison.Ordinal);
        Assert.Contains("SidebarProgressCheckCoordinator.FormatStopMessage", progressBridge, StringComparison.Ordinal);

        var scriptSource = File.ReadAllText(Path.Combine(appDir, "SidebarProgressCheckScript.cs"));
        Assert.DoesNotContain("editor.textContent = ", scriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("editor.replaceChildren", scriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("insertExactText", scriptSource, StringComparison.Ordinal);

        var coordinatorSource = File.ReadAllText(Path.Combine(appDir, "SidebarProgressCheckCoordinator.cs"));
        Assert.DoesNotContain("\u5df2\u9001\u8fbe", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("\u5df2\u9001\u8fbe", progressBridge, StringComparison.Ordinal);

        var browserSettings = File.ReadAllText(Path.Combine(appDir, "SidebarBrowserSettings.cs"));
        Assert.DoesNotContain("ProgressCheck", browserSettings, StringComparison.OrdinalIgnoreCase);

        var appSource = File.ReadAllText(Path.Combine(appDir, "App.xaml.cs"));
        Assert.Contains("ProgressCheckController _progressChecks = new();", appSource, StringComparison.Ordinal);
        Assert.Contains("progressChecks: _progressChecks", appSource, StringComparison.Ordinal);
        Assert.Contains("StopProgressChecksAsync()", appSource, StringComparison.Ordinal);
        Assert.Contains("GetLiveGatewayMcpState()", appSource, StringComparison.Ordinal);
        Assert.Contains("HasEnabledLocalApiKey()", appSource, StringComparison.Ordinal);

        var mainPageSource = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml.cs"));
        Assert.Contains("StopProgressChecksForMcpUnavailableAsync()", mainPageSource, StringComparison.Ordinal);

        var windowSource = File.ReadAllText(Path.Combine(appDir, "InspirationWindow.xaml.cs"));
        Assert.Contains("GatewayDialog.HasActiveDialog(PageContent.XamlRoot)", windowSource, StringComparison.Ordinal);
        Assert.Contains("IsModalDialogOpen: hasModalDialog", windowSource, StringComparison.Ordinal);
        Assert.Contains("NotifySidebarHidden(\"sidebar_closing\")", windowSource, StringComparison.Ordinal);
        Assert.Contains("NotifySidebarHidden(\"app_exiting\")", windowSource, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(windowSource, "private const uint GaRoot = 2;"));
        Assert.Equal(1, CountOccurrences(windowSource, "private static extern IntPtr GetForegroundWindow();"));
        Assert.Equal(1, CountOccurrences(windowSource, "private static extern IntPtr GetAncestor("));
        Assert.Equal(1, CountOccurrences(windowSource, "private static extern bool IsWindowVisible("));
    }

    [Fact]
    public void Last_status_displays_the_known_skip_message_but_not_internal_codes_or_target()
    {
        var status = new SidebarProgressCheckStatusSnapshot(
            SidebarProgressCheckState.Armed, 2, "opaque-target", "opaque-code", "safe description",
            new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));
        var text = SidebarProgressCheckCoordinator.FormatLastStatus(status);
        Assert.Contains("safe description", text, StringComparison.Ordinal);
        Assert.Contains(status.LastUpdatedAt!.Value.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Send")]
    [InlineData("\u53d1\u9001")]
    public async Task Verified_adapter_happy_path_allows_disabled_send_when_blank_ignores_aside_articles_enables_on_insert_and_triggers_send(string submitLabel)
    {
        var dom = SyntheticDomState.CreateReady() with
        {
            SubmitLabel = submitLabel,
            ArticleIds =
            [
                "room-verified-99~room-verified-99~CalpicoMessage~msg-1",
                "room-verified-99~room-verified-99~CalpicoMessage~msg-2"
            ],
            AsideArticleIds =
            [
                "other-aside-room~other-aside-room~CalpicoMessage~aside-1"
            ]
        };

        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var preflight = await coordinator.PreflightAsync();
        Assert.True(preflight.CanArm);
        Assert.False(preflight.IsDryRunOnly);
        Assert.NotNull(preflight.CandidateTarget);
        Assert.Equal("room-verified-99", preflight.CandidateTarget!.VerifiedRoomMarker);
        Assert.DoesNotContain("room-verified-99", preflight.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-dot-42", preflight.Summary, StringComparison.Ordinal);
        Assert.True(dom.SubmitInitiallyDisabled);
        Assert.Equal(string.Empty, dom.EditorText);
        Assert.Equal(0, dom.SubmitClickCount);

        var arm = await coordinator.TryArmAsync(SidebarProgressCheckRoutePolicy.DefaultIntervalMinutes, preflight.CandidateTarget);
        Assert.True(arm.Armed);
        Assert.Equal(TimeSpan.FromMinutes(10), controller.ArmedInterval);
        Assert.DoesNotContain("room-verified-99", coordinator.Status.TargetSummary ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-dot-42", coordinator.Status.TargetSummary ?? string.Empty, StringComparison.Ordinal);

        await controller.TriggerSingleAttemptAsync();

        Assert.Equal("send_triggered", coordinator.Status.LastCode);
        Assert.Contains("\u5df2\u89e6\u53d1\u53d1\u9001", coordinator.Status.LastMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\u5df2\u9001\u8fbe", coordinator.Status.LastMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(SidebarProgressCheckRoutePolicy.ExactMessage, dom.LastSubmittedText);
        Assert.Equal(1, dom.SubmitClickCount);
        Assert.Equal(1, dom.ExecCommandCount);
        Assert.Equal(1, dom.InputEventCount);
    }

    [Fact]
    public async Task Gateway_stopped_and_mcp_disabled_gate_preflight_arming_and_disarm_live()
    {
        var dom = SyntheticDomState.CreateReady();
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        // 1. Gateway stopped -> preflight & arm fail closed without running any script.
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsGatewayRunning = false,
            IsMcpEnabled = false
        };
        var preStopped = await coordinator.PreflightAsync();
        Assert.False(preStopped.CanArm);
        Assert.Equal("gateway_not_running", preStopped.Code);
        Assert.Empty(host.LaunchedScripts);

        // 2. Gateway running, MCP disabled -> preflight & arm fail closed without running any script.
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsGatewayRunning = true,
            IsMcpEnabled = false
        };
        var preMcpOff = await coordinator.PreflightAsync();
        Assert.False(preMcpOff.CanArm);
        Assert.Equal("mcp_disabled", preMcpOff.Code);
        Assert.Empty(host.LaunchedScripts);

        // 3. Arm while live, then flip MCP off -> tick immediately disarms without calling TryBeginAsync.
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken);
        var preOk = await coordinator.PreflightAsync();
        Assert.True(preOk.CanArm);
        Assert.True((await coordinator.TryArmAsync(10, preOk.CandidateTarget!)).Armed);

        host.Snapshot = host.Snapshot with { IsMcpEnabled = false };
        await controller.TriggerSingleAttemptAsync();
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);

        // 4. Arm while live, then flip Gateway off -> live sync immediately disarms.
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken);
        Assert.True((await coordinator.TryArmAsync(10, preOk.CandidateTarget!)).Armed);
        coordinator.SyncExternalState(host.Snapshot with { IsGatewayRunning = false, IsMcpEnabled = false });
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);

        // 5. Gateway running & MCP enabled, but no enabled Local API Key -> preflight fails closed, tick & sync disarm.
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            HasEnabledLocalApiKey = false
        };
        var preNoKey = await coordinator.PreflightAsync();
        Assert.False(preNoKey.CanArm);
        Assert.Equal("local_api_key_unavailable", preNoKey.Code);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken);
        Assert.True((await coordinator.TryArmAsync(10, preOk.CandidateTarget!)).Armed);
        host.Snapshot = host.Snapshot with { HasEnabledLocalApiKey = false };
        await controller.TriggerSingleAttemptAsync();
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken);
        Assert.True((await coordinator.TryArmAsync(10, preOk.CandidateTarget!)).Armed);
        coordinator.SyncExternalState(host.Snapshot with { HasEnabledLocalApiKey = false });
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);
    }

    [Theory]
    [InlineData("missing_main", false, new[] { "room-verified-99~room-verified-99~CalpicoMessage~m1" }, "main_scope_missing")]
    [InlineData("zero_articles", true, new string[0], "room_articles_missing")]
    [InlineData("mismatched_prefix", true, new[] { "room-a~room-b~CalpicoMessage~m1" }, "room_article_unrecognized")]
    [InlineData("wrong_token", true, new[] { "room-a~room-a~OtherType~m1" }, "room_article_unrecognized")]
    [InlineData("missing_msg_id", true, new[] { "room-a~room-a~CalpicoMessage~" }, "room_article_unrecognized")]
    [InlineData("extra_tilde", true, new[] { "room-a~room-a~CalpicoMessage~m1~extra" }, "room_article_unrecognized")]
    [InlineData("conflicting_rooms", true, new[] { "room-a~room-a~CalpicoMessage~m1", "room-b~room-b~CalpicoMessage~m2" }, "room_id_conflict")]
    public async Task Verified_adapter_rejects_missing_scope_unrecognized_or_conflicting_article_ids(
        string _,
        bool hasMainScope,
        string[] articleIds,
        string expectedCode)
    {
        var dom = SyntheticDomState.CreateReady() with
        {
            HasMainScope = hasMainScope,
            ArticleIds = articleIds
        };

        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var preflight = await coordinator.PreflightAsync();

        Assert.False(preflight.CanArm);
        Assert.Equal(expectedCode, preflight.Code);
        Assert.Null(preflight.CandidateTarget);
        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(0, dom.InputEventCount);
    }

    [Fact]
    public async Task Wrong_room_on_same_dot_url_takes_no_action_and_stops()
    {
        var dom = SyntheticDomState.CreateReady();
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var preflight = await coordinator.PreflightAsync();
        Assert.True(preflight.CanArm);
        Assert.True((await coordinator.TryArmAsync(10, preflight.CandidateTarget!)).Armed);

        // Same /dots/<id> URL, but scoped <main> articles now belong to a different room.
        dom.ArticleIds = ["room-wrong-other~room-wrong-other~CalpicoMessage~msg-1"];
        await controller.TriggerSingleAttemptAsync();
        await controller.WaitUntilStoppedAsync();

        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(0, dom.InputEventCount);
        Assert.Equal(string.Empty, dom.EditorText);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);
        Assert.Null(coordinator.PinnedTarget);
    }

    [Theory]
    [InlineData("draft_text", "partial draft", "normal", "draft_present")]
    [InlineData("whitespace_draft", " ", "normal", "draft_present")]
    [InlineData("two_paragraphs", "", "two_paragraphs", "draft_present")]
    [InlineData("chip_span", "", "chip_span", "draft_present")]
    [InlineData("attachment_element", "", "empty_p_br", "attachments_present")]
    [InlineData("attachment_text", "", "empty_p_br", "attachments_present")]
    [InlineData("file_input", "", "empty_p_br", "attachments_present")]
    [InlineData("missing_attachments_container", "", "empty_p_br", "attachments_scope_missing")]
    [InlineData("streaming_attribute", "", "empty_p_br", "streaming_active")]
    [InlineData("stop_button", "", "empty_p_br", "streaming_active")]
    [InlineData("ime_composing", "", "empty_p_br", "composition_active")]
    [InlineData("data_composing", "", "empty_p_br", "composition_active")]
    [InlineData("editor_unfocused", "", "empty_p_br", "editor_not_focused")]
    [InlineData("document_hidden", "", "empty_p_br", "document_hidden")]
    [InlineData("duplicate_composer", "", "empty_p_br", "composer_ambiguous")]
    [InlineData("duplicate_editor", "", "empty_p_br", "editor_ambiguous")]
    [InlineData("duplicate_submit", "", "empty_p_br", "submit_ambiguous")]
    public async Task Verified_adapter_in_page_guards_abort_without_touching_editor_or_clicking_send(
        string scenario,
        string initialText,
        string htmlMode,
        string expectedCode)
    {
        var dom = SyntheticDomState.CreateReady() with
        {
            EditorText = initialText,
            EditorHtmlMode = htmlMode,
            HasAttachmentElement = scenario == "attachment_element",
            AttachmentText = scenario == "attachment_text" ? "file.pdf" : string.Empty,
            HasFileInputFiles = scenario == "file_input",
            HasAttachmentsContainer = scenario != "missing_attachments_container",
            IsStreamingAttribute = scenario == "streaming_attribute",
            HasStopButton = scenario == "stop_button",
            IsComposing = scenario == "ime_composing",
            DataComposing = scenario == "data_composing",
            EditorFocused = scenario != "editor_unfocused",
            DocumentVisibilityState = scenario == "document_hidden" ? "hidden" : "visible",
            DuplicateComposerRoot = scenario == "duplicate_composer",
            DuplicateEditor = scenario == "duplicate_editor",
            DuplicateSubmit = scenario == "duplicate_submit"
        };

        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var pinned = CreatePinnedTarget(host, dom);
        if (scenario == "ime_composing")
        {
            dom.SetupScript = SidebarProgressCheckScript.BuildPreflightScript(
                VerifiedLiveDotRoomAdapter.Instance.TryGetSpec(),
                pinned.Route);
        }

        Assert.True((await coordinator.TryArmAsync(10, pinned)).Armed);

        await controller.TriggerSingleAttemptAsync();

        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(0, dom.InputEventCount);
        Assert.Equal(initialText, dom.EditorText);
        Assert.Equal(expectedCode, coordinator.Status.LastCode);
        Assert.Equal(SidebarProgressCheckState.Armed, controller.State);
    }

    [Fact]
    public async Task Blank_composer_with_already_enabled_send_skips_untouched_in_preflight_and_send()
    {
        var dom = SyntheticDomState.CreateReady() with { SubmitInitiallyDisabled = false };
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var preflight = await coordinator.PreflightAsync();
        Assert.False(preflight.CanArm);
        Assert.Equal("submit_already_enabled", preflight.Code);
        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(0, dom.InputEventCount);
        Assert.Equal(string.Empty, dom.EditorText);

        var pinned = CreatePinnedTarget(host, dom);
        Assert.True((await coordinator.TryArmAsync(10, pinned)).Armed);
        await controller.TriggerSingleAttemptAsync();

        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(0, dom.InputEventCount);
        Assert.Equal(string.Empty, dom.EditorText);
        Assert.Equal("submit_already_enabled", coordinator.Status.LastCode);
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("none")]
    [InlineData("non_collapsed")]
    public async Task Selection_outside_none_or_non_collapsed_skips_without_calling_execCommand_or_touching_dom(string selectionMode)
    {
        var dom = SyntheticDomState.CreateReady() with { SelectionMode = selectionMode };
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var pre = await coordinator.PreflightAsync();
        Assert.True(pre.CanArm);
        Assert.True((await coordinator.TryArmAsync(10, pre.CandidateTarget!)).Armed);

        await controller.TriggerSingleAttemptAsync();

        Assert.Equal("selection_not_in_editor", coordinator.Status.LastCode);
        Assert.Equal(0, dom.ExecCommandCount);
        Assert.Equal(0, dom.InputEventCount);
        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(string.Empty, dom.EditorText);
        Assert.Equal(SidebarProgressCheckState.Armed, controller.State);
    }

    [Fact]
    public async Task Native_insert_rejection_leaves_blank_untouched_and_unknown_residue_disarms_for_manual_check()
    {
        // 1. Native execCommand returns false and editor stays blank -> safe skip, untouched.
        var domRejected = SyntheticDomState.CreateReady() with { RejectInsertCommand = true };
        var controller1 = new FakeProgressCheckController();
        var host1 = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domRejected);
        var coordinator1 = new SidebarProgressCheckCoordinator(controller1, host1, VerifiedLiveDotRoomAdapter.Instance);
        var pre1 = await coordinator1.PreflightAsync();
        Assert.True(pre1.CanArm);
        Assert.True((await coordinator1.TryArmAsync(10, pre1.CandidateTarget!)).Armed);

        await controller1.TriggerSingleAttemptAsync();

        Assert.Equal("native_insert_rejected", coordinator1.Status.LastCode);
        Assert.Equal(1, domRejected.ExecCommandCount);
        Assert.Equal(0, domRejected.SubmitClickCount);
        Assert.Equal(string.Empty, domRejected.EditorText);
        Assert.Equal(SidebarProgressCheckState.Armed, controller1.State);

        // 2. Native execCommand fails with partial residue -> NEVER force-overwrite; disarm & surface manual check.
        var domResidue = SyntheticDomState.CreateReady() with { RejectInsertWithPartialResidue = true };
        var controller2 = new FakeProgressCheckController();
        var host2 = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domResidue);
        var coordinator2 = new SidebarProgressCheckCoordinator(controller2, host2, VerifiedLiveDotRoomAdapter.Instance);
        var pre2 = await coordinator2.PreflightAsync();
        Assert.True(pre2.CanArm);
        Assert.True((await coordinator2.TryArmAsync(10, pre2.CandidateTarget!)).Armed);

        await controller2.TriggerSingleAttemptAsync();
        await controller2.WaitUntilStoppedAsync();

        Assert.Equal(0, domResidue.SubmitClickCount);
        Assert.Equal(0, domResidue.UndoCommandCount);
        Assert.Equal("\u68c0\u67e5", domResidue.EditorText);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller2.State);
    }

    [Fact]
    public async Task Desktop_focus_pane_and_overlay_checks_skip_without_calling_TryBeginAsync()
    {
        var dom = SyntheticDomState.CreateReady();
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var pinned = CreatePinnedTarget(host, dom);
        Assert.True((await coordinator.TryArmAsync(10, pinned)).Armed);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with { IsSidebarForeground = false };
        await controller.TriggerSingleAttemptAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal("sidebar_not_foreground", coordinator.Status.LastCode);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with { IsBrowserPaneActive = false };
        await controller.TriggerSingleAttemptAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal("browser_pane_inactive", coordinator.Status.LastCode);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with { IsBlockingOverlayOpen = true };
        await controller.TriggerSingleAttemptAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal("blocking_overlay_open", coordinator.Status.LastCode);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with { IsToolbarPopupOpen = true };
        await controller.TriggerSingleAttemptAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal("toolbar_overlay_open", coordinator.Status.LastCode);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with { IsActiveModalOpen = true };
        await controller.TriggerSingleAttemptAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal("modal_overlay_open", coordinator.Status.LastCode);

        Assert.Equal(SidebarProgressCheckState.Armed, controller.State);
    }

    [Fact]
    public async Task Toolbar_and_modal_overlays_allow_preflight_and_arm_from_toolbar_but_block_live_injection_until_closed()
    {
        var dom = SyntheticDomState.CreateReady();
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        // 1. Opening the dialog from the browser toolbar leaves ToolbarPopup open and modal active during preflight/retry.
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsToolbarPopupOpen = true,
            IsActiveModalOpen = true
        };
        var preflightWithModal = await coordinator.PreflightAsync();
        Assert.True(preflightWithModal.CanArm);
        Assert.NotNull(preflightWithModal.CandidateTarget);

        // 2. TryArm from the toolbar while ToolbarPopup is still open must succeed once route/gateway/MCP/key are valid.
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsToolbarPopupOpen = true,
            IsActiveModalOpen = false
        };
        var armResult = await coordinator.TryArmAsync(10, preflightWithModal.CandidateTarget!);
        Assert.True(armResult.Armed);
        Assert.Equal("armed", armResult.Code);

        // 3. Exact route / preflight safety checks still fail closed even when overlays are open.
        host.Snapshot = CreateReadySnapshot("https://example.com/not-dots", host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsToolbarPopupOpen = true,
            IsActiveModalOpen = true
        };
        var invalidRouteArm = await coordinator.TryArmAsync(10, preflightWithModal.CandidateTarget!);
        Assert.False(invalidRouteArm.Armed);
        Assert.Equal("target_changed", invalidRouteArm.Code);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsToolbarPopupOpen = true,
            IsBlockingOverlayOpen = true
        };
        var findBarPreflight = await coordinator.PreflightAsync();
        Assert.False(findBarPreflight.CanArm);
        Assert.Equal("blocking_overlay_open", findBarPreflight.Code);

        // 4. While armed, live timer ticks skip without touching DOM when ToolbarPopup or an in-app modal is open.
        var launchesBefore = host.LaunchedScripts.Count;
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsToolbarPopupOpen = true
        };
        await controller.TriggerSingleAttemptAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal(launchesBefore, host.LaunchedScripts.Count);
        Assert.Equal("toolbar_overlay_open", coordinator.Status.LastCode);
        Assert.Equal(SidebarProgressCheckState.Armed, controller.State);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsActiveModalOpen = true
        };
        await controller.TriggerSingleAttemptAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal(launchesBefore, host.LaunchedScripts.Count);
        Assert.Equal("modal_overlay_open", coordinator.Status.LastCode);
        Assert.Equal(SidebarProgressCheckState.Armed, controller.State);

        // 5. Hard invalidation (e.g. route change) still stops even if an overlay is open.
        host.Snapshot = CreateReadySnapshot("https://chatgpt.com/dots/other-dot", host.DefaultWebViewToken, host.DefaultCoreWebViewToken) with
        {
            IsToolbarPopupOpen = true
        };
        await controller.TriggerSingleAttemptAsync();
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Deferred_send_aborts_cleanly_if_toolbar_or_modal_overlay_opens_before_finish(
        bool toolbarOpens,
        bool modalOpens)
    {
        var dom = SyntheticDomState.CreateReady() with
        {
            KeepSubmitDisabledAfterInput = true,
            EnableSubmitAfterBrowserTurn = true
        };
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        host.AfterFirstScriptLaunch = () =>
        {
            host.Snapshot = host.Snapshot with
            {
                IsToolbarPopupOpen = toolbarOpens,
                IsActiveModalOpen = modalOpens
            };
        };
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);

        await controller.TriggerSingleAttemptAsync();

        Assert.Equal(2, host.LaunchedScripts.Count);
        Assert.Equal(1, dom.ExecCommandCount);
        Assert.Equal(1, dom.UndoCommandCount);
        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(string.Empty, dom.EditorText);
        Assert.Equal(SidebarProgressCheckState.Armed, controller.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deferred_button_revalidates_and_never_overwrites_a_new_draft(bool editWhilePending)
    {
        var dom = SyntheticDomState.CreateReady() with
        {
            KeepSubmitDisabledAfterInput = true,
            EnableSubmitAfterBrowserTurn = true,
            UserEditsWhilePending = editWhilePending
        };
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);

        await controller.TriggerSingleAttemptAsync();

        Assert.Equal(2, host.LaunchedScripts.Count);
        Assert.Equal(1, dom.ExecCommandCount);
        Assert.Equal(0, dom.UndoCommandCount);
        if (editWhilePending)
        {
            await controller.WaitUntilStoppedAsync();
            Assert.Equal(0, dom.SubmitClickCount);
            Assert.Equal("new user draft", dom.EditorText);
        }
        else
        {
            Assert.Equal(1, dom.SubmitClickCount);
            Assert.Equal("send_triggered", coordinator.Status.LastCode);
        }
    }

    [Fact]
    public async Task Stop_during_deferred_button_update_only_allows_cleanup()
    {
        var dom = SyntheticDomState.CreateReady() with
        {
            KeepSubmitDisabledAfterInput = true,
            EnableSubmitAfterBrowserTurn = true
        };
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);

        var attempt = Task.Run(controller.TriggerSingleAttemptAsync);
        await host.WaitForScriptLaunchedAsync();
        await coordinator.StopAsync();
        await attempt;

        Assert.Equal(0, dom.SubmitClickCount);
        Assert.Equal(1, dom.UndoCommandCount);
        Assert.Equal(string.Empty, dom.EditorText);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);
    }

    [Fact]
    public async Task Post_insert_recheck_safely_undoes_exact_text_when_send_remains_disabled_and_never_overwrites_mutated_draft()
    {
        // Case 1: Send remains disabled after native insert -> do not click, native undo restores blank <p><br></p>.
        var domDisabled = SyntheticDomState.CreateReady() with { KeepSubmitDisabledAfterInput = true };
        var controller1 = new FakeProgressCheckController();
        var host1 = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domDisabled);
        var coordinator1 = new SidebarProgressCheckCoordinator(controller1, host1, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator1.TryArmAsync(10, CreatePinnedTarget(host1, domDisabled))).Armed);

        await controller1.TriggerSingleAttemptAsync();

        Assert.Equal(0, domDisabled.SubmitClickCount);
        Assert.Equal(1, domDisabled.UndoCommandCount);
        Assert.Equal(string.Empty, domDisabled.EditorText);
        Assert.True(domDisabled.EditorHasBlankParagraph);
        Assert.Equal("post_insert_submit_disabled", coordinator1.Status.LastCode);

        // Case 2: Send remains disabled AND native undo fails -> must NOT force-overwrite; disarms for manual check.
        var domUndoFails = SyntheticDomState.CreateReady() with
        {
            KeepSubmitDisabledAfterInput = true,
            FailUndoCommand = true
        };
        var controllerUndoFail = new FakeProgressCheckController();
        var hostUndoFail = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domUndoFails);
        var coordinatorUndoFail = new SidebarProgressCheckCoordinator(controllerUndoFail, hostUndoFail, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinatorUndoFail.TryArmAsync(10, CreatePinnedTarget(hostUndoFail, domUndoFails))).Armed);

        await controllerUndoFail.TriggerSingleAttemptAsync();
        await controllerUndoFail.WaitUntilStoppedAsync();

        Assert.Equal(0, domUndoFails.SubmitClickCount);
        Assert.Equal(1, domUndoFails.UndoCommandCount);
        Assert.Equal(SidebarProgressCheckRoutePolicy.ExactMessage, domUndoFails.EditorText);
        Assert.Equal(SidebarProgressCheckState.Stopped, controllerUndoFail.State);

        // Case 3: Room changes during input -> post-insert hard invalidation stops and does not click.
        var domMutatingRoom = SyntheticDomState.CreateReady() with
        {
            MutateRoomArticleOnInputTo = "room-switched~room-switched~CalpicoMessage~m9"
        };
        var controller2 = new FakeProgressCheckController();
        var host2 = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domMutatingRoom);
        var coordinator2 = new SidebarProgressCheckCoordinator(controller2, host2, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator2.TryArmAsync(10, CreatePinnedTarget(host2, domMutatingRoom))).Armed);

        await controller2.TriggerSingleAttemptAsync();
        await controller2.WaitUntilStoppedAsync();

        Assert.Equal(0, domMutatingRoom.SubmitClickCount);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller2.State);

        // Case 4: Draft text appears during input -> must NOT overwrite draft; disarms as unknown residue.
        var domMutatedDraft = SyntheticDomState.CreateReady() with
        {
            KeepSubmitDisabledAfterInput = true,
            MutateEditorTextOnInputTo = "user typed concurrent draft"
        };
        var controller3 = new FakeProgressCheckController();
        var host3 = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domMutatedDraft);
        var coordinator3 = new SidebarProgressCheckCoordinator(controller3, host3, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator3.TryArmAsync(10, CreatePinnedTarget(host3, domMutatedDraft))).Armed);

        await controller3.TriggerSingleAttemptAsync();
        await controller3.WaitUntilStoppedAsync();

        Assert.Equal(0, domMutatedDraft.SubmitClickCount);
        Assert.Equal(0, domMutatedDraft.UndoCommandCount);
        Assert.Equal("user typed concurrent draft", domMutatedDraft.EditorText);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller3.State);

        // Case 5: Editor node is replaced during input -> must NOT click, must NOT undo, and must disarm.
        var domReplaced = SyntheticDomState.CreateReady() with { ReplaceEditorOnInput = true };
        var controller4 = new FakeProgressCheckController();
        var host4 = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domReplaced);
        var coordinator4 = new SidebarProgressCheckCoordinator(controller4, host4, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator4.TryArmAsync(10, CreatePinnedTarget(host4, domReplaced))).Armed);

        await controller4.TriggerSingleAttemptAsync();
        await controller4.WaitUntilStoppedAsync();

        Assert.Equal(0, domReplaced.SubmitClickCount);
        Assert.Equal(0, domReplaced.UndoCommandCount);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller4.State);

        // Case 6: Selection moves outside editor while activeElement stays editor -> canNativeUndo must be false (AND, not OR), no undo & disarms.
        var domSelectionMoved = SyntheticDomState.CreateReady() with
        {
            KeepSubmitDisabledAfterInput = true,
            MoveSelectionOutsideOnInput = true
        };
        var controller5 = new FakeProgressCheckController();
        var host5 = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), domSelectionMoved);
        var coordinator5 = new SidebarProgressCheckCoordinator(controller5, host5, VerifiedLiveDotRoomAdapter.Instance);
        Assert.True((await coordinator5.TryArmAsync(10, CreatePinnedTarget(host5, domSelectionMoved))).Armed);

        await controller5.TriggerSingleAttemptAsync();
        await controller5.WaitUntilStoppedAsync();

        Assert.Equal(0, domSelectionMoved.SubmitClickCount);
        Assert.Equal(0, domSelectionMoved.UndoCommandCount);
        Assert.Equal(SidebarProgressCheckRoutePolicy.ExactMessage, domSelectionMoved.EditorText);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller5.State);
    }

    [Fact]
    public async Task Spa_route_change_tab_switch_webview_mismatch_and_process_failure_all_stop()
    {
        var dom = SyntheticDomState.CreateReady();
        var controller = new FakeProgressCheckController();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);
        coordinator.OnSourceChanged("tab-1", "https://chatgpt.com/dots/other-dot");
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);

        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);
        host.Snapshot = CreateReadySnapshot(ValidDotUrl, new object(), host.DefaultCoreWebViewToken);
        await controller.TriggerSingleAttemptAsync();
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(0, controller.TryBeginCalls);
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);

        host.Snapshot = CreateReadySnapshot(ValidDotUrl, host.DefaultWebViewToken, host.DefaultCoreWebViewToken);
        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);
        coordinator.OnTabActivated("tab-2");
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);

        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);
        coordinator.OnWebViewProcessFailed("tab-1", host.DefaultWebViewToken);
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);

        Assert.True((await coordinator.TryArmAsync(10, CreatePinnedTarget(host, dom))).Armed);
        coordinator.OnSidebarHiddenOrClosed("sidebar_closing");
        await controller.WaitUntilStoppedAsync();
        Assert.Equal(SidebarProgressCheckState.Stopped, controller.State);
    }

    [Fact]
    public async Task Real_server_controller_bridge_arms_launches_script_without_canceling_wait_and_stops_cleanly()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var serverController = new ProgressCheckController(time);
        var bridge = new ProgressCheckControllerBridge(serverController);
        var dom = SyntheticDomState.CreateReady();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(bridge, host, VerifiedLiveDotRoomAdapter.Instance);

        var preflight = await coordinator.PreflightAsync();
        Assert.True(preflight.CanArm);

        host.ResetScriptLaunchedSignal();
        var pendingScriptTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PendingExecuteScriptTask = pendingScriptTcs.Task;
        Assert.True((await coordinator.TryArmAsync(10, preflight.CandidateTarget!)).Armed);
        Assert.Equal(ProgressCheckState.Armed, serverController.State);

        // Advance timer by 10 minutes -> controller fires tick and launches ExecuteScriptAsync.
        time.Advance(TimeSpan.FromMinutes(10));
        await host.WaitForScriptLaunchedAsync();

        // Stop while ExecuteScriptAsync is in flight -> enters Stopping without canceling the wait.
        var stopTask = coordinator.StopAsync("mcp_stop");
        Assert.Equal(ProgressCheckState.Stopping, serverController.State);
        Assert.Equal(SidebarProgressCheckState.Stopping, coordinator.State);
        Assert.False(stopTask.IsCompleted);

        pendingScriptTcs.SetResult("{\"ok\":true,\"code\":\"send_triggered\",\"roomMarker\":\"room-verified-99\",\"timeOrigin\":1000,\"articleCount\":1,\"hardInvalidation\":false}");
        var stoppedState = await stopTask;

        Assert.Equal(SidebarProgressCheckState.Stopped, stoppedState);
        Assert.Equal(ProgressCheckState.Stopped, serverController.State);

        // Advancing time after stop must not launch another script.
        var launchesBefore = host.LaunchedScripts.Count;
        time.Advance(TimeSpan.FromMinutes(20));
        await Task.Delay(30);
        Assert.Equal(launchesBefore, host.LaunchedScripts.Count);
    }

    [Fact]
    public async Task Stopping_timeout_reports_stopping_in_stop_async_and_request_stop_until_settled()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var serverController = new ProgressCheckController(time);
        var bridge = new ProgressCheckControllerBridge(serverController);
        var dom = SyntheticDomState.CreateReady();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var coordinator = new SidebarProgressCheckCoordinator(bridge, host, VerifiedLiveDotRoomAdapter.Instance);

        var preflight = await coordinator.PreflightAsync();
        Assert.True(preflight.CanArm);

        // 1. StopAsync times out after 3s StopWait -> must report Stopping (NOT "已停止").
        host.ResetScriptLaunchedSignal();
        var pending1 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PendingExecuteScriptTask = pending1.Task;
        Assert.True((await coordinator.TryArmAsync(10, preflight.CandidateTarget!)).Armed);
        time.Advance(TimeSpan.FromMinutes(10));
        await host.WaitForScriptLaunchedAsync();

        var stopTask = coordinator.StopAsync("user_stopped");
        await Task.Delay(25);
        time.Advance(TimeSpan.FromSeconds(4));

        var stopOutcome = await stopTask;
        Assert.Equal(SidebarProgressCheckState.Stopping, stopOutcome);
        Assert.Equal(SidebarProgressCheckState.Stopping, coordinator.Status.State);
        Assert.Contains("\u6b63\u5728\u505c\u6b62", coordinator.Status.LastMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\u5df2\u505c\u6b62", coordinator.Status.LastMessage ?? string.Empty, StringComparison.Ordinal);

        // Settle in-flight script and sync -> now transitions to Stopped (and never clobbers back to armed message).
        pending1.SetResult("{\"ok\":true,\"code\":\"send_triggered\",\"roomMarker\":\"room-verified-99\",\"timeOrigin\":1000,\"articleCount\":1,\"hardInvalidation\":false}");
        for (var i = 0; i < 40 && coordinator.State != SidebarProgressCheckState.Stopped; i++)
        {
            await Task.Delay(15);
        }
        coordinator.SyncExternalState();
        Assert.Equal(SidebarProgressCheckState.Stopped, coordinator.Status.State);
        Assert.Contains("\u5df2\u505c\u6b62", coordinator.Status.LastMessage ?? string.Empty, StringComparison.Ordinal);

        // 2. RequestStop when StopAsync times out into Stopping -> must keep reporting Stopping until settled.
        host.ResetScriptLaunchedSignal();
        var pending2 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PendingExecuteScriptTask = pending2.Task;
        Assert.True((await coordinator.TryArmAsync(10, preflight.CandidateTarget!)).Armed);
        time.Advance(TimeSpan.FromMinutes(10));
        await host.WaitForScriptLaunchedAsync();

        coordinator.RequestStop("route_changed");
        await Task.Delay(40);
        time.Advance(TimeSpan.FromSeconds(4));
        await Task.Delay(40);

        Assert.Equal(SidebarProgressCheckState.Stopping, coordinator.Status.State);
        Assert.Contains("\u6b63\u5728\u505c\u6b62", coordinator.Status.LastMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\u5df2\u505c\u6b62", coordinator.Status.LastMessage ?? string.Empty, StringComparison.Ordinal);

        pending2.SetResult("{\"ok\":true,\"code\":\"send_triggered\",\"roomMarker\":\"room-verified-99\",\"timeOrigin\":1000,\"articleCount\":1,\"hardInvalidation\":false}");
        for (var i = 0; i < 40 && coordinator.State != SidebarProgressCheckState.Stopped; i++)
        {
            await Task.Delay(15);
        }
        coordinator.SyncExternalState();
        Assert.Equal(SidebarProgressCheckState.Stopped, coordinator.Status.State);
    }

    [Fact]
    public async Task Concurrent_status_and_request_stop_during_controller_gate_never_deadlock_or_invert_locks()
    {
        var dom = SyntheticDomState.CreateReady();
        var host = new FakeSidebarProgressHost(CreateReadySnapshot(ValidDotUrl), dom);
        var gateHeld = new ManualResetEventSlim(false);
        var releaseGate = new ManualResetEventSlim(false);
        var controller = new LockOrderAssertingController(gateHeld, releaseGate);
        var coordinator = new SidebarProgressCheckCoordinator(controller, host, VerifiedLiveDotRoomAdapter.Instance);

        var pinned = CreatePinnedTarget(host, dom);
        Assert.True((await coordinator.TryArmAsync(10, pinned)).Armed);

        var attemptTask = Task.Run(() => controller.TriggerAttemptUnderGateAsync());
        Assert.True(gateHeld.Wait(TimeSpan.FromSeconds(5)));

        var statusTask = Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                _ = coordinator.Status;
                coordinator.SyncExternalState();
            }
        });
        var stopTask = Task.Run(() => coordinator.RequestStop("concurrent_stop"));

        await Task.Delay(40);
        releaseGate.Set();

        await Task.WhenAll(attemptTask, statusTask, stopTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(controller.DetectedLockInversion);
    }

    private static SidebarBrowserTargetSnapshot CreateReadySnapshot(string url)
        => CreateReadySnapshot(url, new object(), new object());

    private static SidebarBrowserTargetSnapshot CreateReadySnapshot(string url, object webViewToken, object coreToken)
        => new(
            IsSidebarOpen: true,
            IsSidebarVisible: true,
            IsSidebarMinimized: false,
            IsSidebarForeground: true,
            IsBrowserPaneActive: true,
            IsBlockingOverlayOpen: false,
            IsGatewayRunning: true,
            IsMcpEnabled: true,
            HasEnabledLocalApiKey: true,
            ActiveTabId: "tab-1",
            ActiveTabTitle: "Dot Chat",
            ActiveTabUrl: url,
            IsActiveTabLoading: false,
            WebViewToken: webViewToken,
            CoreWebViewToken: coreToken,
            DocumentGeneration: 1);

    private static PinnedSidebarProgressTarget CreatePinnedTarget(FakeSidebarProgressHost host, SyntheticDomState dom)
    {
        Assert.True(SidebarProgressCheckRoutePolicy.TryParseStrictDotChatRoute(ValidDotUrl, out var route, out _));
        var roomId = dom.ArticleIds.FirstOrDefault()?.Split('~').FirstOrDefault() ?? "room-verified-99";
        return new PinnedSidebarProgressTarget(
            "tab-1",
            "Dot Chat",
            host.DefaultWebViewToken,
            host.DefaultCoreWebViewToken,
            1,
            route!,
            dom.TimeOrigin,
            roomId);
    }

    private static int CountOccurrences(string source, string marker)
        => source.Split(marker, StringSplitOptions.None).Length - 1;

    private static string FindRepositoryRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "LLMGateway.slnx")))
                {
                    return dir.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not find repository root.");
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<TimerEntry> _timers = [];
        private DateTimeOffset _utcNow = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = new TimerEntry(this, callback, state, dueTime, period);
            lock (_lock)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    entry.DueAt = _utcNow + dueTime;
                    _timers.Add(entry);
                }
            }
            return entry;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_lock)
            {
                _utcNow += delta;
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    var entry = _timers[i];
                    if (entry.Disposed || entry.DueAt is null)
                    {
                        _timers.RemoveAt(i);
                        continue;
                    }

                    if (entry.DueAt <= _utcNow)
                    {
                        due.Add((entry.Callback, entry.State));
                        if (entry.Period == Timeout.InfiniteTimeSpan || entry.Period <= TimeSpan.Zero)
                        {
                            entry.DueAt = null;
                            _timers.RemoveAt(i);
                        }
                        else
                        {
                            entry.DueAt = _utcNow + entry.Period;
                        }
                    }
                }
            }

            foreach (var (callback, state) in due)
            {
                callback(state);
            }
        }

        private sealed class TimerEntry(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public TimeSpan Period { get; private set; } = period;
            public DateTimeOffset? DueAt { get; set; } = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow() + dueTime;
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock)
                {
                    if (Disposed) return false;
                    Period = period;
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._utcNow + dueTime;
                    if (DueAt is not null && !owner._timers.Contains(this))
                    {
                        owner._timers.Add(this);
                    }
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._lock)
                {
                    Disposed = true;
                    DueAt = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class LockOrderAssertingController(
        ManualResetEventSlim gateHeld,
        ManualResetEventSlim releaseGate) : ISidebarProgressCheckController
    {
        private readonly object _gate = new();
        private readonly ManualResetEventSlim _gateHeld = gateHeld;
        private readonly ManualResetEventSlim _releaseGate = releaseGate;
        private Func<ISidebarProgressCheckLease, CancellationToken, Task>? _attempt;
        private SidebarProgressCheckState _state = SidebarProgressCheckState.Stopped;

        public bool DetectedLockInversion { get; private set; }

        public SidebarProgressCheckState State
        {
            get
            {
                if (!Monitor.TryEnter(_gate, TimeSpan.FromSeconds(2)))
                {
                    DetectedLockInversion = true;
                    return _state;
                }
                try
                {
                    return _state;
                }
                finally
                {
                    Monitor.Exit(_gate);
                }
            }
        }

        public bool TryArm(TimeSpan interval, Func<ISidebarProgressCheckLease, CancellationToken, Task> attempt)
        {
            lock (_gate)
            {
                if (_state != SidebarProgressCheckState.Stopped) return false;
                _attempt = attempt;
                _state = SidebarProgressCheckState.Armed;
                return true;
            }
        }

        public Task<SidebarProgressCheckState> StopAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _attempt = null;
                _state = SidebarProgressCheckState.Stopped;
                return Task.FromResult(_state);
            }
        }

        public async Task TriggerAttemptUnderGateAsync()
        {
            Func<ISidebarProgressCheckLease, CancellationToken, Task>? attempt;
            lock (_gate)
            {
                attempt = _attempt;
            }
            if (attempt is not null)
            {
                await attempt(new AssertingLease(this), CancellationToken.None);
            }
        }

        private sealed class AssertingLease(LockOrderAssertingController owner) : ISidebarProgressCheckLease
        {
            public async Task<bool> TryContinueAsync(Func<Task> action)
            {
                await action();
                return true;
            }
            public Task<bool> TryBeginAsync(Func<string, Task> begin)
            {
                lock (owner._gate)
                {
                    var task = begin(SidebarProgressCheckRoutePolicy.ExactMessage);
                    owner._gateHeld.Set();
                    owner._releaseGate.Wait(TimeSpan.FromSeconds(5));
                    return task.ContinueWith(_ => true, TaskScheduler.Default);
                }
            }
        }
    }

    private sealed class FakeProgressCheckController : ISidebarProgressCheckController
    {
        private readonly object _sync = new();
        private Func<ISidebarProgressCheckLease, CancellationToken, Task>? _attempt;
        private CancellationTokenSource? _armCts;
        private Task? _inFlightBegin;
        private SidebarProgressCheckState _state = SidebarProgressCheckState.Stopped;

        public SidebarProgressCheckState State
        {
            get
            {
                lock (_sync)
                {
                    return _state;
                }
            }
        }

        public TimeSpan ArmedInterval { get; private set; }

        public int TryBeginCalls { get; private set; }

        public bool TryArm(TimeSpan interval, Func<ISidebarProgressCheckLease, CancellationToken, Task> attempt)
        {
            lock (_sync)
            {
                if (_state != SidebarProgressCheckState.Stopped)
                {
                    return false;
                }

                ArmedInterval = interval;
                _attempt = attempt;
                _armCts = new CancellationTokenSource();
                _state = SidebarProgressCheckState.Armed;
                return true;
            }
        }

        public async Task TriggerSingleAttemptAsync()
        {
            Func<ISidebarProgressCheckLease, CancellationToken, Task>? attempt;
            CancellationToken ct;
            lock (_sync)
            {
                if (_state != SidebarProgressCheckState.Armed || _attempt is null || _armCts is null)
                {
                    return;
                }
                attempt = _attempt;
                ct = _armCts.Token;
            }

            await attempt(new FakeLease(this), ct);
        }

        public async Task<SidebarProgressCheckState> StopAsync(CancellationToken cancellationToken = default)
        {
            Task? inFlight;
            CancellationTokenSource? cts;
            lock (_sync)
            {
                if (_state == SidebarProgressCheckState.Stopped)
                {
                    return SidebarProgressCheckState.Stopped;
                }

                _state = SidebarProgressCheckState.Stopping;
                cts = _armCts;
                inFlight = _inFlightBegin;
            }

            cts?.Cancel();
            if (inFlight is not null)
            {
                await inFlight.WaitAsync(cancellationToken);
            }

            lock (_sync)
            {
                _attempt = null;
                _armCts?.Dispose();
                _armCts = null;
                _inFlightBegin = null;
                _state = SidebarProgressCheckState.Stopped;
                return _state;
            }
        }

        public async Task WaitUntilStoppedAsync()
        {
            for (var i = 0; i < 100; i++)
            {
                if (State == SidebarProgressCheckState.Stopped)
                {
                    return;
                }
                await Task.Delay(15);
            }
            Assert.Equal(SidebarProgressCheckState.Stopped, State);
        }

        private sealed class FakeLease(FakeProgressCheckController owner) : ISidebarProgressCheckLease
        {
            public async Task<bool> TryContinueAsync(Func<Task> action)
            {
                Task launched;
                lock (owner._sync)
                {
                    if (owner._state != SidebarProgressCheckState.Armed)
                        return false;
                    launched = action();
                }
                await launched;
                return true;
            }
            public async Task<bool> TryBeginAsync(Func<string, Task> begin)
            {
                Task launched;
                lock (owner._sync)
                {
                    if (owner._state != SidebarProgressCheckState.Armed)
                    {
                        return false;
                    }

                    owner.TryBeginCalls++;
                    launched = begin(SidebarProgressCheckRoutePolicy.ExactMessage);
                    owner._inFlightBegin = launched;
                }

                try
                {
                    await launched;
                    return true;
                }
                finally
                {
                    lock (owner._sync)
                    {
                        if (ReferenceEquals(owner._inFlightBegin, launched))
                        {
                            owner._inFlightBegin = null;
                        }
                    }
                }
            }
        }
    }

    private sealed class FakeSidebarProgressHost : ISidebarBrowserProgressHost
    {
        private readonly SyntheticDomState? _dom;
        private (SyntheticDomState Seed, string Script)? _pendingDom;
        private TaskCompletionSource _scriptLaunched = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeSidebarProgressHost(SidebarBrowserTargetSnapshot snapshot, SyntheticDomState? dom = null)
        {
            _dom = dom;
            DefaultWebViewToken = new object();
            DefaultCoreWebViewToken = new object();
            Snapshot = snapshot with
            {
                WebViewToken = DefaultWebViewToken,
                CoreWebViewToken = DefaultCoreWebViewToken
            };
        }

        public object DefaultWebViewToken { get; }

        public object DefaultCoreWebViewToken { get; }

        public SidebarBrowserTargetSnapshot Snapshot { get; set; }

        public List<string> LaunchedScripts { get; } = [];

        public Task<string>? PendingExecuteScriptTask { get; set; }

        public Action? AfterFirstScriptLaunch { get; set; }

        public void ResetScriptLaunchedSignal()
            => _scriptLaunched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitForScriptLaunchedAsync() => _scriptLaunched.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public Task<T> RunOnUiThreadAsync<T>(Func<T> action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(action());
        }

        public Task RunOnUiThreadAsync(Func<Task> action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return action();
        }

        public SidebarBrowserTargetSnapshot CaptureSnapshot() => Snapshot;

        public Task<string> LaunchExecuteScriptAsync(object webViewToken, object coreWebViewToken, string script)
        {
            LaunchedScripts.Add(script);
            _scriptLaunched.TrySetResult();
            if (PendingExecuteScriptTask is not null)
            {
                return PendingExecuteScriptTask;
            }

            if (_dom is null)
            {
                throw new InvalidOperationException("No synthetic DOM configured.");
            }

            if (_pendingDom is { } pending)
            {
                _pendingDom = null;
                return Task.FromResult(NodeSyntheticDomRunner.Execute(_dom, script, pending.Seed, pending.Script));
            }

            var seed = _dom with { };
            var output = NodeSyntheticDomRunner.Execute(_dom, script);
            if (SidebarProgressCheckScript.ParseScriptResult(output).Code == "send_pending")
            {
                _pendingDom = (seed, script);
                AfterFirstScriptLaunch?.Invoke();
            }
            return Task.FromResult(output);
        }

        public void OnStatusChanged(SidebarProgressCheckStatusSnapshot status)
        {
        }
    }

    private sealed record SyntheticDomState
    {
        public string Url { get; set; } = ValidDotUrl;
        public double TimeOrigin { get; set; } = 1000;
        public string ReadyState { get; set; } = "complete";
        public string DocumentVisibilityState { get; set; } = "visible";
        public bool DocumentHasFocus { get; set; } = true;
        public bool HasMainScope { get; set; } = true;
        public string[] ArticleIds { get; set; } = ["room-verified-99~room-verified-99~CalpicoMessage~msg-1"];
        public string[] AsideArticleIds { get; set; } = [];
        public string EditorHtmlMode { get; set; } = "empty_p_br";
        public string EditorText { get; set; } = string.Empty;
        public bool EditorFocused { get; set; } = true;
        public bool EditorHasBlankParagraph { get; set; } = true;
        public string SubmitLabel { get; set; } = "Send";
        public bool SubmitInitiallyDisabled { get; set; } = true;
        public bool KeepSubmitDisabledAfterInput { get; set; }
        public bool EnableSubmitAfterBrowserTurn { get; set; }
        public bool UserEditsWhilePending { get; set; }
        public bool HasAttachmentsContainer { get; set; } = true;
        public bool HasAttachmentElement { get; set; }
        public string AttachmentText { get; set; } = string.Empty;
        public bool HasFileInputFiles { get; set; }
        public bool IsStreamingAttribute { get; set; }
        public bool HasStopButton { get; set; }
        public bool IsComposing { get; set; }
        public bool DataComposing { get; set; }
        public string? SetupScript { get; set; }
        public bool DuplicateComposerRoot { get; set; }
        public bool DuplicateEditor { get; set; }
        public bool DuplicateSubmit { get; set; }
        public string? MutateRoomArticleOnInputTo { get; set; }
        public string? MutateEditorTextOnInputTo { get; set; }
        public bool ReplaceEditorOnInput { get; set; }
        public string SelectionMode { get; set; } = "inside";
        public bool MoveSelectionOutsideOnInput { get; set; }
        public bool RejectInsertCommand { get; set; }
        public bool RejectInsertWithPartialResidue { get; set; }
        public bool FailUndoCommand { get; set; }
        public int ExecCommandCount { get; set; }
        public int UndoCommandCount { get; set; }
        public int SubmitClickCount { get; set; }
        public int InputEventCount { get; set; }
        public string? LastSubmittedText { get; set; }

        public static SyntheticDomState CreateReady() => new();
    }

    private static class NodeSyntheticDomRunner
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public static string Execute(SyntheticDomState state, string script, SyntheticDomState? seed = null, string? firstScript = null)
        {
            var nodePath = ResolveNodeExecutable();
            var stateJson = JsonSerializer.Serialize(seed ?? state, JsonOptions);
            var harness = $$"""
const state = {{stateJson}};
const parsedUrl = new URL(state.url);

class BaseElement {
  constructor(tagName) {
    this.tagName = tagName.toUpperCase();
    this.attributes = new Map();
    this.children = [];
    this.childNodes = [];
    this.parentNode = null;
    this.isConnected = true;
    this.hidden = false;
    this.disabled = false;
    this.readOnly = false;
    this.listeners = new Map();
  }
  setAttribute(k, v) { this.attributes.set(String(k), String(v)); }
  getAttribute(k) { return this.attributes.has(String(k)) ? this.attributes.get(String(k)) : null; }
  getClientRects() { return [{ width: 100, height: 24 }]; }
  addEventListener(type, fn) {
    if (!this.listeners.has(type)) this.listeners.set(type, []);
    this.listeners.get(type).push(fn);
  }
  dispatchEvent(ev) {
    const list = this.listeners.get(ev.type) || [];
    for (const fn of list) fn(ev);
    return true;
  }
  contains(node) {
    if (node === this) return true;
    for (const c of this.childNodes) {
      if (c === node || (c.contains && c.contains(node))) return true;
    }
    return false;
  }
  closest(tag) {
    const target = String(tag).toUpperCase();
    let cur = this;
    while (cur) {
      if (cur.tagName === target) return cur;
      cur = cur.parentNode;
    }
    return null;
  }
  appendChild(child) {
    this.childNodes.push(child);
    if (child && typeof child === 'object') {
      child.parentNode = this;
      if (child.nodeType === 1 || child instanceof BaseElement) {
        child.nodeType = 1;
        this.children.push(child);
      }
    }
    return child;
  }
  replaceChildren(...nodes) {
    this.childNodes = [];
    this.children = [];
    for (const n of nodes) this.appendChild(n);
  }
  get textContent() {
    if (this._explicitText !== undefined) return this._explicitText;
    let out = '';
    for (const c of this.childNodes) {
      if (c.nodeType === 3) out += c.nodeValue || '';
      else if (c instanceof BaseElement) {
        out += c.tagName === 'BR' ? '\n' : c.textContent;
      }
    }
    return out;
  }
  set textContent(v) {
    this._explicitText = undefined;
    const str = v === null || v === undefined ? '' : String(v);
    this.childNodes = [];
    this.children = [];
    if (str.length > 0) {
      this.appendChild({ nodeType: 3, nodeValue: str });
    }
  }
  matchesSingle(sel) {
    sel = sel.trim();
    if (sel === 'article[data-message-id]') return this.tagName === 'ARTICLE' && this.getAttribute('data-message-id') !== null;
    if (sel === '[data-codex-composer-root]') return this.getAttribute('data-codex-composer-root') !== null;
    if (sel === '[data-composer-body]') return this.getAttribute('data-composer-body') !== null;
    if (sel === '[data-composer-attachments]') return this.getAttribute('data-composer-attachments') !== null;
    if (sel === '[data-composer-trailing-controls]') return this.getAttribute('data-composer-trailing-controls') !== null;
    if (sel === "button[aria-label='Send']" || sel === "button[aria-label='\u53d1\u9001']") {
      return this.tagName === 'BUTTON' && this.getAttribute('aria-label') === (sel.includes("Send") ? "Send" : "\u53d1\u9001");
    }
    if (sel === "div[contenteditable='true'][role='textbox'][data-composer-markdown]") {
      return this.tagName === 'DIV' && this.getAttribute('contenteditable') === 'true' &&
        this.getAttribute('role') === 'textbox' && this.getAttribute('data-composer-markdown') !== null;
    }
    if (sel === '[contenteditable="true"]') return this.getAttribute('contenteditable') === 'true';
    if (sel === 'textarea') return this.tagName === 'TEXTAREA';
    if (sel === 'input[type="file"]') return this.tagName === 'INPUT' && this.getAttribute('type') === 'file';
    if (sel === '[data-message-streaming="true"]') return this.getAttribute('data-message-streaming') === 'true';
    if (sel === '[data-streaming="true"]') return this.getAttribute('data-streaming') === 'true';
    if (sel === 'button[aria-label*="Stop" i]') return this.tagName === 'BUTTON' && /stop/i.test(this.getAttribute('aria-label') || '');
    if (sel === 'button[data-testid*="stop" i]') return this.tagName === 'BUTTON' && /stop/i.test(this.getAttribute('data-testid') || '');
    return false;
  }
  querySelectorAll(selector) {
    const parts = selector.split(',').map((s) => s.trim()).filter(Boolean);
    const out = [];
    const walk = (n) => {
      for (const c of (n.children || [])) {
        if (parts.some((p) => c.matchesSingle(p))) out.push(c);
        walk(c);
      }
    };
    walk(this);
    return out;
  }
}

const root = new BaseElement('body');
const mainEl = new BaseElement('main');
const asideEl = new BaseElement('aside');
root.appendChild(mainEl);
root.appendChild(asideEl);

const articleElements = [];
for (const aid of state.articleIds) {
  const art = new BaseElement('article');
  art.setAttribute('data-message-id', aid);
  mainEl.appendChild(art);
  articleElements.push(art);
}
for (const asideId of state.asideArticleIds) {
  const art = new BaseElement('article');
  art.setAttribute('data-message-id', asideId);
  asideEl.appendChild(art);
}
if (state.isStreamingAttribute && articleElements.length > 0) {
  articleElements[0].setAttribute('data-message-streaming', 'true');
}

const composerRoot = new BaseElement('div');
composerRoot.setAttribute('data-codex-composer-root', '');
if (state.hasMainScope) {
  mainEl.appendChild(composerRoot);
} else {
  root.appendChild(composerRoot);
}

if (state.duplicateComposerRoot) {
  const extraRoot = new BaseElement('div');
  extraRoot.setAttribute('data-codex-composer-root', '');
  mainEl.appendChild(extraRoot);
}

const composerBody = new BaseElement('div');
composerBody.setAttribute('data-composer-body', '');
composerRoot.appendChild(composerBody);

let attachmentsEl = null;
if (state.hasAttachmentsContainer) {
  attachmentsEl = new BaseElement('div');
  attachmentsEl.setAttribute('data-composer-attachments', '');
  if (state.hasAttachmentElement) {
    const chip = new BaseElement('div');
    chip.textContent = 'attachment.png';
    attachmentsEl.appendChild(chip);
  } else if (state.attachmentText) {
    attachmentsEl.appendChild({ nodeType: 3, nodeValue: state.attachmentText });
  }
  composerBody.appendChild(attachmentsEl);
}

if (state.hasFileInputFiles) {
  const fileInput = new BaseElement('input');
  fileInput.setAttribute('type', 'file');
  fileInput.files = [{ name: 'secret.txt' }];
  composerRoot.appendChild(fileInput);
}

let editorEl = new BaseElement('div');
editorEl.isContentEditable = true;
editorEl.setAttribute('contenteditable', 'true');
editorEl.setAttribute('role', 'textbox');
editorEl.setAttribute('data-composer-markdown', '');
if (state.dataComposing) {
  editorEl.setAttribute('data-composing', 'true');
}

if (state.editorHtmlMode === 'empty_p_br' && !state.editorText) {
  const p = new BaseElement('p');
  p.appendChild(new BaseElement('br'));
  editorEl.appendChild(p);
} else if (state.editorHtmlMode === 'two_paragraphs') {
  editorEl.appendChild(new BaseElement('p'));
  editorEl.appendChild(new BaseElement('p'));
} else if (state.editorHtmlMode === 'chip_span') {
  editorEl.appendChild(new BaseElement('span'));
} else if (state.editorText) {
  const p = new BaseElement('p');
  p.textContent = state.editorText;
  editorEl.appendChild(p);
}
composerBody.appendChild(editorEl);

if (state.duplicateEditor) {
  const extraEditor = new BaseElement('div');
  extraEditor.isContentEditable = true;
  extraEditor.setAttribute('contenteditable', 'true');
  extraEditor.setAttribute('role', 'textbox');
  extraEditor.setAttribute('data-composer-markdown', '');
  composerBody.appendChild(extraEditor);
}

const trailingControls = new BaseElement('div');
trailingControls.setAttribute('data-composer-trailing-controls', '');
composerRoot.appendChild(trailingControls);

const submitEl = new BaseElement('button');
submitEl.setAttribute('aria-label', state.submitLabel);
submitEl.disabled = !!state.submitInitiallyDisabled;
if (submitEl.disabled) {
  submitEl.setAttribute('aria-disabled', 'true');
} else {
  submitEl.setAttribute('aria-disabled', 'false');
}
submitEl.click = () => {
  state.submitClickCount += 1;
  state.lastSubmittedText = editorEl.textContent.replace(/\n/g, '');
};
trailingControls.appendChild(submitEl);

if (state.hasStopButton) {
  const stopBtn = new BaseElement('button');
  stopBtn.setAttribute('aria-label', 'Stop generating');
  trailingControls.appendChild(stopBtn);
}

if (state.duplicateSubmit) {
  const extraSubmit = new BaseElement('button');
  extraSubmit.setAttribute('aria-label', '\u53d1\u9001');
  trailingControls.appendChild(extraSubmit);
}

editorEl.addEventListener('input', () => {
  state.inputEventCount += 1;
  if (state.mutateRoomArticleOnInputTo && articleElements.length > 0) {
    articleElements[0].setAttribute('data-message-id', state.mutateRoomArticleOnInputTo);
  }
  if (state.mutateEditorTextOnInputTo !== null && state.mutateEditorTextOnInputTo !== undefined) {
    editorEl.textContent = state.mutateEditorTextOnInputTo;
  }
  if (state.replaceEditorOnInput) {
    const replacement = new BaseElement('div');
    replacement.isContentEditable = true;
    replacement.setAttribute('contenteditable', 'true');
    replacement.setAttribute('role', 'textbox');
    replacement.setAttribute('data-composer-markdown', '');
    replacement.textContent = editorEl.textContent;
    if (attachmentsEl) {
      composerBody.replaceChildren(attachmentsEl, replacement);
    } else {
      composerBody.replaceChildren(replacement);
    }
    editorEl = replacement;
  }
  if (state.moveSelectionOutsideOnInput) {
    state.selectionMode = 'outside';
  }
  if (!state.keepSubmitDisabledAfterInput && editorEl.textContent.replace(/\n/g, '').length > 0) {
    submitEl.disabled = false;
    submitEl.setAttribute('aria-disabled', 'false');
  } else {
    submitEl.disabled = true;
    submitEl.setAttribute('aria-disabled', 'true');
  }
});

globalThis.InputEvent = class InputEvent {
  constructor(type, init = {}) { this.type = type; Object.assign(this, init); }
};
globalThis.location = {
  protocol: parsedUrl.protocol,
  hostname: parsedUrl.hostname,
  port: parsedUrl.port,
  origin: parsedUrl.origin,
  pathname: parsedUrl.pathname,
  search: parsedUrl.search
};
globalThis.performance = { timeOrigin: state.timeOrigin };
globalThis.window = {
  getComputedStyle: () => ({ display: 'block', visibility: 'visible' }),
  getSelection: () => {
    if (state.selectionMode === 'inside') {
      return { rangeCount: 1, isCollapsed: true, anchorNode: editorEl, focusNode: editorEl };
    }
    if (state.selectionMode === 'outside') {
      return { rangeCount: 1, isCollapsed: true, anchorNode: root, focusNode: root };
    }
    if (state.selectionMode === 'non_collapsed') {
      return { rangeCount: 1, isCollapsed: false, anchorNode: editorEl, focusNode: editorEl };
    }
    return { rangeCount: 0, isCollapsed: true, anchorNode: null, focusNode: null };
  }
};
globalThis.document = {
  readyState: state.readyState,
  visibilityState: state.documentVisibilityState,
  activeElement: state.editorFocused ? editorEl : root,
  listeners: new Map(),
  hasFocus: () => !!state.documentHasFocus,
  createElement: (tag) => new BaseElement(tag),
  execCommand: (cmd, _ui, val) => {
    if (cmd === 'insertText') {
      state.execCommandCount += 1;
      if (state.rejectInsertCommand) {
        return false;
      }
      if (state.rejectInsertWithPartialResidue) {
        editorEl.textContent = '\u68c0\u67e5';
        return false;
      }
      const childNodes = editorEl.childNodes || [];
      if (childNodes.length === 1 && childNodes[0].tagName === 'P') {
        childNodes[0].textContent = val;
      } else {
        editorEl.textContent = val;
      }
      editorEl.dispatchEvent(new InputEvent('input', { bubbles: true, data: val, inputType: 'insertText' }));
      return true;
    }
    if (cmd === 'undo') {
      state.undoCommandCount += 1;
      if (state.failUndoCommand) {
        return false;
      }
      const p = new BaseElement('p');
      p.appendChild(new BaseElement('br'));
      editorEl.replaceChildren(p);
      return true;
    }
    return false;
  },
  addEventListener(type, fn) {
    if (!this.listeners.has(type)) this.listeners.set(type, []);
    this.listeners.get(type).push(fn);
  },
  dispatchEvent(ev) {
    const list = this.listeners.get(ev.type) || [];
    for (const fn of list) fn(ev);
    return true;
  },
  removeEventListener(type, fn) {
    this.listeners.set(type, (this.listeners.get(type) || []).filter(x => x !== fn));
  },
  querySelectorAll: (sel) => root.querySelectorAll(sel)
};

if (state.setupScript) {
  eval(state.setupScript);
}
if (state.isComposing) {
  globalThis.document.dispatchEvent({ type: 'compositionstart' });
}
const firstScript = {{JsonSerializer.Serialize(firstScript)}};
if (firstScript !== null) {
  const pending = eval(firstScript);
  if (pending.code !== 'send_pending') throw new Error('Expected deferred composer edit');
  if (state.enableSubmitAfterBrowserTurn) {
    submitEl.disabled = false;
    submitEl.setAttribute('aria-disabled', 'false');
  }
  if (state.userEditsWhilePending) {
    editorEl.textContent = 'new user draft';
    document.dispatchEvent({ type: 'input' });
  }
}
const scriptResult = eval({{JsonSerializer.Serialize(script)}});
const isBlankP = editorEl.childNodes.length === 1 &&
  editorEl.childNodes[0].tagName === 'P' &&
  editorEl.childNodes[0].childNodes.length === 1 &&
  editorEl.childNodes[0].childNodes[0].tagName === 'BR';
state.editorHasBlankParagraph = isBlankP;
state.editorText = editorEl.textContent.replace(/\n/g, '');
process.stdout.write(JSON.stringify({ scriptResult, state }));
""";

            var psi = new ProcessStartInfo
            {
                FileName = nodePath,
                Arguments = "-",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start node.");
            process.StandardInput.Write(harness);
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(10_000);
            Assert.True(process.ExitCode == 0, $"Node synthetic DOM failed ({process.ExitCode}): {stderr}");

            using var doc = JsonDocument.Parse(stdout);
            var updatedState = doc.RootElement.GetProperty("state");
            state.EditorText = updatedState.GetProperty("editorText").GetString() ?? string.Empty;
            state.EditorHasBlankParagraph = updatedState.GetProperty("editorHasBlankParagraph").GetBoolean();
            state.ExecCommandCount = updatedState.GetProperty("execCommandCount").GetInt32();
            state.UndoCommandCount = updatedState.GetProperty("undoCommandCount").GetInt32();
            state.SubmitClickCount = updatedState.GetProperty("submitClickCount").GetInt32();
            state.InputEventCount = updatedState.GetProperty("inputEventCount").GetInt32();
            state.LastSubmittedText = updatedState.TryGetProperty("lastSubmittedText", out var lst) && lst.ValueKind == JsonValueKind.String
                ? lst.GetString()
                : null;

            return doc.RootElement.GetProperty("scriptResult").GetRawText();
        }

        private static string ResolveNodeExecutable()
        {
            var candidate = @"D:\Node.js\node.exe";
            return File.Exists(candidate) ? candidate : "node";
        }
    }
}
