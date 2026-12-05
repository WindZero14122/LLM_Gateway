using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LLMGateway.App;

/// <summary>Owns one image's delayed single-tap preview and double-tap copy gesture.</summary>
internal sealed class AttachmentGestureController : IDisposable
{
    private static AttachmentGestureController? _pendingController;
    private readonly FrameworkElement _element;
    private readonly Func<Task> _previewAsync;
    private readonly Func<Task> _copyAsync;
    private readonly Action<Exception> _onError;
    private readonly AttachmentTapGate _tapGate;
    private readonly DispatcherQueueTimer _timer;
    private bool _disposed;

    private AttachmentGestureController(
        FrameworkElement element,
        DispatcherQueue dispatcherQueue,
        Func<Task> previewAsync,
        Func<Task> copyAsync,
        Action<Exception> onError)
    {
        _element = element;
        _previewAsync = previewAsync;
        _copyAsync = copyAsync;
        _onError = onError;
        _tapGate = new AttachmentTapGate(TimeSpan.FromMilliseconds(Math.Max(300, GetDoubleClickTime() + 50)));
        _timer = dispatcherQueue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += OnTimerTick;
        _element.Tapped += OnTapped;
        _element.DoubleTapped += OnDoubleTapped;
        _element.PointerPressed += OnPointerPressed;
        _element.PointerReleased += OnPointerReleased;
        _element.PointerCanceled += OnPointerCanceled;
        _element.PointerCaptureLost += OnPointerCaptureLost;
        _element.PointerExited += OnPointerExited;
        _element.Unloaded += OnUnloaded;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, AttachmentGestureController> _attachedMap = new();

    public static AttachmentGestureController Attach(
        FrameworkElement element,
        DispatcherQueue dispatcherQueue,
        Func<Task> previewAsync,
        Func<Task> copyAsync,
        Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        ArgumentNullException.ThrowIfNull(previewAsync);
        ArgumentNullException.ThrowIfNull(copyAsync);
        ArgumentNullException.ThrowIfNull(onError);

        if (_attachedMap.TryGetValue(element, out var existing))
        {
            existing.Dispose();
            _attachedMap.Remove(element);
        }

        var controller = new AttachmentGestureController(element, dispatcherQueue, previewAsync, copyAsync, onError);
        _attachedMap.Add(element, controller);
        return controller;
    }

    public static bool IsAttached(FrameworkElement element)
        => _attachedMap.TryGetValue(element, out _);

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_disposed) return;

        var previousController = _pendingController;
        if (previousController is not null && !ReferenceEquals(previousController, this))
            previousController.ClearPending();

        _pendingController = this;
        if (_tapGate.Tap((int)e.PointerDeviceType, NowMilliseconds()) == AttachmentTapDecision.Copy)
        {
            ClearPending();
            _ = CopyAsync();
            return;
        }

        SchedulePreview();
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_disposed || !_tapGate.TryTakeCopy()) return;

        ClearPending();
        _ = CopyAsync();
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        if (_tapGate.PointerPressed(e.Pointer.PointerId))
            _timer.Stop();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e) => ReleasePointer(e);

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e) => ReleasePointer(e);

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e) => ReleasePointer(e);

    private void OnPointerExited(object sender, PointerRoutedEventArgs e) => ReleasePointer(e);

    private void ReleasePointer(PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        _tapGate.PointerReleased(e.Pointer.PointerId);
        SchedulePreview();
    }

    private async Task CopyAsync()
    {
        try
        {
            await _copyAsync();
        }
        catch (Exception exception)
        {
            _onError(exception);
        }
    }

    private void OnTimerTick(DispatcherQueueTimer sender, object args) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_disposed) return;
        if (!_tapGate.TryTakePreview(NowMilliseconds()))
        {
            SchedulePreview();
            return;
        }

        ClearPending();
        try
        {
            await _previewAsync();
        }
        catch (Exception exception)
        {
            _onError(exception);
        }
    }, nameof(OnTimerTick));

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // When a parent container (such as MainView) is temporarily collapsed,
        // or an item is recycled in a virtualized ListView, Unloaded can fire.
        // We must stop any in-flight preview timer and clear pending tap state,
        // but DO NOT unsubscribe gesture handlers or mark as disposed so gestures
        // remain active when the element becomes visible again without relying
        // on a re-fired Loaded event.
        ClearPending();
    }

    public static void CancelPendingForPage() => _pendingController?.ClearPending();

    private void SchedulePreview()
    {
        if (_disposed)
            return;

        var delay = _tapGate.DelayUntilPreview(NowMilliseconds());
        if (delay is null)
        {
            _timer.Stop();
            return;
        }

        _timer.Stop();
        _timer.Interval = delay.Value;
        _timer.Start();
    }

    private void ClearPending()
    {
        _timer.Stop();
        _tapGate.Cancel();
        if (ReferenceEquals(_pendingController, this))
            _pendingController = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _attachedMap.Remove(_element);
        ClearPending();
        _timer.Tick -= OnTimerTick;
        _element.Tapped -= OnTapped;
        _element.DoubleTapped -= OnDoubleTapped;
        _element.PointerPressed -= OnPointerPressed;
        _element.PointerReleased -= OnPointerReleased;
        _element.PointerCanceled -= OnPointerCanceled;
        _element.PointerCaptureLost -= OnPointerCaptureLost;
        _element.PointerExited -= OnPointerExited;
        _element.Unloaded -= OnUnloaded;
    }

    private static long NowMilliseconds() => Environment.TickCount64;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
}

/// <summary>Shared preview and clipboard actions for image attachment gestures.</summary>
internal static class AttachmentImageActions
{
    public static async Task PreviewAsync(XamlRoot xamlRoot, string fileName, string? filePath, byte[]? imageBytes)
    {
        var bitmap = new BitmapImage();
        if (imageBytes is not null)
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(imageBytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("找不到这张灵感附图。", fileName);
            var file = await StorageFile.GetFileFromPathAsync(filePath);
            using var stream = await file.OpenReadAsync();
            await bitmap.SetSourceAsync(stream);
        }

        var availableWidth = Math.Max(120, Math.Min(500, xamlRoot.Size.Width - 96));
        var availableHeight = Math.Max(120, Math.Min(650, xamlRoot.Size.Height - 160));
        var scale = Math.Min(availableWidth / Math.Max(1, bitmap.PixelWidth),
            availableHeight / Math.Max(1, bitmap.PixelHeight));
        var dialog = new ContentDialog
        {
            Title = fileName,
            Content = new ScrollViewer
            {
                Content = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    Width = bitmap.PixelWidth * scale,
                    Height = bitmap.PixelHeight * scale,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                },
                MaxWidth = availableWidth,
                MaxHeight = availableHeight,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot
        };
        await GatewayDialog.ShowAsync(dialog);
    }

    public static async Task CopyAsync(string fileName, string? filePath, byte[]? imageBytes)
    {
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        if (imageBytes is not null)
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(imageBytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
            Clipboard.Flush();
            return;
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("找不到这张灵感附图。", fileName);
        var file = await StorageFile.GetFileFromPathAsync(filePath);
        package.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }
}

/// <summary>Small in-window feedback surface for completed or failed image copies.</summary>
internal sealed class ImageCopyToastController : IDisposable
{
    private readonly Border _border;
    private readonly TextBlock _text;
    private readonly DispatcherQueueTimer _timer;

    public ImageCopyToastController(Border border, TextBlock text, DispatcherQueue dispatcherQueue)
    {
        _border = border;
        _text = text;
        _timer = dispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(2.4);
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() => {Hide();
        }, "AttachmentImageInteraction.timer.322");
    }

    public void ShowSuccess(string message = "图片已复制到剪贴板。")
    {
        _text.Text = message;
        _border.Visibility = Visibility.Visible;
        _timer.Stop();
        _timer.Start();
    }

    public void ShowFailure(string message)
    {
        _text.Text = message;
        _border.Visibility = Visibility.Visible;
        _timer.Stop();
        _timer.Start();
    }

    public void Hide()
    {
        _timer.Stop();
        _border.Visibility = Visibility.Collapsed;
    }

    public void Dispose() => Hide();
}
