using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class AttachmentTapGateTests
{
    private const int MouseDevice = 0;
    private const int TouchDevice = 1;
    private static readonly TimeSpan DoubleTapWindow = TimeSpan.FromMilliseconds(550);

    [Fact]
    public void SingleTapPreviewsOnceAfterTheDoubleTapWindow()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);

        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));
        Assert.False(gate.TryTakePreview(549));
        Assert.True(gate.TryTakePreview(550));
        Assert.False(gate.TryTakePreview(551));
        Assert.False(gate.HasPendingTap);
    }

    [Fact]
    public void SecondPressPausesPreviewEvenWhenTheReleaseCrossesTheDeadline()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));

        Assert.True(gate.PointerPressed(7));
        Assert.False(gate.TryTakePreview(600));
        Assert.Null(gate.DelayUntilPreview(600));

        Assert.True(gate.PointerReleased(7));
        Assert.Equal(TimeSpan.FromMilliseconds(50), gate.DelayUntilPreview(620));
        Assert.True(gate.TryTakePreview(670));
    }

    [Fact]
    public void PlatformDoubleTapConsumesThePendingTapBeforePreview()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));
        gate.PointerPressed(7);
        gate.PointerReleased(7);

        Assert.True(gate.TryTakeCopy());
        Assert.False(gate.TryTakeCopy());
        Assert.False(gate.TryTakePreview(1_000));
    }

    [Fact]
    public void RepeatedTapWithinTheWindowIsACompatibilityCopyFallback()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));

        Assert.Equal(AttachmentTapDecision.Copy, gate.Tap(MouseDevice, 200));
        Assert.False(gate.TryTakeCopy());
        Assert.False(gate.TryTakePreview(1_000));
    }

    [Fact]
    public void TapAfterTheWindowStartsANewPreviewSequence()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));
        Assert.True(gate.TryTakePreview(550));

        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 551));
        Assert.False(gate.TryTakePreview(1_100));
        Assert.True(gate.TryTakePreview(1_101));
    }

    [Fact]
    public void ADifferentDeviceStartsANewSequence()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));

        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(TouchDevice, 200));
        Assert.True(gate.TryTakePreview(750));
    }

    [Fact]
    public void AnyActivePointerKeepsPreviewPaused()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(TouchDevice, 0));
        gate.PointerPressed(1);
        gate.PointerPressed(2);

        Assert.True(gate.PointerReleased(1));
        Assert.Null(gate.DelayUntilPreview(600));
        Assert.False(gate.TryTakePreview(600));

        Assert.True(gate.PointerReleased(2));
        Assert.Equal(TimeSpan.FromMilliseconds(50), gate.DelayUntilPreview(600));
    }

    [Fact]
    public void ReleasePreservesTheRemainingWindowWhenThereIsStillTime()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));
        gate.PointerPressed(7);
        gate.PointerReleased(7);

        Assert.Equal(TimeSpan.FromMilliseconds(430), gate.DelayUntilPreview(120));
        Assert.False(gate.TryTakePreview(549));
        Assert.True(gate.TryTakePreview(550));
    }

    [Fact]
    public void CancelClearsPendingAndActivePointers()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));
        gate.PointerPressed(7);

        gate.Cancel();

        Assert.False(gate.HasPendingTap);
        Assert.Null(gate.DelayUntilPreview(200));
        Assert.False(gate.TryTakePreview(1_000));
    }

    [Fact]
    public void UnknownPointerReleaseDoesNotChangeThePendingSequence()
    {
        var gate = new AttachmentTapGate(DoubleTapWindow);
        Assert.Equal(AttachmentTapDecision.AwaitPreview, gate.Tap(MouseDevice, 0));

        Assert.False(gate.PointerReleased(99));
        Assert.Equal(TimeSpan.FromMilliseconds(550), gate.DelayUntilPreview(0));
        Assert.True(gate.TryTakePreview(550));
    }
}
