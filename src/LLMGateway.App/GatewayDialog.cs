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

    internal const double WorkDialogWidth = 680;
    internal const double WorkDialogHeight = 720;
    internal readonly record struct WorkDialogBounds(
        double Width,
        double Height,
        double ContentHeight);

    private const double StandardDialogWidth = 520;
    private const double StandardMinWidthScale = 0.95;
    private const double CustomWideDialogScale = 0.90;
    private const double OuterMargin = 48;
    private const double ChromeHeight = 180;
    private const double MaximumContentHeight = 540;

    internal static WorkDialogBounds MeasureWorkDialog(double hostWidth, double hostHeight)
    {
        var width = MeasureDialogWidth(WorkDialogWidth, hostWidth);
        var height = Math.Min(WorkDialogHeight, Math.Max(0, hostHeight - OuterMargin));
        // Let scrollable content shrink with the host instead of enforcing a fixed minimum.
        var contentHeight = Math.Max(0, Math.Min(MaximumContentHeight, height - ChromeHeight));
        return new WorkDialogBounds(width, height, contentHeight);
    }

    private static double MeasureDialogWidth(double ceiling, double hostWidth)
        => Math.Min(ceiling, Math.Max(0, hostWidth - OuterMargin));

    internal static Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var xamlRoot = dialog.XamlRoot;
        return ShowSerializedAsync(xamlRoot, () => xamlRoot is null
            ? ShowUnmeasuredAsync(dialog)
            : ShowStandardCoreAsync(dialog, xamlRoot));
    }

    private static async Task<ContentDialogResult> ShowUnmeasuredAsync(ContentDialog dialog)
        => await dialog.ShowAsync();

    private static async Task<ContentDialogResult> ShowStandardCoreAsync(ContentDialog dialog, XamlRoot xamlRoot)
    {
        var ceiling = StandardDialogWidth;
        if (dialog.Resources.TryGetValue("ContentDialogMaxWidth", out var resource) &&
            resource is double configuredWidth && double.IsFinite(configuredWidth))
        {
            // Specialized layouts (e.g. the scrollable login window) retain their
            // wider proportion. An already-smaller caller limit is never enlarged.
            ceiling = configuredWidth > StandardDialogWidth
                ? Math.Max(StandardDialogWidth, configuredWidth * CustomWideDialogScale)
                : Math.Max(0, configuredWidth);
        }

        Border? surface = null;
        double templateMinWidth = 0, templateMaxWidth = double.PositiveInfinity;

        void UpdateWidth()
        {
            if (FindTemplateElement<Border>(dialog, "BackgroundElement") is not { } background) return;
            if (!ReferenceEquals(surface, background))
            {
                surface = background;
                templateMinWidth = background.MinWidth;
                templateMaxWidth = background.MaxWidth;
            }

            var width = MeasureDialogWidth(Math.Min(ceiling, templateMaxWidth), xamlRoot.Size.Width);
            background.MinWidth = Math.Min(templateMinWidth * StandardMinWidthScale, width);
            background.MaxWidth = width;
        }

        try
        {
            return await ShowWithBoundsAsync(dialog, xamlRoot, UpdateWidth);
        }
        finally
        {
            if (surface is not null)
            {
                surface.MaxWidth = templateMaxWidth;
                surface.MinWidth = templateMinWidth;
            }
        }
    }

    internal static Task<ContentDialogResult> ShowWorkAsync(ContentDialog dialog, XamlRoot xamlRoot)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(xamlRoot);

        return ShowSerializedAsync(xamlRoot, () => ShowWorkCoreAsync(dialog, xamlRoot));
    }

    private static Task<ContentDialogResult> ShowWorkCoreAsync(ContentDialog dialog, XamlRoot xamlRoot)
    {
        void UpdateBounds()
        {
            var bounds = MeasureWorkDialog(xamlRoot.Size.Width, xamlRoot.Size.Height);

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

        return ShowWithBoundsAsync(dialog, xamlRoot, UpdateBounds);
    }

    private static async Task<ContentDialogResult> ShowWithBoundsAsync(ContentDialog dialog, XamlRoot xamlRoot, Action applyBounds)
    {
        var active = true;
        void UpdateBounds()
        {
            if (active) applyBounds();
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
