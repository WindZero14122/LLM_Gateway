using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace LLMGateway.App;

public sealed partial class SidebarBrowserPage
{
    private DispatcherQueueTimer? _toolbarBlurTimer;
    private bool _toolbarBlurAllowed;
    private bool _toolbarBlurAppearanceKnown;
    private bool _toolbarBlurLight;
    private bool _toolbarBlurBusy;
    private int _toolbarBlurRevision;

    private void InitializeToolbarBlur()
    {
        _toolbarBlurTimer = DispatcherQueue.CreateTimer();
        _toolbarBlurTimer.Interval = TimeSpan.FromMilliseconds(750);
        _toolbarBlurTimer.Tick += (_, _) => QueueToolbarBlur();
        ToolbarPopup.Opened += (_, _) => StartToolbarBlur();
        ToolbarPopup.Closed += (_, _) => StopToolbarBlur();
    }

    private void ApplyToolbarBackdrop(bool isLight, bool highContrast, bool transparency)
    {
        if (_closed) return;
        _toolbarBlurAppearanceKnown = true;
        _toolbarBlurAllowed = !highContrast && transparency;
        _toolbarBlurLight = isLight;
        TopBarOverlay.Background = new SolidColorBrush(highContrast
            ? new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Background)
            : isLight
                ? Color.FromArgb(_toolbarBlurAllowed ? (byte)172 : (byte)255, 248, 251, 255)
                : Color.FromArgb(_toolbarBlurAllowed ? (byte)168 : (byte)255, 23, 29, 42));
        StopToolbarBlur();
        StartToolbarBlur();
    }

    private void StartToolbarBlur()
    {
        if (!_toolbarBlurAllowed || !ToolbarPopup.IsOpen || _closed) return;
        _toolbarBlurTimer?.Start();
        QueueToolbarBlur();
    }

    private void StopToolbarBlur()
    {
        _toolbarBlurTimer?.Stop();
        ClearToolbarBlur();
    }

    private void ClearToolbarBlur()
    {
        ++_toolbarBlurRevision;
        ToolbarBlurLayer.Background = null;
        ToolbarBlurLayer.Visibility = Visibility.Collapsed;
    }

    private async Task WaitForToolbarBlurAsync(long generation)
    {
        // Allow WebView2 to produce the first frame without letting a stalled page block the toolbar.
        var deadline = Environment.TickCount64 + 300;
        while (!_closed && generation == _toolbarAnimationGeneration && ToolbarPopup.IsOpen &&
               (!_toolbarBlurAppearanceKnown || _toolbarBlurAllowed) &&
               ToolbarBlurLayer.Visibility != Visibility.Visible &&
               Environment.TickCount64 < deadline)
        {
            QueueToolbarBlur();
            await Task.Delay(16);
        }
    }

    private void QueueToolbarBlur() => _ = RefreshToolbarBlurAsync();

    private async Task RefreshToolbarBlurAsync()
    {
        if (_toolbarBlurBusy || !_toolbarBlurAllowed || _closed || !_isPaneActive || !ToolbarPopup.IsOpen ||
            TopBarOverlay.ActualWidth < 1 || TopBarOverlay.ActualHeight < 1) return;

        _toolbarBlurBusy = true;
        var revision = _toolbarBlurRevision;
        var light = _toolbarBlurLight;
        try
        {
            using var frame = new InMemoryRandomAccessStream();
            var id = _tabs.ActiveTabId;
            var hasPage = QuickStartOverlay.Visibility != Visibility.Visible;
            double sourceWidth, sourceHeight, sourceX = 0, sourceY = 0;
            int width, height;
            byte[] pixels;
            if (hasPage)
            {
                if (id is null || _loadingTabs.Contains(id) || !_webViews.TryGetValue(id, out var view) ||
                    view.CoreWebView2 is not { } core || view.ActualWidth < 1 || view.ActualHeight < 1) return;
                sourceWidth = view.ActualWidth;
                sourceHeight = view.ActualHeight;
                var origin = view.TransformToVisual(BrowserLayer).TransformPoint(new Point(0, 0));
                sourceX = origin.X;
                sourceY = origin.Y;
                // Only the embedded page is sampled. Never use desktop pixels, write images to disk,
                // inject scripts, or capture anything after the toolbar closes.
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, frame);
                if (frame.Size == 0 || revision != _toolbarBlurRevision) return;
                frame.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(frame);
                (width, height) = ToolbarGaussianBlur.DownsampleSize(decoder.PixelWidth, decoder.PixelHeight);
                var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    new BitmapTransform { ScaledWidth = (uint)width, ScaledHeight = (uint)height, InterpolationMode = BitmapInterpolationMode.Linear },
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                pixels = data.DetachPixelData();
            }
            else
            {
                sourceWidth = QuickStartOverlay.ActualWidth;
                sourceHeight = QuickStartOverlay.ActualHeight;
                if (sourceWidth < 1 || sourceHeight < 1) return;
                var bitmap = new RenderTargetBitmap();
                var size = ToolbarGaussianBlur.DownsampleSize((uint)Math.Ceiling(sourceWidth), (uint)Math.Ceiling(sourceHeight));
                await bitmap.RenderAsync(QuickStartOverlay, size.Width, size.Height);
                width = bitmap.PixelWidth;
                height = bitmap.PixelHeight;
                if (width == 0 || height == 0 || revision != _toolbarBlurRevision) return;
                pixels = (await bitmap.GetPixelsAsync()).ToArray();
            }

            if (revision != _toolbarBlurRevision || _closed || !ToolbarPopup.IsOpen || _tabs.ActiveTabId != id) return;
            var scaleX = width / sourceWidth;
            var scaleY = height / sourceHeight;
            var innerWidth = TopBarOverlay.ActualWidth - TopBarOverlay.BorderThickness.Left - TopBarOverlay.BorderThickness.Right;
            var innerHeight = TopBarOverlay.ActualHeight - TopBarOverlay.BorderThickness.Top - TopBarOverlay.BorderThickness.Bottom;
            var cropX = Math.Clamp((int)Math.Round((_toolbarInsets.Left + TopBarOverlay.BorderThickness.Left - sourceX) * scaleX), 0, width - 1);
            var cropY = Math.Clamp((int)Math.Round((TopBarOverlay.BorderThickness.Top - sourceY) * scaleY), 0, height - 1);
            var cropWidth = Math.Clamp((int)Math.Round(innerWidth * scaleX), 1, width - cropX);
            var cropHeight = Math.Clamp((int)Math.Round(innerHeight * scaleY), 1, height - cropY);
            var result = await Task.Run(() => ToolbarGaussianBlur.Apply(pixels, width, height, cropX, cropY,
                cropWidth, cropHeight, 12 * scaleX, 12 * scaleY, light));
            if (revision != _toolbarBlurRevision || _closed || !ToolbarPopup.IsOpen || !_isPaneActive || _tabs.ActiveTabId != id) return;

            var surface = new WriteableBitmap(cropWidth, cropHeight);
            using (var destination = surface.PixelBuffer.AsStream()) destination.Write(result);
            surface.Invalidate();
            ToolbarBlurLayer.Background = new ImageBrush { ImageSource = surface, Stretch = Stretch.Fill };
            ToolbarBlurLayer.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or
            InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            // WebView2 can suspend or navigate while producing the frame. A later tick retries,
            // and the toolbar remains usable with its translucent tint in the meantime.
        }
        finally
        {
            _toolbarBlurBusy = false;
        }
    }
}
