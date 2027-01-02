using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.UI;

namespace LLMGateway.App;

internal sealed class SidebarConPtyView : Grid
{
    private const string AssetHost = "llmgateway-terminal-assets.invalid";
    private const string DocumentUri = "https://llmgateway-terminal-assets.invalid/index.html";
    private const int MaxInputCharsPerMessage = 4096;
    private const int MaxBridgeMessageChars = 128 * 1024;
    private const int MaxCopyChars = 64 * 1024;
    private const int MaxPasteChunkChars = 16 * 1024;
    private const int WriteChunkSize = 64 * 1024;
    private static readonly TimeSpan PreparationTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AcknowledgementTimeout = TimeSpan.FromSeconds(15);

    private readonly WebView2 _webView;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly TaskCompletionSource<bool> _documentReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Action> _detachHandlers = new();
    private readonly string _ephemeralDataRoot;
    private CoreWebView2Environment? _environment;
    private CoreWebView2? _core;
    private Task? _prepareTask;
    private TaskCompletionSource<bool>? _pendingAcknowledgement;
    private long _pendingAcknowledgementSequence;
    private long _nextSequence;
    private string? _userDataFolder;
    private Exception? _rendererFailure;
    private object? _pendingThemeMessage;
    private Color _defaultBackgroundColor = Color.FromArgb(0, 0, 0, 0);
    private bool _inputEnabled = true;
    private bool _closed;

    public SidebarConPtyView(string? ephemeralDataRoot = null)
    {
        _ephemeralDataRoot = ResolveEphemeralDataRoot(ephemeralDataRoot);
        _webView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            DefaultBackgroundColor = _defaultBackgroundColor
        };
        AutomationProperties.SetName(_webView, "交互式终端");
        AutomationProperties.SetAutomationId(_webView, "SidebarConPtyWebView");
        Children.Add(_webView);
    }

    public int Columns { get; private set; } = 80;
    public int Rows { get; private set; } = 24;

    public event Action<int, int>? ViewportChanged;
    public event Action<string>? InputReceived;
    public event Action<string>? CopyRequested;
    public event Action? PasteRequested;
    public event Action<string>? WorkingDirectoryChanged;
    public event Action<string, int?>? CommandStateChanged;
    public event Action? UserCommandSubmitted;
    public event Action<double>? FontSizeChanged;
    public event Action? ElementMarkerRequested;
    public event Action<Exception>? RendererFailed;

    public Task PrepareAsync()
    {
        VerifyUiThread();
        ObjectDisposedException.ThrowIf(_closed, this);
        return _prepareTask ??= PrepareCoreAsync();
    }

    public async Task WriteAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        VerifyUiThread();
        ThrowIfUnavailable();
        if (bytes.Length == 0)
            return;

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            for (var offset = 0; offset < bytes.Length; offset += WriteChunkSize)
            {
                ThrowIfUnavailable();
                var length = Math.Min(WriteChunkSize, bytes.Length - offset);
                var base64 = Convert.ToBase64String(bytes, offset, length);
                await PostAndWaitForAcknowledgementAsync(
                    new { type = "write", sequence = ++_nextSequence, bytes = base64 },
                    _nextSequence,
                    cancellationToken);
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        VerifyUiThread();
        ThrowIfUnavailable();

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfUnavailable();
            var sequence = ++_nextSequence;
            await PostAndWaitForAcknowledgementAsync(
                new { type = "reset", sequence },
                sequence,
                cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void SetInputEnabled(bool enabled)
    {
        VerifyUiThread();
        if (_closed)
            return;

        _inputEnabled = enabled;
        if (_documentReady.Task.IsCompletedSuccessfully)
            PostControlMessage(new { type = "inputEnabled", enabled });
    }

    public void FocusTerminal()
    {
        VerifyUiThread();
        if (_closed)
            return;

        _webView.Focus(FocusState.Programmatic);
        if (_documentReady.Task.IsCompletedSuccessfully)
            PostControlMessage(new { type = "focus" });
    }

    public void ApplyAppearance(SidebarTerminalSurfaceSpec spec, bool isLightTheme, double fontSize)
    {
        VerifyUiThread();
        if (_closed)
            return;

        var useTransparent = !spec.UseHighContrastSystemColors && spec.ScrimA == 0;
        _defaultBackgroundColor = spec.UseHighContrastSystemColors || useTransparent
            ? Color.FromArgb(0, 0, 0, 0)
            : Color.FromArgb(255, spec.ScrimR, spec.ScrimG, spec.ScrimB);
        _webView.DefaultBackgroundColor = _defaultBackgroundColor;

        var effectiveLight = isLightTheme && !spec.UseHighContrastSystemColors && (useTransparent || spec.ScrimA == 0);
        var bgCss = useTransparent
            ? "transparent"
            : spec.UseHighContrastSystemColors
                ? "#000000"
                : $"#{spec.ScrimR:x2}{spec.ScrimG:x2}{spec.ScrimB:x2}";
        var fgCss = spec.UseHighContrastSystemColors
            ? "#ffffff"
            : effectiveLight ? "#1c1e23" : "#e8ebf1";
        var cursorCss = spec.UseHighContrastSystemColors
            ? "#ffffff"
            : effectiveLight ? "#1a73e8" : "#4ac3f6";
        var selectionCss = spec.UseHighContrastSystemColors
            ? "#264f78"
            : effectiveLight ? "rgba(38, 79, 120, 0.28)" : "rgba(38, 79, 120, 0.65)";

        var message = new
        {
            type = "theme",
            background = bgCss,
            foreground = fgCss,
            cursor = cursorCss,
            selectionBackground = selectionCss,
            isLight = effectiveLight,
            fontSize = Math.Clamp(fontSize, SidebarTerminalLogic.MinFontSizeDip, SidebarTerminalLogic.MaxFontSizeDip)
        };
        _pendingThemeMessage = message;
        if (_documentReady.Task.IsCompletedSuccessfully)
            PostControlMessage(message);
    }

    public void Paste(string text)
    {
        VerifyUiThread();
        if (_closed || string.IsNullOrEmpty(text) || !_inputEnabled)
            return;

        if (!_documentReady.Task.IsCompletedSuccessfully)
            return;

        for (var offset = 0; offset < text.Length;)
        {
            var end = Math.Min(text.Length, offset + MaxPasteChunkChars);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1]))
                end--;
            if (end <= offset)
                end = Math.Min(text.Length, offset + 2);
            PostControlMessage(new { type = "paste", text = text[offset..end] });
            offset = end;
        }
    }

    public void Clear()
    {
        VerifyUiThread();
        if (_closed || !_documentReady.Task.IsCompletedSuccessfully)
            return;

        PostControlMessage(new { type = "clear" });
    }

    public void Close()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(Close);
            return;
        }
        if (_closed)
            return;

        _closed = true;
        var closedException = new ObjectDisposedException(nameof(SidebarConPtyView));
        _documentReady.TrySetException(closedException);
        _pendingAcknowledgement?.TrySetException(closedException);
        _pendingAcknowledgement = null;

        foreach (var detach in _detachHandlers)
        {
            try { detach(); }
            catch (Exception) { }
        }
        _detachHandlers.Clear();

        try { _core?.ClearVirtualHostNameToFolderMapping(AssetHost); }
        catch (Exception) { }
        _core = null;
        _environment = null;
        _webView.Close();
        Children.Remove(_webView);
        ScheduleUserDataCleanup();
    }

    private async Task PrepareCoreAsync()
    {
        try
        {
            var assetFolder = Path.Combine(AppContext.BaseDirectory, "Assets", "Terminal");
            EnsureAssetsArePresent(assetFolder);

            _userDataFolder = Path.Combine(_ephemeralDataRoot, "LLMGateway", "TerminalWebView2", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_userDataFolder);
            var options = new CoreWebView2EnvironmentOptions();
            _environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, _userDataFolder, options)
                .AsTask().WaitAsync(PreparationTimeout);
            ObjectDisposedException.ThrowIf(_closed, this);

            await _webView.EnsureCoreWebView2Async(_environment).AsTask().WaitAsync(PreparationTimeout);
            ObjectDisposedException.ThrowIf(_closed, this);
            _webView.DefaultBackgroundColor = _defaultBackgroundColor;
            _core = _webView.CoreWebView2 ?? throw new InvalidOperationException("WebView2 did not create a core instance.");

            ConfigureCore(_core, assetFolder);
            AttachCoreHandlers(_core);
            _webView.Source = new Uri(DocumentUri);
            await _documentReady.Task.WaitAsync(PreparationTimeout);
        }
        catch (Exception error) when (!_closed)
        {
            FailRenderer(error);
            throw;
        }
    }

    private static void EnsureAssetsArePresent(string assetFolder)
    {
        foreach (var fileName in new[] { "index.html", "terminal.js", "xterm.js", "xterm.css", "addon-fit.js" })
        {
            if (!File.Exists(Path.Combine(assetFolder, fileName)))
                throw new FileNotFoundException($"Terminal renderer asset '{fileName}' is missing.");
        }
    }

    private void ConfigureCore(CoreWebView2 core, string assetFolder)
    {
        var settings = core.Settings;
        settings.IsScriptEnabled = true;
        settings.IsWebMessageEnabled = true;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;

        core.SetVirtualHostNameToFolderMapping(
            AssetHost,
            assetFolder,
            CoreWebView2HostResourceAccessKind.Deny);
    }

    private void AttachCoreHandlers(CoreWebView2 core)
    {
        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationStartingEventArgs> navigationStarting =
            (_, args) => args.Cancel = !string.Equals(args.Uri, DocumentUri, StringComparison.OrdinalIgnoreCase);
        core.NavigationStarting += navigationStarting;
        _detachHandlers.Add(() => core.NavigationStarting -= navigationStarting);

        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationStartingEventArgs> frameNavigationStarting =
            (_, args) => args.Cancel = true;
        core.FrameNavigationStarting += frameNavigationStarting;
        _detachHandlers.Add(() => core.FrameNavigationStarting -= frameNavigationStarting);

        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationCompletedEventArgs> navigationCompleted =
            (_, args) =>
            {
                if (!args.IsSuccess)
                    FailRenderer(new InvalidOperationException($"Terminal renderer navigation failed: {args.WebErrorStatus}."));
            };
        core.NavigationCompleted += navigationCompleted;
        _detachHandlers.Add(() => core.NavigationCompleted -= navigationCompleted);

        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2WebMessageReceivedEventArgs> webMessageReceived =
            (_, args) => ReceiveWebMessage(args);
        core.WebMessageReceived += webMessageReceived;
        _detachHandlers.Add(() => core.WebMessageReceived -= webMessageReceived);

        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NewWindowRequestedEventArgs> newWindowRequested =
            (_, args) => args.Handled = true;
        core.NewWindowRequested += newWindowRequested;
        _detachHandlers.Add(() => core.NewWindowRequested -= newWindowRequested);

        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2LaunchingExternalUriSchemeEventArgs> launchingExternalUriScheme =
            (_, args) => args.Cancel = true;
        core.LaunchingExternalUriScheme += launchingExternalUriScheme;
        _detachHandlers.Add(() => core.LaunchingExternalUriScheme -= launchingExternalUriScheme);

        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2ProcessFailedEventArgs> processFailed =
            (_, args) => FailRenderer(new InvalidOperationException($"Terminal WebView2 process failed: {args.ProcessFailedKind}."));
        core.ProcessFailed += processFailed;
        _detachHandlers.Add(() => core.ProcessFailed -= processFailed);
    }

    private void ReceiveWebMessage(CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closed || !string.Equals(args.Source, DocumentUri, StringComparison.OrdinalIgnoreCase))
            return;
        if (args.WebMessageAsJson.Length > MaxBridgeMessageChars)
        {
            FailRenderer(new InvalidOperationException("Terminal renderer sent an oversized bridge message."));
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var message = document.RootElement;
            if (message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
                return;

            switch (typeElement.GetString())
            {
                case "ready":
                    UpdateViewportFromMessage(message);
                    _documentReady.TrySetResult(true);
                    PostControlMessage(new { type = "inputEnabled", enabled = _inputEnabled });
                    if (_pendingThemeMessage is { } themeMessage)
                        PostControlMessage(themeMessage);
                    break;
                case "viewport":
                    UpdateViewportFromMessage(message);
                    break;
                case "input":
                    if (!_inputEnabled || !message.TryGetProperty("data", out var inputElement) ||
                        inputElement.ValueKind != JsonValueKind.String)
                        return;
                    var input = inputElement.GetString();
                    if (string.IsNullOrEmpty(input))
                        return;
                    if (input.Length > MaxInputCharsPerMessage)
                    {
                        FailRenderer(new InvalidOperationException("Terminal renderer sent an oversized input message."));
                        return;
                    }
                    InputReceived?.Invoke(input);
                    break;
                case "copy":
                    if (message.TryGetProperty("text", out var copyElement) &&
                        copyElement.ValueKind == JsonValueKind.String &&
                        copyElement.GetString() is { Length: > 0 and <= MaxCopyChars } copyText)
                        CopyRequested?.Invoke(copyText);
                    break;
                case "requestPaste":
                    PasteRequested?.Invoke();
                    break;
                case "cwd":
                    if (message.TryGetProperty("path", out var cwdElement) &&
                        cwdElement.ValueKind == JsonValueKind.String &&
                        cwdElement.GetString() is { Length: > 0 and <= 1024 } cwdPath &&
                        !cwdPath.Contains('\0'))
                        WorkingDirectoryChanged?.Invoke(cwdPath);
                    break;
                case "commandState":
                    if (message.TryGetProperty("state", out var stateElement) &&
                        stateElement.ValueKind == JsonValueKind.String &&
                        stateElement.GetString() is { } cmdState &&
                        cmdState is "A" or "B" or "C" or "D")
                    {
                        int? exitCode = null;
                        if (message.TryGetProperty("exitCode", out var exitElement) &&
                            exitElement.ValueKind == JsonValueKind.Number &&
                            exitElement.TryGetInt32(out var parsedExit))
                            exitCode = parsedExit;
                        CommandStateChanged?.Invoke(cmdState, exitCode);
                    }
                    break;
                case "userCommandSubmitted":
                    UserCommandSubmitted?.Invoke();
                    break;
                case "fontSizeChanged":
                    if (message.TryGetProperty("fontSize", out var fontSizeElement) &&
                        fontSizeElement.ValueKind == JsonValueKind.Number &&
                        fontSizeElement.TryGetDouble(out var newFontSize) &&
                        double.IsFinite(newFontSize))
                        FontSizeChanged?.Invoke(Math.Clamp(newFontSize, SidebarTerminalLogic.MinFontSizeDip, SidebarTerminalLogic.MaxFontSizeDip));
                    break;
                case "shortcut":
                    if (message.TryGetProperty("action", out var actionElement) &&
                        actionElement.ValueKind == JsonValueKind.String &&
                        string.Equals(actionElement.GetString(), "elementMarker", StringComparison.Ordinal))
                        ElementMarkerRequested?.Invoke();
                    break;
                case "writeAck":
                case "resetAck":
                    if (message.TryGetProperty("sequence", out var sequenceElement) &&
                        sequenceElement.TryGetInt64(out var sequence) &&
                        sequence == _pendingAcknowledgementSequence)
                        _pendingAcknowledgement?.TrySetResult(true);
                    break;
                case "failure":
                    var failure = message.TryGetProperty("message", out var failureElement) &&
                                  failureElement.ValueKind == JsonValueKind.String
                        ? failureElement.GetString()
                        : null;
                    FailRenderer(new InvalidOperationException(
                        string.IsNullOrWhiteSpace(failure) ? "Terminal renderer reported an error." : failure));
                    break;
            }
        }
        catch (JsonException error)
        {
            FailRenderer(new InvalidOperationException("Terminal renderer sent invalid bridge data.", error));
        }
        catch (Exception error)
        {
            FailRenderer(new InvalidOperationException("Terminal renderer message handling failed.", error));
        }
    }

    private void UpdateViewportFromMessage(JsonElement message)
    {
        if (!message.TryGetProperty("columns", out var columnsElement) ||
            !columnsElement.TryGetInt32(out var columns) ||
            !message.TryGetProperty("rows", out var rowsElement) ||
            !rowsElement.TryGetInt32(out var rows) ||
            columns is < 2 or > 500 || rows is < 2 or > 300)
            return;

        if (Columns == columns && Rows == rows)
            return;
        Columns = columns;
        Rows = rows;
        ViewportChanged?.Invoke(columns, rows);
    }

    private async Task PostAndWaitForAcknowledgementAsync(
        object message,
        long sequence,
        CancellationToken cancellationToken)
    {
        ThrowIfUnavailable();
        if (_pendingAcknowledgement is not null)
            throw new InvalidOperationException("A terminal write acknowledgement is already pending.");

        var acknowledgement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingAcknowledgement = acknowledgement;
        _pendingAcknowledgementSequence = sequence;
        try
        {
            _core!.PostWebMessageAsJson(JsonSerializer.Serialize(message));
            await acknowledgement.Task.WaitAsync(AcknowledgementTimeout, cancellationToken);
        }
        catch (TimeoutException error)
        {
            var timeout = new TimeoutException("The terminal renderer did not acknowledge output in time.", error);
            FailRenderer(timeout);
            throw timeout;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            FailRenderer(error);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_pendingAcknowledgement, acknowledgement))
                _pendingAcknowledgement = null;
        }
    }

    private void PostControlMessage(object message)
    {
        if (_closed || _core is null || !_documentReady.Task.IsCompletedSuccessfully)
            return;
        try
        {
            _core.PostWebMessageAsJson(JsonSerializer.Serialize(message));
        }
        catch (Exception error)
        {
            FailRenderer(error);
        }
    }

    private void FailRenderer(Exception error)
    {
        if (_closed || _rendererFailure is not null)
            return;

        _rendererFailure = error;
        _documentReady.TrySetException(error);
        _pendingAcknowledgement?.TrySetException(error);
        var handlers = RendererFailed;
        if (handlers is null)
            return;
        foreach (Action<Exception> handler in handlers.GetInvocationList())
        {
            try { handler(error); }
            catch (Exception) { }
        }
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_rendererFailure is not null)
            throw new InvalidOperationException("The terminal renderer has failed.", _rendererFailure);
        if (!_documentReady.Task.IsCompletedSuccessfully || _core is null)
            throw new InvalidOperationException("Call PrepareAsync and wait for the terminal renderer before sending data.");
    }

    private void VerifyUiThread()
    {
        if (!DispatcherQueue.HasThreadAccess)
            throw new InvalidOperationException("SidebarConPtyView must be used from its UI thread.");
    }

    private static string ResolveEphemeralDataRoot(string? candidate)
    {
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(candidate) ? Path.GetTempPath() : candidate);
        if (IsSameOrUnder(root, AppContext.BaseDirectory))
            throw new ArgumentException("WebView2 user data must be outside the installed application directory.", nameof(candidate));
        return root;
    }

    private static bool IsSameOrUnder(string path, string root)
    {
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return true;
        var rootPrefix = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private void ScheduleUserDataCleanup()
    {
        var folder = _userDataFolder;
        _userDataFolder = null;
        if (folder is null || !IsSameOrUnder(folder, _ephemeralDataRoot) ||
            string.Equals(Path.GetFullPath(folder), Path.GetFullPath(_ephemeralDataRoot), StringComparison.OrdinalIgnoreCase))
            return;

        _ = DeleteUserDataFolderAsync(folder);
    }

    private static async Task DeleteUserDataFolderAsync(string folder)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5)
                    return;
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)));
            }
        }
    }
}
