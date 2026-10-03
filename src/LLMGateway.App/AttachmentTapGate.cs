namespace LLMGateway.App;

internal enum AttachmentTapDecision
{
    AwaitPreview,
    Copy
}

/// <summary>
/// Tracks the short interval between a tap and its possible double-tap follow-up.
/// </summary>
internal sealed class AttachmentTapGate
{
    private const int MinimumPreviewGraceMilliseconds = 50;
    private readonly TimeSpan _doubleTapWindow;
    private readonly HashSet<uint> _activePointers = [];
    private long _previewDeadlineMilliseconds;
    private int? _pendingDeviceType;
    private bool _hasPendingTap;

    public AttachmentTapGate(TimeSpan doubleTapWindow)
    {
        if (doubleTapWindow < TimeSpan.FromMilliseconds(1))
            throw new ArgumentOutOfRangeException(nameof(doubleTapWindow), "The double-tap window must be positive.");

        _doubleTapWindow = doubleTapWindow;
    }

    public bool HasPendingTap => _hasPendingTap;

    public AttachmentTapDecision Tap(int deviceType, long timestampMilliseconds)
    {
        if (_hasPendingTap && _pendingDeviceType == deviceType && timestampMilliseconds <= _previewDeadlineMilliseconds)
        {
            CancelPendingTap();
            return AttachmentTapDecision.Copy;
        }

        _hasPendingTap = true;
        _pendingDeviceType = deviceType;
        _previewDeadlineMilliseconds = AddSaturating(timestampMilliseconds, (long)_doubleTapWindow.TotalMilliseconds);
        return AttachmentTapDecision.AwaitPreview;
    }

    public bool PointerPressed(uint pointerId)
    {
        _activePointers.Add(pointerId);
        return _hasPendingTap;
    }

    public bool PointerReleased(uint pointerId)
        => _activePointers.Remove(pointerId);

    public bool TryTakeCopy()
    {
        if (!_hasPendingTap)
            return false;

        CancelPendingTap();
        return true;
    }

    public bool TryTakePreview(long timestampMilliseconds)
    {
        if (!_hasPendingTap || _activePointers.Count > 0 || timestampMilliseconds < _previewDeadlineMilliseconds)
            return false;

        CancelPendingTap();
        return true;
    }

    public TimeSpan? DelayUntilPreview(long timestampMilliseconds)
    {
        if (!_hasPendingTap || _activePointers.Count > 0)
            return null;

        var remainingMilliseconds = _previewDeadlineMilliseconds - timestampMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Max(MinimumPreviewGraceMilliseconds, remainingMilliseconds));
    }

    public void Cancel()
    {
        CancelPendingTap();
        _activePointers.Clear();
    }

    private void CancelPendingTap()
    {
        _hasPendingTap = false;
        _pendingDeviceType = null;
        _previewDeadlineMilliseconds = 0;
    }

    private static long AddSaturating(long value, long increment)
        => value > long.MaxValue - increment ? long.MaxValue : value + increment;
}
