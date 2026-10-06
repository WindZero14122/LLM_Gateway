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

    public RacePoolDragSessionPhase Phase => _phase;
    public string? CurrentToken => _currentToken;

    public string BeginPress()
    {
        _currentToken = Interlocked.Increment(ref _nextToken).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _phase = RacePoolDragSessionPhase.Pressed;
        return _currentToken;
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

    public bool End(string token)
    {
        if (!IsCurrent(token))
        {
            return false;
        }

        _currentToken = null;
        _phase = RacePoolDragSessionPhase.Idle;
        return true;
    }

    public bool IsCurrent(string token)
        => !string.IsNullOrWhiteSpace(token) &&
           string.Equals(_currentToken, token, StringComparison.Ordinal);
}

public enum RacePoolDragSessionPhase
{
    Idle,
    Pressed,
    Starting,
    Dragging
}
