namespace LLMGateway.App;

internal static class ElementMarkerPreferences
{
    internal const string EnabledSettingKey = "ElementMarker.Enabled";
    internal const bool DefaultEnabled = true;

    internal static bool ParseEnabled(string? value)
        => !string.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    internal static string FormatEnabled(bool enabled)
        => enabled ? "true" : "false";
}

internal sealed class ElementMarkerController
{
    private readonly object _gate = new();
    private readonly List<ElementMarkerWindowRegistration> _windows = [];
    private bool _isEnabled;
    private long _revision;

    internal static ElementMarkerController Shared { get; } = new();

    internal ElementMarkerController(bool initialEnabled = ElementMarkerPreferences.DefaultEnabled)
    {
        _isEnabled = initialEnabled;
    }

    internal bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _isEnabled;
            }
        }
    }

    internal long Revision
    {
        get
        {
            lock (_gate)
            {
                return _revision;
            }
        }
    }

    internal void SetEnabled(bool enabled)
    {
        ElementMarkerWindowRegistration[] snapshot;
        lock (_gate)
        {
            _revision++;
            _isEnabled = enabled;
            snapshot = [.. _windows];
        }

        foreach (var window in snapshot)
        {
            window.SyncEnabledState(enabled);
        }
    }

    internal bool TryApplyLoadedEnabled(bool enabled, long expectedRevision)
    {
        ElementMarkerWindowRegistration[] snapshot;
        lock (_gate)
        {
            if (_revision != expectedRevision)
            {
                return false;
            }

            _isEnabled = enabled;
            snapshot = [.. _windows];
        }

        foreach (var window in snapshot)
        {
            window.SyncEnabledState(enabled);
        }

        return true;
    }

    internal ElementMarkerWindowRegistration RegisterWindow(
        object rootScope,
        Func<object, IDisposable> attachScopeListeners,
        Action stopOverlay,
        Action<object>? onDialogDetached = null,
        Action<Action>? dispatchToUi = null)
    {
        ArgumentNullException.ThrowIfNull(rootScope);
        ArgumentNullException.ThrowIfNull(attachScopeListeners);
        ArgumentNullException.ThrowIfNull(stopOverlay);

        var registration = new ElementMarkerWindowRegistration(
            this,
            rootScope,
            attachScopeListeners,
            stopOverlay,
            onDialogDetached,
            dispatchToUi ?? InvokeInline);

        bool enabled;
        lock (_gate)
        {
            _windows.Add(registration);
            enabled = _isEnabled;
        }

        if (enabled)
        {
            registration.SyncEnabledState(true);
        }

        return registration;
    }

    private static void InvokeInline(Action action) => action();

    internal void UnregisterWindow(ElementMarkerWindowRegistration registration)
    {
        lock (_gate)
        {
            _windows.Remove(registration);
        }
    }
}

internal sealed class ElementMarkerWindowRegistration : IDisposable
{
    private readonly ElementMarkerController _controller;
    private readonly object _rootScope;
    private readonly Func<object, IDisposable> _attachScopeListeners;
    private readonly Action _stopOverlay;
    private readonly Action<object>? _onDialogDetached;
    private readonly Action<Action> _dispatchToUi;
    private readonly List<ScopeSlot> _dialogs = [];
    private IDisposable? _rootListeners;
    private bool _closed;

    internal ElementMarkerWindowRegistration(
        ElementMarkerController controller,
        object rootScope,
        Func<object, IDisposable> attachScopeListeners,
        Action stopOverlay,
        Action<object>? onDialogDetached,
        Action<Action> dispatchToUi)
    {
        _controller = controller;
        _rootScope = rootScope;
        _attachScopeListeners = attachScopeListeners;
        _stopOverlay = stopOverlay;
        _onDialogDetached = onDialogDetached;
        _dispatchToUi = dispatchToUi;
    }

    internal bool CanStartOrCapture() => !_closed && _controller.IsEnabled;

    internal IDisposable AttachDialog(object dialogScope)
    {
        ArgumentNullException.ThrowIfNull(dialogScope);
        if (_closed)
        {
            return new DetachAction(static () => { });
        }

        _stopOverlay();
        var slot = new ScopeSlot(dialogScope);
        _dialogs.Add(slot);
        if (_controller.IsEnabled)
        {
            slot.Listeners = _attachScopeListeners(dialogScope);
        }

        return new DetachAction(() =>
        {
            _dialogs.Remove(slot);
            slot.DetachListeners();
            _onDialogDetached?.Invoke(dialogScope);
        });
    }

    internal void SyncEnabledState(bool enabled)
    {
        _dispatchToUi(() =>
        {
            if (_closed)
            {
                return;
            }

            if (!enabled || !_controller.IsEnabled)
            {
                DisableOnUiThread();
                return;
            }

            EnableOnUiThread();
        });
    }

    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _controller.UnregisterWindow(this);
        DisableOnUiThread();
        _dialogs.Clear();
    }

    private void EnableOnUiThread()
    {
        _rootListeners ??= _attachScopeListeners(_rootScope);
        foreach (var dialog in _dialogs)
        {
            dialog.Listeners ??= _attachScopeListeners(dialog.Scope);
        }
    }

    private void DisableOnUiThread()
    {
        _stopOverlay();
        DetachRootListeners();
        foreach (var dialog in _dialogs)
        {
            dialog.DetachListeners();
        }
    }

    private void DetachRootListeners()
    {
        var listeners = _rootListeners;
        _rootListeners = null;
        listeners?.Dispose();
    }

    private sealed class ScopeSlot(object scope)
    {
        internal object Scope { get; } = scope;
        internal IDisposable? Listeners { get; set; }

        internal void DetachListeners()
        {
            var listeners = Listeners;
            Listeners = null;
            listeners?.Dispose();
        }
    }

    private sealed class DetachAction(Action action) : IDisposable
    {
        private Action? _action = action;

        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
