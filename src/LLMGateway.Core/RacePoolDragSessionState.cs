namespace LLMGateway.Core;

/// <summary>
/// Tracks one race-pool pointer interaction without depending on WinUI types.
/// The token guards against stale asynchronous callbacks clearing a newer session.
/// </summary>
public sealed class RacePoolDragSessionState
{
    private long _nextToken;
    private string? _currentToken;
    private RacePoolDragSessionPhase _phase;
    private bool _nativeOperationCompleted;
    private bool _dropHandlerStarted;
    private bool _dropHandlerCompleted;

    public RacePoolDragSessionPhase Phase => _phase;
    public string? CurrentToken => _currentToken;

    public bool TryBeginPress(out string? token)
    {
        if (_phase != RacePoolDragSessionPhase.Idle || _currentToken is not null)
        {
            token = null;
            return false;
        }

        _currentToken = Interlocked.Increment(ref _nextToken).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _phase = RacePoolDragSessionPhase.Pressed;
        _nativeOperationCompleted = false;
        _dropHandlerStarted = false;
        _dropHandlerCompleted = false;
        token = _currentToken;
        return true;
    }

    public bool TryBeginStarting(string token, double deltaX, double deltaY, double threshold)
    {
        if (!IsCurrent(token) || _phase != RacePoolDragSessionPhase.Pressed)
        {
            return false;
        }

        if (deltaX * deltaX + deltaY * deltaY < threshold * threshold)
        {
            return false;
        }

        _phase = RacePoolDragSessionPhase.Starting;
        return true;
    }

    public bool TryBeginDragging(string token)
    {
        if (!IsCurrent(token) || _phase != RacePoolDragSessionPhase.Starting)
        {
            return false;
        }

        _phase = RacePoolDragSessionPhase.Dragging;
        return true;
    }

    /// <summary>
    /// Marks the start of the asynchronous Drop handler. The session remains
    /// alive until that handler and the native StartDragAsync operation finish.
    /// </summary>
    public bool TryBeginDrop(string token)
    {
        if (!IsCurrent(token) ||
            _phase != RacePoolDragSessionPhase.Dragging ||
            _dropHandlerStarted)
        {
            return false;
        }

        _dropHandlerStarted = true;
        _dropHandlerCompleted = false;
        _phase = RacePoolDragSessionPhase.DropPending;
        return true;
    }

    public bool CompleteDrop(string token)
    {
        if (!IsCurrent(token) || !_dropHandlerStarted || _dropHandlerCompleted)
        {
            return false;
        }

        _dropHandlerCompleted = true;
        if (_phase == RacePoolDragSessionPhase.DropPending)
        {
            _phase = RacePoolDragSessionPhase.Dragging;
        }

        return CanFinalize(token);
    }

    public bool CompleteNativeOperation(string token)
    {
        if (!IsCurrent(token))
        {
            return false;
        }

        _nativeOperationCompleted = true;
        return CanFinalize(token);
    }

    public bool CanFinalize(string token)
        => IsCurrent(token) &&
           _nativeOperationCompleted &&
           (!_dropHandlerStarted || _dropHandlerCompleted);

    /// <summary>
    /// Atomically consumes a fully completed session. Callers clear their
    /// external session reference before applying the saved visual state.
    /// </summary>
    public bool TryFinalize(string token)
    {
        if (!CanFinalize(token))
        {
            return false;
        }

        Reset();
        return true;
    }

    public bool End(string token)
    {
        if (!IsCurrent(token))
        {
            return false;
        }

        Reset();
        return true;
    }

    public bool IsCurrent(string token)
        => !string.IsNullOrWhiteSpace(token) &&
           string.Equals(_currentToken, token, StringComparison.Ordinal);

    private void Reset()
    {
        _currentToken = null;
        _phase = RacePoolDragSessionPhase.Idle;
        _nativeOperationCompleted = false;
        _dropHandlerStarted = false;
        _dropHandlerCompleted = false;
    }
}

public enum RacePoolDragSessionPhase
{
    Idle,
    Pressed,
    Starting,
    Dragging,
    DropPending
}
