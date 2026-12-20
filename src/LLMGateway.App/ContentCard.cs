using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

// Opt in only structural cards. Standalone controls and smoke hosts without a
// MainPage retain their normal theme resources; no visual-tree-wide styling.
public sealed class ContentCard : DependencyObject
{
    // A dialog's visual ancestors do not include its owner page; use the shared
    // XamlRoot, not a global appearance or a reference to a particular window.
    private static readonly ConditionalWeakTable<XamlRoot, Action<Border, bool>> Hosts = new();

    private static readonly ConditionalWeakTable<Border, Action<Border, bool>> ActiveCards = new();

    internal static void RegisterHost(XamlRoot root, Action<Border, bool> track) => Hosts.AddOrUpdate(root, track);
    internal static void RemoveHost(XamlRoot root) => Hosts.Remove(root);

    public static readonly DependencyProperty IsSurfaceProperty = DependencyProperty.RegisterAttached(
        "IsSurface", typeof(bool), typeof(ContentCard), new PropertyMetadata(false, SurfaceChanged));

    public static bool GetIsSurface(DependencyObject target) => (bool)target.GetValue(IsSurfaceProperty);
    public static void SetIsSurface(DependencyObject target, bool value) => target.SetValue(IsSurfaceProperty, value);

    // Nested code panels keep their standard theme resource outside Liquid Glass.
    public static readonly DependencyProperty IsLiquidGlassOnlyProperty = DependencyProperty.RegisterAttached(
        "IsLiquidGlassOnly", typeof(bool), typeof(ContentCard), new PropertyMetadata(false));

    public static bool GetIsLiquidGlassOnly(DependencyObject target) => (bool)target.GetValue(IsLiquidGlassOnlyProperty);
    public static void SetIsLiquidGlassOnly(DependencyObject target, bool value) => target.SetValue(IsLiquidGlassOnlyProperty, value);

    // Floating structural surfaces use the same backdrop and lens as shell toasts.
    public static readonly DependencyProperty IsFloatingSurfaceProperty = DependencyProperty.RegisterAttached(
        "IsFloatingSurface", typeof(bool), typeof(ContentCard), new PropertyMetadata(false));

    public static bool GetIsFloatingSurface(DependencyObject target) => (bool)target.GetValue(IsFloatingSurfaceProperty);
    public static void SetIsFloatingSurface(DependencyObject target, bool value) => target.SetValue(IsFloatingSurfaceProperty, value);

    // Keep error/disabled fills on a separate property: writing Background for
    // glass must not replace the binding when a virtualized row changes state.
    public static readonly DependencyProperty StatusFillProperty = DependencyProperty.RegisterAttached(
        "StatusFill", typeof(Brush), typeof(ContentCard), new PropertyMetadata(null, StatusChanged));

    public static Brush? GetStatusFill(DependencyObject target) => (Brush?)target.GetValue(StatusFillProperty);
    public static void SetStatusFill(DependencyObject target, Brush? value) => target.SetValue(StatusFillProperty, value);

    private static void SurfaceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not Border card) return;
        if ((bool)args.NewValue)
        {
            card.Loaded += Loaded;
            card.Unloaded += Unloaded;
            if (card.IsLoaded) Refresh(card);
        }
        else
        {
            card.Loaded -= Loaded;
            card.Unloaded -= Unloaded;
            Detach(card);
        }
    }

    private static void StatusChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not Border card) return;
        if (args.NewValue is null && ReferenceEquals(card.Background, args.OldValue))
        {
            if (Application.Current?.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out var normal) == true &&
                normal is Brush brush)
                card.Background = brush;
            else
                card.ClearValue(Border.BackgroundProperty);
        }
        Refresh(card);
    }

    private static void Loaded(object sender, RoutedEventArgs args)
    {
        var card = (Border)sender;
        // A template can load before its containing Page.Loaded has registered.
        // Retry once after that layout turn; Refresh rechecks the live root.
        if (card.XamlRoot is { } root && Hosts.TryGetValue(root, out _)) Refresh(card);
        else card.DispatcherQueue.TryEnqueue(() => Refresh(card));
    }

    private static void Unloaded(object sender, RoutedEventArgs args) => Detach((Border)sender);

    private static void Detach(Border card)
    {
        // Unloaded can run after the card has lost its XamlRoot.
        if (ActiveCards.Remove(card, out var track)) track(card, false);
    }

    private static void Refresh(Border card)
    {
        if (GetStatusFill(card) is { } status)
        {
            Detach(card);
            card.Background = status;
        }
        else if (card.IsLoaded && GetIsSurface(card) && card.XamlRoot is { } root &&
                 Hosts.TryGetValue(root, out var track) && ActiveCards.TryAdd(card, track))
        {
            track(card, true);
        }
    }
}
