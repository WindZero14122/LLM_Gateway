using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private readonly Dictionary<UIElement, PointerEventHandler> _providerSortHandles = new();
    private readonly DispatcherTimer _providerSortScroll = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private ProviderSortSession? _providerSort;
    private bool _providerSortSaving;
    private bool _providerReleasingCapture;
    private long _lastModelCardDragCompletedTick;

    private void ApplyProviderCardOrder(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized)) return;
        try
        {
            var ids = System.Text.Json.JsonSerializer.Deserialize<string[]>(serialized);
            if (ids is null) return;
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
                if (!string.IsNullOrWhiteSpace(id) && !rank.ContainsKey(id)) rank.Add(id, rank.Count);
            var ordered = Providers.Select((card, index) => (card, index))
                .OrderBy(x => rank.TryGetValue(x.card.Source.Id, out var position) ? position : int.MaxValue)
                .ThenBy(x => x.index).Select(x => x.card).ToArray();
            for (var index = 0; index < ordered.Length; index++)
            {
                var current = Providers.IndexOf(ordered[index]);
                if (current != index) Providers.Move(current, index);
            }
        }
        catch (System.Text.Json.JsonException) { }
    }

    private static void TraceProviderSort(string message)
    {
        var path = Environment.GetEnvironmentVariable("RACE_POOL_DRAG_DIAGNOSTICS");
        if (string.IsNullOrWhiteSpace(path)) return;
        try { File.AppendAllText(path, $"provider-sort {message}{Environment.NewLine}"); }
        catch (Exception) { }
    }

    private sealed class ProviderSortSession(ListView list, object item, UIElement handle, Pointer pointer, FrameworkElement source, Windows.Foundation.Point press, ScrollViewer? scroller)
    {
        public ListView List { get; } = list;
        public object Item { get; } = item;
        public UIElement Handle { get; } = handle;
        public Pointer Pointer { get; } = pointer;
        public FrameworkElement Source { get; set; } = source;
        public double SourceOpacity { get; set; } = source.Opacity;
        public double SourceHeight { get; } = source.ActualHeight;
        public bool SourceAttached { get; set; } = true;
        public Windows.Foundation.Point Press { get; } = press;
        public ScrollViewer? Scroller { get; } = scroller;
        public Windows.Foundation.Point ScrollPoint { get; set; }
        public bool Dragging { get; set; }
        public int? TargetIndex { get; set; }
        public ReorderPreviewAnimator Preview { get; } = new();
        public Popup? Popup { get; set; }
    }

    private void InitializeProviderReordering()
    {
        AddHandler(PointerMovedEvent, new PointerEventHandler(ProviderSort_PointerMoved), true);
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler(ProviderSort_PointerWheelChanged), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(ProviderSort_PointerReleased), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(ProviderSort_PointerCanceled), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(ProviderSort_PointerCaptureLost), true);
        AddHandler(KeyDownEvent, new KeyEventHandler(ProviderSort_KeyDown), true);
        _providerSortScroll.Tick += ProviderSort_ScrollTick;
    }

    private void ProviderSortHandle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border card && card.Background is not SolidColorBrush { Color.A: 0 }) MaterialCard_Loaded(sender, e);
        if (sender is not UIElement handle || _providerSortHandles.ContainsKey(handle)) return;
        PointerEventHandler pressed = (_, args) => ProviderSort_Press(handle, args);
        _providerSortHandles.Add(handle, pressed);
        handle.AddHandler(PointerPressedEvent, pressed, true);
    }

    private void ProviderSortHandle_Unloaded(object sender, RoutedEventArgs e)
    {
        MaterialCard_Unloaded(sender, e);
        if (sender is not UIElement handle || !_providerSortHandles.Remove(handle, out var pressed)) return;
        handle.RemoveHandler(PointerPressedEvent, pressed);
        if (_providerSort is { } session && ReferenceEquals(session.Handle, handle))
        {
            // The pointer is captured by the page, not the virtualized card.
            if (session.Item is (ProviderCard or ProviderModelCard) && session.Dragging) return;
            if (session.Item is ProviderCredentialRow && session.Dragging)
                ReleaseProviderSortSource(session);
            else
                CancelProviderReorder();
        }
    }

    private void ProviderSort_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (_providerSort is not { } session || !ReferenceEquals(session.List, sender) ||
            !args.InRecycleQueue || args.ItemContainer is not FrameworkElement recycled) return;
        session.Preview.Release(recycled);
        if (ReferenceEquals(session.Source, recycled))
            ReleaseProviderSortSource(session);
    }

    private void ProviderSort_Press(UIElement handle, PointerRoutedEventArgs e)
    {
        if (_providerSort is not null || _providerSortSaving || handle is not FrameworkElement element ||
            !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
        if (!CardDragHitTest.CanStart(e.OriginalSource as DependencyObject, handle)) return;
        var item = element.DataContext;
        var list = item switch
        {
            ProviderCard => ProviderList,
            ProviderModelCard => ProviderModelList,
            ProviderCredentialRow row when CanReorderProviderCredential(row) => ProviderCredentialList,
            _ => null
        };
        if (list is null || item is null || list.ContainerFromItem(item) is not FrameworkElement source) { TraceProviderSort("press-invalid-source"); return; }
        ScrollViewer? scroller = null;
        // Model rows scroll with the detail page. Providers and credentials have their own viewers.
        var scrollOrigin = item is (ProviderCard or ProviderCredentialRow) ? source : list;
        for (DependencyObject? node = VisualTreeHelper.GetParent(scrollOrigin);
             node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer viewer && viewer.ScrollableHeight > 0) { scroller = viewer; break; }
        var session = new ProviderSortSession(list, item, handle, e.Pointer, source, e.GetCurrentPoint(this).Position, scroller);
        _providerSort = session;
        TraceProviderSort("pressed");
    }

    private void ProviderSort_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_providerSort is not { } session || session.Pointer.PointerId != e.Pointer.PointerId ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var point = e.GetCurrentPoint(this).Position;
        var dx = point.X - session.Press.X;
        var dy = point.Y - session.Press.Y;
        if (!session.Dragging && dx * dx + dy * dy >= 64)
        {
            if (!TryCaptureProviderSortPointer(session, e))
            {
                TraceProviderSort("capture-refused");
                CancelProviderReorder();
                return;
            }
            session.Dragging = true;
            TraceProviderSort("dragging");
            session.Source.Opacity = 0;
            var label = session.Item switch
            {
                ProviderCard card => card.Name,
                ProviderModelCard card => card.DisplayName,
                ProviderCredentialRow row => row.Alias,
                _ => ""
            };
            session.Popup = new Popup { XamlRoot = XamlRoot, IsHitTestVisible = false,
                Child = new Border { Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(6),
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], BorderThickness = new Thickness(1),
                    Child = new TextBlock { Text = label, MaxWidth = 400, TextWrapping = TextWrapping.Wrap } } };
            session.Popup.IsOpen = true;
        }
        if (!session.Dragging) return;
        if (session.Scroller is { } viewer) session.ScrollPoint = e.GetCurrentPoint(viewer).Position;
        UpdateProviderSort(session, point, e.GetCurrentPoint(null).Position);
        if (!_providerSortScroll.IsEnabled) _providerSortScroll.Start();
        e.Handled = true;
    }

    private bool TryCaptureProviderSortPointer(ProviderSortSession session, PointerRoutedEventArgs e)
    {
        if (session.Item is not ProviderCard) return CapturePointer(e.Pointer);

        // ListViewItem may take capture on press to handle selection. Transfer it only after
        // crossing the drag threshold so a usual click still opens the provider.
        _providerReleasingCapture = true;
        try
        {
            if (CapturePointer(e.Pointer)) return true;
            for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, this);
                 node = VisualTreeHelper.GetParent(node))
            {
                if (node is not UIElement element ||
                    element.PointerCaptures?.Any(pointer => pointer.PointerId == session.Pointer.PointerId) != true)
                    continue;
                element.ReleasePointerCapture(e.Pointer);
                return CapturePointer(e.Pointer);
            }
            return false;
        }
        finally { _providerReleasingCapture = false; }
    }

    private void ProviderSort_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled ||
            _providerSort is not { Dragging: true, Item: ProviderCard or ProviderModelCard, Scroller: { } viewer } session ||
            session.Pointer.PointerId != e.Pointer.PointerId || !IsProviderCardSortVisible(session)) return;
        var point = e.GetCurrentPoint(viewer);
        var properties = point.Properties;
        if (!properties.IsLeftButtonPressed || properties.IsHorizontalMouseWheel || properties.MouseWheelDelta == 0 ||
            !IsInsideSortViewport(viewer, point.Position)) return;

        e.Handled = true;
        ScrollCapturedProviderSort(session, viewer, point.Position, properties.MouseWheelDelta);
    }

    private static void ScrollCapturedProviderSort(ProviderSortSession session, ScrollViewer viewer, Windows.Foundation.Point position, int delta)
    {
        // Captured wheel events no longer flow through the list or page ScrollViewer.
        // Keep high-resolution deltas proportional and leave the timer to refresh the drop target after layout.
        const double dipsPerNotch = 48;
        const double wheelDeltaPerNotch = 120;
        session.ScrollPoint = position;
        var offset = Math.Clamp(viewer.VerticalOffset - delta * dipsPerNotch / wheelDeltaPerNotch,
            0, viewer.ScrollableHeight);
        if (offset != viewer.VerticalOffset) viewer.ChangeView(null, offset, null, disableAnimation: true);
    }

    private void UpdateProviderSort(ProviderSortSession session, Windows.Foundation.Point pagePoint, Windows.Foundation.Point rootPoint)
    {
        if (session.Item is (ProviderCard or ProviderModelCard) && !IsProviderCardSortVisible(session))
        {
            session.TargetIndex = null;
            return;
        }

        if (session.Popup is { } popup) { popup.HorizontalOffset = rootPoint.X + 12; popup.VerticalOffset = rootPoint.Y + 12; }
        var listPoint = TransformToVisual(session.List).TransformPoint(pagePoint);
        var sourceIndex = session.List.Items.IndexOf(session.Item);
        if (session.Item is (ProviderCard or ProviderModelCard) && !session.SourceAttached && sourceIndex >= 0 &&
            session.List.ContainerFromIndex(sourceIndex) is FrameworkElement source)
        {
            session.Source = source;
            session.SourceOpacity = source.Opacity;
            session.SourceAttached = true;
            source.Opacity = 0;
        }

        var target = -1;
        if (sourceIndex >= 0 && listPoint.X >= 0 && listPoint.X <= session.List.ActualWidth &&
            listPoint.Y >= 0 && listPoint.Y <= session.List.ActualHeight &&
            IsInsideSortViewport(session, pagePoint))
        {
            var insertion = 0;
            for (var i = 0; i < session.List.Items.Count; i++)
            {
                if (session.List.ContainerFromIndex(i) is not FrameworkElement container) continue;
                var top = container.TransformToVisual(session.List).TransformPoint(new Windows.Foundation.Point(0, 0)).Y
                    - session.Preview.CurrentOffset(container);
                if (listPoint.Y < top + container.ActualHeight / 2) { insertion = i; break; }
                insertion = i + 1;
            }
            target = Math.Clamp(insertion > sourceIndex ? insertion - 1 : insertion, 0, session.List.Items.Count - 1);
        }
        session.TargetIndex = target < 0 ? null : target;
        for (var i = 0; i < session.List.Items.Count; i++)
        {
            if (session.List.ContainerFromIndex(i) is not FrameworkElement container || i == sourceIndex) continue;
            session.Preview.SetOffset(container, target < 0 ? 0 : RacePoolDragRules.PreviewOffset(sourceIndex, target, i, session.SourceHeight));
        }
    }

    private bool IsProviderCardSortVisible(ProviderSortSession session)
        => _currentSectionTag == "providers" && session.List.IsLoaded &&
           (session.Item is ProviderModelCard ? IsProviderDetailVisible() : ProviderListPanel.Visibility == Visibility.Visible);

    private bool IsInsideSortViewport(ProviderSortSession session, Windows.Foundation.Point pagePoint)
        => session.Scroller is not { } viewer || IsInsideSortViewport(viewer, TransformToVisual(viewer).TransformPoint(pagePoint));

    private static bool IsInsideSortViewport(ScrollViewer viewer, Windows.Foundation.Point point)
        => point.X >= 0 && point.X <= viewer.ActualWidth && point.Y >= 0 && point.Y <= viewer.ActualHeight;

    private void ProviderSort_ScrollTick(object? sender, object e) => UiAsyncEventGuard.RunSafe(() =>
    {
        if (_providerSort is not { Dragging: true } session || session.Scroller is not { } viewer) { _providerSortScroll.Stop(); return; }
        if (session.Item is (ProviderCard or ProviderModelCard) && !IsProviderCardSortVisible(session))
        {
            CancelProviderReorder();
            return;
        }
        var point = session.ScrollPoint;
        if (point.X < 0 || point.X > viewer.ActualWidth) return;
        var page = viewer.TransformToVisual(this).TransformPoint(point);
        var root = viewer.TransformToVisual(null).TransformPoint(point);
        UpdateProviderSort(session, page, root);
        var delta = point.Y is >= 0 and < 48 ? -16 : point.Y <= viewer.ActualHeight && point.Y > viewer.ActualHeight - 48 ? 16 : 0;
        if (delta != 0) viewer.ChangeView(null, Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight), null, true);
    }, nameof(ProviderSort_ScrollTick), ShowAsyncEventFailure);

    private void ProviderSort_PointerReleased(object sender, PointerRoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_providerSort is not { } session || session.Pointer.PointerId != e.Pointer.PointerId) return;
        if (session.Dragging) UpdateProviderSort(session, e.GetCurrentPoint(this).Position, e.GetCurrentPoint(null).Position);
        var sourceIndex = session.List.Items.IndexOf(session.Item);
        var target = session.TargetIndex;
        var shouldSave = session.Dragging && target is not null && sourceIndex >= 0 && sourceIndex != target;
        if (session.Dragging && session.Item is ProviderModelCard)
        {
            _lastModelCardDragCompletedTick = Environment.TickCount64;
        }
        TraceProviderSort($"released source={sourceIndex} target={target} save={shouldSave}");
        CancelProviderReorder();
        if (session.Dragging) e.Handled = true;
        if (!shouldSave || target is null) return;
        if (session.Item is ProviderCredentialRow credential)
        {
            if (MoveProviderCredential(credential, target.Value))
                TraceProviderSort($"credential moved:{sourceIndex}->{target.Value}");
            return;
        }
        _providerSortSaving = true;
        try
        {
            if (session.Item is ProviderCard)
            {
                Providers.Move(sourceIndex, target.Value);
                await _repository.ReorderProviderCardsAsync(Providers.Select(card => card.Source.Id).ToArray(),
                    Providers.Where(card => card.IsPersisted).Select(card => card.Source.Id).ToArray());
                foreach (var (card, index) in Providers.Select(static (card, index) => (card, index))) card.ApplySortOrder(index * 10);
            }
            else
            {
                ProviderModels.Move(sourceIndex, target.Value);
                var providerId = ((ProviderModelCard)session.Item).Source.ProviderId;
                await _repository.ReorderProviderModelsAsync(providerId, ProviderModels.Select(card => card.Source.Id).ToArray());
                foreach (var (card, index) in ProviderModels.Select(static (card, index) => (card, index))) card.ApplySortOrder(index * 10);
            }
            _snapshot = await _repository.LoadAsync();
        }
        catch (Exception exception)
        {
            await ReloadAsync();
            await ShowMessageAsync("未能保存排序", "排序未能保存，请检查当前顺序后重试。", exception);
        }
        finally { _providerSortSaving = false; }
    }, nameof(ProviderSort_PointerReleased), ShowAsyncEventFailure);

    private void ProviderSort_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_providerReleasingCapture && _providerSort?.Pointer.PointerId == e.Pointer.PointerId) CancelProviderReorder();
    }
    private void ProviderSort_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_providerReleasingCapture || _providerSort is not { } session || session.Pointer.PointerId != e.Pointer.PointerId) return;
        if (session.Item is ProviderCard && session.Dragging && !ReferenceEquals(e.OriginalSource, this)) return;
        TraceProviderSort("capture-lost");
        CancelProviderReorder();
    }
    private void ProviderSort_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && _providerSort is not null) { TraceProviderSort("cancel-escape"); CancelProviderReorder(); e.Handled = true; }
        if (_providerSort is not null || e.Key is not (VirtualKey.Up or VirtualKey.Down) ||
            !IsProviderSortModifierDown(VirtualKey.Control) || !IsProviderSortModifierDown(VirtualKey.Shift)) return;
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, ProviderCredentialList);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ListViewItem container || ProviderCredentialList.ItemFromContainer(container) is not ProviderCredentialRow credential)
                continue;
            var index = ProviderCredentialRows.IndexOf(credential);
            if (index >= 0 && MoveProviderCredential(credential, index + (e.Key == VirtualKey.Up ? -1 : 1)))
            {
                ProviderCredentialList.ScrollIntoView(credential);
                if (ProviderCredentialList.ContainerFromItem(credential) is Control row) row.Focus(FocusState.Keyboard);
                e.Handled = true;
            }
            break;
        }
    }

    private static bool IsProviderSortModifierDown(VirtualKey key)
        => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private static void ReleaseProviderSortSource(ProviderSortSession session)
    {
        if (!session.SourceAttached) return;
        session.Source.Opacity = session.SourceOpacity;
        session.SourceAttached = false;
    }

    private void CancelProviderReorder()
    {
        var session = _providerSort;
        if (session is null) return;
        if (session.Dragging && session.Item is ProviderModelCard)
        {
            _lastModelCardDragCompletedTick = Environment.TickCount64;
        }
        _providerSort = null;
        _providerSortScroll.Stop();
        session.Preview.Restore();
        ReleaseProviderSortSource(session);
        if (session.Popup is { } popup) popup.IsOpen = false;
        _providerReleasingCapture = true;
        ReleasePointerCapture(session.Pointer);
        _providerReleasingCapture = false;
    }
}
