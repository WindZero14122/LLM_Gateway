using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LLMGateway.App;

// Owns only temporary transforms. Restores each element's original transform on exit.
internal sealed class ReorderPreviewAnimator
{
    private sealed record Entry(Transform? Original, TranslateTransform Transform)
    {
        public Storyboard? Animation { get; set; }
        public double Target { get; set; }
    }

    private readonly Dictionary<FrameworkElement, Entry> _entries = new();

    public double CurrentOffset(FrameworkElement element)
        => _entries.TryGetValue(element, out var entry) ? entry.Transform.Y : 0;

    public void SetOffset(FrameworkElement element, double offset)
    {
        if (!_entries.TryGetValue(element, out var entry))
        {
            if (offset == 0) return;
            entry = new Entry(element.RenderTransform, new TranslateTransform());
            element.RenderTransform = entry.Transform;
            _entries.Add(element, entry);
        }
        if (Math.Abs(entry.Target - offset) < 0.01) return;
        var current = entry.Transform.Y;
        entry.Animation?.Stop();
        entry.Transform.Y = current;
        entry.Target = offset;
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            entry.Transform.Y = offset;
            entry.Animation = null;
            return;
        }
        var animation = new DoubleAnimation
        {
            From = current,
            To = offset,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(animation, entry.Transform);
        Storyboard.SetTargetProperty(animation, "Y");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        entry.Animation = storyboard;
        storyboard.Begin();
    }

    public void Restore()
    {
        foreach (var element in _entries.Keys.ToArray()) Release(element);
    }

    public void Release(FrameworkElement element)
    {
        if (!_entries.Remove(element, out var entry)) return;
        entry.Animation?.Stop();
        element.RenderTransform = entry.Original;
    }
}
