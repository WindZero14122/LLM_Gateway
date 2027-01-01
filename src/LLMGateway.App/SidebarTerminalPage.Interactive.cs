using Microsoft.UI.Xaml;

namespace LLMGateway.App;

public sealed partial class SidebarTerminalPage
{
    private SidebarConPtyView? _interactiveView;
    private SidebarConPtySession? _interactiveSession;
    private CancellationTokenSource? _interactiveRun;
    private bool _interactiveRendererFailed;

    internal Func<bool>? IsForegroundTerminal { get; set; }
    private bool IsShowingInteractive => InteractiveHost.Visibility == Visibility.Visible;
    internal bool CanClearScreen => !IsShowingInteractive && _interactiveRun is null;

    private async Task RunInteractiveAsync(string directory, string arguments)
    {
        using var run = new CancellationTokenSource();
        _interactiveRun = run;
        var cancellation = run.Token;
        SidebarConPtySession? session = null;
        var succeeded = false;
        var status = "无法启动 agy 的交互终端。";
        ClearError();
        UpdateTerminalEditability();
        try
        {
            var exe = await Task.Run(SidebarAgyCommand.ResolveExecutable, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (exe is null)
            {
                status = "未找到 agy.exe，请检查 Antigravity CLI 是否已安装。";
                return;
            }

            var view = GetInteractiveView();
            view.SetInputEnabled(false);
            SetInteractiveStatus("正在启动 agy…");
            ShowInteractiveView(true, focus: false);
            await view.PrepareAsync().WaitAsync(cancellation);
            await view.ResetAsync(cancellation);
            var columns = view.Columns;
            var rows = view.Rows;
            session = await Task.Run(() => SidebarConPtySession.Start(exe, arguments, directory, columns, rows), cancellation);
            cancellation.ThrowIfCancellationRequested();
            _interactiveSession = session;
            if (_interactiveRendererFailed) return;
            SetInteractiveStatus(null);
            view.SetInputEnabled(true);
            session.Resize(view.Columns, view.Rows);
            if (IsForegroundTerminal?.Invoke() == true) view.FocusTerminal();

            await foreach (var data in session.Output.ReadAllAsync(cancellation))
                await view.WriteAsync(data, cancellation);

            var exitCode = await session.Completion.WaitAsync(cancellation);
            if (_interactiveRendererFailed)
            {
                status = "agy 交互终端连接已中断。";
                return;
            }
            succeeded = exitCode == 0;
            status = succeeded ? "agy 已退出" : $"agy 退出码：{exitCode}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (session is not null) status = "agy 交互终端连接已中断。";
            else if (_interactiveView is not null) status = "无法启动 agy 的交互终端。可从菜单在 Windows 终端中运行。";
        }
        finally
        {
            session?.Dispose();
            if (ReferenceEquals(_interactiveRun, run))
            {
                _interactiveSession = null;
                _interactiveRun = null;
                if (!_closed)
                {
                    if (!_interactiveRendererFailed) _interactiveView?.SetInputEnabled(false);
                    if (IsShowingInteractive) SetInteractiveStatus(status);
                    _transcript += $"[{status}]\r";
                    if (_session is not null) AppendPrompt();
                    TrimTranscript();
                    RenderTerminal(string.Empty);
                    UpdateTerminalEditability();
                    RefreshInteractiveToggle();
                    _activity.Complete(succeeded);
                    AttentionChanged?.Invoke();
                }
            }
        }
    }

    private SidebarConPtyView GetInteractiveView()
    {
        if (_interactiveView is { } existing)
        {
            if (!_interactiveRendererFailed) return existing;
            InteractiveViewport.Children.Remove(existing);
            existing.Close();
        }
        _interactiveRendererFailed = false;
        var view = new SidebarConPtyView();
        view.RendererFailed += _ =>
        {
            if (!ReferenceEquals(_interactiveView, view)) return;
            _interactiveRendererFailed = true;
            _interactiveSession?.Dispose();
        };
        view.ViewportChanged += (columns, rows) => _interactiveSession?.Resize(columns, rows);
        view.InputReceived += input =>
        {
            if (_interactiveSession is { } session && !session.TryWriteInput(input))
                SetInteractiveStatus("终端尚未接收输入，请稍后重试。");
            else if (_interactiveSession is not null && InteractiveStatus.Visibility == Visibility.Visible)
                SetInteractiveStatus(null);
        };
        InteractiveViewport.Children.Add(view);
        _interactiveView = view;
        return view;
    }

    private void SetInteractiveStatus(string? status)
    {
        InteractiveStatus.Text = status ?? string.Empty;
        InteractiveStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void InteractiveToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_interactiveView is not null && _interactiveRun is null)
            ShowInteractiveView(!IsShowingInteractive);
    }

    private void ShowInteractiveView(bool visible, bool focus = true)
    {
        InteractiveHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        TerminalBox.Visibility = TerminalHighlightLayer.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        RefreshInteractiveToggle();
        if (!visible) QueueHighlights();
        if (focus) FocusCurrentView();
    }

    private void RefreshInteractiveToggle()
    {
        InteractiveToggle.Visibility = _interactiveView is not null && _interactiveRun is null
            ? Visibility.Visible : Visibility.Collapsed;
        InteractiveToggle.Content = IsShowingInteractive ? "返回 PowerShell" : "查看 agy";
    }

    private void FocusCurrentView()
    {
        if (!IsShowingInteractive) TerminalBox.Focus(FocusState.Programmatic);
        else _interactiveView?.FocusTerminal();
    }

    private void CloseInteractiveView()
    {
        var run = _interactiveRun;
        _interactiveRun = null;
        run?.Cancel();
        _interactiveSession?.Dispose();
        _interactiveSession = null;
        if (_interactiveView is { } view)
        {
            view.Close();
            InteractiveViewport.Children.Remove(view);
            _interactiveView = null;
            if (!_closed) ShowInteractiveView(false, focus: false);
        }
        if (run is not null)
        {
            _activity.Complete(succeeded: false);
            if (!_closed) AttentionChanged?.Invoke();
        }
    }
}
