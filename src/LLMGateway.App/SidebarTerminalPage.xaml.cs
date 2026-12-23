using System.ComponentModel;
using LLMGateway.Core.Inspirations;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace LLMGateway.App;

public sealed partial class SidebarTerminalPage : UserControl
{
    private const string OmittedNotice = "[已省略较早的输出]\r\n";
    private const int CommandLineLimit = 8192;
    private const int TranscriptLimit = SidebarPowerShellSession.TranscriptLimit;
    private readonly DispatcherQueueTimer _outputTimer;
    private readonly SidebarTerminalCommandHistory _history = new();
    private readonly UISettings _uiSettings = new();
    private MainWindowBackgroundRenderState _appearanceState;
    private bool _hasAppearanceState;
    private SidebarPowerShellSession? _session;
    private string? _projectPrimaryFolder;
    private string? _sessionDirectory;
    private string _transcript = string.Empty;
    private bool _historyOmitted;
    private bool _waitingForCommand;
    private bool _updatingTerminal;
    private bool _startupFailed;
    private bool _closed;

    internal Func<bool>? TransparencyEnabledOverride { get; set; }

    public SidebarTerminalPage()
    {
        InitializeComponent();
        _outputTimer = DispatcherQueue.CreateTimer();
        _outputTimer.Interval = TimeSpan.FromMilliseconds(120);
        _outputTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(ReadOutput, "SidebarTerminalPage.OutputTimer");
        TerminalBox.IsReadOnly = true;
        Loaded += SidebarTerminalPage_Loaded;
        ActualThemeChanged += SidebarTerminalPage_ActualThemeChanged;
        _uiSettings.AdvancedEffectsEnabledChanged += OnSystemTransparencyChanged;
    }

    internal void SetProject(InspirationProject? project)
    {
        // Only updates the primary folder for a future lazy start; a running shell is never stopped or restarted.
        _projectPrimaryFolder = ProjectCatalogEditorState.GetPrimaryFolderPath(project);
        if (_session is null)
            _startupFailed = false;
    }

    internal void OnActivated()
    {
        if (_closed) return;
        if (_session is null && !_startupFailed)
            TryStartSession();
        TerminalBox.Focus(FocusState.Programmatic);
    }

    internal void OpenDirectory(string directoryPath)
    {
        if (_closed || string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return;

        if (_session is null)
        {
            _projectPrimaryFolder = directoryPath;
            _startupFailed = false;
            TryStartSession();
            TerminalBox.Focus(FocusState.Programmatic);
            return;
        }

        if (_waitingForCommand)
            return;

        var escaped = directoryPath.Replace("'", "''", StringComparison.Ordinal);
        var command = $"Set-Location -LiteralPath '{escaped}'";
        var session = _session;
        _history.Record(command);
        _waitingForCommand = true;
        _transcript += command + Environment.NewLine;
        RenderTerminal(string.Empty);
        UpdateTerminalEditability();
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            try
            {
                await session.SendAsync(command);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                if (_session == session)
                    EndSession("命令未发送，PowerShell 会话已断开。", isError: true);
            }
        }, "SidebarTerminalPage.OpenDirectory");
        TerminalBox.Focus(FocusState.Programmatic);
    }

    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        _appearanceState = state;
        _hasAppearanceState = true;
        RefreshTerminalSurface();
    }

    private void SidebarTerminalPage_Loaded(object sender, RoutedEventArgs e)
        => RefreshTerminalSurface();

    private void SidebarTerminalPage_ActualThemeChanged(FrameworkElement sender, object args)
        => RefreshTerminalSurface();

    private void OnSystemTransparencyChanged(UISettings sender, object args)
    {
        if (_closed) return;
        DispatcherQueue?.TryEnqueue(() => UiAsyncEventGuard.RunSafe(RefreshTerminalSurface, "SidebarTerminalPage.TransparencyChanged"));
    }

    private void RefreshTerminalSurface()
    {
        if (_closed || TerminalRootGrid is null || TerminalBox is null)
            return;

        var effectiveState = _hasAppearanceState
            ? _appearanceState
            : MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
                RequestedMode: MainWindowBackgroundMode.Default,
                HasUsableLocalImage: false,
                ImageLoadFailed: false,
                IsHighContrast: false,
                IsLightTheme: ActualTheme == ElementTheme.Light,
                SystemAnimationsEnabled: true,
                IsHostVisible: true,
                IsWindowMinimized: false,
                IsWindowOffscreen: false,
                IsSurfaceLoaded: true,
                HasNonZeroBounds: true,
                RequestedMaterialStyle: WindowMaterialStyle.Mica));

        var spec = SidebarTerminalAppearancePolicy.Resolve(
            effectiveState,
            ActualTheme == ElementTheme.Light,
            ReadSystemTransparencyEnabled());

        if (spec.UseHighContrastSystemColors)
        {
            TerminalRootGrid.ClearValue(Panel.BackgroundProperty);
            TerminalBox.ClearValue(Control.BackgroundProperty);
            TerminalBox.ClearValue(Control.ForegroundProperty);
            ClearTerminalForegroundResources();
            return;
        }

        TerminalRootGrid.Background = new SolidColorBrush(Color.FromArgb(spec.ScrimA, spec.ScrimR, spec.ScrimG, spec.ScrimB));
        TerminalBox.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ApplyTerminalForeground(new SolidColorBrush(spec.ScrimA == 255 || ActualTheme != ElementTheme.Light
            ? Color.FromArgb(255, 232, 235, 241)
            : Color.FromArgb(255, 28, 30, 35)));
    }

    private void ApplyTerminalForeground(SolidColorBrush brush)
    {
        TerminalBox.Foreground = brush;
        foreach (var key in TerminalForegroundResourceKeys)
            TerminalBox.Resources[key] = brush;
    }

    private void ClearTerminalForegroundResources()
    {
        foreach (var key in TerminalForegroundResourceKeys)
            TerminalBox.Resources.Remove(key);
    }

    private static readonly string[] TerminalForegroundResourceKeys =
    [
        "TextControlForeground",
        "TextControlForegroundPointerOver",
        "TextControlForegroundFocused",
        "TextControlForegroundDisabled"
    ];

    private bool ReadSystemTransparencyEnabled()
    {
        if (TransparencyEnabledOverride is { } overrideReader)
        {
            try { return overrideReader(); }
            catch { }
        }

        try { return _uiSettings.AdvancedEffectsEnabled; }
        catch { return true; }
    }

    private void RetryStart_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _session is not null) return;
        _startupFailed = false;
        TryStartSession();
        TerminalBox.Focus(FocusState.Programmatic);
    }

    private void TryStartSession()
    {
        if (_closed || _session is not null) return;

        var resolution = SidebarTerminalStartupResolver.ResolveStartingDirectory(
            _projectPrimaryFolder,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Directory.Exists);
        if (!resolution.Succeeded || string.IsNullOrWhiteSpace(resolution.DirectoryPath))
        {
            _startupFailed = true;
            ShowError(resolution.ErrorMessage ?? "启动目录不可用，请检查项目文件夹设置后重试。", InfoBarSeverity.Error, "重试");
            UpdateTerminalEditability();
            return;
        }

        try
        {
            var session = SidebarPowerShellSession.Start(resolution.DirectoryPath);
            _session = session;
            _sessionDirectory = resolution.DirectoryPath;
            _historyOmitted = false;
            _waitingForCommand = false;
            _startupFailed = false;
            _transcript = string.Empty;
            _history.ResetNavigation();
            ClearError();
            AppendPrompt();
            RenderTerminal(string.Empty);
            UpdateTerminalEditability();
            _outputTimer.Start();
            _ = ObserveCompletionAsync(session);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _startupFailed = true;
            ShowError("无法启动 PowerShell，请检查系统 Windows PowerShell 后重试。", InfoBarSeverity.Error, "重试");
            UpdateTerminalEditability();
        }
    }

    private async Task ObserveCompletionAsync(SidebarPowerShellSession session)
    {
        var message = "PowerShell 会话已结束。";
        var isError = false;
        try { await session.Completion; }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            message = "PowerShell 会话连接已断开。";
            isError = true;
        }

        if (_session == session)
            EndSession(message, isError);
    }

    private void TerminalBox_BeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        if (_updatingTerminal) return;
        if (_session is null || _waitingForCommand || !args.NewText.StartsWith(_transcript, StringComparison.Ordinal))
        {
            args.Cancel = true;
            return;
        }

        var input = args.NewText.AsSpan(_transcript.Length);
        if (input.Length > CommandLineLimit || input.IndexOfAny('\r', '\n') >= 0)
            args.Cancel = true;
    }

    private void TerminalBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        var ctrl = IsModifierDown(VirtualKey.Control);
        var shift = IsModifierDown(VirtualKey.Shift);
        var alt = IsModifierDown(VirtualKey.Menu);

        if (e.Key == VirtualKey.Enter && !ctrl && !shift && !alt)
        {
            e.Handled = true;
            if (_session is null)
            {
                _startupFailed = false;
                TryStartSession();
                return;
            }
            await SendCommandAsync();
            return;
        }

        var currentText = TerminalBox.Text;
        var hasSelection = TerminalBox.SelectionLength > 0;
        var inputLength = currentText.StartsWith(_transcript, StringComparison.Ordinal)
            ? currentText.Length - _transcript.Length
            : 0;
        var isInInputLine = _session is not null &&
                            !_waitingForCommand &&
                            TerminalBox.SelectionStart >= _transcript.Length;

        var action = SidebarTerminalLogic.ResolveShortcut(
            (int)e.Key,
            ctrl,
            shift,
            alt,
            hasSelection,
            hasInput: inputLength > 0,
            isInInputLine);

        if (action == SidebarTerminalShortcutAction.None)
            return;

        switch (action)
        {
            case SidebarTerminalShortcutAction.CopySelection:
                e.Handled = true;
                CopySelection();
                break;
            case SidebarTerminalShortcutAction.CancelInput:
                e.Handled = true;
                CancelCurrentInput();
                break;
            case SidebarTerminalShortcutAction.Paste:
                e.Handled = true;
                await PasteFromClipboardAsync();
                break;
            case SidebarTerminalShortcutAction.SelectAll:
                e.Handled = true;
                TerminalBox.Select(0, TerminalBox.Text.Length);
                break;
            case SidebarTerminalShortcutAction.ZoomIn:
                e.Handled = true;
                TerminalBox.FontSize = SidebarTerminalLogic.AdjustFontSize(TerminalBox.FontSize, +1);
                break;
            case SidebarTerminalShortcutAction.ZoomOut:
                e.Handled = true;
                TerminalBox.FontSize = SidebarTerminalLogic.AdjustFontSize(TerminalBox.FontSize, -1);
                break;
            case SidebarTerminalShortcutAction.ResetZoom:
                e.Handled = true;
                TerminalBox.FontSize = SidebarTerminalLogic.DefaultFontSizeDip;
                break;
            case SidebarTerminalShortcutAction.ScrollUpLine:
                e.Handled = true;
                ScrollViewportLines(-1);
                break;
            case SidebarTerminalShortcutAction.ScrollDownLine:
                e.Handled = true;
                ScrollViewportLines(+1);
                break;
            case SidebarTerminalShortcutAction.ScrollUpPage:
                e.Handled = true;
                ScrollViewportPages(-1);
                break;
            case SidebarTerminalShortcutAction.ScrollDownPage:
                e.Handled = true;
                ScrollViewportPages(+1);
                break;
            case SidebarTerminalShortcutAction.ScrollToTop:
                e.Handled = true;
                ScrollViewportToEdge(top: true);
                break;
            case SidebarTerminalShortcutAction.ScrollToBottom:
                e.Handled = true;
                ScrollViewportToEdge(top: false);
                break;
            case SidebarTerminalShortcutAction.ClearScreen:
                e.Handled = true;
                ClearScreen();
                break;
            case SidebarTerminalShortcutAction.HistoryPrevious:
                e.Handled = true;
                ApplyHistoryEntry(previous: true);
                break;
            case SidebarTerminalShortcutAction.HistoryNext:
                e.Handled = true;
                ApplyHistoryEntry(previous: false);
                break;
            case SidebarTerminalShortcutAction.MoveToInputStart:
                e.Handled = true;
                TerminalBox.Select(_transcript.Length, 0);
                break;
            case SidebarTerminalShortcutAction.ClearInput:
                if (_session is not null && !_waitingForCommand)
                {
                    e.Handled = true;
                    _history.ResetNavigation();
                    RenderTerminal(string.Empty);
                }
                break;
        }
    }, nameof(TerminalBox_PreviewKeyDown), _ => ShowError("命令未能完成，请检查终端状态后重试。", InfoBarSeverity.Error, "重试"));

    private static bool IsModifierDown(VirtualKey key)
        => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private async Task SendCommandAsync()
    {
        if (_session is not { } session || _waitingForCommand) return;
        var currentText = TerminalBox.Text;
        if (!currentText.StartsWith(_transcript, StringComparison.Ordinal)) return;
        var command = currentText[_transcript.Length..];
        if (command.Length == 0) return;

        _history.Record(command);
        _waitingForCommand = true;
        _transcript = currentText + Environment.NewLine;
        RenderTerminal(string.Empty);
        UpdateTerminalEditability();
        try
        {
            await session.SendAsync(command);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            if (_session == session)
                EndSession("命令未发送，PowerShell 会话已断开。", isError: true);
        }
    }

    private void ReadOutput()
    {
        if (_session is not { } session) return;
        var output = session.TakeOutput();
        // Reading the native TextBox can copy the entire transcript. An idle poll
        // has nothing to apply, so do not marshal the text or selection.
        if (output.Text.Length == 0 && !output.CommandCompleted && !output.Omitted) return;

        var currentText = TerminalBox.Text;
        var input = currentText.StartsWith(_transcript, StringComparison.Ordinal)
            ? currentText[_transcript.Length..]
            : string.Empty;
        var selectionStart = TerminalBox.SelectionStart;
        var selectionLength = TerminalBox.SelectionLength;
        var followTail = TerminalBox.FocusState != FocusState.Unfocused &&
                         selectionStart + selectionLength == currentText.Length;

        _transcript += output.Text;
        if (output.Omitted) _historyOmitted = true;

        if (output.CommandCompleted && _waitingForCommand)
        {
            if (!string.IsNullOrWhiteSpace(output.WorkingDirectory))
                _sessionDirectory = output.WorkingDirectory;
            if (!_transcript.EndsWith('\n')) _transcript += Environment.NewLine;
            AppendPrompt();
            _waitingForCommand = false;
        }

        TrimTranscript();
        RenderTerminal(input, followTail, selectionStart, selectionLength);
        UpdateTerminalEditability();
    }

    private void AppendPrompt() => _transcript += $"PS {_sessionDirectory}> ";

    private void TrimTranscript()
    {
        if (!_historyOmitted && _transcript.Length <= TranscriptLimit) return;
        var transcriptBody = _transcript;
        if (_historyOmitted && transcriptBody.StartsWith(OmittedNotice, StringComparison.Ordinal))
            transcriptBody = transcriptBody[OmittedNotice.Length..];
        else
            _historyOmitted = true;

        var retainedLength = TranscriptLimit - OmittedNotice.Length;
        var excess = Math.Max(0, transcriptBody.Length - retainedLength);
        if (excess > 0)
        {
            var lineEnd = transcriptBody.IndexOf('\n', excess);
            var start = lineEnd >= 0 ? lineEnd + 1 : excess;
            transcriptBody = start >= transcriptBody.Length ? string.Empty : transcriptBody[start..];
        }
        _transcript = OmittedNotice + transcriptBody;
    }

    private void RenderTerminal(
        string input,
        bool followTail = true,
        int selectionStart = 0,
        int selectionLength = 0)
    {
        _updatingTerminal = true;
        try
        {
            TerminalBox.Text = _transcript + input;
            if (followTail)
            {
                TerminalBox.Select(TerminalBox.Text.Length, 0);
            }
            else
            {
                var start = Math.Clamp(selectionStart, 0, TerminalBox.Text.Length);
                var length = Math.Clamp(selectionLength, 0, TerminalBox.Text.Length - start);
                TerminalBox.Select(start, length);
            }
        }
        finally
        {
            _updatingTerminal = false;
        }
    }

    private void CopySelection()
    {
        var selected = TerminalBox.SelectedText;
        if (string.IsNullOrEmpty(selected)) return;
        var package = new DataPackage();
        package.SetText(selected);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    private void CancelCurrentInput()
    {
        if (_session is null || _waitingForCommand) return;
        var currentText = TerminalBox.Text;
        _history.ResetNavigation();
        _transcript = currentText + "^C" + Environment.NewLine;
        AppendPrompt();
        TrimTranscript();
        RenderTerminal(string.Empty);
    }

    private async Task PasteFromClipboardAsync()
    {
        if (_session is null || _waitingForCommand) return;
        try
        {
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.Text)) return;
            var raw = await view.GetTextAsync();
            var currentText = TerminalBox.Text;
            var currentInput = currentText.StartsWith(_transcript, StringComparison.Ordinal)
                ? currentText[_transcript.Length..]
                : string.Empty;
            var remaining = CommandLineLimit - currentInput.Length;
            var sanitized = SidebarTerminalLogic.SanitizePasteText(raw, remaining);
            if (sanitized.Length == 0) return;

            var selStart = Math.Max(_transcript.Length, TerminalBox.SelectionStart) - _transcript.Length;
            var selLength = Math.Clamp(TerminalBox.SelectionLength, 0, Math.Max(0, currentInput.Length - selStart));
            selStart = Math.Clamp(selStart, 0, currentInput.Length);
            var updatedInput = currentInput[..selStart] + sanitized + currentInput[(selStart + selLength)..];
            if (updatedInput.Length > CommandLineLimit)
                updatedInput = updatedInput[..CommandLineLimit];
            RenderTerminal(updatedInput, followTail: false,
                selectionStart: _transcript.Length + selStart + sanitized.Length,
                selectionLength: 0);
        }
        catch (Exception)
        {
            ShowError("无法读取剪贴板内容，请重试。", InfoBarSeverity.Warning, "重试");
        }
    }

    private void ClearScreen()
    {
        if (_session is null) return;
        var currentText = TerminalBox.Text;
        var input = currentText.StartsWith(_transcript, StringComparison.Ordinal)
            ? currentText[_transcript.Length..]
            : string.Empty;
        _historyOmitted = false;
        _transcript = string.Empty;
        if (!_waitingForCommand)
            AppendPrompt();
        RenderTerminal(input);
    }

    private void ApplyHistoryEntry(bool previous)
    {
        if (_session is null || _waitingForCommand) return;
        var currentText = TerminalBox.Text;
        var input = currentText.StartsWith(_transcript, StringComparison.Ordinal)
            ? currentText[_transcript.Length..]
            : string.Empty;
        var next = previous ? _history.NavigatePrevious(input) : _history.NavigateNext();
        if (next is not null)
            RenderTerminal(next);
    }

    private void ScrollViewportLines(int lineDelta)
    {
        var scroller = FindVisualChild<ScrollViewer>(TerminalBox);
        if (scroller is null) return;
        var step = Math.Max(18, TerminalBox.FontSize * 1.4);
        var target = Math.Clamp(scroller.VerticalOffset + lineDelta * step, 0, scroller.ScrollableHeight);
        scroller.ChangeView(null, target, null, disableAnimation: true);
    }

    private void ScrollViewportPages(int pageDelta)
    {
        var scroller = FindVisualChild<ScrollViewer>(TerminalBox);
        if (scroller is null) return;
        var page = Math.Max(64, scroller.ViewportHeight * 0.85);
        var target = Math.Clamp(scroller.VerticalOffset + pageDelta * page, 0, scroller.ScrollableHeight);
        scroller.ChangeView(null, target, null, disableAnimation: true);
    }

    private void ScrollViewportToEdge(bool top)
    {
        var scroller = FindVisualChild<ScrollViewer>(TerminalBox);
        if (scroller is null) return;
        scroller.ChangeView(null, top ? 0 : scroller.ScrollableHeight, null, disableAnimation: true);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    internal void Shutdown()
    {
        _closed = true;
        Loaded -= SidebarTerminalPage_Loaded;
        ActualThemeChanged -= SidebarTerminalPage_ActualThemeChanged;
        _uiSettings.AdvancedEffectsEnabledChanged -= OnSystemTransparencyChanged;
        EndSession(string.Empty, isError: false);
    }

    private void EndSession(string status, bool isError)
    {
        if (_session is not { } session) return;
        _outputTimer.Stop();
        ReadOutput();
        _session = null;
        _sessionDirectory = null;
        _waitingForCommand = false;
        try { session.Dispose(); }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or AggregateException)
        {
            status = "无法确认 PowerShell 会话已结束。";
            isError = true;
        }

        if (!_closed && !string.IsNullOrWhiteSpace(status))
            ShowError(status, isError ? InfoBarSeverity.Error : InfoBarSeverity.Informational, "重新启动");

        UpdateTerminalEditability();
    }

    private void ShowError(string message, InfoBarSeverity severity, string actionLabel)
    {
        ErrorBar.Severity = severity;
        ErrorBar.Message = message;
        RetryButton.Content = actionLabel;
        ErrorBar.IsOpen = true;
        ErrorBar.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        ErrorBar.IsOpen = false;
        ErrorBar.Visibility = Visibility.Collapsed;
        ErrorBar.Message = string.Empty;
    }

    private void UpdateTerminalEditability()
    {
        TerminalBox.IsReadOnly = _closed || _session is null || _waitingForCommand;
    }
}
