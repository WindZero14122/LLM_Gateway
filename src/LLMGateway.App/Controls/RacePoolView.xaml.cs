using System.Collections.ObjectModel;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LLMGateway.App.Controls;

public sealed partial class RacePoolView : UserControl
{
    private const double DragThreshold = 8;
    private readonly Dictionary<UIElement, HandleRegistration> _handleRegistrations = new();
    private readonly RacePoolDragSessionState _sessionState = new();
    private DragSession? _dragSession;
    private bool _releasingCapture;
    private readonly DispatcherTimer _dragScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private Windows.Foundation.Point _lastDragPoint;
    private ScrollViewer? _dragScrollViewer;
    private Windows.Foundation.Point _dragScrollPoint;

    private static readonly string? DiagnosticsPath = Environment.GetEnvironmentVariable("RACE_POOL_DRAG_DIAGNOSTICS");

    private static void WriteDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(DiagnosticsPath))
        {
            return;
        }

        try
        {
            File.AppendAllText(DiagnosticsPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // Diagnostics must never affect an interactive drag.
        }
    }

    public RacePoolView()
    {
        InitializeComponent();
        _dragScrollTimer.Tick += DragScrollTimer_Tick;
        Unloaded += RacePoolView_Unloaded;
        KeyDown += RacePoolView_KeyDown;
        SizeChanged += RacePoolView_SizeChanged;
        DragRoot.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(DragRoot_PointerMoved), true);
        DragRoot.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(DragRoot_PointerReleased), true);
        DragRoot.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(DragRoot_PointerCanceled), true);
        DragRoot.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(DragRoot_PointerCaptureLost), true);
        ApplyAvailableWidth(ActualWidth);
    }

    public ObservableCollection<RacePoolCard> Items { get; } = new();

    public void SetItems(IEnumerable<RacePoolCard> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        ClearDragState();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
        ApplyAvailableWidth(ActualWidth);
    }

    public event EventHandler<RacePoolEditRequestedEventArgs>? EditRequested;
    public event EventHandler<RacePoolAddMembersRequestedEventArgs>? AddMembersRequested;
    public event EventHandler<RacePoolRemoveMemberRequestedEventArgs>? RemoveMemberRequested;
    public event EventHandler<RacePoolDeleteRequestedEventArgs>? DeletePoolRequested;
    public event EventHandler<RacePoolToggleRequestedEventArgs>? TogglePoolRequested;
    public event EventHandler<RacePoolSettingToggledEventArgs>? SettingToggledRequested;
    public event EventHandler<RacePoolReorderRequestedEventArgs>? ReorderRequested;

    public void ApplyAvailableWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0 || PoolList is null)
        {
            return;
        }

        foreach (var item in Items)
        {
            if (PoolList.ContainerFromItem(item) is DependencyObject container)
            {
                ApplyFooterLayout(container, width);
                ApplyMemberLayout(container, width);
            }
        }
    }

    private static void SetNamedOrientation(DependencyObject root, string name, Orientation orientation)
    {
        if (root is StackPanel panel && panel.Name == name)
        {
            panel.Orientation = orientation;
            return;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            SetNamedOrientation(VisualTreeHelper.GetChild(root, index), name, orientation);
        }
    }

    private void RacePoolView_SizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyAvailableWidth(e.NewSize.Width);

    private void PoolList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue && args.ItemContainer is FrameworkElement recycled) _dragSession?.Preview.Release(recycled);
        if (args.InRecycleQueue || args.ItemContainer is null)
            return;
        ApplyContainerLayout(args.ItemContainer, ActualWidth);
    }

    private void MemberList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ListView list)
            return;
        foreach (var item in list.Items)
        {
            if (list.ContainerFromItem(item) is not DependencyObject container)
                continue;
            ApplyMemberLayout(container, e.NewSize.Width);
        }
    }

    private void MemberList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue && args.ItemContainer is FrameworkElement recycled) _dragSession?.Preview.Release(recycled);
        if (args.InRecycleQueue || args.ItemContainer is null)
            return;
        ApplyMemberLayout(args.ItemContainer, sender.ActualWidth);
    }

    private void ApplyContainerLayout(DependencyObject container, double width)
    {
        ApplyFooterLayout(container, width);
    }

    private static void ApplyFooterLayout(DependencyObject root, double width)
    {
        var footer = FindNamedGrid(root, "FooterPanel");
        var actions = FindNamedStackPanel(root, "PoolActionsPanel");
        var settings = FindNamedStackPanel(root, "SettingsPanel");
        if (footer is null || actions is null || settings is null)
        {
            return;
        }

        // Keep all four footer controls on one line at every width. The
        // surrounding card already scrolls vertically; horizontal overflow is
        // preferable to wrapping or overlapping the toggles on narrow windows.
        settings.Orientation = Orientation.Horizontal;
        Grid.SetRow(actions, 0);
        Grid.SetColumn(actions, 1);
        Grid.SetColumnSpan(actions, 1);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
    }

    private static void ApplyMemberLayout(DependencyObject root, double width)
    {
        var grid = FindNamedGrid(root, "MemberRowGrid");
        var text = FindNamedStackPanel(root, "MemberTextPanel");
        var handle = FindNamedButton(root, "MemberDragHandle");
        var remove = FindNamedButton(root, "MemberRemoveButton");
        if (grid is null || text is null || handle is null || remove is null)
            return;

        var narrow = width < 360;
        if (narrow)
        {
            Grid.SetRow(text, 0);
            Grid.SetRowSpan(text, 1);
            Grid.SetColumn(text, 0);
            Grid.SetColumnSpan(text, 3);
            Grid.SetRow(handle, 1);
            Grid.SetRowSpan(handle, 1);
            Grid.SetColumn(handle, 1);
            Grid.SetColumnSpan(handle, 1);
            Grid.SetRow(remove, 1);
            Grid.SetRowSpan(remove, 1);
            Grid.SetColumn(remove, 2);
            Grid.SetColumnSpan(remove, 1);
            handle.HorizontalAlignment = HorizontalAlignment.Center;
            remove.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else
        {
            Grid.SetRow(text, 0);
            Grid.SetRowSpan(text, 2);
            Grid.SetColumn(text, 0);
            Grid.SetColumnSpan(text, 1);
            Grid.SetRow(handle, 0);
            Grid.SetRowSpan(handle, 2);
            Grid.SetColumn(handle, 1);
            Grid.SetColumnSpan(handle, 1);
            Grid.SetRow(remove, 0);
            Grid.SetRowSpan(remove, 2);
            Grid.SetColumn(remove, 2);
            Grid.SetColumnSpan(remove, 1);
            handle.HorizontalAlignment = HorizontalAlignment.Center;
            remove.HorizontalAlignment = HorizontalAlignment.Center;
        }
    }

    private static Grid? FindNamedGrid(DependencyObject root, string name)
        => FindNamed<Grid>(root, name);

    private static StackPanel? FindNamedStackPanel(DependencyObject root, string name)
        => FindNamed<StackPanel>(root, name);

    private static Button? FindNamedButton(DependencyObject root, string name)
        => FindNamed<Button>(root, name);

    private static T? FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T match && match.Name == name)
            return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            if (FindNamed<T>(VisualTreeHelper.GetChild(root, index), name) is { } found)
                return found;
        }
        return null;
    }

    private void RacePoolView_Unloaded(object sender, RoutedEventArgs e)
    {
        ClearDragState();
    }

    private void RacePoolView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            ClearDragState();
        }
    }

    private void DragHandle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not UIElement handle || _handleRegistrations.ContainsKey(handle))
        {
            return;
        }

        var kind = sender is FrameworkElement { DataContext: RaceMemberCard } ? DragItemKind.Member : DragItemKind.Pool;
        var registration = new HandleRegistration(handle, this, kind);
        handle.AddHandler(UIElement.PointerPressedEvent, registration.PointerPressedHandler, true);
        _handleRegistrations[handle] = registration;
    }

    private void DragHandle_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not UIElement handle || !_handleRegistrations.Remove(handle, out var registration))
        {
            return;
        }

        handle.RemoveHandler(UIElement.PointerPressedEvent, registration.PointerPressedHandler);
        if (_dragSession is { } session && ReferenceEquals(session.Handle, handle) &&
            _sessionState.Phase != RacePoolDragSessionPhase.Saving)
        {
            ClearDragState(session.Token);
        }
    }

    private void BeginPress(object sender, PointerRoutedEventArgs e, DragItemKind kind)
    {
        if (sender is not UIElement handle)
        {
            return;
        }

        var point = e.GetCurrentPoint(handle);
        if (!point.Properties.IsLeftButtonPressed || handle is not FrameworkElement element)
        {
            return;
        }

        var item = element.DataContext;
        if (kind == DragItemKind.Pool && item is not RacePoolCard ||
            kind == DragItemKind.Member && item is not RaceMemberCard)
        {
            return;
        }

        if (!_sessionState.TryBeginPress(out var token) || token is null)
        {
            WriteDiagnostic($"press-rejected-active kind={kind} phase={_sessionState.Phase}");
            e.Handled = true;
            return;
        }

        var sourceElement = FindCardElement(handle) ?? element;
        var anchor = e.GetCurrentPoint(sourceElement).Position;
        var pointerPosition = e.GetCurrentPoint(DragRoot).Position;
        var origin = sourceElement.TransformToVisual(DragRoot).TransformPoint(new Windows.Foundation.Point(0, 0));
        var session = DragSession.From(item!, kind, anchor, new Windows.Foundation.Point(pointerPosition.X - origin.X, pointerPosition.Y - origin.Y),
            pointerPosition, sourceElement, handle, e.Pointer, token, DragRoot.ActualWidth, DragRoot.ActualHeight);
        _dragSession = session;

        _releasingCapture = true;
        if (handle.PointerCaptures.Any(captured => captured.PointerId == e.Pointer.PointerId))
        {
            handle.ReleasePointerCapture(e.Pointer);
        }
        _releasingCapture = false;
        if (!DragRoot.CapturePointer(e.Pointer))
        {
            WriteDiagnostic($"capture-failed kind={kind} pointer={e.Pointer.PointerId}");
            ClearDragState(token);
            e.Handled = true;
            return;
        }

        WriteDiagnostic($"pressed kind={kind} pointer={e.Pointer.PointerId} anchor={anchor.X:0.##},{anchor.Y:0.##}");
        e.Handled = true;
    }

    private void DragRoot_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSession is not { } session || session.Pointer.PointerId != e.Pointer.PointerId ||
            !e.GetCurrentPoint(DragRoot).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var current = e.GetCurrentPoint(DragRoot).Position;
        var deltaX = current.X - session.PressPosition.X;
        var deltaY = current.Y - session.PressPosition.Y;
        if (_sessionState.Phase == RacePoolDragSessionPhase.Pressed &&
            _sessionState.TryBeginDragging(session.Token, deltaX, deltaY, DragThreshold))
        {
            session.SourceElement.Opacity = 0;
            DragPreviewTitle.Text = session.Item switch
            {
                RacePoolCard pool => pool.PublicModelId,
                RaceMemberCard member => member.Label,
                _ => string.Empty
            };
            DragPreviewDetail.Text = session.Item is RaceMemberCard memberCard ? memberCard.Detail : string.Empty;
            DragPreviewLayer.Visibility = Visibility.Visible;
            WriteDiagnostic($"dragging kind={session.Kind} token={session.Token}");
        }

        if (_sessionState.Phase == RacePoolDragSessionPhase.Dragging)
        {
            _lastDragPoint = current;
            if (_dragScrollViewer is null)
                for (DependencyObject? node = VisualTreeHelper.GetParent(this); node is not null; node = VisualTreeHelper.GetParent(node))
                    if (node is ScrollViewer scroll && scroll.ScrollableHeight > 0) { _dragScrollViewer = scroll; break; }
            if (_dragScrollViewer is { } viewer) _dragScrollPoint = e.GetCurrentPoint(viewer).Position;
            if (!_dragScrollTimer.IsEnabled) _dragScrollTimer.Start();
            PositionPreview(session, current);
            UpdateTarget(session, current);
            UpdateReorderPreview(session, current);
            e.Handled = true;
        }
    }

    private void DragScrollTimer_Tick(object? sender, object e)
    {
        if (_dragSession is not { } session || _sessionState.Phase != RacePoolDragSessionPhase.Dragging)
        {
            _dragScrollTimer.Stop();
            return;
        }
        if (_dragScrollViewer is not { } viewer) return;
        var point = _dragScrollPoint;
        if (point.X < 0 || point.X > viewer.ActualWidth) return;
        _lastDragPoint = viewer.TransformToVisual(DragRoot).TransformPoint(point);
        PositionPreview(session, _lastDragPoint);
        UpdateTarget(session, _lastDragPoint);
        UpdateReorderPreview(session, _lastDragPoint);
        var delta = point.Y < 48 && point.Y >= 0 ? -16 : point.Y > viewer.ActualHeight - 48 && point.Y <= viewer.ActualHeight ? 16 : 0;
        if (delta == 0) return;
        viewer.ChangeView(null, Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight), null, true);
    }

    private void DragRoot_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSession is not { } session || session.Pointer.PointerId != e.Pointer.PointerId)
        {
            return;
        }

        var point = e.GetCurrentPoint(DragRoot).Position;
        if (_sessionState.Phase == RacePoolDragSessionPhase.Dragging && _sessionState.TryBeginSaving(session.Token))
        {
            ReleaseRootCapture(session);
            _ = SaveDropAsync(session, point);
        }
        else
        {
            ClearDragState(session.Token);
        }
        e.Handled = true;
    }

    private void DragRoot_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSession is { } session && session.Pointer.PointerId == e.Pointer.PointerId &&
            _sessionState.Phase != RacePoolDragSessionPhase.Saving)
        {
            ClearDragState(session.Token);
        }
    }

    private void DragRoot_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_releasingCapture && _dragSession is { } session && session.Pointer.PointerId == e.Pointer.PointerId &&
            _sessionState.Phase != RacePoolDragSessionPhase.Saving)
        {
            WriteDiagnostic($"capture-lost kind={session.Kind}");
            ClearDragState(session.Token);
        }
    }

    private void DragRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_dragSession is { } session &&
            _sessionState.Phase != RacePoolDragSessionPhase.Saving &&
            (Math.Abs(session.RootWidth - e.NewSize.Width) > 0.5 || Math.Abs(session.RootHeight - e.NewSize.Height) > 0.5))
        {
            ClearDragState(session.Token);
        }
    }

    private void PositionPreview(DragSession session, Windows.Foundation.Point pointer)
    {
        var left = pointer.X - session.AnchorInRoot.X;
        var top = pointer.Y - session.AnchorInRoot.Y;
        Canvas.SetLeft(DragPreviewCard, left);
        Canvas.SetTop(DragPreviewCard, top);
    }

    private void UpdateTarget(DragSession session, Windows.Foundation.Point rootPoint)
    {
        session.TargetIndex = null;
        if (session.Kind == DragItemKind.Pool)
        {
            if (TryGetListPoint(PoolList, rootPoint, out var listPoint))
            {
                var sourceIndex = Items.IndexOf(session.Pool!);
                if (sourceIndex >= 0)
                {
                    session.TargetIndex = AdjustInsertionIndex(sourceIndex, InsertionIndex(PoolList, listPoint));
                }
            }
            return;
        }

        if (session.Member is not { } member || session.SourceGroup is not { } group)
        {
            return;
        }

        var targetList = FindMemberListAt(rootPoint, session.SourcePoolId, group);
        if (targetList is null || targetList.Tag is not RacePoolCard targetPool)
        {
            return;
        }
        var targetGroup = GroupFor(targetList, targetPool, member);
        if (!RacePoolDragRules.IsMatchingStage(ToStage(group), ToStage(targetGroup)) ||
            !TryGetListPoint(targetList, rootPoint, out var memberPoint))
        {
            return;
        }
        var collection = CollectionFor(targetPool, targetGroup);
        var memberSourceIndex = collection.IndexOf(member);
        if (memberSourceIndex >= 0)
        {
            session.TargetIndex = AdjustInsertionIndex(memberSourceIndex, InsertionIndex(targetList, memberPoint));
        }
    }

    private void UpdateReorderPreview(DragSession session, Windows.Foundation.Point rootPoint)
    {
        ListView? list = session.Kind == DragItemKind.Pool
            ? PoolList
            : session.SourceGroup is { } group ? FindMemberListAt(rootPoint, session.SourcePoolId, group) : null;
        var sourceIndex = list?.Items.IndexOf(session.Item) ?? -1;
        var targetIndex = session.TargetIndex;
        var source = sourceIndex >= 0 ? list!.ContainerFromIndex(sourceIndex) as FrameworkElement : null;
        var height = source?.ActualHeight ?? 0;
        var active = new HashSet<FrameworkElement>();
        if (list is not null && sourceIndex >= 0 && targetIndex is { } target && height > 0)
        {
            for (var index = 0; index < list.Items.Count; index++)
            {
                if (list.ContainerFromIndex(index) is not FrameworkElement container || index == sourceIndex)
                    continue;
                var offset = RacePoolDragRules.PreviewOffset(sourceIndex, target, index, height);
                if (offset == 0)
                    continue;
                active.Add(container);
                session.Preview.SetOffset(container, offset);
            }
        }
        for (var index = 0; list is not null && index < list.Items.Count; index++)
            if (list.ContainerFromIndex(index) is FrameworkElement element && !active.Contains(element))
                session.Preview.SetOffset(element, 0);
        if (list is null) session.Preview.Restore();
    }

    private async Task SaveDropAsync(DragSession session, Windows.Foundation.Point rootPoint)
    {
        RacePoolReorderResult? result = null;
        try
        {
            UpdateTarget(session, rootPoint);
            if (session.TargetIndex is not { } targetIndex)
            {
                return;
            }

            if (session.Kind == DragItemKind.Pool)
            {
                var sourceIndex = Items.IndexOf(session.Pool!);
                var proposed = Items.Select(static item => item.Pool.Id).ToList();
                proposed.RemoveAt(sourceIndex);
                proposed.Insert(Math.Clamp(targetIndex, 0, proposed.Count), session.SourcePoolId);
                var current = Items.Select(static item => item.Pool.Id).ToArray();
                if (!RacePoolDragRules.ValidateDrop(DragKind.Pool, [session.SourcePoolId], proposed, current).IsValid)
                    return;

                result = await RequestReorderAsync(new RacePoolReorderRequestedEventArgs(
                    RacePoolReorderKind.Pool, session.SourcePoolId, null, null, null, null, targetIndex));
            }
            else if (session.Member is { } member && session.SourceGroup is { } group)
            {
                var collection = CollectionFor(member.PoolCard, group);
                var sourceIndex = collection.IndexOf(member);
                var proposed = collection.Select(static item => item.Source.Id).ToList();
                proposed.RemoveAt(sourceIndex);
                proposed.Insert(Math.Clamp(targetIndex, 0, proposed.Count), member.Source.Id);
                var current = collection.Select(static item => item.Source.Id).ToArray();
                if (!RacePoolDragRules.ValidateDrop(DragKind.Member, [member.Source.Id], proposed, current,
                        session.SourcePoolId, session.SourcePoolId, ToStage(group), ToStage(group)).IsValid)
                    return;

                result = await RequestReorderAsync(new RacePoolReorderRequestedEventArgs(
                    RacePoolReorderKind.Member, session.SourcePoolId, member.Source.Id, group,
                    session.SourcePoolId, group, targetIndex));
            }
        }
        catch (Exception exception)
        {
            WriteDiagnostic($"save-failed token={session.Token} error={exception.GetType().Name}");
        }
        finally
        {
            if (_sessionState.End(session.Token))
            {
                ResetDragVisual(session);
                _dragSession = null;
                if (result is { Saved: true } saved)
                {
                    ApplyReorderResult(session, saved);
                }
            }
        }
    }

    private ListView? FindMemberListAt(Windows.Foundation.Point rootPoint, string poolId, RacePoolMemberGroup group)
    {
        foreach (var list in DescendantElements<ListView>(DragRoot))
        {
            if (list.Tag is not RacePoolCard pool || !string.Equals(pool.Pool.Id, poolId, StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(list.ItemsSource, CollectionFor(pool, group)) || !TryGetListPoint(list, rootPoint, out _))
            {
                continue;
            }
            return list;
        }
        return null;
    }

    private static IEnumerable<T> DescendantElements<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
            yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var child in DescendantElements<T>(VisualTreeHelper.GetChild(root, index)))
                yield return child;
        }
    }

    private bool TryGetListPoint(FrameworkElement list, Windows.Foundation.Point rootPoint, out Windows.Foundation.Point listPoint)
    {
        listPoint = DragRoot.TransformToVisual(list).TransformPoint(rootPoint);
        return list.Visibility == Visibility.Visible && list.ActualWidth > 0 && list.ActualHeight > 0 &&
               listPoint.X >= 0 && listPoint.Y >= 0 && listPoint.X <= list.ActualWidth && listPoint.Y <= list.ActualHeight;
    }

    private void ReleaseRootCapture(DragSession session)
    {
        _releasingCapture = true;
        DragRoot.ReleasePointerCapture(session.Pointer);
        _releasingCapture = false;
    }

    private static FrameworkElement? FindCardElement(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { Name: "PoolCardBorder" or "MemberCardBorder" } card)
                return card;
        }
        return null;
    }

    private async Task<RacePoolReorderResult?> RequestReorderAsync(RacePoolReorderRequestedEventArgs args)
    {
        var handler = ReorderRequested;
        if (handler is null)
        {
            return null;
        }

        var completion = new TaskCompletionSource<RacePoolReorderResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        args.SetCompletion(completion);
        handler(this, args);
        return await completion.Task;
    }

    private void MovePool(RacePoolCard card, int targetIndex)
    {
        var sourceIndex = Items.IndexOf(card);
        if (sourceIndex < 0 || Items.Count == 0)
        {
            return;
        }

        var finalIndex = Math.Clamp(targetIndex, 0, Items.Count - 1);
        if (sourceIndex != finalIndex)
        {
            Items.Move(sourceIndex, finalIndex);
        }
    }

    private static void MoveMember(RaceMemberCard member, ObservableCollection<RaceMemberCard> collection, int targetIndex)
    {
        var sourceIndex = collection.IndexOf(member);
        if (sourceIndex < 0 || collection.Count == 0)
        {
            return;
        }

        var finalIndex = Math.Clamp(targetIndex, 0, collection.Count - 1);
        if (sourceIndex != finalIndex)
        {
            collection.Move(sourceIndex, finalIndex);
        }
    }

    private int InsertionIndex(ListView list, Windows.Foundation.Point point)
    {
        var lastVisibleIndex = -1;
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ContainerFromIndex(index) is not FrameworkElement container)
                continue;
            var origin = container.TransformToVisual(list).TransformPoint(new Windows.Foundation.Point(0, 0));
            origin.Y -= _dragSession?.Preview.CurrentOffset(container) ?? 0;
            if (point.Y < origin.Y + container.ActualHeight / 2)
                return index;
            lastVisibleIndex = index;
        }
        return lastVisibleIndex < 0 ? 0 : lastVisibleIndex + 1;
    }

    private static int AdjustInsertionIndex(int sourceIndex, int insertionIndex)
        => sourceIndex >= 0 && sourceIndex < insertionIndex ? insertionIndex - 1 : insertionIndex;

    private static RacePoolMemberGroup GroupFor(ListView list, RacePoolCard pool, RaceMemberCard member)
        => ReferenceEquals(list.ItemsSource, pool.FallbackMembers)
            ? RacePoolMemberGroup.Fallback
            : RacePoolMemberGroup.Competition;

    private static ObservableCollection<RaceMemberCard> CollectionFor(RacePoolCard pool, RacePoolMemberGroup group)
        => group == RacePoolMemberGroup.Fallback ? pool.FallbackMembers : pool.CompetitionMembers;

    private static RaceMemberStage ToStage(RacePoolMemberGroup group)
        => group == RacePoolMemberGroup.Fallback ? RaceMemberStage.Fallback : RaceMemberStage.Competition;

    private void CompetitionAdd_Click(object sender, RoutedEventArgs e)
        => RaiseAdd(sender, RacePoolMemberGroup.Competition);

    private void FallbackAdd_Click(object sender, RoutedEventArgs e)
        => RaiseAdd(sender, RacePoolMemberGroup.Fallback);

    private void RaiseAdd(object sender, RacePoolMemberGroup group)
    {
        if (sender is FrameworkElement { Tag: RacePoolCard card })
        {
            AddMembersRequested?.Invoke(this, new RacePoolAddMembersRequestedEventArgs(card.Pool.Id, card.Source.Id, group));
        }
    }

    private void PoolCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var source = e.OriginalSource as DependencyObject;
             source is not null && !ReferenceEquals(source, sender);
             source = VisualTreeHelper.GetParent(source))
        {
            if (source is ButtonBase or ToggleSwitch or ListView)
            {
                e.Handled = true;
                return;
            }
        }

        if (sender is FrameworkElement { Tag: RacePoolCard card })
        {
            EditRequested?.Invoke(this, new RacePoolEditRequestedEventArgs(card.Source.Id));
            e.Handled = true;
        }
    }

    private void MemberRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RaceMemberCard member })
        {
            RemoveMemberRequested?.Invoke(this, new RacePoolRemoveMemberRequestedEventArgs(
                member.PoolCard.Pool.Id, member.PoolCard.Source.Id, member.Source.Id));
        }
    }

    private void DeletePool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RacePoolCard card })
        {
            DeletePoolRequested?.Invoke(this, new RacePoolDeleteRequestedEventArgs(card.Pool.Id, card.Source.Id));
        }
    }

    private void TogglePool_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch toggle && toggle.Tag is RacePoolCard card)
        {
            TogglePoolRequested?.Invoke(this, new RacePoolToggleRequestedEventArgs(card.Pool.Id, card.Source.Id, toggle.IsOn));
        }
    }

    private void UnknownCapabilities_Toggled(object sender, RoutedEventArgs e)
        => RaiseSetting(sender, RacePoolSetting.UnknownCapabilities);

    private void InternalReuse_Toggled(object sender, RoutedEventArgs e)
        => RaiseSetting(sender, RacePoolSetting.InternalReuse);

    private void RaiseSetting(object sender, RacePoolSetting setting)
    {
        if (sender is ToggleSwitch toggle && toggle.Tag is RacePoolCard card)
        {
            SettingToggledRequested?.Invoke(this, new RacePoolSettingToggledEventArgs(
                card.Pool.Id, card.Source.Id, setting, toggle.IsOn));
        }
    }

    private void ClearDragState()
        => ClearDragState(_dragSession?.Token ?? _sessionState.CurrentToken);

    private void ClearDragState(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !_sessionState.IsCurrent(token))
        {
            return;
        }

        var session = _dragSession;
        if (session is null || !string.Equals(session.Token, token, StringComparison.Ordinal))
        {
            _sessionState.End(token);
            return;
        }

        _dragSession = null;
        ResetDragVisual(session);
        _releasingCapture = true;
        DragRoot.ReleasePointerCapture(session.Pointer);
        _releasingCapture = false;
        _sessionState.End(token);
    }

    private void ResetDragVisual(DragSession session)
    {
        session.Preview.Restore();
        _dragScrollTimer.Stop();
        _dragScrollViewer = null;
        session.SourceElement.Opacity = session.SourceOpacity;
        DragPreviewLayer.Visibility = Visibility.Collapsed;
        session.TargetIndex = null;
    }

    private void ApplyReorderResult(DragSession session, RacePoolReorderResult result)
    {
        if (session.Kind == DragItemKind.Pool && session.Pool is { } pool)
        {
            MovePool(pool, result.TargetIndex);
            return;
        }

        if (session.Member is { } member && result.UpdatedPool is { } updatedPool)
        {
            member.PoolCard.ApplyPool(updatedPool);
        }
    }

    private sealed class DragSession(
        DragItemKind kind,
        string sourcePoolId,
        RacePoolCard? pool,
        RaceMemberCard? member,
        RacePoolMemberGroup? sourceGroup,
        object item,
        Windows.Foundation.Point anchor,
        Windows.Foundation.Point anchorInRoot,
        Windows.Foundation.Point pressPosition,
        FrameworkElement sourceElement,
        UIElement handle,
        Pointer pointer,
        string token,
        double rootWidth,
        double rootHeight)
    {
        public DragItemKind Kind { get; } = kind;
        public string SourcePoolId { get; } = sourcePoolId;
        public RacePoolCard? Pool { get; } = pool;
        public RaceMemberCard? Member { get; } = member;
        public RacePoolMemberGroup? SourceGroup { get; } = sourceGroup;
        public object Item { get; } = item;
        public Windows.Foundation.Point Anchor { get; } = anchor;
        public Windows.Foundation.Point AnchorInRoot { get; } = anchorInRoot;
        public Windows.Foundation.Point PressPosition { get; } = pressPosition;
        public FrameworkElement SourceElement { get; } = sourceElement;
        public UIElement Handle { get; } = handle;
        public Pointer Pointer { get; } = pointer;
        public string Token { get; } = token;
        public double RootWidth { get; } = rootWidth;
        public double RootHeight { get; } = rootHeight;
        public double SourceOpacity { get; } = sourceElement.Opacity;
        public int? TargetIndex { get; set; }
        public ReorderPreviewAnimator Preview { get; } = new();

        public static DragSession From(object item, DragItemKind kind, Windows.Foundation.Point anchor,
            Windows.Foundation.Point anchorInRoot, Windows.Foundation.Point pressPosition, FrameworkElement sourceElement, UIElement handle,
            Pointer pointer, string token, double rootWidth, double rootHeight)
            => item switch
            {
                RacePoolCard pool => new DragSession(kind, pool.Pool.Id, pool, null, null, item, anchor, anchorInRoot,
                    pressPosition, sourceElement, handle, pointer, token, rootWidth, rootHeight),
                RaceMemberCard member => new DragSession(kind, member.PoolCard.Pool.Id, null, member,
                    member.PoolCard.FallbackMembers.Contains(member)
                        ? RacePoolMemberGroup.Fallback
                        : RacePoolMemberGroup.Competition,
                    item, anchor, anchorInRoot, pressPosition, sourceElement, handle, pointer, token, rootWidth, rootHeight),
                _ => throw new ArgumentOutOfRangeException(nameof(item))
            };
    }

    private sealed class HandleRegistration(UIElement handle, RacePoolView owner, DragItemKind kind)
    {
        public PointerEventHandler PointerPressedHandler { get; } = (_, e) => owner.BeginPress(handle, e, kind);
    }

    private enum DragItemKind { Pool, Member }
}

public enum RacePoolMemberGroup { Competition, Fallback }
public enum RacePoolSetting { UnknownCapabilities, InternalReuse }
public enum RacePoolReorderKind { Pool, Member }

public sealed record RacePoolReorderResult(bool Saved, int TargetIndex, StoredRacePool? UpdatedPool);

public sealed record RacePoolEditRequestedEventArgs(string ExposedModelId);
public sealed record RacePoolAddMembersRequestedEventArgs(string PoolId, string ExposedModelId, RacePoolMemberGroup Group);
public sealed record RacePoolRemoveMemberRequestedEventArgs(string PoolId, string ExposedModelId, string MemberId);
public sealed record RacePoolDeleteRequestedEventArgs(string PoolId, string ExposedModelId);
public sealed record RacePoolToggleRequestedEventArgs(string PoolId, string ExposedModelId, bool IsEnabled);
public sealed record RacePoolSettingToggledEventArgs(string PoolId, string ExposedModelId, RacePoolSetting Setting, bool IsEnabled);

public sealed class RacePoolReorderRequestedEventArgs : EventArgs
{
    private TaskCompletionSource<RacePoolReorderResult?>? _completion;

    internal RacePoolReorderRequestedEventArgs(
        RacePoolReorderKind kind,
        string sourcePoolId,
        string? memberId,
        RacePoolMemberGroup? sourceGroup,
        string? targetPoolId,
        RacePoolMemberGroup? targetGroup,
        int targetIndex)
    {
        Kind = kind;
        SourcePoolId = sourcePoolId;
        MemberId = memberId;
        SourceGroup = sourceGroup;
        TargetPoolId = targetPoolId;
        TargetGroup = targetGroup;
        TargetIndex = targetIndex;
    }

    public RacePoolReorderKind Kind { get; }
    public string SourcePoolId { get; }
    public string? MemberId { get; }
    public RacePoolMemberGroup? SourceGroup { get; }
    public string? TargetPoolId { get; }
    public RacePoolMemberGroup? TargetGroup { get; }
    public int TargetIndex { get; }

    public void Complete(bool saved, StoredRacePool? updatedPool = null)
        => _completion?.TrySetResult(new RacePoolReorderResult(saved, TargetIndex, updatedPool));

    internal void SetCompletion(TaskCompletionSource<RacePoolReorderResult?> completion)
        => _completion = completion;
}
