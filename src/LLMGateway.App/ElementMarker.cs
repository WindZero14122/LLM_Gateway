using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace LLMGateway.App;

/// <summary>One local, read-only element picker per app window. No global keyboard hook.</summary>
internal sealed class ElementMarker
{
    private static readonly ConditionalWeakTable<XamlRoot, ElementMarker> Markers = new();
    internal const VirtualKey TriggerKey = VirtualKey.Z;
    internal const VirtualKeyModifiers TriggerModifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;

    private readonly Window _window;
    private readonly FrameworkElement _root;
    private readonly ElementMarkerSettings _settings;
    private readonly ElementMarkerSessionState _session = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private XamlRoot? _xamlRoot;
    private Popup? _overlay;
    private Canvas? _overlayCanvas;
    private Border? _outline;
    private TextBlock? _hint;
    private UIElement? _targetScope;
    private uint? _pressedPointerId;

    private ElementMarker(Window window, FrameworkElement root, ElementMarkerSettings settings)
    {
        _window = window;
        _root = root;
        _settings = settings;
        _settings.Changed += SettingsChanged;
        _timer = window.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(40);
        _timer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(UpdatePreview, "ElementMarker.Preview", _ => Stop());
        var rootKeys = AddKeys(root);
        if (root.XamlRoot is not null) RegisterRoot();
        else root.Loaded += RootLoaded;
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Stop();
        };
        window.Closed += (_, _) =>
        {
            _settings.Changed -= SettingsChanged;
            rootKeys.Dispose();
            Stop();
            root.Loaded -= RootLoaded;
            if (_xamlRoot is not null) Markers.Remove(_xamlRoot);
        };
    }

    internal static ElementMarker? Attach(Window window, ElementMarkerSettings settings)
    {
        if (window.Content is not FrameworkElement root) return null;
        GatewayDialog.AttachElementMarker = AttachDialog;
        return new ElementMarker(window, root, settings);
    }

    // Both windows are created on the app UI thread; this also clears an overlay
    // whose current marking scope is an already-open ContentDialog.
    private void SettingsChanged()
    {
        if (!_settings.IsEnabled)
            UiAsyncEventGuard.RunSafe(Stop, "ElementMarker.Disable");
    }

    private void RootLoaded(object sender, RoutedEventArgs args)
    {
        _root.Loaded -= RootLoaded;
        RegisterRoot();
    }

    private void RegisterRoot()
    {
        _xamlRoot = _root.XamlRoot;
        if (_xamlRoot is not null)
        {
            Markers.Remove(_xamlRoot);
            Markers.Add(_xamlRoot, this);
        }
    }

    private static IDisposable? AttachDialog(ContentDialog dialog, XamlRoot? root)
    {
        if (root is null || !Markers.TryGetValue(root, out var marker)) return null;
        marker.Stop();
        return marker.AddKeys(dialog);
    }

    private IDisposable AddKeys(UIElement scope)
    {
        var mark = new KeyboardAccelerator { Key = TriggerKey, Modifiers = TriggerModifiers };
        mark.Invoked += (_, args) =>
        {
            if (!args.Handled) args.Handled = InvokeMarkShortcut(scope);
        };
        var cancel = new KeyboardAccelerator { Key = VirtualKey.Escape };
        cancel.Invoked += (_, args) =>
        {
            if (!IsMarking) return;
            args.Handled = true;
            Cancel();
        };
        // Keep shortcuts functional without WinUI's hover-generated key badge.
        var priorPlacement = scope.ReadLocalValue(UIElement.KeyboardAcceleratorPlacementModeProperty);
        scope.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        scope.KeyboardAccelerators.Add(mark);
        scope.KeyboardAccelerators.Add(cancel);
        return new Subscription(() =>
        {
            scope.KeyboardAccelerators.Remove(mark);
            if (priorPlacement == DependencyProperty.UnsetValue)
                scope.ClearValue(UIElement.KeyboardAcceleratorPlacementModeProperty);
            else
                scope.SetValue(UIElement.KeyboardAcceleratorPlacementModeProperty, priorPlacement);
            scope.KeyboardAccelerators.Remove(cancel);
            if (ReferenceEquals(_targetScope, scope)) Stop();
        });
    }

    internal bool IsMarking => _overlay?.IsOpen == true && _session.IsActive;

    internal bool InvokeMarkShortcut(UIElement scope)
    {
        var decision = _session.OnLaunchShortcut(_settings.IsEnabled);
        if (!decision.Handled) return false;
        if (decision.Started)
            UiAsyncEventGuard.RunSafe(() => Start(scope), "ElementMarker.Start", _ => Stop());
        else if (_targetScope is not null)
            _targetScope = scope;
        return true;
    }

    internal bool Cancel()
    {
        var cancelled = _session.OnEscape();
        Stop();
        return cancelled;
    }

    internal bool TryPickPoint(Point pointer, Action<string>? clipboardWriter = null)
        => HandleClickAt(pointer, clipboardWriter);

    private void Start(UIElement scope)
    {
        if (_xamlRoot is null)
        {
            _session.Cancel();
            return;
        }

        _targetScope = scope;
        _pressedPointerId = null;
        var canvas = new Canvas
        {
            IsHitTestVisible = true,
            Width = _xamlRoot.Size.Width,
            Height = _xamlRoot.Size.Height,
            // Transparent brush keeps the overlay hit-testable so clicks never pass through to underlying controls.
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        var accent = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 200, 255));
        _outline = new Border
        {
            IsHitTestVisible = false,
            BorderThickness = new Thickness(2),
            BorderBrush = accent,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(28, 76, 200, 255)),
            Visibility = Visibility.Collapsed
        };
        var hint = new TextBlock
        {
            Text = ElementMarkerInteraction.Instructions,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            TextWrapping = TextWrapping.Wrap
        };
        _hint = hint;
        var badge = new Border
        {
            IsHitTestVisible = false,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 22, 22, 22)),
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(4),
            MaxWidth = Math.Max(80, _xamlRoot.Size.Width - 24),
            Child = hint
        };
        Canvas.SetLeft(badge, 12);
        Canvas.SetTop(badge, 48);
        canvas.Children.Add(_outline);
        canvas.Children.Add(badge);

        canvas.PointerMoved += OverlayCanvas_PointerMoved;
        canvas.PointerPressed += OverlayCanvas_PointerPressed;
        canvas.PointerReleased += OverlayCanvas_PointerReleased;
        canvas.PointerCanceled += OverlayCanvas_PointerCanceled;
        canvas.PointerCaptureLost += OverlayCanvas_PointerCaptureLost;
        canvas.RightTapped += OverlayCanvas_RightTapped;

        _overlayCanvas = canvas;
        // An in-tree overlay renders below native popup windows and cannot intercept their clicks.
        var hasWindowedPopup = VisualTreeHelper.GetOpenPopupsForXamlRoot(_xamlRoot)
            .Any(popup => popup.IsOpen && !popup.IsConstrainedToRootBounds);
        _overlay = new Popup
        {
            XamlRoot = _xamlRoot,
            ShouldConstrainToRootBounds = !hasWindowedPopup,
            IsHitTestVisible = true,
            Child = canvas
        };
        _overlay.IsOpen = true;
        _timer.Start();
        UpdatePreview();
    }

    private void OverlayCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (!IsMarking) return;
            UpdatePreview(e.GetCurrentPoint(null).Position);
        }, "ElementMarker.PointerMoved", _ => Stop());

    private void OverlayCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (!IsMarking || sender is not Canvas canvas) return;
            e.Handled = true;
            var point = e.GetCurrentPoint(canvas);
            var properties = point.Properties;
            if (properties.IsRightButtonPressed || properties.IsMiddleButtonPressed)
                return;

            _pressedPointerId = e.Pointer.PointerId;
            if (!canvas.CapturePointer(e.Pointer))
            {
                _pressedPointerId = null;
                HandleClickAt(e.GetCurrentPoint(null).Position);
            }
        }, "ElementMarker.PointerPressed", _ => Stop());

    private void OverlayCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (!IsMarking || sender is not Canvas canvas) return;
            e.Handled = true;
            var wasPressed = _pressedPointerId == e.Pointer.PointerId;
            _pressedPointerId = null;
            canvas.ReleasePointerCapture(e.Pointer);
            if (wasPressed)
                HandleClickAt(e.GetCurrentPoint(null).Position);
        }, "ElementMarker.PointerReleased", _ => Stop());

    private void OverlayCanvas_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedPointerId == e.Pointer.PointerId)
            _pressedPointerId = null;
        e.Handled = true;
    }

    private void OverlayCanvas_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedPointerId == e.Pointer.PointerId)
            _pressedPointerId = null;
    }

    private static void OverlayCanvas_RightTapped(object sender, RightTappedRoutedEventArgs e)
        => e.Handled = true;

    private bool HandleClickAt(Point pointer, Action<string>? clipboardWriter = null)
    {
        if (!IsMarking || _xamlRoot is null) return false;
        var hasTarget = TryFindTarget(pointer, out var hit, out var origin);
        var outcome = _session.OnPrimaryClick(hasTarget, () =>
        {
            var b = hit.Bounds;
            var json = ElementMarkerCoordinates.ToClipboardJson(
                hit.Element.GetType().Name,
                b.X, b.Y, b.Width, b.Height,
                _xamlRoot.RasterizationScale, origin.X, origin.Y);
            return TryWriteClipboard(json, clipboardWriter);
        });

        switch (outcome)
        {
            case ElementMarkerClickOutcome.CopiedAndExited:
                Stop();
                return true;
            case ElementMarkerClickOutcome.NoTarget:
                if (_hint is not null) _hint.Text = ElementMarkerInteraction.NoTargetHint;
                return false;
            case ElementMarkerClickOutcome.CopyFailed:
                if (_hint is not null) _hint.Text = ElementMarkerInteraction.CopyFailedHint;
                return false;
            default:
                return false;
        }
    }

    private static bool TryWriteClipboard(string json, Action<string>? clipboardWriter)
    {
        var succeeded = false;
        UiAsyncEventGuard.RunSafe(() =>
        {
            if (clipboardWriter is not null)
            {
                clipboardWriter(json);
                succeeded = true;
                return;
            }

            var package = new DataPackage();
            package.SetText(json);
            Clipboard.SetContent(package);
            succeeded = true;
        }, "ElementMarker.Clipboard");
        return succeeded;
    }

    private void UpdatePreview()
    {
        if (!TryGetCursorPointer(out var pointer, out _))
        {
            if (_outline is not null) _outline.Visibility = Visibility.Collapsed;
            return;
        }

        UpdatePreview(pointer);
    }

    private void UpdatePreview(Point pointer)
    {
        if (_outline is null || _xamlRoot is null) return;
        if (_overlay?.Child is Canvas canvas)
        {
            canvas.Width = _xamlRoot.Size.Width;
            canvas.Height = _xamlRoot.Size.Height;
        }
        if (!TryFindTarget(pointer, out var hit, out _))
        {
            _outline.Visibility = Visibility.Collapsed;
            return;
        }
        _outline.Width = hit.Bounds.Width;
        _outline.Height = hit.Bounds.Height;
        Canvas.SetLeft(_outline, hit.Bounds.X);
        Canvas.SetTop(_outline, hit.Bounds.Y);
        _outline.Visibility = Visibility.Visible;
    }

    private bool TryGetCursorPointer(out Point pointer, out NativePoint origin)
    {
        pointer = default;
        origin = default;
        if (_xamlRoot is not { RasterizationScale: > 0 } root || !GetCursorPos(out var screen))
            return false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        if (!ClientToScreen(hwnd, ref origin)) return false;
        pointer = new Point(
            (screen.X - (double)origin.X) / root.RasterizationScale,
            (screen.Y - (double)origin.Y) / root.RasterizationScale);
        return true;
    }

    private bool TryFindTarget(Point pointer, out (FrameworkElement Element, Rect Bounds) hit, out NativePoint origin)
    {
        hit = default;
        origin = default;
        if (_xamlRoot is not { RasterizationScale: > 0 } root || _targetScope is null)
            return false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        if (!ClientToScreen(hwnd, ref origin)) return false;
        if (pointer.X < 0 || pointer.Y < 0 || pointer.X >= root.Size.Width || pointer.Y >= root.Size.Height)
            return false;

        var scope = _targetScope;
        // Main-window accelerators can still bubble from a modal in some templates.
        // When a native popup owns the point, inspect its child before the main tree.
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Reverse())
        {
            if (ReferenceEquals(popup, _overlay) || popup.Child is not UIElement child) continue;
            if (TryHit(pointer, child, out hit))
                return true;
        }
        return TryHit(pointer, scope, out hit);
    }

    internal static bool TryHit(Point pointer, UIElement scope, out (FrameworkElement Element, Rect Bounds) hit)
    {
        hit = default;
        foreach (var visual in VisualTreeHelper.FindElementsInHostCoordinates(pointer, scope))
        {
            if (visual is not FrameworkElement element || ReferenceEquals(element, scope)) continue;
            // Decorator glyphs and template parts of a clickable control should resolve to the control.
            for (DependencyObject? current = element; current is not null && !ReferenceEquals(current, scope);
                 current = VisualTreeHelper.GetParent(current))
            {
                if (current is ButtonBase or ToggleSwitch or TextBox or PasswordBox or ComboBox or Slider or Expander)
                {
                    element = (FrameworkElement)current;
                    break;
                }
            }
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
            var bounds = element.TransformToVisual(null).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            if (bounds.Width > 0 && bounds.Height > 0 &&
                pointer.X >= bounds.Left && pointer.X <= bounds.Right && pointer.Y >= bounds.Top && pointer.Y <= bounds.Bottom)
            {
                hit = (element, bounds);
                return true;
            }
        }
        return false;
    }

    private void Stop()
    {
        _session.Cancel();
        _pressedPointerId = null;
        _timer.Stop();
        if (_overlayCanvas is not null)
        {
            _overlayCanvas.PointerMoved -= OverlayCanvas_PointerMoved;
            _overlayCanvas.PointerPressed -= OverlayCanvas_PointerPressed;
            _overlayCanvas.PointerReleased -= OverlayCanvas_PointerReleased;
            _overlayCanvas.PointerCanceled -= OverlayCanvas_PointerCanceled;
            _overlayCanvas.PointerCaptureLost -= OverlayCanvas_PointerCaptureLost;
            _overlayCanvas.RightTapped -= OverlayCanvas_RightTapped;
            _overlayCanvas = null;
        }
        if (_overlay is not null) _overlay.IsOpen = false;
        _overlay = null;
        _outline = null;
        _hint = null;
        _targetScope = null;
    }

    private sealed class Subscription(Action detach) : IDisposable
    {
        public void Dispose() => detach();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
}
