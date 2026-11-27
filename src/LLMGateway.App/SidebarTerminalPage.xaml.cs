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
    private readonly DispatcherQueueTimer _outputTimer;
    private SidebarPowerShellSession? _session;
    private string? _projectFolder;
    private string? _sessionDirectory;
    private string _transcript = string.Empty;
    private bool _omitted;
    private bool _sending;
    private bool _closed;

    public SidebarTerminalPage()
    {
        InitializeComponent();
        _outputTimer = DispatcherQueue.CreateTimer();
        _outputTimer.Interval = TimeSpan.FromMilliseconds(120);
        _outputTimer.Tick += (_, _) => ReadOutput();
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
        var label = (_sessionDirectory is null ? "启动目录 · " : "会话启动目录 · ") +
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
            _omitted = false;
            _transcript = string.Empty;
            OutputBox.Text = string.Empty;
            StatusText.Text = "PowerShell 会话运行中";
            UpdateDirectory();
            UpdateCommands();
            CommandBox.Focus(FocusState.Programmatic);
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

    private async void Run_Click(object sender, RoutedEventArgs e) => await SendCommandAsync();

    private async void CommandBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await SendCommandAsync();
    }

    private async Task SendCommandAsync()
    {
        if (_session is not { } session || _sending || string.IsNullOrWhiteSpace(CommandBox.Text)) return;
        var command = CommandBox.Text;
        if (command.IndexOfAny(['\r', '\n']) >= 0)
        {
            StatusText.Text = "请每次输入一行 PowerShell 命令。";
            return;
        }

        _sending = true;
        RunButton.IsEnabled = false;
        try
        {
            await session.SendAsync(command);
            if (_session == session && CommandBox.Text == command) CommandBox.Text = string.Empty;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            if (_session == session) EndSession("命令未发送。PowerShell 会话已断开。");
        }
        finally
        {
            if (_session == session)
            {
                _sending = false;
                UpdateCommands();
            }
        }
    }

    private void ReadOutput()
    {
        if (_session is not { } session) return;
        var (text, omitted) = session.TakeOutput();
        if (text.Length == 0) return;

        var transcript = omitted ? text : _transcript + text;
        var limit = SidebarPowerShellSession.TranscriptLimit;
        _omitted |= omitted || transcript.Length > limit;
        if (_omitted) limit -= OmittedNotice.Length;
        _transcript = transcript.Length > limit ? transcript[^limit..] : transcript;
        var selecting = OutputBox.FocusState != FocusState.Unfocused;
        var selectionStart = OutputBox.SelectionStart;
        var selectionLength = OutputBox.SelectionLength;
        OutputBox.Text = _omitted ? OmittedNotice + _transcript : _transcript;
        var newLength = OutputBox.Text.Length;
        if (selecting && selectionStart + selectionLength <= newLength)
            OutputBox.Select(selectionStart, selectionLength);
        else
            OutputBox.Select(newLength, 0);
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
        _sending = false;
        try { session.Dispose(); }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or AggregateException)
        {
            status = "无法确认 PowerShell 会话已结束。";
        }
        CommandBox.Text = string.Empty;
        StatusText.Text = status;
        UpdateDirectory();
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        StartButton.IsEnabled = !_closed && _session is null;
        StopButton.IsEnabled = CommandBox.IsEnabled = _session is not null;
        RunButton.IsEnabled = _session is not null && !_sending;
    }
}
