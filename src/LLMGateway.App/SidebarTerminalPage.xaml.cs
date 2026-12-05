using System.ComponentModel;
using LLMGateway.Core.Inspirations;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;

namespace LLMGateway.App;

public sealed partial class SidebarTerminalPage : UserControl
{
    private const string OmittedNotice = "[已省略较早的输出]\r\n";
    private const int CommandLineLimit = 8192;
    private const int TranscriptLimit = SidebarPowerShellSession.TranscriptLimit;
    private readonly DispatcherQueueTimer _outputTimer;
    private SidebarPowerShellSession? _session;
    private string? _projectFolder;
    private string? _sessionDirectory;
    private string _transcript = string.Empty;
    private bool _historyOmitted;
    private bool _waitingForCommand;
    private bool _updatingTerminal;
    private bool _closed;

    public SidebarTerminalPage()
    {
        InitializeComponent();
        _outputTimer = DispatcherQueue.CreateTimer();
        _outputTimer.Interval = TimeSpan.FromMilliseconds(120);
        _outputTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() => {ReadOutput();
        }, "SidebarTerminalPage.xaml.timer.31");
        TerminalBox.IsReadOnly = true;
        UpdateDirectory();
    }

    internal void SetProject(InspirationProject? project)
    {
        _projectFolder = project?.FolderPath;
        UpdateDirectory();
    }

    private string StartingDirectory => _projectFolder is { Length: > 0 } folder &&
        !folder.StartsWith("unbound://", StringComparison.OrdinalIgnoreCase)
            ? folder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private void UpdateDirectory()
    {
        var label = (_sessionDirectory is null ? "启动目录 · " : "工作目录 · ") +
            (_sessionDirectory ?? StartingDirectory);
        DirectoryText.Text = label;
        ToolTipService.SetToolTip(DirectoryText, label);
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _session is not null) return;
        var directory = StartingDirectory;
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
        {
            StatusText.Text = "启动目录不可用。请在项目菜单选择可用的文件夹或切换到未绑定事项。";
            return;
        }

        try
        {
            var session = SidebarPowerShellSession.Start(directory);
            _session = session;
            _sessionDirectory = directory;
            _historyOmitted = false;
            _waitingForCommand = false;
            _transcript = string.Empty;
            AppendPrompt();
            RenderTerminal(string.Empty);
            StatusText.Text = "PowerShell 会话运行中";
            UpdateDirectory();
            UpdateCommands();
            TerminalBox.Focus(FocusState.Programmatic);
            _outputTimer.Start();
            _ = ObserveCompletionAsync(session);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "无法启动 PowerShell。请检查 Windows PowerShell 和启动目录。";
        }
    }

    private async Task ObserveCompletionAsync(SidebarPowerShellSession session)
    {
        var status = "PowerShell 会话已退出。";
        try { await session.Completion; }
        catch (OperationCanceledException) { }
        catch (Exception) { status = "PowerShell 会话连接已断开。"; }

        if (_session == session) EndSession(status);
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

    private void TerminalBox_KeyDown(object sender, KeyRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await SendCommandAsync();
    }, nameof(TerminalBox_KeyDown), _ => StatusText.Text = "命令未能完成，请检查终端状态后重试。");

    private async Task SendCommandAsync()
    {
        if (_session is not { } session || _waitingForCommand) return;
        var currentText = TerminalBox.Text;
        if (!currentText.StartsWith(_transcript, StringComparison.Ordinal)) return;
        var command = currentText[_transcript.Length..];
        if (command.Length == 0) return;

        _waitingForCommand = true;
        _transcript = currentText + Environment.NewLine;
        RenderTerminal(string.Empty);
        StatusText.Text = "正在运行命令…";
        UpdateCommands();
        try
        {
            await session.SendAsync(command);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            if (_session == session) EndSession("命令未发送。PowerShell 会话已断开。");
        }
    }

    private void ReadOutput()
    {
        if (_session is not { } session) return;
        var output = session.TakeOutput();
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
            {
                _sessionDirectory = output.WorkingDirectory;
                UpdateDirectory();
            }
            if (!_transcript.EndsWith('\n')) _transcript += Environment.NewLine;
            AppendPrompt();
            _waitingForCommand = false;
            StatusText.Text = "PowerShell 会话运行中";
        }

        if (output.Text.Length == 0 && !output.CommandCompleted && !output.Omitted) return;
        TrimTranscript();
        RenderTerminal(input, followTail, selectionStart, selectionLength);
        UpdateCommands();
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

    private void Stop_Click(object sender, RoutedEventArgs e) => EndSession("PowerShell 会话已结束。");

    internal void Shutdown()
    {
        _closed = true;
        EndSession(string.Empty);
    }

    private void EndSession(string status)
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
        }
        StatusText.Text = status;
        UpdateDirectory();
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        StartButton.IsEnabled = !_closed && _session is null;
        StopButton.IsEnabled = _session is not null;
        TerminalBox.IsReadOnly = _session is null || _waitingForCommand;
    }
}
