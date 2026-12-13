using LLMGateway.App;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.VideoSettingsSmoke;

public partial class App
{
    private async Task CheckMaterialSurfaceAsync(Grid root)
    {
        // x:Load sections have no Border before their first navigation.
        foreach (var style in new[] { WindowMaterialStyle.Mica, WindowMaterialStyle.FrostedGlass, WindowMaterialStyle.LiquidGlass })
        {
            var deferred = default(MainWindowBackgroundRenderState) with { EffectiveMaterialStyle = style };
            MaterialSurface.Apply(null, deferred, floating: false);
            Check(true, $"An uncreated XAML card is ignored for {style}");
        }

        var original = new SolidColorBrush(Microsoft.UI.Colors.Black);
        var button = new Button { Content = "Test" };
        var bar = new Border
        {
            Name = "HomeFloatingActionBar", Width = 344, Height = 82,
            Background = original, CornerRadius = new CornerRadius(12),
            Child = button, BorderThickness = new Thickness(1)
        };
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
