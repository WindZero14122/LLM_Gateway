namespace LLMGateway.App;

internal enum SidebarProgressCheckState
{
    Stopped,
    Armed,
    Stopping
}

internal interface ISidebarProgressCheckLease
{
    Task<bool> TryBeginAsync(Func<string, Task> begin);
    Task<bool> TryContinueAsync(Func<Task> action);
}

internal interface ISidebarProgressCheckController
{
    SidebarProgressCheckState State { get; }

    bool TryArm(TimeSpan interval, Func<ISidebarProgressCheckLease, CancellationToken, Task> attempt);

    Task<SidebarProgressCheckState> StopAsync(CancellationToken cancellationToken = default);
}

internal sealed record SidebarDotRoomAdapterSpec(
    string ComposerRootSelector,
    string ComposerBodySelector,
    string EditorSelector,
    string AttachmentsContainerSelector,
    string TrailingControlsSelector,
    string SubmitButtonSelector,
    string ArticleSelector,
    string MessageIdAttribute,
    string MessageIdMarkerToken);

internal interface ISidebarDotRoomAdapter
{
    bool IsProductionReady { get; }

    string? UnavailableReason { get; }

    SidebarDotRoomAdapterSpec? TryGetSpec();
}

internal sealed class VerifiedLiveDotRoomAdapter : ISidebarDotRoomAdapter
{
    public const string ComposerRootSelector = "[data-codex-composer-root]";
    public const string ComposerBodySelector = "[data-composer-body]";
    public const string EditorSelector = "div[contenteditable='true'][role='textbox'][data-composer-markdown]";
    public const string AttachmentsContainerSelector = "[data-composer-attachments]";
    public const string TrailingControlsSelector = "[data-composer-trailing-controls]";
    public const string SubmitButtonSelector = "button[aria-label='Send'], button[aria-label='\u53d1\u9001']";
    public const string ArticleSelector = "article[data-message-id]";
    public const string MessageIdAttribute = "data-message-id";
    public const string MessageIdMarkerToken = "CalpicoMessage";

    private static readonly SidebarDotRoomAdapterSpec FixedSpec = new(
        ComposerRootSelector,
        ComposerBodySelector,
        EditorSelector,
        AttachmentsContainerSelector,
        TrailingControlsSelector,
        SubmitButtonSelector,
        ArticleSelector,
        MessageIdAttribute,
        MessageIdMarkerToken);

    public static VerifiedLiveDotRoomAdapter Instance { get; } = new();

    private VerifiedLiveDotRoomAdapter()
    {
    }

    public bool IsProductionReady => true;

    public string? UnavailableReason => null;

    public SidebarDotRoomAdapterSpec TryGetSpec() => FixedSpec;
}

internal sealed class UnverifiedLiveDotRoomAdapter : ISidebarDotRoomAdapter
{
    public static UnverifiedLiveDotRoomAdapter Instance { get; } = new();

    private UnverifiedLiveDotRoomAdapter()
    {
    }

    public bool IsProductionReady => false;

    public string UnavailableReason =>
        "\u5c1a\u672a\u9a8c\u8bc1 Dot \u4f1a\u8bdd\u623f\u95f4\u6807\u8bb0\u4e0e DOM \u9009\u62e9\u5668\uff1b\u751f\u4ea7\u81ea\u52a8\u53d1\u9001\u4e0d\u53ef\u7528\uff08\u4ec5\u9884\u68c0/\u7a7a\u8dd1\uff09\u3002";

    public SidebarDotRoomAdapterSpec? TryGetSpec() => null;
}

internal sealed record SidebarWindowProgressState(
    bool IsOpen,
    bool IsVisible,
    bool IsMinimized,
    bool IsForeground,
    bool IsBrowserPaneActive,
    bool IsProjectPickerOpen,
    bool IsGatewayRunning,
    bool IsMcpEnabled,
    bool HasEnabledLocalApiKey,
    bool IsModalDialogOpen = false);

internal sealed record SidebarBrowserTargetSnapshot(
    bool IsSidebarOpen,
    bool IsSidebarVisible,
    bool IsSidebarMinimized,
    bool IsSidebarForeground,
    bool IsBrowserPaneActive,
    bool IsBlockingOverlayOpen,
    bool IsGatewayRunning,
    bool IsMcpEnabled,
    bool HasEnabledLocalApiKey,
    string? ActiveTabId,
    string? ActiveTabTitle,
    string? ActiveTabUrl,
    bool IsActiveTabLoading,
    object? WebViewToken,
    object? CoreWebViewToken,
    long DocumentGeneration,
    bool IsToolbarPopupOpen = false,
    bool IsActiveModalOpen = false);

internal sealed record ParsedDotChatRoute(
    string Origin,
    string Pathname,
    string Search,
    string CanonicalRouteUrl,
    string UrlSegment);

internal sealed record PinnedSidebarProgressTarget(
    string TabId,
    string TabTitle,
    object WebViewToken,
    object CoreWebViewToken,
    long DocumentGeneration,
    ParsedDotChatRoute Route,
    double DocumentTimeOrigin,
    string VerifiedRoomMarker);

internal sealed record SidebarProgressCheckScriptResult(
    bool Ok,
    string Code,
    string? RoomMarker,
    double? TimeOrigin,
    bool HardInvalidation,
    int ArticleCount = 0);

internal sealed record SidebarProgressCheckPreflightResult(
    bool CanArm,
    bool IsDryRunOnly,
    string Code,
    string Summary,
    SidebarBrowserTargetSnapshot Snapshot,
    PinnedSidebarProgressTarget? CandidateTarget);

internal sealed record SidebarProgressCheckStatusSnapshot(
    SidebarProgressCheckState State,
    int IntervalMinutes,
    string? TargetSummary,
    string? LastCode,
    string? LastMessage,
    DateTimeOffset? LastUpdatedAt);

internal interface ISidebarBrowserProgressHost
{
    Task<T> RunOnUiThreadAsync<T>(Func<T> action, CancellationToken cancellationToken);

    Task RunOnUiThreadAsync(Func<Task> action, CancellationToken cancellationToken);

    SidebarBrowserTargetSnapshot CaptureSnapshot();

    Task<string> LaunchExecuteScriptAsync(object webViewToken, object coreWebViewToken, string script);

    void OnStatusChanged(SidebarProgressCheckStatusSnapshot status);
}
