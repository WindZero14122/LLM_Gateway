using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using LLMGateway.Server.Logging;
using Windows.Foundation;

namespace LLMGateway.App;

internal static class GatewayDialog
{
    private static readonly DialogSerialGateCoordinator _showGate = new(exception =>
        App.WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, nameof(GatewayDialog)));

    internal const double WorkDialogWidth = 760;
    internal const double WorkDialogHeight = 720;
    internal readonly record struct WorkDialogBounds(
        double Width,
        double Height,
        double ContentHeight);

    private const double OuterMargin = 48;
    private const double ChromeHeight = 180;
    private const double MaximumContentHeight = 540;

    internal static WorkDialogBounds MeasureWorkDialog(double hostWidth, double hostHeight)
    {
        var width = Math.Min(WorkDialogWidth, Math.Max(0, hostWidth - OuterMargin));
        var height = Math.Min(WorkDialogHeight, Math.Max(0, hostHeight - OuterMargin));
        // Let scrollable content shrink with the host instead of enforcing a fixed minimum.
        var contentHeight = Math.Max(0, Math.Min(MaximumContentHeight, height - ChromeHeight));
        return new WorkDialogBounds(width, height, contentHeight);
    }

    internal static Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return ShowSerializedAsync(dialog.XamlRoot, async () => await dialog.ShowAsync());
    }

    internal static Task<ContentDialogResult> ShowWorkAsync(ContentDialog dialog, XamlRoot xamlRoot)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(xamlRoot);

        return ShowSerializedAsync(xamlRoot, () => ShowWorkCoreAsync(dialog, xamlRoot));
    }

    private static async Task<ContentDialogResult> ShowWorkCoreAsync(ContentDialog dialog, XamlRoot xamlRoot)
    {
        var active = true;
        void UpdateBounds()
        {
            if (!active) return;
            var bounds = MeasureWorkDialog(xamlRoot.Size.Width, xamlRoot.Size.Height);

            // ContentDialog sizing is driven by these template resource keys. The
            // element bounds keep the dialog stable while the host is resized.
            dialog.Resources["ContentDialogMinWidth"] = bounds.Width;
            dialog.Resources["ContentDialogMaxWidth"] = bounds.Width;
            dialog.Resources["ContentDialogMinHeight"] = bounds.Height;
            dialog.Resources["ContentDialogMaxHeight"] = bounds.Height;
            dialog.Width = bounds.Width;
            dialog.MinWidth = bounds.Width;
            dialog.MaxWidth = bounds.Width;
            dialog.Height = bounds.Height;
            dialog.MinHeight = bounds.Height;
            dialog.MaxHeight = bounds.Height;

            if (FindTemplateElement<Border>(dialog, "BackgroundElement") is { } background)
            {
                background.MinWidth = bounds.Width;
                background.MaxWidth = bounds.Width;
                background.Width = bounds.Width;
                background.MinHeight = bounds.Height;
                background.MaxHeight = bounds.Height;
                background.Height = bounds.Height;
            }

            if (dialog.Content is FrameworkElement content)
            {
                content.MinWidth = 0;
            }

            if (dialog.Content is ScrollViewer scrollViewer)
            {
                scrollViewer.MaxHeight = bounds.ContentHeight;
            }
        }

        TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> resizeHandler = (_, _) =>
        {
            UpdateBounds();
            // The popup can retain its first template constraints until the next frame.
            dialog.DispatcherQueue.TryEnqueue(UpdateBounds);
        };
        TypedEventHandler<ContentDialog, ContentDialogOpenedEventArgs> openedHandler = (_, _) =>
        {
            UpdateBounds();
            dialog.DispatcherQueue.TryEnqueue(UpdateBounds);
        };
        UpdateBounds();
        try
        {
            xamlRoot.Changed += resizeHandler;
            dialog.Opened += openedHandler;
            return await dialog.ShowAsync();
        }
        finally
        {
            active = false;
            dialog.Opened -= openedHandler;
            xamlRoot.Changed -= resizeHandler;
        }
    }

    private static Task<ContentDialogResult> ShowSerializedAsync(
        object? xamlRoot,
        Func<Task<ContentDialogResult>> showDialogAsync)
        => _showGate.RunAsync(xamlRoot, showDialogAsync);

    private static T? FindTemplateElement<T>(DependencyObject root, string name)
        where T : FrameworkElement
    {
        if (root is T element && string.Equals(element.Name, name, StringComparison.Ordinal))
        {
            return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            if (FindTemplateElement<T>(VisualTreeHelper.GetChild(root, index), name) is { } child)
            {
                return child;
            }
        }

        return null;
    }
}
