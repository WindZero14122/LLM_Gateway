using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LLMGateway.App;

internal enum LiquidGlassLightLayer
{
    Edge,
    Sheen,
    Refraction
}

/// <summary>Shared fixed light for all liquid-glass surfaces. Alpha falls away from the upper left.</summary>
internal static class LiquidGlassLighting
{
    // A corner-to-corner linear projection illuminates the entire short side of a
    // wide card. Normalize the axes independently and fade faster down the left.
    internal const float RadiusX = 1f;
    internal const float RadiusY = 0.8f;

    internal static (float Offset, Color Color)[] Stops(bool light, LiquidGlassLightLayer layer)
    {
        var (near, middle, far) = layer switch
        {
            LiquidGlassLightLayer.Edge => light ? (164, 80, 12) : (120, 54, 7),
            LiquidGlassLightLayer.Sheen => light ? (32, 13, 0) : (24, 9, 0),
            _ => (150, 56, 0)
        };
        return
        [
            (0f, Color.FromArgb((byte)near, 255, 255, 255)),
            (0.43f, Color.FromArgb((byte)middle, 255, 255, 255)),
            (1f, Color.FromArgb((byte)far, 255, 255, 255))
        ];
    }

    internal static RadialGradientBrush CreateXamlBrush(bool light, LiquidGlassLightLayer layer)
    {
        var brush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            Center = new Point(0, 0),
            GradientOrigin = new Point(0, 0),
            RadiusX = RadiusX,
            RadiusY = RadiusY
        };
        foreach (var (offset, color) in Stops(light, layer))
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = color });
        return brush;
    }
}

internal static class MaterialSurface
{
    // Keep the original resource with the control, without rooting recycled items.
    private sealed record Original(Brush? Background, Brush? BorderBrush, Thickness BorderThickness,
        bool ManagesBorder, bool RestoreStyledBackground, bool RestoreStyledBorderBrush, bool RestoreStyledBorderThickness);
    private static readonly ConditionalWeakTable<Border, Original> Originals = new();

    internal static void Apply(Border? border, MainWindowBackgroundRenderState state, bool floating = true, bool drawCardEdge = true,
        bool topLeftEdgeOnly = false, bool preserveBoundBorder = false, bool liquidGlassOnly = false)
    {
        if (border is null) return;

        var style = state.EffectiveMaterialStyle;
        if (style == WindowMaterialStyle.Mica || (liquidGlassOnly && style != WindowMaterialStyle.LiquidGlass))
        {
            Restore(border);
            return;
        }

        var liquid = style == WindowMaterialStyle.LiquidGlass;
        var original = Originals.GetValue(border, b => new Original(b.Background, b.BorderBrush, b.BorderThickness,
            !preserveBoundBorder, PreserveStyle(b, Border.BackgroundProperty), PreserveStyle(b, Border.BorderBrushProperty),
            PreserveStyle(b, Border.BorderThicknessProperty)));
        var light = border.ActualTheme == ElementTheme.Light;
        border.Background = floating
            ? liquid
                ? WindowBackdropCoordinator.CreateInAppFrostedBrush(light, isLiquidGlass: true)
                : WindowBackdropCoordinator.CreateFrostedFloatingCardBrush(light)
            : new SolidColorBrush(light
                ? Color.FromArgb(liquid ? (byte)64 : MainWindowBackgroundPolicy.ResolveFrostedCardMaterial(light).InPageAlpha, 255, 255, 255)
                : Color.FromArgb(liquid ? (byte)60 : MainWindowBackgroundPolicy.ResolveFrostedCardMaterial(light).InPageAlpha, 22, 25, 33));

        // Fill-only cards retain selection/status borders, including framework bindings.
        if (original.ManagesBorder)
        {
            // Use a native border for in-flow cards and the sidebar strip.
            var nativeEdge = liquid && (topLeftEdgeOnly || (!floating && drawCardEdge));
            border.BorderBrush = nativeEdge
                ? LiquidGlassLighting.CreateXamlBrush(light, LiquidGlassLightLayer.Edge)
                : original.BorderBrush;
            border.BorderThickness = nativeEdge
                ? topLeftEdgeOnly
                    ? new Thickness(1, 1, 0, 0)
                    : original.BorderThickness.Equals(default(Thickness)) ? new Thickness(1) : original.BorderThickness
                : original.BorderThickness;
        }
        if (floating) LiquidGlassSurface.Apply(border, liquid && drawCardEdge && !topLeftEdgeOnly);

        bool PreserveStyle(Border b, DependencyProperty property) =>
            liquidGlassOnly && b.ReadLocalValue(property) == DependencyProperty.UnsetValue;
    }

    internal static void Restore(Border border)
    {
        if (!Originals.TryGetValue(border, out var original)) return;
        // Returning to the style keeps its ThemeResource live across Light/Dark changes.
        if (original.RestoreStyledBackground)
            border.ClearValue(Border.BackgroundProperty);
        else
            border.Background = original.Background;
        if (original.ManagesBorder)
        {
            if (original.RestoreStyledBorderBrush)
                border.ClearValue(Border.BorderBrushProperty);
            else
                border.BorderBrush = original.BorderBrush;
            if (original.RestoreStyledBorderThickness)
                border.ClearValue(Border.BorderThicknessProperty);
            else
                border.BorderThickness = original.BorderThickness;
        }
        Originals.Remove(border);
        LiquidGlassSurface.Apply(border, false);
    }
}
