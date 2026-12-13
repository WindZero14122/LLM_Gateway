using LLMGateway.App;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.VideoSettingsSmoke;

public partial class App
{
    private async Task CheckContentCardLifecycleAsync(Grid root)
    {
        var card = new Border();
        var status = new SolidColorBrush(Microsoft.UI.Colors.Red);
        var badge = new Border { Background = status };
        var active = new HashSet<Border>();
        var liquid = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = WindowMaterialStyle.LiquidGlass };
        var host = new Grid();
        host.Loaded += (_, _) => ContentCard.RegisterHost(host.XamlRoot, (target, enabled) =>
        {
            if (enabled && active.Add(target)) MaterialSurface.Apply(target, liquid, floating: false);
            if (!enabled && active.Remove(target)) MaterialSurface.Restore(target);
        });
        try
        {
            ContentCard.SetIsSurface(card, true);
            host.Children.Add(card);
            host.Children.Add(badge);
            root.Children.Add(host);
            await UntilAsync(() => active.Contains(card), "A late-loaded content card joins its own window's glass surfaces");
            Check(card.BorderBrush is RadialGradientBrush && badge.Background == status && active.Count == 1,
                "Opt-in glass does not restyle nearby status badges");
            ContentCard.SetStatusFill(card, status);
            Check(active.Count == 0 && card.Background == status && card.BorderBrush is null,
                "Disabled and failed rows retain their status fill instead of glass");
            ContentCard.SetStatusFill(card, null);
            Check(active.Contains(card) && card.BorderBrush is RadialGradientBrush,
                "Re-enabled and recycled rows regain glass");
            host.Children.Remove(card);
            await UntilAsync(() => active.Count == 0, "Unloaded content cards leave the active set");
        }
        finally
        {
            ContentCard.RemoveHost(root.XamlRoot);
            root.Children.Remove(host);
        }
    }

    private async Task CheckGlassRimPixelsAsync(Grid root)
    {
        var state = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = WindowMaterialStyle.LiquidGlass };
        var sample = new Border { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(4) };
        root.Children.Add(sample);
        try
        {
            foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
            {
                sample.RequestedTheme = theme;
                MaterialSurface.Apply(sample, state, floating: false);
                // Resize the same card, including the shallow 5.5:1 provider shape.
                foreach (var (width, height) in new[] { (220, 40), (120, 120), (40, 220) })
                {
                    sample.Width = width;
                    sample.Height = height;
                    root.UpdateLayout();
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await bitmap.RenderAsync(sample, width, height);
                    var buffer = await bitmap.GetPixelsAsync();
                    var pixels = new byte[buffer.Length];
                    using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer))
                        reader.ReadBytes(pixels);
                    // Premultiplied BGRA: the blue channel tracks the strength of the white rim.
                    int Blue(int x, int y) => pixels[(y * bitmap.PixelWidth + x) * 4];
                    int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
                    int top = Blue(w / 6, 0), left = Blue(0, h / 6);
                    int right = Blue(w - 1, h / 6), bottom = Blue(w / 6, h - 1);
                    int lowerLeft = Blue(0, h * 5 / 6), upperRight = Blue(w * 5 / 6, 0);
                    Check(Math.Min(top, left) > Math.Max(Math.Max(bottom, right), Math.Max(lowerLeft, upperRight)) + 24,
                        $"Upper-left rim {theme} {width}x{height}: top={top}, left={left}, bottom={bottom}, right={right}, lower-left={lowerLeft}, upper-right={upperRight}");
                }
            }
        }
        finally
        {
            MaterialSurface.Restore(sample);
            root.Children.Remove(sample);
        }
    }

    private async Task CheckMaterialSurfaceAsync(Grid root)
    {
        await CheckContentCardLifecycleAsync(root);
        await CheckGlassRimPixelsAsync(root);
        // x:Load sections have no Border before their first navigation.
        foreach (var style in new[] { WindowMaterialStyle.Mica, WindowMaterialStyle.FrostedGlass, WindowMaterialStyle.LiquidGlass })
        {
            var deferred = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = style };
            MaterialSurface.Apply(null, deferred, floating: false);
            Check(true, $"An uncreated XAML card is ignored for {style}");
        }

        foreach (var light in new[] { false, true })
        foreach (var layer in new[] { LiquidGlassLightLayer.Edge, LiquidGlassLightLayer.Sheen, LiquidGlassLightLayer.Refraction })
        {
            var gradient = LiquidGlassLighting.CreateXamlBrush(light, layer);
            var stops = gradient.GradientStops.ToArray();
            Check(gradient.Center == default && gradient.GradientOrigin == default &&
                  gradient.MappingMode == BrushMappingMode.RelativeToBoundingBox && gradient.RadiusX > gradient.RadiusY &&
                  stops[0].Color.A > stops[1].Color.A && stops[1].Color.A > stops[2].Color.A,
                $"Liquid glass {layer} has one upper-left light, theme light={light}");
        }

        var original = new SolidColorBrush(Microsoft.UI.Colors.Black);
        var button = new Button { Content = "Test" };
        var bar = new Border
        {
            Name = "HomeFloatingActionBar", Width = 344, Height = 82,
            Background = original, CornerRadius = new CornerRadius(12),
            Child = button, BorderThickness = new Thickness(1)
        };
        var card = new Border { Width = 220, Height = 90, Background = original, CornerRadius = new CornerRadius(10) };
        root.Children.Add(card);
        var cardState = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = WindowMaterialStyle.LiquidGlass };
        MaterialSurface.Apply(card, cardState, floating: false);
        Check(card.Background is SolidColorBrush { Color.A: < 80 } && card.Opacity == 1 &&
              card.BorderBrush is RadialGradientBrush && card.BorderThickness.Left == 1,
            "In-flow liquid glass card reveals the background without fading text");
        MaterialSurface.Apply(card, cardState, floating: false, drawCardEdge: false);
        Check(card.Background is SolidColorBrush { Color.A: < 80 } && card.BorderBrush is null &&
              card.BorderThickness.Left == 0, "Nested controls keep a translucent fill without a second outline");
        MaterialSurface.Restore(card);
        Check(card.Background == original && card.BorderBrush is null && card.BorderThickness.Left == 0,
            "Leaving the glass state restores the original card fill and border");
        MaterialSurface.Apply(card, cardState, topLeftEdgeOnly: true);
        Check(card.BorderBrush is RadialGradientBrush &&
              card.BorderThickness.Left == 1 && card.BorderThickness.Top == 1 &&
              card.BorderThickness.Right == 0 && card.BorderThickness.Bottom == 0 &&
              ElementCompositionPreview.GetElementChildVisual(card) is null,
            "Sidebar tab strip draws one upper-left edge without a secondary bottom highlight");
        MaterialSurface.Restore(card);
        var selectedBrush = new SolidColorBrush(Microsoft.UI.Colors.Blue);
        var alternateBrush = new SolidColorBrush(Microsoft.UI.Colors.Purple);
        card.BorderBrush = selectedBrush;
        card.BorderThickness = new Thickness(2);
        MaterialSurface.Apply(card, cardState, floating: false, preserveBoundBorder: true);
        Check(card.BorderBrush == selectedBrush && card.BorderThickness.Left == 2,
            "Fill-only glass keeps a model selection border");
        card.BorderBrush = alternateBrush;
        MaterialSurface.Apply(card, cardState, floating: false, preserveBoundBorder: true);
        MaterialSurface.Restore(card);
        Check(card.BorderBrush == alternateBrush && card.Background == original,
            "Refreshing and restoring a fill-only card cannot reset its current status border");
        root.Children.Remove(card);

        var source = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Coral) };
        root.Children.Add(source);
        root.Children.Add(bar);
        try
        {
            await UntilAsync(() => bar.IsLoaded && bar.ActualWidth > 0, "Floating surface loaded");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                bar.RequestedTheme = theme;
                var state = default(MainWindowBackgroundRenderState);
                MaterialSurface.Apply(bar, state with { EffectiveMaterialStyle = WindowMaterialStyle.FrostedGlass });
                Check(bar.Background is AcrylicBrush && ElementCompositionPreview.GetElementChildVisual(bar) is null,
                    "Frosted surface uses acrylic without a lens edge");
                var liquid = state with { EffectiveMaterialStyle = WindowMaterialStyle.LiquidGlass };
                MaterialSurface.Apply(bar, liquid);
                MaterialSurface.Apply(bar, liquid);
                LiquidGlassSurface.SetLensSource(bar, source);
                await Task.Delay(60);
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
                {
                    var host = (Microsoft.UI.Composition.ContainerVisual)ElementCompositionPreview.GetElementChildVisual(bar);
                    var shape = host.Children.OfType<Microsoft.UI.Composition.ShapeVisual>().Single();
                    Check(shape.Shapes.Count == 1 && host.Children.OfType<Microsoft.UI.Composition.SpriteVisual>().Any(v => v.Brush is Microsoft.UI.Composition.CompositionMaskBrush), "Curved rim samples artwork under the specular edge");
                    var edge = (Microsoft.UI.Composition.CompositionRadialGradientBrush)
                        ((Microsoft.UI.Composition.CompositionSpriteShape)shape.Shapes.Single()).StrokeBrush;
                    Check(edge.EllipseCenter == System.Numerics.Vector2.Zero && edge.GradientOriginOffset == System.Numerics.Vector2.Zero &&
                          edge.MappingMode == Microsoft.UI.Composition.CompositionMappingMode.Relative &&
                          edge.EllipseRadius == new System.Numerics.Vector2(LiquidGlassLighting.RadiusX, LiquidGlassLighting.RadiusY) &&
                          edge.ColorStops[0].Color.A > edge.ColorStops[1].Color.A &&
                          edge.ColorStops[1].Color.A > edge.ColorStops[2].Color.A,
                        "Composition edge uses the same fixed upper-left gradient");
                }
                Check(ElementCompositionPreview.GetElementChildVisual(bar) is not null &&
                    bar.Child == button && bar.ActualWidth == 344 && bar.ActualHeight == 82,
                    "Liquid glass keeps child and bounds while adding a compositor edge");
                MaterialSurface.Apply(bar, state);
                Check(bar.Background == original && ElementCompositionPreview.GetElementChildVisual(bar) is null,
                    "Mica restores the original surface");
            }
        }
        finally { root.Children.Remove(bar); root.Children.Remove(source); }
    }
}
