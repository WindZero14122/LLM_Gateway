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
    private DragSession? _dragSession;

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

    private void PoolHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
        => BeginPress(sender, e, DragItemKind.Pool);

    private void MemberHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
        => BeginPress(sender, e, DragItemKind.Member);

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
        var sourceElement = FindAncestorBorder(handle) ?? element;
        var anchor = e.GetCurrentPoint(sourceElement).Position;
        _presses[handle] = new PressState(e.Pointer, anchor, item!, kind, sourceElement);
        handle.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private async void PoolHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
        => await MoveHandleAsync(sender, e, DragItemKind.Pool);

    private async void MemberHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
        => await MoveHandleAsync(sender, e, DragItemKind.Member);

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
        if ((deltaX * deltaX) + (deltaY * deltaY) < DragThreshold * DragThreshold)
        {
            return;
        }

        _dragSession = DragSession.From(press.Item, press.Kind, press.Position, press.SourceElement);
        try
        {
            _presses.Remove(handle);
            handle.ReleasePointerCapture(press.Pointer);
            await handle.StartDragAsync(e.GetCurrentPoint(press.SourceElement));
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"竞争池拖拽启动失败: {exception.Message}");
            ClearDragState();
        }
        finally
        {
            ClearPresses();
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
            _presses.Remove(handle);
        }
    }

    private void DragHandle_DropCompleted(UIElement sender, DropCompletedEventArgs args)
        => ClearDragState();

    private void EndPress(object sender, Pointer pointer)
    {
        if (sender is UIElement handle && _presses.Remove(handle, out var press))
        {
            handle.ReleasePointerCapture(press.Pointer);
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
                e.Cancel = true;
                return;
            }

            await PrepareDragVisualAsync(sender, e, session);
            e.Data.SetData(LocalDragFormat, session.Token);
            e.AllowedOperations = DataPackageOperation.Move;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"竞争池拖拽视觉准备失败: {exception.Message}");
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
                e.Cancel = true;
                return;
            }

            await PrepareDragVisualAsync(sender, e, session);
            e.Data.SetData(LocalDragFormat, session.Token);
            e.AllowedOperations = DataPackageOperation.Move;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"竞争池成员拖拽视觉准备失败: {exception.Message}");
            e.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static async Task PrepareDragVisualAsync(UIElement handle, DragStartingEventArgs e, DragSession session)
    {
        var source = session.SourceElement;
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
    }

    private static FrameworkElement? FindAncestorBorder(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Border border)
                return border;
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
            ClearDragState();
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
        if (_dragSession is not { Kind: DragItemKind.Pool } session ||
            !await IsCurrentLocalDragAsync(e, DragItemKind.Pool, session))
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
        ClearDragState();
    }

    private async void MemberList_Drop(object sender, DragEventArgs e)
    {
        if (sender is not ListView { Tag: RacePoolCard targetPool } targetList ||
            _dragSession is not { Kind: DragItemKind.Member, Member: { } member } session ||
            !await IsCurrentLocalDragAsync(e, DragItemKind.Member, session) || session.SourcePoolId != targetPool.Pool.Id)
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
        ClearDragState();
    }

    private async Task RequestReorderAsync(RacePoolReorderRequestedEventArgs args, Action applyMove)
    {
        var handler = ReorderRequested;
        if (handler is null)
        {
            return;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        args.SetCompletion(completion);
        handler(this, args);
        if (!await completion.Task)
        {
            return;
        }

        applyMove();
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
            pair.Key.ReleasePointerCapture(pair.Value.Pointer);
        }

        _presses.Clear();
    }

    private void ClearDragState()
    {
        _dragSession = null;
        ClearPresses();
    }

    private sealed record PressState(
        Pointer Pointer,
        Windows.Foundation.Point Position,
        object Item,
        DragItemKind Kind,
        FrameworkElement SourceElement);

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
        public static DragSession From(object item, DragItemKind kind, Windows.Foundation.Point anchor, FrameworkElement sourceElement)
            => item switch
            {
                RacePoolCard pool => new DragSession(kind, pool.Pool.Id, pool, null, null, anchor, sourceElement, Guid.NewGuid().ToString("N")),
                RaceMemberCard member => new DragSession(kind, member.PoolCard.Pool.Id, null, member,
                    ReferenceEquals(member.PoolCard.FallbackMembers.FirstOrDefault(entry => ReferenceEquals(entry, member)), member)
                        ? RacePoolMemberGroup.Fallback
                        : RacePoolMemberGroup.Competition,
                    anchor, sourceElement, Guid.NewGuid().ToString("N")),
                _ => throw new ArgumentOutOfRangeException(nameof(item))
            };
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
