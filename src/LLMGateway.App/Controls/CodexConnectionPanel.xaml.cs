using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace LLMGateway.App.Controls;

public sealed record CodexModelOrderChangedEventArgs(int SourceIndex, int TargetIndex);

/// <summary>The shared native connection surface; persistence and integration stay with MainPage.</summary>
public sealed partial class CodexConnectionPanel : UserControl
{
    private const string ModelOrderDragHelpText = "正在拖动，松开鼠标即可放置。";
    private const string ModelOrderIdleHelpText = "拖动卡片，或使用 Ctrl 加上下方向键调整顺序。";

    private void ModelOrderMoveUp_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = TryMoveSelectedModel(-1);

    private void ModelOrderMoveDown_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = TryMoveSelectedModel(1);

    private bool TryMoveSelectedModel(int delta)
    {
        var index = CodexModelOrderList.SelectedIndex;
        var target = index + delta;
        if (!CodexModelOrderList.IsEnabled || index < 0 || target < 0 ||
            CodexModelOrderList.ItemsSource is not { } items || target >= CodexModelOrderList.Items.Count)
            return false;

        MoveModelOrderItem(items, index, target);
        CodexModelOrderList.SelectedIndex = target;
        ModelOrderChanged?.Invoke(this, new CodexModelOrderChangedEventArgs(index, target));
        return true;
    }

    public CodexConnectionPanel()
    {
        InitializeComponent();
        CodexDotsTaskReportingPromptText.Text = CodexDotsTaskReportingPrompt.Text;
        CodexStatisticsModeButton.Checked += ConnectionMode_Checked;
        CodexExternalModeButton.Checked += ConnectionMode_Checked;
        ConnectionModePill.SizeChanged += (_, _) => UpdateConnectionActionsLayout();
        CodexIntegrationApplyButton.SizeChanged += (_, _) => UpdateConnectionActionsLayout();

        // Populate Native context tiers
        CodexNativeContextComboBox.Items.Add(new ComboBoxItem
        {
            Content = "未设置",
            Tag = 0
        });
        foreach (var tier in CodexContextWindowSettings.Options)
        {
            CodexNativeContextComboBox.Items.Add(new ComboBoxItem
            {
                Content = tier.Label,
                Tag = tier.TokenCount
            });
        }
        CodexNativeContextComboBox.SelectedIndex = 0;

        // Populate Gateway unified context tiers
        foreach (var tier in CodexContextWindowSettings.Options)
        {
            var item = new ComboBoxItem { Content = tier.Label, Tag = tier.TokenCount };
            CodexUnifiedContextComboBox.Items.Add(item);
            if (tier.TokenCount == CodexContextWindowSettings.DefaultTokenCount)
                CodexUnifiedContextComboBox.SelectedItem = item;
        }
        CodexUnifiedContextSwitch.Toggled += (_, _) =>
            CodexUnifiedContextComboBox.IsEnabled = CodexUnifiedContextSwitch.IsEnabled && CodexUnifiedContextSwitch.IsOn;
        SizeChanged += (_, _) => UpdateLayoutForWidth();
        InitializeModelOrderDrag();
    }

    private void CopyDotsTaskReportingPrompt_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(CodexDotsTaskReportingPrompt.Text);
            Clipboard.SetContent(package);
            CodexDotsTaskReportingCopyStatus.Text = "已复制提示词。";
        }
        catch (Exception)
        {
            CodexDotsTaskReportingCopyStatus.Text = "复制失败，可直接选中提示词复制。";
        }
    }

    private bool _settingMode;
    private CodexConnectionMode _selectedMode;

    public event EventHandler? ModeChanged;

    public CodexConnectionMode SelectedMode
    {
        get => _selectedMode;
        set
        {
            var option = value switch
            {
                CodexConnectionMode.Statistics => CodexStatisticsModeButton,
                CodexConnectionMode.External => CodexExternalModeButton,
                _ => throw new ArgumentOutOfRangeException(nameof(value))
            };
            _settingMode = true;
            try
            {
                _selectedMode = value;
                option.IsChecked = true;
            }
            finally
            {
                _settingMode = false;
            }
        }
    }

    public void SetModeEnabled(bool enabled)
    {
        CodexStatisticsModeButton.IsEnabled = enabled;
        CodexExternalModeButton.IsEnabled = enabled;
    }

    private void ConnectionMode_Checked(object sender, RoutedEventArgs args)
    {
        if (_settingMode) return;
        _selectedMode = ReferenceEquals(sender, CodexStatisticsModeButton)
            ? CodexConnectionMode.Statistics : CodexConnectionMode.External;
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateConnectionActionsLayout()
    {
        var needed = CodexIntegrationApplyButton.ActualWidth + ConnectionActions.Spacing + ConnectionModePill.ActualWidth;
        ConnectionActions.Orientation = ActualWidth < needed ? Orientation.Vertical : Orientation.Horizontal;
    }

    private const double ModelOrderDragThreshold = 8;
    private readonly Dictionary<UIElement, ModelOrderHandleRegistration> _modelOrderHandles = new();
    private readonly DispatcherTimer _modelOrderDragScroll = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly List<string> _modelOrderDragTrace = [];
    private ModelOrderDragSession? _modelOrderDrag;
    private bool _modelOrderReleasingCapture;

    public event EventHandler<CodexModelOrderChangedEventArgs>? ModelOrderChanged;

    internal IReadOnlyList<string> ModelOrderDragTraceForTest => _modelOrderDragTrace;

    private void InitializeModelOrderDrag()
    {
        // CapturePointer is called on the panel, so the follow-up pointer route must
        // start at the same element after the pointer leaves the original card.
        AddHandler(PointerMovedEvent, new PointerEventHandler(ModelOrder_PointerMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(ModelOrder_PointerReleased), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(ModelOrder_PointerCanceled), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(ModelOrder_PointerCaptureLost), true);
        AddHandler(KeyDownEvent, new KeyEventHandler(ModelOrder_KeyDown), true);
        CodexModelOrderList.ContainerContentChanging += ModelOrderList_ContainerContentChanging;
        CodexModelOrderList.Unloaded += (_, _) => CancelModelOrderDrag();
        _modelOrderDragScroll.Tick += ModelOrderDragScroll_Tick;
    }

    private void ModelOrderCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement card) return;
        if (_modelOrderDrag is { } session && ReferenceEquals(session.Card, card) &&
            ReferenceEquals(card.DataContext, session.Item))
        {
            session.CardAttached = true;
            ApplyModelOrderCardVisual(session, card, session.Dragging);
        }
        if (_modelOrderHandles.ContainsKey(card)) return;
        var registration = new ModelOrderHandleRegistration(card, this);
        card.AddHandler(PointerPressedEvent, registration.PointerPressedHandler, true);
        _modelOrderHandles[card] = registration;
    }

    private void ModelOrderCard_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement card) return;
        if (_modelOrderDrag is { } session && ReferenceEquals(session.Card, card))
        {
            session.CardAttached = false;
            RestoreModelOrderCardVisual(card, session.SourceOpacity);
            TraceModelOrderDrag("card-unloaded");
        }
        if (!_modelOrderHandles.Remove(card, out var registration)) return;
        card.RemoveHandler(PointerPressedEvent, registration.PointerPressedHandler);
    }

    private void ModelOrderList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue && args.ItemContainer is FrameworkElement recycled)
            _modelOrderDrag?.Preview.Release(recycled);
    }

    private void BeginModelOrderPress(UIElement cardElement, PointerRoutedEventArgs e)
    {
        if (_modelOrderDrag is not null || cardElement is not FrameworkElement card ||
            card.DataContext is not { } item || !e.GetCurrentPoint(card).Properties.IsLeftButtonPressed ||
            !CardDragHitTest.CanStart(e.OriginalSource as DependencyObject, card))
        {
            return;
        }

        var sourceIndex = CodexModelOrderList.Items.IndexOf(item);
        if (sourceIndex < 0) return;
        _modelOrderDrag = new ModelOrderDragSession(item, sourceIndex, card, card.Opacity, e.Pointer,
            e.GetCurrentPoint(this).Position);
        TraceModelOrderDrag($"press:{sourceIndex}");
    }

    private void ModelOrder_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_modelOrderDrag is not { } session || session.Pointer?.PointerId != e.Pointer.PointerId ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetCurrentPoint(this).Position;
        var dx = point.X - session.PressPosition.X;
        var dy = point.Y - session.PressPosition.Y;
        if (!session.Dragging && dx * dx + dy * dy >= ModelOrderDragThreshold * ModelOrderDragThreshold)
        {
            if (!BeginModelOrderDrag(e.Pointer))
            {
                TraceModelOrderDrag($"capture-failed:{session.SourceIndex}");
                return;
            }
        }
        if (!session.Dragging) return;

        EnsureModelOrderScroller(session);
        if (session.Scroller is { } scroller) session.ScrollPoint = e.GetCurrentPoint(scroller).Position;
        var previousTarget = session.TargetIndex;
        session.TargetIndex = ResolveModelTargetIndex(session, e.GetCurrentPoint(CodexModelOrderList).Position);
        if (session.TargetIndex != previousTarget)
            TraceModelOrderDrag($"target:{session.TargetIndex?.ToString() ?? "none"}");
        UpdateModelOrderPreview(session);
        if (!_modelOrderDragScroll.IsEnabled) _modelOrderDragScroll.Start();
        e.Handled = true;
    }

    private void EnsureModelOrderScroller(ModelOrderDragSession session)
    {
        if (session.Scroller is not null) return;
        session.Scroller = FindDescendant<ScrollViewer>(CodexModelOrderList);
    }

    internal ScrollViewer? ModelOrderScrollerForTest => FindDescendant<ScrollViewer>(CodexModelOrderList);

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } descendant) return descendant;
        }
        return null;
    }

    private void ModelOrderDragScroll_Tick(object? sender, object e) => UiAsyncEventGuard.RunSafe(() =>
    {
        if (_modelOrderDrag is not { Dragging: true } session || session.Scroller is not { } scroller)
        {
            _modelOrderDragScroll.Stop();
            return;
        }

        var point = session.ScrollPoint;
        if (point.X < 0 || point.X > scroller.ActualWidth) return;
        session.TargetIndex = ResolveModelTargetIndex(session, scroller.TransformToVisual(CodexModelOrderList).TransformPoint(point));
        UpdateModelOrderPreview(session);
        var delta = CodexModelOrderDragRules.ScrollDelta(point.Y, scroller.ActualHeight);
        if (delta == 0) return;
        scroller.ChangeView(null, Math.Clamp(scroller.VerticalOffset + delta, 0, scroller.ScrollableHeight), null, true);
    }, nameof(ModelOrderDragScroll_Tick));

    private void ModelOrder_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_modelOrderDrag is not { } session || session.Pointer?.PointerId != e.Pointer.PointerId) return;
        if (session.Dragging)
        {
            EnsureModelOrderScroller(session);
            if (session.Scroller is { } scroller)
                session.ScrollPoint = e.GetCurrentPoint(scroller).Position;
            session.TargetIndex = ResolveModelTargetIndex(session, e.GetCurrentPoint(CodexModelOrderList).Position);
        }
        var wasDragging = session.Dragging;
        if (wasDragging) e.Handled = true;
        if (wasDragging) TraceModelOrderDrag($"release:{session.TargetIndex?.ToString() ?? "none"}");
        CompleteModelOrderDrag(session);
    }

    private void ModelOrder_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_modelOrderDrag?.Pointer?.PointerId == e.Pointer.PointerId) CancelModelOrderDrag("pointer-canceled");
    }

    private void ModelOrder_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_modelOrderReleasingCapture && _modelOrderDrag?.Pointer?.PointerId == e.Pointer.PointerId)
            CancelModelOrderDrag("capture-lost");
    }

    private void ModelOrder_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || _modelOrderDrag is null) return;
        CancelModelOrderDrag("escape");
        e.Handled = true;
    }

    private int? ResolveModelTargetIndex(ModelOrderDragSession session, Windows.Foundation.Point listPoint)
    {
        if (listPoint.X < 0 || listPoint.X > CodexModelOrderList.ActualWidth ||
            listPoint.Y < 0 || listPoint.Y > CodexModelOrderList.ActualHeight)
        {
            return null;
        }

        var insertion = CodexModelOrderList.Items.Count;
        var lastVisibleIndex = -1;
        for (var index = 0; index < CodexModelOrderList.Items.Count; index++)
        {
            if (CodexModelOrderList.ContainerFromIndex(index) is not FrameworkElement container) continue;
            lastVisibleIndex = Math.Max(lastVisibleIndex, index);
            if (index == session.SourceIndex) continue;
            var top = container.TransformToVisual(CodexModelOrderList).TransformPoint(new Windows.Foundation.Point()).Y;
            top -= session.Preview.CurrentOffset(container);
            if (listPoint.Y < top + container.ActualHeight / 2d)
            {
                insertion = index;
                break;
            }
        }
        return CodexModelOrderDragRules.ResolveTargetIndex(
            session.SourceIndex, insertion, CodexModelOrderList.Items.Count, lastVisibleIndex);
    }

    private void UpdateModelOrderPreview(ModelOrderDragSession session)
    {
        var height = session.Card.ActualHeight;
        var target = session.TargetIndex;
        for (var index = 0; index < CodexModelOrderList.Items.Count; index++)
        {
            if (CodexModelOrderList.ContainerFromIndex(index) is not FrameworkElement container || index == session.SourceIndex)
                continue;
            var offset = target is { } targetIndex && height > 0
                ? RacePoolDragRules.PreviewOffset(session.SourceIndex, targetIndex, index, height)
                : 0;
            session.Preview.SetOffset(container, offset);
        }
    }

    private bool BeginModelOrderDrag(Pointer pointer)
    {
        if (_modelOrderDrag is not { } session || !CapturePointer(pointer)) return false;
        session.Dragging = true;
        ApplyModelOrderCardVisual(session, session.Card, true);
        TraceModelOrderDrag($"drag-start:{session.SourceIndex}");
        return true;
    }

    private void CompleteModelOrderDrag(ModelOrderDragSession session)
    {
        var shouldMove = session.Dragging && session.TargetIndex is { } target && session.SourceIndex != target;
        var sourceIndex = session.SourceIndex;
        var targetIndex = session.TargetIndex;
        CancelModelOrderDrag(shouldMove ? "commit" : "unchanged");
        if (!shouldMove || targetIndex is null) return;

        var items = CodexModelOrderList.ItemsSource;
        if (items is null || sourceIndex < 0 || sourceIndex >= CodexModelOrderList.Items.Count) return;
        MoveModelOrderItem(items, sourceIndex, targetIndex.Value);
        CodexModelOrderList.SelectedIndex = targetIndex.Value;
        TraceModelOrderDrag($"moved:{sourceIndex}->{targetIndex.Value}");
        ModelOrderChanged?.Invoke(this, new CodexModelOrderChangedEventArgs(sourceIndex, targetIndex.Value));
    }

    internal void VerifyModelOrderDragCommitForTest(int sourceIndex, int targetIndex)
    {
        if (sourceIndex < 0 || sourceIndex >= CodexModelOrderList.Items.Count ||
            targetIndex < 0 || targetIndex >= CodexModelOrderList.Items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceIndex));
        }

        var session = new ModelOrderDragSession(
            CodexModelOrderList.Items[sourceIndex],
            sourceIndex,
            CodexModelOrderList.ContainerFromIndex(sourceIndex) as FrameworkElement ?? this,
            1,
            null,
            new Windows.Foundation.Point())
        {
            Dragging = true,
            TargetIndex = targetIndex
        };
        CompleteModelOrderDrag(session);
    }

    private void MoveModelOrderItem(object itemsSource, int sourceIndex, int targetIndex)
    {
        var item = CodexModelOrderList.Items[sourceIndex];
        if (itemsSource is IList<object> objectList)
        {
            CodexModelOrderDragRules.MoveToTargetIndex(objectList, sourceIndex, targetIndex);
            return;
        }
        if (itemsSource is System.Collections.IList list)
        {
            CodexModelOrderDragRules.MoveToTargetIndex(list, sourceIndex, targetIndex);
            return;
        }
        var insertionIndex = Math.Clamp(targetIndex, 0, CodexModelOrderList.Items.Count - 1);
        CodexModelOrderList.Items.RemoveAt(sourceIndex);
        CodexModelOrderList.Items.Insert(insertionIndex, item);
    }

    private void CancelModelOrderDrag(string reason = "canceled")
    {
        if (_modelOrderDrag is not { } session) return;
        TraceModelOrderDrag($"{reason}:{session.SourceIndex}->{session.TargetIndex?.ToString() ?? "none"}");
        _modelOrderDrag = null;
        _modelOrderDragScroll.Stop();
        session.Preview.Restore();
        if (session.CardAttached) RestoreModelOrderCardVisual(session.Card, session.SourceOpacity);
        _modelOrderReleasingCapture = true;
        if (session.Pointer is { } pointer) ReleasePointerCapture(pointer);
        _modelOrderReleasingCapture = false;
    }

    private static void ApplyModelOrderCardVisual(ModelOrderDragSession session, FrameworkElement card, bool dragging)
    {
        card.Opacity = dragging ? 0.35 : session.SourceOpacity;
        AutomationProperties.SetHelpText(card, dragging ? ModelOrderDragHelpText : ModelOrderIdleHelpText);
    }

    private static void RestoreModelOrderCardVisual(FrameworkElement card, double opacity)
    {
        card.Opacity = opacity;
        AutomationProperties.SetHelpText(card, ModelOrderIdleHelpText);
    }

    private void TraceModelOrderDrag(string state)
    {
        if (_modelOrderDragTrace.Count >= 256) _modelOrderDragTrace.RemoveAt(0);
        _modelOrderDragTrace.Add(state);
    }

    internal void TraceModelOrderDragForTest(string state) => TraceModelOrderDrag(state);

    private sealed class ModelOrderDragSession(
        object item,
        int sourceIndex,
        FrameworkElement card,
        double sourceOpacity,
        Pointer? pointer,
        Windows.Foundation.Point pressPosition)
    {
        public object Item { get; } = item;
        public int SourceIndex { get; } = sourceIndex;
        public FrameworkElement Card { get; } = card;
        public double SourceOpacity { get; } = sourceOpacity;
        public Pointer? Pointer { get; } = pointer;
        public Windows.Foundation.Point PressPosition { get; } = pressPosition;
        public bool Dragging { get; set; }
        public int? TargetIndex { get; set; }
        public bool CardAttached { get; set; } = true;
        public ScrollViewer? Scroller { get; set; }
        public Windows.Foundation.Point ScrollPoint { get; set; }
        public ReorderPreviewAnimator Preview { get; } = new();
    }

    private sealed class ModelOrderHandleRegistration(UIElement card, CodexConnectionPanel owner)
    {
        public PointerEventHandler PointerPressedHandler { get; } = (_, e) => owner.BeginModelOrderPress(card, e);
    }

    private void UpdateLayoutForWidth()
    {
        var narrow = ActualWidth < 560;
        UpdateConnectionActionsLayout();
        CodexNativeContextActions.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;

        Grid.SetColumn(CodexNativeSubagentReasoningEffortComboBox, narrow ? 0 : 1);
        Grid.SetRow(CodexNativeSubagentReasoningEffortComboBox, narrow ? 1 : 0);
        NativeSubagentFields.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

        Grid.SetColumn(CodexSubagentReasoningEffortComboBox, narrow ? 0 : 1);
        Grid.SetRow(CodexSubagentReasoningEffortComboBox, narrow ? 1 : 0);
        SubagentFields.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
    }
}
