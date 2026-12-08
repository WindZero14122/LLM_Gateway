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
    private const string Instructions = "标记模式：悬停到控件，再按 Ctrl+Shift+M 复制坐标 · Esc 退出";

    internal static ElementMarkerController Controller => ElementMarkerController.Shared;
    internal static bool IsEnabled => Controller.IsEnabled;
    internal static void SetEnabled(bool enabled) => Controller.SetEnabled(enabled);

    private readonly Window _window;
    private readonly FrameworkElement _root;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private readonly ElementMarkerWindowRegistration _registration;
    private XamlRoot? _xamlRoot;
    private Popup? _overlay;
    private Border? _outline;
    private TextBlock? _hint;
    private UIElement? _targetScope;

    private ElementMarker(Window window, FrameworkElement root)
    {
        _window = window;
        _root = root;
        _timer = window.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(40);
        _timer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(UpdatePreview, "ElementMarker.Preview", _ => Stop());
        _registration = Controller.RegisterWindow(
            root,
            scope => AddKeys((UIElement)scope),
            Stop,
            scope =>
            {
                if (ReferenceEquals(_targetScope, scope)) Stop();
            },
            DispatchToUi);
        if (root.XamlRoot is not null) RegisterRoot();
        else root.Loaded += RootLoaded;
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Stop();
        };
        window.Closed += (_, _) =>
        {
            _registration.Dispose();
            root.Loaded -= RootLoaded;
            if (_xamlRoot is not null) Markers.Remove(_xamlRoot);
        };
    }

    internal static void Attach(Window window)
    {
        if (window.Content is FrameworkElement root)
        {
            _ = new ElementMarker(window, root);
            GatewayDialog.AttachElementMarker = AttachDialog;
        }
    }

    private void DispatchToUi(Action action)
    {
        if (_window.DispatcherQueue.HasThreadAccess)
        {
            action();
            return;
        }

        _window.DispatcherQueue.TryEnqueue(() => UiAsyncEventGuard.RunSafe(action, "ElementMarker.SyncEnabled", _ => Stop()));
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
        return marker._registration.AttachDialog(dialog);
    }

    private IDisposable AddKeys(UIElement scope)
    {
        var mark = new KeyboardAccelerator { Key = VirtualKey.M, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };
        mark.Invoked += (_, args) =>
        {
            if (args.Handled) return;
            if (!_registration.CanStartOrCapture())
            {
                Stop();
                return;
            }

            args.Handled = true;
            UiAsyncEventGuard.RunSafe(() => Toggle(scope), "ElementMarker.Toggle", _ => Stop());
        };
        var cancel = new KeyboardAccelerator { Key = VirtualKey.Escape };
        cancel.Invoked += (_, args) =>
        {
            if (_overlay is null) return;
            args.Handled = true;
            Stop();
        };
        scope.KeyboardAccelerators.Add(mark);
        scope.KeyboardAccelerators.Add(cancel);
        return new Subscription(() =>
        {
            mark.IsEnabled = false;
            cancel.IsEnabled = false;
            scope.KeyboardAccelerators.Remove(mark);
            scope.KeyboardAccelerators.Remove(cancel);
        });
    }

    private void Toggle(UIElement scope)
    {
        if (!_registration.CanStartOrCapture())
        {
            Stop();
            return;
        }

        if (_overlay is not null)
        {
            if (!TryFindTarget(out var hit, out var origin))
            {
                if (_hint is not null) _hint.Text = "把鼠标移到要标记的控件上，再按 Ctrl+Shift+M";
                return;
            }

            var package = new DataPackage();
            var b = hit.Bounds;
            package.SetText(ElementMarkerCoordinates.ToClipboardJson(hit.Element.GetType().Name,
                b.X, b.Y, b.Width, b.Height, _xamlRoot!.RasterizationScale, origin.X, origin.Y));
            Clipboard.SetContent(package);
            Stop();
            return;
        }

        if (_xamlRoot is null) return;
        _targetScope = scope;
        var canvas = new Canvas { IsHitTestVisible = false, Width = _xamlRoot.Size.Width, Height = _xamlRoot.Size.Height };
        var accent = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 200, 255));
        _outline = new Border
        {
            BorderThickness = new Thickness(2),
            BorderBrush = accent,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(28, 76, 200, 255)),
            Visibility = Visibility.Collapsed
        };
        var hint = new TextBlock { Text = Instructions, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), TextWrapping = TextWrapping.Wrap };
        _hint = hint;
        var badge = new Border
        {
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
        _overlay = new Popup { XamlRoot = _xamlRoot, IsHitTestVisible = false, Child = canvas };
        _overlay.IsOpen = true;
        _timer.Start();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (!_registration.CanStartOrCapture())
        {
            Stop();
            return;
        }

        if (_outline is null || _xamlRoot is null) return;
        if (_overlay?.Child is Canvas canvas)
        {
            canvas.Width = _xamlRoot.Size.Width;
            canvas.Height = _xamlRoot.Size.Height;
        }
        if (!TryFindTarget(out var hit, out _))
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

    private bool TryFindTarget(out (FrameworkElement Element, Rect Bounds) hit, out NativePoint origin)
    {
        hit = default;
        origin = default;
        if (_xamlRoot is not { RasterizationScale: > 0 } root || _targetScope is null ||
            !GetCursorPos(out var screen))
            return false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        if (!ClientToScreen(hwnd, ref origin)) return false;
        var pointer = new Point((screen.X - (double)origin.X) / root.RasterizationScale,
            (screen.Y - (double)origin.Y) / root.RasterizationScale);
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
        _timer.Stop();
        if (_overlay is not null) _overlay.IsOpen = false;
        _overlay = null;
        _outline = null;
        _hint = null;
        _targetScope = null;
    }

    private sealed class Subscription(Action detach) : IDisposable
    {
        private Action? _detach = detach;
        public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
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
