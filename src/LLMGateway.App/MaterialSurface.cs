using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LLMGateway.App;

internal static class MaterialSurface
{
    // Keep the original resource with the control, without rooting recycled items.
    private sealed record Original(Brush? Background);
    private static readonly ConditionalWeakTable<Border, Original> Originals = new();

    internal static void Apply(Border? border, MainWindowBackgroundRenderState state, bool floating = true)
    {
        if (border is null) return;

        var style = state.EffectiveMaterialStyle;
        var liquid = style == WindowMaterialStyle.LiquidGlass;
        if (style == WindowMaterialStyle.Mica)
        {
            if (Originals.TryGetValue(border, out var original))
            {
                border.Background = original.Background;
                Originals.Remove(border);
                if (floating) LiquidGlassSurface.Apply(border, false);
            }
            return;
        }

        Originals.GetValue(border, static b => new Original(b.Background));
        var light = border.ActualTheme == ElementTheme.Light;
        border.Background = floating
            ? WindowBackdropCoordinator.CreateInAppFrostedBrush(light, liquid)
            : new SolidColorBrush(light
                ? Color.FromArgb(liquid ? (byte)76 : (byte)122, 255, 255, 255)
                : Color.FromArgb(liquid ? (byte)68 : (byte)116, 22, 25, 33));
        if (floating) LiquidGlassSurface.Apply(border, liquid);
    }
}
