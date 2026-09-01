namespace LLMGateway.App;

/// <summary>
/// 防止重复启动（单实例保护）。
/// 内嵌网关、UI 与 SQLite 数据库（%LOCALAPPDATA%\LLMGateway\gateway.db）设计为单进程占用：
/// 重复启动会争抢监听端口、写锁数据库。第一个实例持有命名互斥体；
/// 后续实例发现已被占用时，通过命名事件通知第一个实例把主窗口恢复到前台，然后立即退出。
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    // Local\ 前缀 = 仅当前登录会话可见：不同 Windows 用户各自拥有独立的
    // 数据库与端口空间，本就不应互相阻塞；跨用户重复启动不在保护范围内。
    private const string MutexName = @"Local\LLMGateway.SingleInstance.Mutex";
    private const string ActivationEventName = @"Local\LLMGateway.SingleInstance.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _activationEvent;
    private readonly Thread? _listenerThread;
    private readonly Action<string>? _log;
    private volatile bool _disposed;

    /// <summary>当前进程是否成功成为唯一实例（拿到互斥体所有权）。</summary>
    public bool IsFirstInstance { get; }

    /// <summary>
    /// 第一个实例收到「已有其他进程试图重复启动」时触发。
    /// 回调运行在后台监听线程上，接触 UI 前必须调度回 UI 线程。
    /// </summary>
    public event Action? ActivateRequested;

    /// <param name="log">可选诊断日志（与 App.WriteDiagnosticLog 同一落盘通道）。</param>
    public SingleInstanceGuard(Action<string>? log = null)
    {
        _log = log;
        _mutex = new Mutex(initiallyOwned: false, MutexName);

        try
        {
            IsFirstInstance = _mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // 上一个实例异常终止未释放互斥体：等待方自动获得所有权，
            // 本进程成为唯一实例（与正常获取等价）。
            IsFirstInstance = true;
        }

        if (!IsFirstInstance)
        {
            return;
        }

        // 命名事件紧随互斥体创建，把「第二个实例可见的激活入口」窗口期压到最小。
        try
        {
            _activationEvent = new EventWaitHandle(
                initialState: false, EventResetMode.AutoReset, ActivationEventName, out _);
        }
        catch (Exception exception)
        {
            // 事件创建失败不影响单实例保护本身，只是失去「唤醒已有窗口」能力。
            _log?.Invoke("Single-instance activation event creation failed: " + exception);
            _activationEvent = null;
        }

        _listenerThread = new Thread(ListenForActivationRequests)
        {
            IsBackground = true,
            Name = "LLMGateway.SingleInstanceListener",
        };
        _listenerThread.Start();
    }

    /// <summary>由第二个实例调用：通知第一个实例把主窗口带到前台。</summary>
    /// <returns>是否成功通知（事件不存在 = 第一个实例尚未创建事件或已异常退出）。</returns>
    public static bool SignalFirstInstance()
    {
        try
        {
            using var activationEvent = EventWaitHandle.OpenExisting(ActivationEventName);
            return activationEvent.Set();
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void ListenForActivationRequests()
    {
        var handle = _activationEvent;
        if (handle is null)
        {
            return;
        }

        while (!_disposed)
        {
            bool signaled;
            try
            {
                signaled = handle.WaitOne();
            }
            catch (ObjectDisposedException)
            {
                return; // Dispose 唤醒/关闭监听。
            }
            catch (Exception exception)
            {
                _log?.Invoke("Single-instance listener wait failed: " + exception);
                return;
            }

            // Dispose() 会主动 Set 事件以结束监听线程：此时不得再转发激活请求。
            if (_disposed || !signaled)
            {
                continue;
            }

            try
            {
                ActivateRequested?.Invoke();
            }
            catch (Exception exception)
            {
                _log?.Invoke("Single-instance activation callback failed: " + exception);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // 先置位 _disposed 再 Set：监听线程被唤醒后看到 _disposed 会直接退出，
        // 不会把这次「结束监听」误当成另一个实例的激活请求。
        try
        {
            _activationEvent?.Set();
        }
        catch
        {
            // 退出路径上的清理不允许抛异常。
        }

        _listenerThread?.Join(TimeSpan.FromSeconds(1));

        try
        {
            _activationEvent?.Dispose();
        }
        catch
        {
        }

        // 不显式 ReleaseMutex：所有权随进程退出由系统回收；跨线程 Release 会抛异常。
        _mutex.Dispose();
        GC.SuppressFinalize(this);
    }
}
