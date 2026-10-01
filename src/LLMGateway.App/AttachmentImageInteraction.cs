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
        _timer = dispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(300, GetDoubleClickTime() + 50));
        _timer.IsRepeating = false;
        _timer.Tick += OnTimerTick;
        _element.Tapped += OnTapped;
        _element.DoubleTapped += OnDoubleTapped;
        _element.Unloaded += OnUnloaded;
    }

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
        return new AttachmentGestureController(element, dispatcherQueue, previewAsync, copyAsync, onError);
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_disposed) return;
        _pendingController?.CancelPending();
        _pendingController = this;
        _timer.Stop();
        _timer.Start();
    }

    private async void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        _pendingController?.CancelPending();
        if (_disposed) return;
        try
        {
            await _copyAsync();
        }
        catch (Exception exception)
        {
            _onError(exception);
        }
    }

    private async void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        CancelPending();
        if (_disposed) return;
        try
        {
            await _previewAsync();
        }
        catch (Exception exception)
        {
            _onError(exception);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Dispose();

    public static void CancelPendingForPage() => _pendingController?.CancelPending();

    private void CancelPending()
    {
        _timer.Stop();
        if (ReferenceEquals(_pendingController, this))
            _pendingController = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPending();
        _timer.Tick -= OnTimerTick;
        _element.Tapped -= OnTapped;
        _element.DoubleTapped -= OnDoubleTapped;
        _element.Unloaded -= OnUnloaded;
    }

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
        await dialog.ShowAsync();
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
        _timer.Tick += (_, _) => Hide();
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
