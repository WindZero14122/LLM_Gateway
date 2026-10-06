using System.Collections.ObjectModel;
using LLMGateway.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;

namespace LLMGateway.App.Controls;

public sealed partial class RacePoolView : UserControl
{
    private const double DragThreshold = 8;
    private const string LocalDragFormat = "application/x-llmgateway-racepool-drag";
    private readonly Dictionary<UIElement, PressState> _presses = new();
    private readonly Dictionary<UIElement, HandleRegistration> _handleRegistrations = new();
    private readonly RacePoolDragSessionState _sessionState = new();
    private DragSession? _dragSession;
    private UIElement? _dropCompletedHandle;
    private string? _dropCompletedToken;
    private bool _reorderPending;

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
        Unloaded += RacePoolView_Unloaded;
        KeyDown += RacePoolView_KeyDown;
        SizeChanged += RacePoolView_SizeChanged;
        ApplyAvailableWidth(ActualWidth);
    }

    public ObservableCollection<RacePoolCard> Items { get; } = new();

    public void SetItems(IEnumerable<RacePoolCard> items)
    {
        ArgumentNullException.ThrowIfNull(items);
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

        var footer = width >= 720 ? Orientation.Horizontal : Orientation.Vertical;
        var settings = width >= 480 ? Orientation.Horizontal : Orientation.Vertical;
        foreach (var item in Items)
        {
            if (PoolList.ContainerFromItem(item) is DependencyObject container)
            {
                SetNamedOrientation(container, "FooterPanel", footer);
                SetNamedOrientation(container, "SettingsPanel", settings);
                SetNamedOrientation(container, "PoolActionsPanel", Orientation.Horizontal);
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
        if (args.InRecycleQueue || args.ItemContainer is null)
            return;
        ApplyMemberLayout(args.ItemContainer, sender.ActualWidth);
    }

    private void ApplyContainerLayout(DependencyObject container, double width)
    {
        var footer = width >= 720 ? Orientation.Horizontal : Orientation.Vertical;
        var settings = width >= 480 ? Orientation.Horizontal : Orientation.Vertical;
        SetNamedOrientation(container, "FooterPanel", footer);
        SetNamedOrientation(container, "SettingsPanel", settings);
        SetNamedOrientation(container, "PoolActionsPanel", Orientation.Horizontal);
    }

    private static void ApplyMemberLayout(DependencyObject root, double width)
    {
        var grid = FindNamedGrid(root, "MemberRowGrid");
        var text = FindNamedStackPanel(root, "MemberTextPanel");
        var remove = FindNamedButton(root, "MemberRemoveButton");
        if (grid is null || text is null || remove is null)
            return;

        var narrow = width < 360;
        if (narrow)
        {
            Grid.SetRow(text, 0);
            Grid.SetColumn(text, 1);
            Grid.SetColumnSpan(text, 2);
            Grid.SetRow(remove, 1);
            Grid.SetColumn(remove, 1);
            Grid.SetColumnSpan(remove, 2);
            remove.HorizontalAlignment = HorizontalAlignment.Right;
        }
        else
        {
            Grid.SetRow(text, 0);
            Grid.SetRowSpan(text, 2);
            Grid.SetColumn(text, 1);
            Grid.SetColumnSpan(text, 1);
            Grid.SetRow(remove, 0);
            Grid.SetRowSpan(remove, 2);
            Grid.SetColumn(remove, 2);
            Grid.SetColumnSpan(remove, 1);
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
        handle.AddHandler(UIElement.PointerMovedEvent, registration.PointerMovedHandler, true);
        handle.AddHandler(UIElement.PointerReleasedEvent, registration.PointerReleasedHandler, true);
        handle.AddHandler(UIElement.PointerCanceledEvent, registration.PointerCanceledHandler, true);
        handle.AddHandler(UIElement.PointerCaptureLostEvent, registration.PointerCaptureLostHandler, true);
        _handleRegistrations[handle] = registration;
    }

    private void DragHandle_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not UIElement handle || !_handleRegistrations.Remove(handle, out var registration))
        {
            return;
        }

        handle.RemoveHandler(UIElement.PointerPressedEvent, registration.PointerPressedHandler);
        handle.RemoveHandler(UIElement.PointerMovedEvent, registration.PointerMovedHandler);
        handle.RemoveHandler(UIElement.PointerReleasedEvent, registration.PointerReleasedHandler);
        handle.RemoveHandler(UIElement.PointerCanceledEvent, registration.PointerCanceledHandler);
        handle.RemoveHandler(UIElement.PointerCaptureLostEvent, registration.PointerCaptureLostHandler);
        ClearPress(handle);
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

        ClearPresses();
        var token = _sessionState.BeginPress();
        var sourceElement = FindCardElement(handle) ?? element;
        var anchor = e.GetCurrentPoint(sourceElement).Position;
        _presses[handle] = new PressState(e.Pointer, anchor, item!, kind, sourceElement, token);
        var alreadyCaptured = handle.PointerCaptures.Any(captured => captured.PointerId == e.Pointer.PointerId);
        if (!alreadyCaptured && !handle.CapturePointer(e.Pointer))
        {
            WriteDiagnostic($"capture-failed kind={kind} pointer={e.Pointer.PointerId}");
            ClearPress(handle);
            e.Handled = true;
            return;
        }

        WriteDiagnostic($"pressed kind={kind} pointer={e.Pointer.PointerId} already-captured={alreadyCaptured} anchor={anchor.X:0.##},{anchor.Y:0.##}");
        e.Handled = true;
    }

    private async Task MoveHandleAsync(object sender, PointerRoutedEventArgs e, DragItemKind kind)
    {
        if (sender is not UIElement handle || !_presses.TryGetValue(handle, out var press) ||
            press.Kind != kind || press.Pointer.PointerId != e.Pointer.PointerId ||
            !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var current = e.GetCurrentPoint(press.SourceElement).Position;
        var deltaX = current.X - press.Position.X;
        var deltaY = current.Y - press.Position.Y;
        if (!_sessionState.TryBeginStarting(press.Token, deltaX, deltaY, DragThreshold))
        {
            return;
        }

        _dragSession = DragSession.From(press.Item, press.Kind, press.Position, press.SourceElement, press.Token);
        try
        {
            _presses.Remove(handle);
            _dropCompletedHandle = handle;
            _dropCompletedToken = press.Token;
            handle.ReleasePointerCapture(press.Pointer);
            WriteDiagnostic($"starting kind={kind} token={press.Token}");
            var operation = await handle.StartDragAsync(e.GetCurrentPoint(press.SourceElement));
            if (operation == DataPackageOperation.None)
            {
                WriteDiagnostic($"start-returned-none kind={kind} token={press.Token}");
                if (_sessionState.IsCurrent(press.Token))
                {
                    ClearDragState(press.Token);
                }
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"竞争池拖拽启动失败: {exception.Message}");
            WriteDiagnostic($"start-failed kind={kind} token={press.Token} error={exception.GetType().Name}:{exception.Message}");
            ClearDragState(press.Token);
        }
    }

    private void DragHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
        => EndPress(sender, e.Pointer);

    private void DragHandle_PointerCanceled(object sender, PointerRoutedEventArgs e)
        => EndPress(sender, e.Pointer);

    private void DragHandle_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement handle)
        {
            WriteDiagnostic($"capture-lost kind={DescribeDataType(handle)}");
            ClearPress(handle);
        }
    }

    private void DragHandle_DropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        WriteDiagnostic($"drop-completed status={args.DropResult}");
        if (!ReferenceEquals(sender, _dropCompletedHandle) ||
            !string.Equals(_dropCompletedToken, _dragSession?.Token, StringComparison.Ordinal))
        {
            WriteDiagnostic("drop-completed-stale");
            return;
        }

        if (_reorderPending)
        {
            WriteDiagnostic("drop-completed-deferred-for-save");
            return;
        }

        ClearDragState(_dropCompletedToken);
    }

    private void EndPress(object sender, Pointer pointer)
    {
        if (sender is UIElement handle && _presses.TryGetValue(handle, out var press) &&
            press.Pointer.PointerId == pointer.PointerId)
        {
            ClearPress(handle);
        }
    }

    private async void PoolHandle_DragStarting(UIElement sender, DragStartingEventArgs e)
    {
        var session = _dragSession;
        var deferral = e.GetDeferral();
        try
        {
            if (session is null || session.Kind != DragItemKind.Pool)
            {
                WriteDiagnostic("drag-starting-rejected-pool");
                e.Cancel = true;
                return;
            }

            e.Data.SetData(LocalDragFormat, session.Token);
            e.AllowedOperations = DataPackageOperation.Move;
            await TryPrepareDragVisualAsync(e, session);
            _sessionState.TryBeginDragging(session.Token);
            WriteDiagnostic($"drag-starting kind=Pool token={session.Token}");
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"竞争池拖拽启动数据准备失败: {exception.Message}");
            WriteDiagnostic($"drag-starting-failed kind=Pool error={exception.GetType().Name}:{exception.Message}");
            e.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void MemberHandle_DragStarting(UIElement sender, DragStartingEventArgs e)
    {
        var session = _dragSession;
        var deferral = e.GetDeferral();
        try
        {
            if (session is null || session.Kind != DragItemKind.Member)
            {
                WriteDiagnostic("drag-starting-rejected-member");
                e.Cancel = true;
                return;
            }

            e.Data.SetData(LocalDragFormat, session.Token);
            e.AllowedOperations = DataPackageOperation.Move;
            await TryPrepareDragVisualAsync(e, session);
            _sessionState.TryBeginDragging(session.Token);
            WriteDiagnostic($"drag-starting kind=Member token={session.Token}");
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"竞争池成员拖拽启动数据准备失败: {exception.Message}");
            WriteDiagnostic($"drag-starting-failed kind=Member error={exception.GetType().Name}:{exception.Message}");
            e.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static async Task TryPrepareDragVisualAsync(DragStartingEventArgs e, DragSession session)
    {
        var source = session.SourceElement;
        try
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(source);
            var pixels = await bitmap.GetPixelsAsync();
            using var softwareBitmap = SoftwareBitmap.CreateCopyFromBuffer(
                pixels, BitmapPixelFormat.Bgra8, bitmap.PixelWidth, bitmap.PixelHeight,
                BitmapAlphaMode.Premultiplied);
            var scaleX = source.ActualWidth > 0 ? bitmap.PixelWidth / source.ActualWidth : 1d;
            var scaleY = source.ActualHeight > 0 ? bitmap.PixelHeight / source.ActualHeight : 1d;
            e.DragUI.SetContentFromSoftwareBitmap(softwareBitmap, new Windows.Foundation.Point(
                Math.Clamp(session.Anchor.X * scaleX, 0, bitmap.PixelWidth),
                Math.Clamp(session.Anchor.Y * scaleY, 0, bitmap.PixelHeight)));
            WriteDiagnostic($"visual-ready kind={session.Kind} size={bitmap.PixelWidth}x{bitmap.PixelHeight}");
        }
        catch (Exception exception)
        {
            WriteDiagnostic($"visual-fallback kind={session.Kind} error={exception.GetType().Name}:{exception.Message}");
        }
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

    private void PoolList_DragOver(object sender, DragEventArgs e)
    {
        if (IsCurrentLocalDrag(e, DragItemKind.Pool))
        {
            e.AcceptedOperation = DataPackageOperation.Move;
        }
    }

    private void DropTarget_DragLeave(object sender, DragEventArgs e)
    {
        var point = e.GetPosition(this);
        if (point.X < 0 || point.Y < 0 || point.X > ActualWidth || point.Y > ActualHeight)
        {
            WriteDiagnostic("drag-left-view");
        }
    }

    private void MemberList_DragOver(object sender, DragEventArgs e)
    {
        if (sender is ListView { Tag: RacePoolCard targetPool } targetList &&
            IsCurrentLocalDrag(e, DragItemKind.Member) &&
            _dragSession is { Member: { } member } session &&
            session.SourcePoolId == targetPool.Pool.Id &&
            session.SourceGroup is { } sourceGroup &&
            RacePoolDragRules.IsMatchingStage(ToStage(sourceGroup), ToStage(GroupFor(targetList, targetPool, member))))
        {
            e.AcceptedOperation = DataPackageOperation.Move;
        }
    }

    private bool IsCurrentLocalDrag(DragEventArgs e, DragItemKind kind)
        => _dragSession is { } session && session.Kind == kind && e.DataView.Contains(LocalDragFormat);

    private async void PoolList_Drop(object sender, DragEventArgs e)
    {
        if (_reorderPending ||
            _dragSession is not { Kind: DragItemKind.Pool } session ||
            !IsCurrentLocalDrag(e, DragItemKind.Pool))
        {
            return;
        }

        _reorderPending = true;
        var deferral = e.GetDeferral();
        try
        {
            if (!await IsCurrentLocalDragAsync(e, DragItemKind.Pool, session) ||
                !_sessionState.IsCurrent(session.Token) ||
                !ReferenceEquals(_dragSession, session))
            {
                return;
            }

            var sourceIndex = Items.IndexOf(session.Pool!);
            if (sourceIndex < 0)
            {
                return;
            }

            var insertionIndex = InsertionIndex(PoolList, e.GetPosition(PoolList));
            var index = AdjustInsertionIndex(sourceIndex, insertionIndex);
            var proposedOrder = Items.Select(static item => item.Pool.Id).ToList();
            proposedOrder.RemoveAt(sourceIndex);
            proposedOrder.Insert(Math.Clamp(index, 0, proposedOrder.Count), session.SourcePoolId);
            var currentOrder = Items.Select(static item => item.Pool.Id).ToArray();
            if (!RacePoolDragRules.ValidateDrop(DragKind.Pool, [session.SourcePoolId], proposedOrder, currentOrder).IsValid)
            {
                return;
            }

            e.AcceptedOperation = DataPackageOperation.Move;
            await RequestReorderAsync(new RacePoolReorderRequestedEventArgs(
                RacePoolReorderKind.Pool, session.SourcePoolId, null, null, null, null, index),
                () => MovePool(session.Pool!, index));
        }
        finally
        {
            _reorderPending = false;
            ClearDragState(session.Token);
            deferral.Complete();
        }
    }

    private async void MemberList_Drop(object sender, DragEventArgs e)
    {
        if (_reorderPending ||
            sender is not ListView { Tag: RacePoolCard targetPool } targetList ||
            _dragSession is not { Kind: DragItemKind.Member, Member: { } member } session ||
            !IsCurrentLocalDrag(e, DragItemKind.Member) ||
            session.SourcePoolId != targetPool.Pool.Id)
        {
            return;
        }

        _reorderPending = true;
        var deferral = e.GetDeferral();
        try
        {
            if (!await IsCurrentLocalDragAsync(e, DragItemKind.Member, session) ||
                !_sessionState.IsCurrent(session.Token) ||
                !ReferenceEquals(_dragSession, session))
            {
                return;
            }

            var targetGroup = GroupFor(targetList, targetPool, member);
            if (session.SourceGroup != targetGroup)
            {
                return;
            }

            var collection = CollectionFor(targetPool, targetGroup);
            var sourceIndex = collection.IndexOf(member);
            if (sourceIndex < 0)
            {
                return;
            }

            var insertionIndex = InsertionIndex(targetList, e.GetPosition(targetList));
            var index = AdjustInsertionIndex(sourceIndex, insertionIndex);
            var proposedOrder = collection.Select(static item => item.Source.Id).ToList();
            proposedOrder.RemoveAt(sourceIndex);
            proposedOrder.Insert(Math.Clamp(index, 0, proposedOrder.Count), member.Source.Id);
            var currentOrder = collection.Select(static item => item.Source.Id).ToArray();
            var validation = RacePoolDragRules.ValidateDrop(
                DragKind.Member,
                [member.Source.Id],
                proposedOrder,
                currentOrder,
                session.SourcePoolId,
                targetPool.Pool.Id,
                ToStage(session.SourceGroup!.Value),
                ToStage(targetGroup));
            if (!validation.IsValid)
            {
                return;
            }

            e.AcceptedOperation = DataPackageOperation.Move;
            await RequestReorderAsync(new RacePoolReorderRequestedEventArgs(
                RacePoolReorderKind.Member, session.SourcePoolId, member.Source.Id,
                session.SourceGroup, targetPool.Pool.Id, targetGroup, index),
                () => MoveMember(member, collection, index));
            // MainPage applies the authoritative snapshot after a successful
            // save. Do not move the stale member reference a second time.
        }
        finally
        {
            _reorderPending = false;
            ClearDragState(session.Token);
            deferral.Complete();
        }
    }

    private async Task<bool> RequestReorderAsync(RacePoolReorderRequestedEventArgs args, Action applyMove)
    {
        var handler = ReorderRequested;
        if (handler is null)
        {
            return false;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        args.SetCompletion(completion);
        handler(this, args);
        if (!await completion.Task)
        {
            return false;
        }

        applyMove();
        return true;
    }

    private static async Task<bool> IsCurrentLocalDragAsync(DragEventArgs e, DragItemKind kind, DragSession session)
    {
        if (session.Kind != kind || !e.DataView.Contains(LocalDragFormat))
        {
            return false;
        }

        try
        {
            var token = await e.DataView.GetDataAsync(LocalDragFormat);
            return string.Equals(token as string, session.Token, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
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

    private static int InsertionIndex(ListView list, Windows.Foundation.Point point)
    {
        var bounds = new List<RacePoolItemBounds>(list.Items.Count);
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ContainerFromIndex(index) is not FrameworkElement container)
            {
                continue;
            }

            var origin = container.TransformToVisual(list).TransformPoint(new Windows.Foundation.Point(0, 0));
            var id = list.Items[index] switch
            {
                RacePoolCard pool => pool.Pool.Id,
                RaceMemberCard member => member.Source.Id,
                _ => index.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            bounds.Add(new RacePoolItemBounds(id, origin.Y, origin.Y + container.ActualHeight));
        }

        return RacePoolDragRules.GetInsertionIndex(point.Y, bounds);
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

    private void ClearPresses()
    {
        foreach (var pair in _presses.ToArray())
        {
            ClearPress(pair.Key);
        }
    }

    private void ClearPress(UIElement handle)
    {
        if (!_presses.Remove(handle, out var press))
        {
            return;
        }

        handle.ReleasePointerCapture(press.Pointer);
        if (_sessionState.Phase != RacePoolDragSessionPhase.Starting)
        {
            _sessionState.End(press.Token);
        }
    }

    private void ClearDragState()
        => ClearDragState(_dragSession?.Token);

    private void ClearDragState(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            ClearPresses();
            return;
        }

        if (!_sessionState.IsCurrent(token))
        {
            return;
        }

        _dragSession = null;
        _dropCompletedHandle = null;
        _dropCompletedToken = null;
        ClearPresses();
        _sessionState.End(token);
    }

    private static string DescribeDataType(UIElement handle)
        => handle is FrameworkElement { DataContext: RaceMemberCard } ? "member" : "pool";

    private sealed record PressState(
        Pointer Pointer,
        Windows.Foundation.Point Position,
        object Item,
        DragItemKind Kind,
        FrameworkElement SourceElement,
        string Token);

    private sealed record DragSession(
        DragItemKind Kind,
        string SourcePoolId,
        RacePoolCard? Pool,
        RaceMemberCard? Member,
        RacePoolMemberGroup? SourceGroup,
        Windows.Foundation.Point Anchor,
        FrameworkElement SourceElement,
        string Token)
    {
        public static DragSession From(object item, DragItemKind kind, Windows.Foundation.Point anchor, FrameworkElement sourceElement, string token)
            => item switch
            {
                RacePoolCard pool => new DragSession(kind, pool.Pool.Id, pool, null, null, anchor, sourceElement, token),
                RaceMemberCard member => new DragSession(kind, member.PoolCard.Pool.Id, null, member,
                    ReferenceEquals(member.PoolCard.FallbackMembers.FirstOrDefault(entry => ReferenceEquals(entry, member)), member)
                        ? RacePoolMemberGroup.Fallback
                        : RacePoolMemberGroup.Competition,
                    anchor, sourceElement, token),
                _ => throw new ArgumentOutOfRangeException(nameof(item))
            };
    }

    private sealed class HandleRegistration(UIElement handle, RacePoolView owner, DragItemKind kind)
    {
        public PointerEventHandler PointerPressedHandler { get; } = (_, e) => owner.BeginPress(handle, e, kind);
        public PointerEventHandler PointerMovedHandler { get; } = async (s, e) => await owner.MoveHandleAsync(s, e, kind);
        public PointerEventHandler PointerReleasedHandler { get; } = (s, e) => owner.EndPress(s, e.Pointer);
        public PointerEventHandler PointerCanceledHandler { get; } = (s, e) => owner.EndPress(s, e.Pointer);
        public PointerEventHandler PointerCaptureLostHandler { get; } = (_, _) => owner.ClearPress(handle);
    }

    private enum DragItemKind { Pool, Member }
}

public enum RacePoolMemberGroup { Competition, Fallback }
public enum RacePoolSetting { UnknownCapabilities, InternalReuse }
public enum RacePoolReorderKind { Pool, Member }

public sealed record RacePoolEditRequestedEventArgs(string ExposedModelId);
public sealed record RacePoolAddMembersRequestedEventArgs(string PoolId, string ExposedModelId, RacePoolMemberGroup Group);
public sealed record RacePoolRemoveMemberRequestedEventArgs(string PoolId, string ExposedModelId, string MemberId);
public sealed record RacePoolDeleteRequestedEventArgs(string PoolId, string ExposedModelId);
public sealed record RacePoolToggleRequestedEventArgs(string PoolId, string ExposedModelId, bool IsEnabled);
public sealed record RacePoolSettingToggledEventArgs(string PoolId, string ExposedModelId, RacePoolSetting Setting, bool IsEnabled);

public sealed class RacePoolReorderRequestedEventArgs : EventArgs
{
    private TaskCompletionSource<bool>? _completion;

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

    public void Complete(bool saved)
        => _completion?.TrySetResult(saved);

    internal void SetCompletion(TaskCompletionSource<bool> completion)
        => _completion = completion;
}
