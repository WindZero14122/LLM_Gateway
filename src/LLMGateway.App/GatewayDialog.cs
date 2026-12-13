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

    internal const double WorkDialogWidth = 660;
    internal const double WorkDialogHeight = 720;
    internal readonly record struct WorkDialogBounds(
        double Width,
        double Height,
        double ContentHeight);

    private const double OuterMargin = 48;
    private const double ChromeHeight = 180;
    private const double MaximumContentHeight = 540;

    internal static WorkDialogBounds MeasureWorkDialog(double hostWidth, double hostHeight, double maximumWidth = WorkDialogWidth)
    {
        var width = Math.Min(maximumWidth, Math.Max(0, hostWidth - OuterMargin));
        var height = Math.Min(WorkDialogHeight, Math.Max(0, hostHeight - OuterMargin));
        // Let scrollable content shrink with the host instead of enforcing a fixed minimum.
        var contentHeight = Math.Max(0, Math.Min(MaximumContentHeight, height - ChromeHeight));
        return new WorkDialogBounds(width, height, contentHeight);
    }

    internal static Func<ContentDialog, XamlRoot?, IDisposable?>? AttachElementMarker { get; set; }
    internal static Func<ContentDialog, XamlRoot?, IDisposable?>? AttachDialogAppearance { get; set; }

    internal static bool HasActiveDialog(XamlRoot? xamlRoot)
        => xamlRoot is not null && _showGate.HasActive(xamlRoot);

    internal static Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return ShowSerializedAsync(dialog.XamlRoot, () => ShowNativeDialogAsync(dialog, dialog.XamlRoot));
    }

    internal static Task<ContentDialogResult> ShowWorkAsync(ContentDialog dialog, XamlRoot xamlRoot, double maximumWidth = WorkDialogWidth)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(xamlRoot);

        return ShowSerializedAsync(xamlRoot, () => ShowWorkCoreAsync(dialog, xamlRoot, maximumWidth));
    }

    private static async Task<ContentDialogResult> ShowWorkCoreAsync(ContentDialog dialog, XamlRoot xamlRoot, double maximumWidth)
    {
        var active = true;
        void UpdateBounds()
        {
            if (!active) return;
            var bounds = MeasureWorkDialog(xamlRoot.Size.Width, xamlRoot.Size.Height, maximumWidth);

            // WinUI sizes the outer ContentDialog to the whole popup host so the
            // template can center its visible surface. Constrain only that surface;
            // clamping dialog.Width/Height or Min/Max shrinks the overlay to its origin.
            dialog.Resources["ContentDialogMinWidth"] = bounds.Width;
            dialog.Resources["ContentDialogMaxWidth"] = bounds.Width;
            dialog.Resources["ContentDialogMinHeight"] = bounds.Height;
            dialog.Resources["ContentDialogMaxHeight"] = bounds.Height;
            if (FindTemplateElement<Border>(dialog, "BackgroundElement") is { } background)
            {
                background.HorizontalAlignment = HorizontalAlignment.Center;
                background.VerticalAlignment = VerticalAlignment.Center;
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
            return await ShowNativeDialogAsync(dialog, xamlRoot);
        }
        finally
        {
            active = false;
            dialog.Opened -= openedHandler;
            xamlRoot.Changed -= resizeHandler;
        }
    }

    private static async Task<ContentDialogResult> ShowNativeDialogAsync(ContentDialog dialog, XamlRoot? root)
    {
        using var appearance = AttachDialogAppearance?.Invoke(dialog, root);
        using var marker = AttachElementMarker?.Invoke(dialog, root);
        return await dialog.ShowAsync();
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
