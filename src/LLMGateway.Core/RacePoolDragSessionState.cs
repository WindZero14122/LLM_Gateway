namespace LLMGateway.Core;

/// <summary>Tracks one pointer reorder without depending on WinUI types.</summary>
public sealed class RacePoolDragSessionState
{
    private long _nextToken;
    private string? _currentToken;
    private RacePoolDragSessionPhase _phase;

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
        token = _currentToken;
        return true;
    }

    public bool TryBeginDragging(string token, double deltaX, double deltaY, double threshold)
    {
        if (!IsCurrent(token) || _phase != RacePoolDragSessionPhase.Pressed ||
            deltaX * deltaX + deltaY * deltaY < threshold * threshold)
        {
            return false;
        }

        _phase = RacePoolDragSessionPhase.Dragging;
        return true;
    }

    public bool TryBeginSaving(string token)
    {
        if (!IsCurrent(token) || _phase != RacePoolDragSessionPhase.Dragging)
        {
            return false;
        }

        _phase = RacePoolDragSessionPhase.Saving;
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
        => !string.IsNullOrWhiteSpace(token) && string.Equals(_currentToken, token, StringComparison.Ordinal);
}

public enum RacePoolDragSessionPhase
{
    Idle,
    Pressed,
    Dragging,
    Saving
}
