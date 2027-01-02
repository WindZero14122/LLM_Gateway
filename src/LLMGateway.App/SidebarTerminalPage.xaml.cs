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
    private const string OmittedNotice = "[已省略较早的输出]\r";
    private const int CommandLineLimit = 32768;
    private const int TranscriptLimit = SidebarPowerShellSession.TranscriptLimit;
    private readonly DispatcherQueueTimer _outputTimer;
    private readonly SidebarTerminalCommandHistory _history = new();
    private readonly UISettings _uiSettings = new();
    private MainWindowBackgroundRenderState _appearanceState;
    private bool _hasAppearanceState;
    private SidebarTerminalSettings _terminalSettings = new();
    private SidebarTerminalSurfaceSpec _lastSurfaceSpec;
    private bool _hasSurfaceSpec;
    private double _terminalFontSize = SidebarTerminalLogic.DefaultFontSizeDip;
    private SidebarPowerShellSession? _session;
    private string? _projectPrimaryFolder;
    private string? _sessionDirectory;
    private string _transcript = string.Empty;
    private bool _historyOmitted;
    private bool _waitingForCommand;
    private bool _updatingTerminal;
    private bool _startupFailed;
    private bool _closed;
    private bool _highlightQueued;
    private ScrollViewer? _highlightScroller;
    private string? _highlightedTranscript;
    private readonly List<(int Start, int End, SidebarTerminalDiagnosticKind Kind)> _diagnostics = [];
    private readonly SidebarTerminalActivity _activity = new();

    internal event Action? AttentionChanged;
    internal event Action<SidebarTerminalSettings>? TerminalSettingsSelected;
    internal event Action? OpenTerminalSettingsRequested;
    internal event Action? ElementMarkerRequested;
    internal SidebarTerminalAttention Attention => _activity.Attention;
    internal bool HasContent => _activity.HasExecuted || _conPtyHasUserInput || _startupFailed || ErrorBar.IsOpen ||
        (_sessionDirectory is { } directory
            ? TerminalBox.Text != $"PS {directory}> "
            : TerminalBox.Text.Length != 0);
    internal string ProjectName { get; private set; } = "未绑定事项";
    internal string? CurrentDirectory => _sessionDirectory;

    internal Func<bool>? TransparencyEnabledOverride { get; set; }

    public SidebarTerminalPage()
    {
        InitializeComponent();
        _outputTimer = DispatcherQueue.CreateTimer();
        _outputTimer.Interval = TimeSpan.FromMilliseconds(120);
        _outputTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(ReadOutput, "SidebarTerminalPage.OutputTimer");
        TerminalBox.IsReadOnly = true;
        Loaded += SidebarTerminalPage_Loaded;
        TerminalBox.SizeChanged += (_, _) => QueueHighlights();
        TerminalBox.RegisterPropertyChangedCallback(Control.FontSizeProperty, (_, _) => QueueHighlights());
        ActualThemeChanged += SidebarTerminalPage_ActualThemeChanged;
        _uiSettings.AdvancedEffectsEnabledChanged += OnSystemTransparencyChanged;
        UpdateShellButtonLabel();
    }

    internal void ApplyTerminalSettings(SidebarTerminalSettings settings, bool restartIfIdle = false)
    {
        _terminalSettings = SidebarTerminalSettings.Normalize(settings);
        UpdateShellButtonLabel();
        if (_session is null && _interactiveRun is null)
        {
            _startupFailed = false;
            return;
        }

        if (restartIfIdle && !HasContent && _attentionIdle())
        {
            Restart();
            if (Visibility == Visibility.Visible)
                OnActivated();
        }
    }

    private bool _attentionIdle() => Attention != SidebarTerminalAttention.Running;

    private void UpdateShellButtonLabel()
    {
        if (TerminalShellButton is null) return;
        var label = SidebarTerminalShellCatalog.GetShortLabel(_terminalSettings);
        TerminalShellButton.Content = label;
        ToolTipService.SetToolTip(TerminalShellButton, $"切换终端程序（当前：{label}）");
    }

    private void TerminalShellMenu_Opening(object sender, object e)
    {
        TerminalShellMenu.Items.Clear();
        var options = SidebarTerminalShellCatalog.DetectOptions();
        foreach (var option in options)
        {
            if (option.Kind == SidebarTerminalProfileKind.Custom)
                continue;

            var isSelected = _terminalSettings.ProfileKind == option.Kind;
            var text = option.IsAvailable
                ? (isSelected ? $"\u2713 {option.Label}" : option.Label)
                : $"{option.Label}（未检测到）";
            var item = new MenuFlyoutItem
            {
                Text = text,
                IsEnabled = option.IsAvailable,
                Tag = option.Kind
            };
            item.Click += TerminalShellOption_Click;
            TerminalShellMenu.Items.Add(item);
        }

        TerminalShellMenu.Items.Add(new MenuFlyoutSeparator());
        var customItem = new MenuFlyoutItem
        {
            Text = _terminalSettings.ProfileKind == SidebarTerminalProfileKind.Custom
                ? $"\u2713 自定义终端程序（{SidebarTerminalShellCatalog.GetShortLabel(_terminalSettings)}）…"
                : "自定义终端程序…"
        };
        customItem.Click += (_, _) => OpenTerminalSettingsRequested?.Invoke();
        TerminalShellMenu.Items.Add(customItem);
    }

    private void TerminalShellOption_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_closed || sender is not MenuFlyoutItem { Tag: SidebarTerminalProfileKind kind })
            return;

        if (Attention == SidebarTerminalAttention.Running)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "切换并重启终端？",
                Content = $"会结束「{ProjectName}」正在运行的命令，并使用新的终端程序重新启动。",
                PrimaryButtonText = "切换并重启",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await GatewayDialog.ShowAsync(dialog) != ContentDialogResult.Primary)
                return;
        }

        if (_closed) return;
        var updated = _terminalSettings.Clone();
        updated.ProfileKind = kind;
        _terminalSettings = SidebarTerminalSettings.Normalize(updated);
        UpdateShellButtonLabel();
        TerminalSettingsSelected?.Invoke(_terminalSettings.Clone());
        Restart();
        OnActivated();
    }, nameof(TerminalShellOption_Click));

    internal void SetProject(InspirationProject? project)
    {
        // Only updates the primary folder for a future lazy start; a running shell is never stopped or restarted.
        _projectPrimaryFolder = ProjectCatalogEditorState.GetPrimaryFolderPath(project);
        ProjectName = project?.Name ?? "未绑定事项";
        TerminalProjectTitle.Text = ProjectName;
        ToolTipService.SetToolTip(TerminalProjectTitle, ProjectName);
        if (_session is null)
            _startupFailed = false;
    }

    internal void OnActivated()
    {
        if (_closed) return;
        if (_session is null && !_startupFailed && _interactiveRun is null)
            TryStartSession();
        QueueHighlights();
        FocusCurrentView();
    }

    internal void MarkViewed()
    {
        var previous = Attention;
        _activity.MarkViewed();
        if (previous != Attention) AttentionChanged?.Invoke();
    }

    internal void Restart()
    {
        CloseInteractiveView();
        EndSession(string.Empty, isError: false);
        _startupFailed = false;
        TryStartSession();
    }

    internal void CopyDirectory()
    {
        if (_sessionDirectory is not { } directory) return;
        var data = new DataPackage();
        data.SetText(directory);
        Clipboard.SetContent(data);
    }

    internal void OpenDirectory(string directoryPath)
    {
        if (_closed || string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return;

        if (_interactiveSession is { } conPty && _interactiveLaunchSpec is { } spec && IsShowingInteractive)
        {
            var cdCommand = SidebarTerminalShellCatalog.FormatChangeDirectoryCommand(spec.Family, directoryPath);
            if (cdCommand is not null)
            {
                _conPtyHasUserInput = true;
                _sessionDirectory = directoryPath;
                conPty.TryWriteInput(cdCommand + "\r");
            }
            FocusCurrentView();
            return;
        }

        if (_interactiveRun is not null)
            return;

        if (_session is null)
        {
            _projectPrimaryFolder = directoryPath;
            _startupFailed = false;
            TryStartSession();
            FocusCurrentView();
            return;
        }

        if (_waitingForCommand)
            return;

        var escaped = directoryPath.Replace("'", "''", StringComparison.Ordinal);
        var command = $"Set-Location -LiteralPath '{escaped}'";
        var session = _session;
        _history.Record(command);
        _waitingForCommand = true;
        _activity.Begin();
        AttentionChanged?.Invoke();
        _transcript += command + '\r';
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
    {
        RefreshTerminalSurface();
        QueueHighlights();
    }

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
        _lastSurfaceSpec = spec;
        _hasSurfaceSpec = true;

        if (spec.UseHighContrastSystemColors)
        {
            TerminalRootGrid.ClearValue(Panel.BackgroundProperty);
            TerminalBox.ClearValue(Control.BackgroundProperty);
            TerminalBox.ClearValue(Control.ForegroundProperty);
            ClearTerminalForegroundResources();
            _interactiveView?.ApplyAppearance(spec, ActualTheme == ElementTheme.Light, _terminalFontSize);
            return;
        }

        TerminalRootGrid.Background = new SolidColorBrush(Color.FromArgb(spec.ScrimA, spec.ScrimR, spec.ScrimG, spec.ScrimB));
        TerminalBox.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ApplyTerminalForeground(new SolidColorBrush(spec.ScrimA == 255 || ActualTheme != ElementTheme.Light
            ? Color.FromArgb(255, 232, 235, 241)
            : Color.FromArgb(255, 28, 30, 35)));
        _interactiveView?.ApplyAppearance(spec, ActualTheme == ElementTheme.Light, _terminalFontSize);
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
        if (_closed || _session is not null || _interactiveRun is not null) return;
        _startupFailed = false;
        TryStartSession();
        FocusCurrentView();
    }

    private void TryStartSession()
    {
        if (_closed || _session is not null || _interactiveRun is not null) return;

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

        var shellResult = SidebarTerminalShellCatalog.ResolveLaunchSpec(_terminalSettings);
        if (!shellResult.Succeeded || shellResult.Spec is null)
        {
            _startupFailed = true;
            ShowError(shellResult.ErrorMessage ?? "无法解析所选终端程序，请在设置中检查后重试。", InfoBarSeverity.Error, "重试");
            UpdateTerminalEditability();
            return;
        }

        UpdateShellButtonLabel();
        _sessionDirectory = resolution.DirectoryPath;
        _startupFailed = false;
        ClearError();
        _ = StartConPtySessionAsync(resolution.DirectoryPath, shellResult.Spec);
    }

    private void StartFallbackPowerShellSession(string directoryPath, string? executablePath, string? noticeMessage = null)
    {
        if (_closed || _session is not null) return;
        try
        {
            var session = SidebarPowerShellSession.Start(directoryPath, executablePath);
            _session = session;
            _sessionDirectory = directoryPath;
            _historyOmitted = false;
            _waitingForCommand = false;
            _startupFailed = false;
            _transcript = string.Empty;
            _history.ResetNavigation();
            ShowInteractiveView(false, focus: false);
            if (!string.IsNullOrWhiteSpace(noticeMessage))
                ShowError(noticeMessage, InfoBarSeverity.Informational, null);
            else
                ClearError();
            AppendPrompt();
            RenderTerminal(string.Empty);
            UpdateTerminalEditability();
            _outputTimer.Start();
            _ = ObserveCompletionAsync(session);
            if (IsForegroundTerminal?.Invoke() == true)
                TerminalBox.Focus(FocusState.Programmatic);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _startupFailed = true;
            ShowError("无法启动 PowerShell，请检查系统 PowerShell 后重试。", InfoBarSeverity.Error, "重试");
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
        if (_session is null || _waitingForCommand || _interactiveRun is not null ||
            !args.NewText.StartsWith(_transcript, StringComparison.Ordinal))
        {
            args.Cancel = true;
            return;
        }

        var input = args.NewText.AsSpan(_transcript.Length);
        if (input.Length > CommandLineLimit)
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
        if (_session is not { } session || _waitingForCommand || _interactiveRun is not null) return;
        var currentText = TerminalBox.Text;
        if (!currentText.StartsWith(_transcript, StringComparison.Ordinal)) return;
        var command = currentText[_transcript.Length..];
        if (command.Length == 0) return;

        _history.Record(command);
        _waitingForCommand = true;
        _activity.Begin();
        AttentionChanged?.Invoke();
        _transcript = currentText + '\r';
        RenderTerminal(string.Empty);
        UpdateTerminalEditability();
        if (_sessionDirectory is { } directory && SidebarAgyCommand.TryGetArguments(command, out var arguments))
        {
            _waitingForCommand = false;
            await RunInteractiveAsync(directory, arguments);
            return;
        }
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

        _transcript += SidebarTerminalLogic.NormalizeDisplayLineEndings(output.Text);
        if (output.Omitted) _historyOmitted = true;

        if (output.CommandCompleted && _waitingForCommand)
        {
            if (!string.IsNullOrWhiteSpace(output.WorkingDirectory))
                _sessionDirectory = output.WorkingDirectory;
            if (!_transcript.EndsWith('\r')) _transcript += '\r';
            AppendPrompt();
            _waitingForCommand = false;
            _activity.Complete(output.CommandSucceeded);
        }

        TrimTranscript();
        RenderTerminal(input, followTail, selectionStart, selectionLength);
        UpdateTerminalEditability();
        if (output.CommandCompleted) AttentionChanged?.Invoke();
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
            var lineEnd = transcriptBody.IndexOf('\r', excess);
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
        QueueHighlights();
    }

    private void TerminalScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e) => QueueHighlights();

    private void QueueHighlights()
    {
        if (_closed || _highlightQueued) return;
        _highlightQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _highlightQueued = false;
            UiAsyncEventGuard.RunSafe(RefreshHighlights, nameof(RefreshHighlights));
        });
    }

    private void RefreshHighlights()
    {
        if (_closed || Visibility != Visibility.Visible || TerminalBox.ActualWidth < 15 || TerminalBox.ActualHeight <= 0)
            return;
        if (_highlightScroller is null && FindVisualChild<ScrollViewer>(TerminalBox) is { } scroller)
        {
            _highlightScroller = scroller;
            scroller.ViewChanged += TerminalScrollChanged;
        }

        if (!ReferenceEquals(_highlightedTranscript, _transcript))
        {
            _highlightedTranscript = _transcript;
            _diagnostics.Clear();
            var start = 0;
            while (start < _transcript.Length)
            {
                var offset = _transcript.AsSpan(start).IndexOfAny('\r', '\n');
                var end = offset >= 0 ? start + offset : _transcript.Length;
                var kind = SidebarTerminalDiagnostics.Classify(_transcript[start..end]);
                if (kind != SidebarTerminalDiagnosticKind.None) _diagnostics.Add((start, end - 1, kind));
                start = end + 1;
                if (offset >= 0 && _transcript[end] == '\r' && start < _transcript.Length && _transcript[start] == '\n')
                    start++;
            }
        }

        var warnings = new GeometryGroup();
        var errors = new GeometryGroup();
        var warningStripes = new GeometryGroup();
        var errorStripes = new GeometryGroup();
        var height = TerminalBox.ActualHeight;
        var width = TerminalBox.ActualWidth - 14;
        foreach (var (start, end, kind) in _diagnostics)
        {
            // Character rectangles are in TextBox coordinates; the overlay shares its origin.
            var first = TerminalBox.GetRectFromCharacterIndex(start, false);
            var last = start == end ? first : TerminalBox.GetRectFromCharacterIndex(end, false);
            if (first.Height <= 0 || last.Height <= 0 || first.Y >= height || last.Bottom <= 0) continue;
            var y = Math.Max(0, first.Y);
            var h = Math.Min(height, last.Bottom) - y;
            if (h <= 0) continue;
            var isError = kind == SidebarTerminalDiagnosticKind.Error;
            (isError ? errors : warnings).Children.Add(new RectangleGeometry { Rect = new(4, y, width, h) });
            (isError ? errorStripes : warningStripes).Children.Add(new RectangleGeometry { Rect = new(4, y, 3, h) });
        }
        TerminalWarningHighlight.Data = warnings;
        TerminalErrorHighlight.Data = errors;
        TerminalWarningStripe.Data = warningStripes;
        TerminalErrorStripe.Data = errorStripes;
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
        _transcript = currentText + "^C\r";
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

    internal void ClearScreen()
    {
        if (IsShowingInteractive && _interactiveView is { } view)
        {
            view.Clear();
            return;
        }
        if (_session is null || !CanClearScreen) return;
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
        CloseInteractiveView();
        Loaded -= SidebarTerminalPage_Loaded;
        ActualThemeChanged -= SidebarTerminalPage_ActualThemeChanged;
        _uiSettings.AdvancedEffectsEnabledChanged -= OnSystemTransparencyChanged;
        if (_highlightScroller is not null) _highlightScroller.ViewChanged -= TerminalScrollChanged;
        EndSession(string.Empty, isError: false);
    }

    private void EndSession(string status, bool isError)
    {
        if (_session is not { } session) return;
        _outputTimer.Stop();
        ReadOutput();
        _session = null;
        _sessionDirectory = null;
        if (_waitingForCommand)
        {
            _activity.Complete(succeeded: false);
            if (!_closed) AttentionChanged?.Invoke();
        }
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

    private void ShowError(string message, InfoBarSeverity severity, string? actionLabel)
    {
        ErrorBar.Severity = severity;
        ErrorBar.Message = message;
        if (string.IsNullOrWhiteSpace(actionLabel))
        {
            RetryButton.Visibility = Visibility.Collapsed;
            RetryButton.Content = string.Empty;
        }
        else
        {
            RetryButton.Content = actionLabel;
            RetryButton.Visibility = Visibility.Visible;
        }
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
        TerminalBox.IsReadOnly = _closed || _session is null || _waitingForCommand || _interactiveRun is not null;
    }
}
