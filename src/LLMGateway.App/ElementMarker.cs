using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace LLMGateway.App;

/// <summary>One local, read-only element picker per app window. No global keyboard hook.</summary>
internal sealed class ElementMarker
{
    private static readonly ConditionalWeakTable<XamlRoot, ElementMarker> Markers = new();
    internal const VirtualKey TriggerKey = VirtualKey.Z;
    internal const VirtualKeyModifiers TriggerModifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;
    private const long DialogCloseSuppressionMilliseconds = 350;

    private readonly Window _window;
    private readonly FrameworkElement _root;
    private readonly ElementMarkerSettings _settings;
    private readonly Func<(string? MaterialStyle, string? BackgroundMode)>? _appearanceProvider;
    private readonly Func<FrameworkElement?>? _floatingSurfaceProvider;
    private readonly ElementMarkerSessionState _session = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private readonly List<ContentDialog> _activeDialogs = new();
    private readonly List<Action> _temporaryPopupKeyDetachers = new();
    private XamlRoot? _xamlRoot;
    private Popup? _overlay;
    private Canvas? _overlayCanvas;
    private Border? _outline;
    private TextBlock? _hint;
    private TextBlock? _targetHint;
    private Border? _hintBadge;
    private int _hintCorner;
    private UIElement? _targetScope;
    private readonly List<PressedTargetSnapshot> _selectionPath = new(8);
    private int _selectionIndex;
    private uint? _pressedPointerId;
    private PressedTargetSnapshot? _pressedTarget;
    private long _suppressDialogCloseUntilTicks;
    private bool _isMarkingState;

    private readonly record struct PressedTargetSnapshot(
        FrameworkElement Element,
        FrameworkElement HitElement,
        Rect Bounds,
        NativePoint Origin,
        bool IsFromPopup);

    internal event Action<bool>? ActiveChanged;

    private ElementMarker(Window window, FrameworkElement root, ElementMarkerSettings settings,
        Func<(string? MaterialStyle, string? BackgroundMode)>? appearanceProvider,
        Func<FrameworkElement?>? floatingSurfaceProvider)
    {
        _window = window;
        _root = root;
        _settings = settings;
        _appearanceProvider = appearanceProvider;
        _floatingSurfaceProvider = floatingSurfaceProvider;
        _settings.Changed += SettingsChanged;
        _timer = window.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(40);
        _timer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(UpdatePreview, "ElementMarker.Preview", _ => Stop());
        var rootKeys = AddKeys(root, isDialog: false);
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

    internal static ElementMarker? Attach(Window window, ElementMarkerSettings settings,
        Func<(string? MaterialStyle, string? BackgroundMode)>? appearanceProvider = null,
        Func<FrameworkElement?>? floatingSurfaceProvider = null)
    {
        if (window.Content is not FrameworkElement root) return null;
        GatewayDialog.AttachElementMarker = AttachDialog;
        return new ElementMarker(window, root, settings, appearanceProvider, floatingSurfaceProvider);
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
        marker._activeDialogs.Add(dialog);
        var keySubscription = marker.AddKeys(dialog, isDialog: true);
        TypedEventHandler<ContentDialog, ContentDialogClosingEventArgs> closingHandler = (_, args) =>
        {
            if (marker.IsMarking || Environment.TickCount64 <= marker._suppressDialogCloseUntilTicks)
                args.Cancel = true;
        };
        dialog.Closing += closingHandler;

        var comboDetachers = new List<Action>();
        var dialogScopedPopupDetachers = new List<Action>();

        void ClearDialogScopedPopups()
        {
            foreach (var detach in dialogScopedPopupDetachers)
                detach();
            dialogScopedPopupDetachers.Clear();
        }

        void RefreshDialogScopedPopups()
        {
            ClearDialogScopedPopups();
            if (marker._xamlRoot is null) return;
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(marker._xamlRoot))
            {
                if (ReferenceEquals(popup, marker._overlay) || !popup.IsOpen || popup.Child is not UIElement popupChild)
                    continue;
                if (ReferenceEquals(popupChild, dialog))
                    continue;

                var child = popupChild;
                KeyEventHandler handler = (_, args) =>
                {
                    if (marker.TryHandlePreviewKeyDown(args.Key, dialog))
                        args.Handled = true;
                };
                child.AddHandler(UIElement.PreviewKeyDownEvent, handler, handledEventsToo: true);
                dialogScopedPopupDetachers.Add(() => child.RemoveHandler(UIElement.PreviewKeyDownEvent, handler));
            }
        }

        void HookComboBoxes()
        {
            foreach (var detach in comboDetachers)
                detach();
            comboDetachers.Clear();
            foreach (var combo in FindComboBoxDescendants(dialog))
            {
                var c = combo;
                EventHandler<object> opened = (_, _) =>
                    marker._window.DispatcherQueue.TryEnqueue(RefreshDialogScopedPopups);
                EventHandler<object> closed = (_, _) => ClearDialogScopedPopups();
                c.DropDownOpened += opened;
                c.DropDownClosed += closed;
                comboDetachers.Add(() =>
                {
                    c.DropDownOpened -= opened;
                    c.DropDownClosed -= closed;
                });
            }
        }

        TypedEventHandler<ContentDialog, ContentDialogOpenedEventArgs> openedHandler = (_, _) => HookComboBoxes();
        dialog.Opened += openedHandler;
        HookComboBoxes();

        return new Subscription(() =>
        {
            dialog.Opened -= openedHandler;
            foreach (var detach in comboDetachers)
                detach();
            comboDetachers.Clear();
            ClearDialogScopedPopups();
            dialog.Closing -= closingHandler;
            marker._activeDialogs.Remove(dialog);
            keySubscription.Dispose();
        });
    }

    private static IEnumerable<ComboBox> FindComboBoxDescendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ComboBox combo)
                yield return combo;
            foreach (var nested in FindComboBoxDescendants(child))
                yield return nested;
        }
    }

    private IDisposable AddKeys(UIElement scope, bool isDialog)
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

        // TextBox/NumberBox inside ContentDialog can consume Ctrl+Shift+Z (Redo) and Escape before accelerators run.
        KeyEventHandler previewKeyDown = (_, args) =>
        {
            if (TryHandlePreviewKeyDown(args.Key, scope))
                args.Handled = true;
        };
        scope.AddHandler(UIElement.PreviewKeyDownEvent, previewKeyDown, handledEventsToo: true);

        return new Subscription(() =>
        {
            scope.RemoveHandler(UIElement.PreviewKeyDownEvent, previewKeyDown);
            scope.KeyboardAccelerators.Remove(mark);
            if (priorPlacement == DependencyProperty.UnsetValue)
                scope.ClearValue(UIElement.KeyboardAcceleratorPlacementModeProperty);
            else
                scope.SetValue(UIElement.KeyboardAcceleratorPlacementModeProperty, priorPlacement);
            scope.KeyboardAccelerators.Remove(cancel);
            if (isDialog && ReferenceEquals(_targetScope, scope)) Stop();
            else if (!isDialog && ReferenceEquals(_targetScope, scope)) Stop();
        });
    }

    internal bool IsMarking => _isMarkingState && _session.IsActive;

    internal bool HandlePreviewKeyDownForTest(VirtualKey key, bool controlDown, bool shiftDown, bool altDown, UIElement? scope = null)
    {
        var effectiveScope = scope ?? (_activeDialogs.Count > 0 ? _activeDialogs[^1] : _root);
        if (key == VirtualKey.Escape && IsMarking)
        {
            _suppressDialogCloseUntilTicks = Environment.TickCount64 + DialogCloseSuppressionMilliseconds;
            Cancel();
            return true;
        }

        if (ElementMarkerInteraction.IsLaunchShortcut((int)key, controlDown, shiftDown, altDown))
            return InvokeMarkShortcut(effectiveScope);

        return false;
    }

    private bool TryHandlePreviewKeyDown(VirtualKey key, UIElement scope)
    {
        if (key == VirtualKey.Escape && IsMarking)
        {
            _suppressDialogCloseUntilTicks = Environment.TickCount64 + DialogCloseSuppressionMilliseconds;
            Cancel();
            return true;
        }

        var controlDown = IsKeyDown(VirtualKey.Control);
        var shiftDown = IsKeyDown(VirtualKey.Shift);
        var altDown = IsKeyDown((VirtualKey)0x12 /* VK_MENU / Alt */);
        if (ElementMarkerInteraction.IsLaunchShortcut((int)key, controlDown, shiftDown, altDown))
        {
            return InvokeMarkShortcut(scope);
        }

        return false;
    }

    private static bool IsKeyDown(VirtualKey key)
        => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    internal bool InvokeMarkShortcut(UIElement scope)
    {
        var effectiveScope = _activeDialogs.Count > 0 ? _activeDialogs[^1] : scope;
        var decision = _session.OnLaunchShortcut(_settings.IsEnabled);
        if (!decision.Handled) return false;
        if (decision.Started)
            UiAsyncEventGuard.RunSafe(() => Start(effectiveScope), "ElementMarker.Start", _ => Stop());
        else if (_targetScope is not null)
            _targetScope = effectiveScope;
        return true;
    }

    internal bool Cancel()
    {
        if (IsMarking)
            _suppressDialogCloseUntilTicks = Environment.TickCount64 + DialogCloseSuppressionMilliseconds;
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

        _targetScope = _activeDialogs.Count > 0 ? _activeDialogs[^1] : scope;
        _pressedPointerId = null;
        _pressedTarget = null;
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
        var targetHint = new TextBlock
        {
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 180, 220, 255)),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3
        };
        _targetHint = targetHint;
        var badge = new Border
        {
            IsHitTestVisible = false,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 22, 22, 22)),
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(4),
            Child = new StackPanel { Spacing = 4, Children = { hint, targetHint } }
        };
        _hintBadge = badge;
        _hintCorner = 0;
        canvas.Children.Add(_outline);
        canvas.Children.Add(badge);

        canvas.PointerMoved += OverlayCanvas_PointerMoved;
        canvas.PointerWheelChanged += OverlayCanvas_PointerWheelChanged;
        canvas.PointerPressed += OverlayCanvas_PointerPressed;
        canvas.PointerReleased += OverlayCanvas_PointerReleased;
        canvas.PointerCanceled += OverlayCanvas_PointerCanceled;
        canvas.PointerCaptureLost += OverlayCanvas_PointerCaptureLost;
        canvas.RightTapped += OverlayCanvas_RightTapped;

        _overlayCanvas = canvas;

        // Attach temporary PreviewKeyDown interceptors to any already-open non-overlay popups (e.g., ComboBox dropdowns)
        // so Escape and Ctrl+Shift+Z keep working without stealing focus and triggering light-dismiss.
        AttachOpenPopupKeyInterceptors();

        // An in-tree overlay renders below native popup windows and cannot intercept their clicks.
        var hasWindowedPopup = VisualTreeHelper.GetOpenPopupsForXamlRoot(_xamlRoot)
            .Any(popup => popup.IsOpen && !popup.IsConstrainedToRootBounds);
        _overlay = new Popup
        {
            XamlRoot = _xamlRoot,
            IsLightDismissEnabled = false,
            HorizontalOffset = 0,
            VerticalOffset = 0,
            ShouldConstrainToRootBounds = !hasWindowedPopup,
            IsHitTestVisible = true,
            Child = canvas
        };
        var wasMarking = _isMarkingState;
        _isMarkingState = true;
        if (!wasMarking)
            ActiveChanged?.Invoke(true);
        try
        {
            _overlay.IsOpen = true;
            _timer.Start();
            UpdatePreview();
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private void AttachOpenPopupKeyInterceptors()
    {
        DetachOpenPopupKeyInterceptors();
        if (_xamlRoot is null) return;

        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(_xamlRoot))
        {
            if (ReferenceEquals(popup, _overlay) || !popup.IsOpen || popup.Child is not UIElement popupChild)
                continue;

            var child = popupChild;
            KeyEventHandler handler = (_, args) =>
            {
                if (TryHandlePreviewKeyDown(args.Key, _targetScope ?? _root))
                    args.Handled = true;
            };
            child.AddHandler(UIElement.PreviewKeyDownEvent, handler, handledEventsToo: true);
            _temporaryPopupKeyDetachers.Add(() => child.RemoveHandler(UIElement.PreviewKeyDownEvent, handler));
        }
    }

    private void DetachOpenPopupKeyInterceptors()
    {
        foreach (var detach in _temporaryPopupKeyDetachers)
            detach();
        _temporaryPopupKeyDetachers.Clear();
    }

    private void OverlayCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (!IsMarking || sender is not Canvas canvas) return;
            UpdatePreview(ResolveHostPointer(canvas, e));
        }, "ElementMarker.PointerMoved", _ => Stop());

    private void OverlayCanvas_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (!IsMarking || sender is not Canvas canvas || _selectionPath.Count == 0) return;
            e.Handled = true;
            var delta = e.GetCurrentPoint(canvas).Properties.MouseWheelDelta;
            if (delta != 0) CycleSelection(delta > 0 ? 1 : -1);
        }, "ElementMarker.PointerWheelChanged", _ => Stop());

    internal bool CycleSelectionForTest(int wheelDelta)
        => wheelDelta != 0 && CycleSelection(wheelDelta > 0 ? 1 : -1);

    internal bool PrepareSelectionForTest(Point pointer)
    {
        if (!TryFindTargetWithSource(pointer, out var hit, out var origin, out var isFromPopup)) return false;
        BuildSelectionPath(hit.Element, hit.HitElement, pointer, origin, isFromPopup);
        RenderSelectedTarget();
        return _selectionPath.Count > 0;
    }

    private bool CycleSelection(int direction)
    {
        if (_selectionPath.Count == 0) return false;
        var next = Math.Clamp(_selectionIndex + direction, 0, _selectionPath.Count - 1);
        if (next == _selectionIndex) return false;
        _selectionIndex = next;
        RenderSelectedTarget();
        return true;
    }

    private void OverlayCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (!IsMarking || sender is not Canvas canvas) return;
            e.Handled = true;
            var point = e.GetCurrentPoint(canvas);
            var properties = point.Properties;
            if (properties.IsRightButtonPressed || properties.IsMiddleButtonPressed)
                return;

            var hostPointer = ResolveHostPointer(canvas, e);
            _pressedTarget = ResolvePressedTarget(hostPointer);
            _pressedPointerId = e.Pointer.PointerId;
            if (!canvas.CapturePointer(e.Pointer))
            {
                _pressedPointerId = null;
                CommitClickAt(hostPointer, _pressedTarget, clipboardWriter: null);
            }
        }, "ElementMarker.PointerPressed", _ => Stop());

    private void OverlayCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
        => UiAsyncEventGuard.RunSafe(() =>
        {
            if (!IsMarking || sender is not Canvas canvas) return;
            e.Handled = true;
            var wasPressed = _pressedPointerId == e.Pointer.PointerId;
            var pressedTarget = _pressedTarget;
            _pressedPointerId = null;
            _pressedTarget = null;
            canvas.ReleasePointerCapture(e.Pointer);
            if (wasPressed)
                CommitClickAt(ResolveHostPointer(canvas, e), pressedTarget, clipboardWriter: null);
        }, "ElementMarker.PointerReleased", _ => Stop());

    private void OverlayCanvas_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedPointerId == e.Pointer.PointerId)
        {
            _pressedPointerId = null;
            _pressedTarget = null;
        }
        e.Handled = true;
    }

    private void OverlayCanvas_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedPointerId == e.Pointer.PointerId)
        {
            _pressedPointerId = null;
            _pressedTarget = null;
        }
    }

    private static void OverlayCanvas_RightTapped(object sender, RightTappedRoutedEventArgs e)
        => e.Handled = true;

    private Point ResolveHostPointer(Canvas canvas, PointerRoutedEventArgs e)
    {
        var canvasPoint = e.GetCurrentPoint(canvas).Position;
        if (_xamlRoot is { RasterizationScale: > 0 })
        {
            try
            {
                var transformed = canvas.TransformToVisual(null).TransformPoint(canvasPoint);
                if (double.IsFinite(transformed.X) && double.IsFinite(transformed.Y))
                    return transformed;
            }
            catch
            {
                // Fallback below when canvas is detached or between visual commits.
            }
        }

        if (TryGetCursorPointer(out var cursorPointer, out _))
            return cursorPointer;

        return e.GetCurrentPoint(null).Position;
    }

    private bool HandleClickAt(Point pointer, Action<string>? clipboardWriter = null)
        => CommitClickAt(pointer, ResolvePressedTarget(pointer), clipboardWriter);

    private PressedTargetSnapshot? ResolvePressedTarget(Point pointer)
    {
        // A scroller's previous bounds can still contain a newly hit floating control.
        // Keep a wheel-selected ancestor only while the original leaf is still under the pointer.
        if (!TryFindTargetWithSource(pointer, out var hit, out var origin, out var isFromPopup))
            return null;
        if (_selectionIndex > 0 && _selectionIndex < _selectionPath.Count &&
            ReferenceEquals(_selectionPath[0].Element, hit.Element) &&
            _selectionPath[_selectionIndex].Bounds.Contains(pointer))
            return _selectionPath[_selectionIndex];
        return new PressedTargetSnapshot(hit.Element, hit.HitElement, hit.Bounds, origin, isFromPopup);
    }

    private bool CommitClickAt(
        Point pointer,
        PressedTargetSnapshot? pressedTarget,
        Action<string>? clipboardWriter)
    {
        if (!IsMarking || _xamlRoot is null) return false;

        var hasTarget = TryFindTargetWithSource(pointer, out var hit, out var origin, out var isFromPopup);
        if (pressedTarget is { } captured && captured.Bounds.Contains(pointer))
        {
            hit = (captured.Element, captured.HitElement, captured.Bounds);
            origin = captured.Origin;
            hasTarget = true;
        }

        var outcome = _session.OnPrimaryClick(hasTarget, () =>
        {
            var b = hit.Bounds;
            var prefs = _appearanceProvider?.Invoke() ?? default;
            var owner = _activeDialogs.Count > 0 ? _activeDialogs[^1] : _targetScope as FrameworkElement;
            var fromPopup = pressedTarget?.IsFromPopup ?? isFromPopup;
            var metadata = ElementMarkerMetadata.Create(
                hit.Element,
                hit.HitElement,
                _window,
                prefs.MaterialStyle,
                prefs.BackgroundMode,
                _activeDialogs.Count > 0 ? "ContentDialog" : fromPopup ? "Popup" : "WindowContent",
                owner is null ? null : string.IsNullOrWhiteSpace(owner.Name) ? owner.GetType().Name : owner.Name);
            var json = ElementMarkerCoordinates.ToClipboardJson(
                hit.Element.GetType().Name,
                b.X, b.Y, b.Width, b.Height,
                _xamlRoot.RasterizationScale, origin.X, origin.Y, metadata);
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
        if (!TryFindTargetWithSource(pointer, out var hit, out var origin, out var isFromPopup))
        {
            _selectionPath.Clear();
            _selectionIndex = 0;
            if (_targetHint is not null) _targetHint.Text = string.Empty;
            _outline.Visibility = Visibility.Collapsed;
            PlaceHint(pointer);
            return;
        }
        var previousElement = _selectionPath.Count > 0 ? _selectionPath[0].Element : null;
        var previousIndex = _selectionIndex;
        BuildSelectionPath(hit.Element, hit.HitElement, pointer, origin, isFromPopup);
        _selectionIndex = ReferenceEquals(previousElement, hit.Element)
            ? Math.Clamp(previousIndex, 0, _selectionPath.Count - 1)
            : 0;
        RenderSelectedTarget();
        PlaceHint(pointer);
    }

    private void PlaceHint(Point pointer)
    {
        if (_hintBadge is not { } badge || _xamlRoot is not { } root) return;
        var size = root.Size;
        var maxWidth = Math.Max(0, size.Width - 24);
        if (badge.MaxWidth != maxWidth) badge.MaxWidth = maxWidth;
        badge.Measure(size);
        var (corner, left, top) = ElementMarkerCoordinates.PlaceHint(_hintCorner, size.Width, size.Height,
            badge.DesiredSize.Width, badge.DesiredSize.Height, pointer.X, pointer.Y);
        _hintCorner = corner;
        if (Canvas.GetLeft(badge) != left) Canvas.SetLeft(badge, left);
        if (Canvas.GetTop(badge) != top) Canvas.SetTop(badge, top);
    }

    private void BuildSelectionPath(FrameworkElement selected, FrameworkElement hitElement, Point pointer, NativePoint origin, bool isFromPopup)
    {
        _selectionPath.Clear();
        var scope = _activeDialogs.Count > 0 ? _activeDialogs[^1] : _targetScope;
        DependencyObject? current = selected;
        while (current is FrameworkElement element && _selectionPath.Count < 12)
        {
            if (element.ActualWidth > 0 && element.ActualHeight > 0 && element.Visibility == Visibility.Visible)
            {
                var bounds = GetElementHostBounds(element);
                if (bounds.Width > 0 && bounds.Height > 0 && bounds.Contains(pointer) &&
                    (ReferenceEquals(element, selected) || IsUsefulSelectionAncestor(element)))
                    _selectionPath.Add(new PressedTargetSnapshot(element, hitElement, bounds, origin, isFromPopup));
            }
            if (ReferenceEquals(current, scope)) break;
            current = VisualTreeHelper.GetParent(current);
        }
        _selectionIndex = 0;
    }

    private static bool IsUsefulSelectionAncestor(FrameworkElement element)
        => !string.IsNullOrWhiteSpace(element.Name) ||
           element is Border or Grid or StackPanel or Page or ContentDialog or Control;

    private void RenderSelectedTarget()
    {
        if (_outline is null || _selectionPath.Count == 0) return;
        _selectionIndex = Math.Clamp(_selectionIndex, 0, _selectionPath.Count - 1);
        var target = _selectionPath[_selectionIndex];
        _outline.Width = target.Bounds.Width;
        _outline.Height = target.Bounds.Height;
        Canvas.SetLeft(_outline, target.Bounds.X);
        Canvas.SetTop(_outline, target.Bounds.Y);
        _outline.Visibility = Visibility.Visible;
        if (_targetHint is not null)
        {
            var name = target.Element.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                var parent = _selectionPath.Skip(_selectionIndex + 1).FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Element.Name));
                name = parent.Element?.Name is { Length: > 0 } parentName ? $"位于 {parentName}" : "未命名";
            }
            var id = ElementMarkerMetadata.SafeAutomationId(target.Element);
            var text = string.IsNullOrWhiteSpace(id) || id == name
                ? $"{target.Element.GetType().Name} · {name} · {target.Bounds.Width:0.#} × {target.Bounds.Height:0.#} DIP"
                : $"{target.Element.GetType().Name} · {name} · {id} · {target.Bounds.Width:0.#} × {target.Bounds.Height:0.#} DIP";
            if (_targetHint.Text != text) _targetHint.Text = text;
        }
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

    private bool TryFindTarget(Point pointer, out (FrameworkElement Element, FrameworkElement HitElement, Rect Bounds) hit, out NativePoint origin)
        => TryFindTargetWithSource(pointer, out hit, out origin, out _);

    private bool TryFindTargetWithSource(
        Point pointer,
        out (FrameworkElement Element, FrameworkElement HitElement, Rect Bounds) hit,
        out NativePoint origin,
        out bool isFromPopup)
    {
        hit = default;
        origin = default;
        isFromPopup = false;
        if (_xamlRoot is not { RasterizationScale: > 0 } root || _targetScope is null)
            return false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        if (!ClientToScreen(hwnd, ref origin)) return false;
        if (pointer.X < 0 || pointer.Y < 0 || pointer.X >= root.Size.Width || pointer.Y >= root.Size.Height)
            return false;

        var scope = _activeDialogs.Count > 0 ? _activeDialogs[^1] : _targetScope;

        // WinUI lists the topmost popups first. A dropdown menu can overlap the ContentDialog that opened it.
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (ReferenceEquals(popup, _overlay) || !popup.IsOpen || popup.Child is not UIElement child)
                continue;
            // ContentDialog is itself a popup. Everything below it (including
            // WinUI's separate full-window smoke layer) is behind the modal.
            if (ReferenceEquals(child, scope))
                break;
            if (TryHit(pointer, child, out hit) || TryHitSurfaceVisualTree(pointer, child, out hit))
            {
                isFromPopup = true;
                return true;
            }
        }

        // WinUI can omit the entire Z-translated bar from the root's native hit list.
        // Inspect just the visible foreground subtree, never through popups or dialogs.
        if (ReferenceEquals(scope, _root) &&
            _floatingSurfaceProvider?.Invoke() is { IsLoaded: true, Visibility: Visibility.Visible, IsHitTestVisible: true } surface &&
            ReferenceEquals(surface.XamlRoot, root) && GetElementHostBounds(surface).Contains(pointer) &&
            TryHitSurfaceVisualTree(pointer, surface, out hit))
            return true;

        return TryHit(pointer, scope, out hit);
    }

    internal static bool TryHit(Point pointer, UIElement scope, out (FrameworkElement Element, FrameworkElement HitElement, Rect Bounds) hit)
    {
        hit = default;
        var dialogContent = (scope as ContentDialog)?.Content;
        foreach (var visual in VisualTreeHelper.FindElementsInHostCoordinates(pointer, scope))
        {
            if (visual is not FrameworkElement leaf || ReferenceEquals(leaf, scope)) continue;
            if (IsModalSmokeLayer(leaf, scope)) continue;

            FrameworkElement? innerControl = null;
            FrameworkElement? compositeControl = null;
            FrameworkElement? backgroundSurface = null;
            var inDialogContent = false;
            DependencyObject? current = leaf;

            // Hit testing can also return overlapping visuals outside the requested subtree.
            while (current is not null && !ReferenceEquals(current, scope))
            {
                if (ReferenceEquals(current, dialogContent)) inDialogContent = true;
                if (current is ComboBox or NumberBox or AutoSuggestBox or DatePicker or TimePicker)
                {
                    compositeControl ??= (FrameworkElement)current;
                }
                else if (current is SelectorItem or MenuFlyoutItemBase or ButtonBase or ToggleSwitch or TextBox or PasswordBox or Slider or Expander)
                {
                    innerControl ??= (FrameworkElement)current;
                }
                else if (scope is ContentDialog &&
                         current is Border { Name: "BackgroundElement" } dialogCard)
                {
                    backgroundSurface ??= dialogCard;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            if (current is null) continue;
            // The template fills the host even outside the visible modal card.
            if (scope is ContentDialog && !inDialogContent && backgroundSurface is null) continue;

            FrameworkElement element;
            if (compositeControl is not null)
            {
                element = compositeControl;
            }
            else if (inDialogContent && innerControl is null or Expander &&
                     dialogContent is FrameworkElement content &&
                     FindDialogField(content, pointer) is { } field)
            {
                // Disabled fields and empty areas of templated controls can
                // yield only the enclosing scroller/expander in native hits.
                hit = (field, field, GetElementHostBounds(field));
                return true;
            }
            else if (scope is not ContentDialog && innerControl is null &&
                     FindDisabledControl(leaf, pointer, GetElementHostBounds(leaf)) is { } disabledControl)
            {
                // WinUI skips IsEnabled=false controls during native hit testing,
                // returning their enclosing panel/Grid instead.
                hit = (disabledControl, disabledControl, GetElementHostBounds(disabledControl));
                return true;
            }
            else if (innerControl is not null)
            {
                element = innerControl;
            }
            else if (scope is ContentDialog dialog && !inDialogContent && backgroundSurface is not null)
            {
                // When clicking empty padding/chrome on the modal card, select the ContentDialog with card bounds.
                var bgBounds = GetElementHostBounds(backgroundSurface);
                if (bgBounds.Width > 0 && bgBounds.Height > 0 && bgBounds.Contains(pointer))
                {
                    hit = (dialog, leaf, bgBounds);
                    return true;
                }
                element = leaf;
            }
            else
            {
                element = leaf;
            }

            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
            var bounds = GetElementHostBounds(element);
            if (bounds.Width > 0 && bounds.Height > 0 &&
                pointer.X >= bounds.Left && pointer.X <= bounds.Right && pointer.Y >= bounds.Top && pointer.Y <= bounds.Bottom)
            {
                hit = (element, leaf, bounds);
                return true;
            }
        }
        return false;
    }

    private static FrameworkElement? FindDialogField(DependencyObject node, Point pointer)
    {
        // Respect the viewport: an off-screen row can overlap the footer in
        // host coordinates even though a ScrollViewer clips that row.
        if (node is FrameworkElement fe)
        {
            if (fe.Visibility != Visibility.Visible || fe.Opacity <= 0 || !GetElementHostBounds(fe).Contains(pointer))
                return null;
            if (fe is ComboBox or TextBox or PasswordBox or ToggleSwitch or ButtonBase or NumberBox or Slider or TextBlock)
                return fe;
        }
        for (var i = VisualTreeHelper.GetChildrenCount(node) - 1; i >= 0; i--)
            if (FindDialogField(VisualTreeHelper.GetChild(node, i), pointer) is { } field)
                return field;
        return null;
    }

    private static FrameworkElement? FindDisabledControl(DependencyObject node, Point pointer, Rect clipBounds)
    {
        if (clipBounds.IsEmpty || !clipBounds.Contains(pointer))
            return null;

        Control? disabledItem = null;
        if (node is FrameworkElement fe)
        {
            if (fe.Visibility != Visibility.Visible || fe.Opacity <= 0)
                return null;

            var bounds = GetElementHostBounds(fe);
            if (bounds.IsEmpty)
                return null;

            if (fe is ScrollViewer or ScrollContentPresenter)
            {
                clipBounds = IntersectRects(clipBounds, bounds);
                if (clipBounds.IsEmpty || !clipBounds.Contains(pointer))
                    return null;
            }

            if (fe is Control { IsEnabled: false } control && bounds.Contains(pointer))
            {
                // Stop before entering composite/input templates so the picker
                // selects the logical control rather than an internal template part.
                if (control is ComboBox or NumberBox or AutoSuggestBox or DatePicker or TimePicker or
                    TextBox or PasswordBox or ToggleSwitch or ButtonBase or Slider)
                {
                    return control;
                }

                if (control is SelectorItem)
                    disabledItem = control;
            }
        }

        for (var i = VisualTreeHelper.GetChildrenCount(node) - 1; i >= 0; i--)
        {
            if (FindDisabledControl(VisualTreeHelper.GetChild(node, i), pointer, clipBounds) is { } match)
                return match;
        }

        return disabledItem;
    }

    private static Rect IntersectRects(Rect a, Rect b)
    {
        var left = Math.Max(a.Left, b.Left);
        var top = Math.Max(a.Top, b.Top);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return right > left && bottom > top
            ? new Rect(left, top, right - left, bottom - top)
            : Rect.Empty;
    }

    private static bool TryHitSurfaceVisualTree(
        Point pointer,
        UIElement surfaceRoot,
        out (FrameworkElement Element, FrameworkElement HitElement, Rect Bounds) hit)
    {
        hit = default;
        var match = FindDeepestMatchingElement(pointer, surfaceRoot);
        if (match is null)
            return false;

        var bounds = GetElementHostBounds(match.Value.Element);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return false;

        hit = (match.Value.Element, match.Value.HitElement, bounds);
        return true;
    }

    private static (FrameworkElement Element, FrameworkElement HitElement, int Depth)? FindDeepestMatchingElement(
        Point pointer,
        DependencyObject node,
        int depth = 0,
        FrameworkElement? enclosingComposite = null,
        FrameworkElement? enclosingInner = null)
    {
        if (node is UIElement ui && ui.Visibility != Visibility.Visible)
            return null;

        if (node is FrameworkElement fe)
        {
            if (fe is ComboBox or NumberBox or AutoSuggestBox or DatePicker or TimePicker)
                enclosingComposite = fe;
            else if (fe is SelectorItem or MenuFlyoutItemBase or ButtonBase or ToggleSwitch or TextBox or PasswordBox or Slider)
                enclosingInner ??= fe;
        }

        (FrameworkElement Element, FrameworkElement HitElement, int Depth)? best = null;
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var index = count - 1; index >= 0; index--)
        {
            var child = VisualTreeHelper.GetChild(node, index);
            var candidate = FindDeepestMatchingElement(
                pointer,
                child,
                depth + 1,
                enclosingComposite,
                enclosingInner);
            if (candidate is not null)
                return candidate;
        }

        if (node is FrameworkElement currentFe &&
            currentFe.ActualWidth > 0 &&
            currentFe.ActualHeight > 0 &&
            currentFe.IsHitTestVisible)
        {
            var bounds = GetElementHostBounds(currentFe);
            if (bounds.Width > 0 && bounds.Height > 0 && bounds.Contains(pointer))
            {
                var target = enclosingComposite ?? enclosingInner ?? currentFe;
                if (target.ActualWidth > 0 && target.ActualHeight > 0)
                    best = (target, currentFe, depth);
            }
        }

        return best;
    }

    private static bool IsModalSmokeLayer(FrameworkElement leaf, UIElement scope)
    {
        if (scope is not ContentDialog)
            return false;

        DependencyObject? current = leaf;
        while (current is not null && !ReferenceEquals(current, scope))
        {
            if (current is FrameworkElement { Name: "SmokeLayerBorder" or "SmokeLayerBackground" })
                return true;
            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static Rect GetElementHostBounds(FrameworkElement element)
    {
        try
        {
            return element.TransformToVisual(null)
                .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        catch
        {
            return Rect.Empty;
        }
    }

    private void Stop()
    {
        _session.Cancel();
        _pressedPointerId = null;
        _pressedTarget = null;
        _timer.Stop();
        DetachOpenPopupKeyInterceptors();
        if (_overlayCanvas is not null)
        {
            _overlayCanvas.PointerMoved -= OverlayCanvas_PointerMoved;
            _overlayCanvas.PointerWheelChanged -= OverlayCanvas_PointerWheelChanged;
            _overlayCanvas.PointerWheelChanged -= OverlayCanvas_PointerWheelChanged;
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
        _hintBadge = null;
        _targetHint = null;
        _selectionPath.Clear();
        _selectionIndex = 0;
        _targetHint = null;
        _selectionPath.Clear();
        _selectionIndex = 0;
        _targetScope = null;
        if (_isMarkingState)
        {
            _isMarkingState = false;
            ActiveChanged?.Invoke(false);
        }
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
