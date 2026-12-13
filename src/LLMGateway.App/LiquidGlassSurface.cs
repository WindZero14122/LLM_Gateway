using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace LLMGateway.App;

/// <summary>
/// Adds a live specular edge to a glass Border without changing its XAML child or background.
/// </summary>
internal static class LiquidGlassSurface
{
    private static readonly ConditionalWeakTable<FrameworkElement, SurfaceState> States = new();

    internal static void Apply(FrameworkElement element, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (enabled)
        {
            if (!States.TryGetValue(element, out var state))
            {
                state = new SurfaceState(element);
                States.Add(element, state);
            }

            state.Refresh(element);
            return;
        }

        if (States.TryGetValue(element, out var existing))
            existing.Detach(element);
    }

    internal static void SetLensSource(FrameworkElement owner, FrameworkElement? source)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) && States.TryGetValue(owner, out var state))
            state.BindLens(owner, source);
    }

    private sealed class SurfaceState
    {
        private readonly Compositor _compositor;
        private readonly ShapeVisual _shapeVisual;
        private readonly ContainerVisual _hostVisual;
        private readonly Visual? _previousChildVisual;
        private readonly CompositionRoundedRectangleGeometry _geometry;
        private readonly CompositionSpriteShape _shape;
        private readonly CompositionRadialGradientBrush _gradient;
        private bool _isLight;
        private bool _attached;

        internal SurfaceState(FrameworkElement owner)
        {
            var ownerVisual = ElementCompositionPreview.GetElementVisual(owner);
            _compositor = ownerVisual.Compositor;
            _previousChildVisual = ElementCompositionPreview.GetElementChildVisual(owner);
            if (_previousChildVisual is not null)
                ElementCompositionPreview.SetElementChildVisual(owner, null);
            _hostVisual = _compositor.CreateContainerVisual();
            _geometry = _compositor.CreateRoundedRectangleGeometry();
            _shape = _compositor.CreateSpriteShape(_geometry);
            _shape.Offset = new Vector2(0.75f, 0.75f);
            _shape.StrokeThickness = 1.5f;
            _gradient = CreateUpperLeftGradient();
            _shape.StrokeBrush = _gradient;
            _shapeVisual = _compositor.CreateShapeVisual();
            _shapeVisual.Shapes.Add(_shape);
            if (_previousChildVisual is not null)
                _hostVisual.Children.InsertAtTop(_previousChildVisual);
            _hostVisual.Children.InsertAtTop(_shapeVisual);
        }

        private FrameworkElement? _source;
        private FrameworkElement? _owner;
        private CompositionVisualSurface? _sample;
        private SpriteVisual? _lens;
        private ShapeVisual? _outline;
        private CompositionVisualSurface? _mask;
        private Vector2 _offset;
        private Vector2 _extent;

        // Only sample the sibling artwork, never the acrylic or the control itself.
        [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.18362")]
        internal void BindLens(FrameworkElement owner, FrameworkElement? source)
        {
            if (_source == source) return;
            ReleaseLens();
            if (source is null) return;
            try
            {
                _owner = owner;
                _source = source;
                _sample = _compositor.CreateVisualSurface();
                _sample.SourceVisual = ElementCompositionPreview.GetElementVisual(source);
                var brush = _compositor.CreateSurfaceBrush(_sample);
                brush.Stretch = CompositionStretch.Fill;
                // Shape strokes only accept color/gradient brushes. Use the stroke as
                // an alpha mask on a sprite so the source can be a live visual surface.
                var rim = _compositor.CreateSpriteShape(_geometry);
                rim.Offset = _shape.Offset;
                rim.StrokeThickness = 4;
                var alpha = CreateUpperLeftGradient();
                SetGradientColors(alpha, _isLight, LiquidGlassLightLayer.Refraction);
                rim.StrokeBrush = alpha;
                _outline = _compositor.CreateShapeVisual();
                _outline.Shapes.Add(rim);
                _mask = _compositor.CreateVisualSurface();
                _mask.SourceVisual = _outline;
                var masked = _compositor.CreateMaskBrush();
                masked.Source = brush;
                masked.Mask = _compositor.CreateSurfaceBrush(_mask);
                _lens = _compositor.CreateSpriteVisual();
                _lens.Brush = masked;
                _lens.Opacity = 0.46f;
                owner.LayoutUpdated += UpdateSample;
                UpdateSample(null, null);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
            {
                ReleaseLens();
            }
        }

        private void UpdateSample(object? sender, object? args)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) ||
                _owner is not { IsLoaded: true, ActualWidth: > 8, ActualHeight: > 8 } owner ||
                _source is not { IsLoaded: true } source || owner.XamlRoot != source.XamlRoot ||
                _sample is null || _lens is null || owner.Visibility != Visibility.Visible) return;
            try
            {
                var point = owner.TransformToVisual(source).TransformPoint(default);
                var size = new Vector2((float)owner.ActualWidth, (float)owner.ActualHeight);
                // Magnify the underlying art only within the curved rim.
                var inset = Vector2.Min(size * 0.08f, new Vector2(12));
                var offset = new Vector2((float)point.X, (float)point.Y) + inset;
                if (_offset == offset && _extent == size) return;
                _sample.SourceOffset = offset;
                _sample.SourceSize = size - inset * 2;
                _lens.Size = size;
                _outline!.Size = size;
                _mask!.SourceSize = size;
                if (_extent == default) _hostVisual.Children.InsertBelow(_lens, _shapeVisual);
                _offset = offset;
                _extent = size;
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
            {
                ReleaseLens();
            }
        }

        private void ReleaseLens()
        {
            if (_owner is not null) _owner.LayoutUpdated -= UpdateSample;
            if (_lens is not null && _extent != default) _hostVisual.Children.Remove(_lens);
            _lens?.Dispose();
            _sample?.Dispose();
            _mask?.Dispose();
            _outline?.Dispose();
            _mask = null;
            _outline = null;
            _owner = _source = null;
            _sample = null;
            _lens = null;
            _extent = default;
        }

        internal void Refresh(FrameworkElement owner)
        {
            var isLight = owner.ActualTheme == ElementTheme.Light ||
                (owner.ActualTheme == ElementTheme.Default && Application.Current?.RequestedTheme == ApplicationTheme.Light);
            if (_isLight != isLight || _gradient.ColorStops.Count == 0)
            {
                _isLight = isLight;
                SetGradientColors(_gradient, isLight, LiquidGlassLightLayer.Edge);
            }

            UpdateSize(owner);
            if (_attached)
                return;

            _attached = true;
            ElementCompositionPreview.SetElementChildVisual(owner, _hostVisual);
            owner.SizeChanged += OnSizeChanged;
            owner.ActualThemeChanged += OnActualThemeChanged;
        }

        internal void Detach(FrameworkElement owner)
        {
            if (_attached)
            {
                ReleaseLens();
                owner.SizeChanged -= OnSizeChanged;
                owner.ActualThemeChanged -= OnActualThemeChanged;
                if (_previousChildVisual is not null)
                    _hostVisual.Children.Remove(_previousChildVisual);
                ElementCompositionPreview.SetElementChildVisual(owner, _previousChildVisual);
                _attached = false;
            }
            States.Remove(owner);
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (sender is FrameworkElement owner)
                UpdateSize(owner);
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args)
        {
            if (sender is FrameworkElement owner)
                Refresh(owner);
        }

        private void UpdateSize(FrameworkElement owner)
        {
            var width = (float)Math.Max(0, owner.ActualWidth);
            var height = (float)Math.Max(0, owner.ActualHeight);
            var strokeInset = 1.5f;
            _geometry.Size = new Vector2(Math.Max(0, width - strokeInset * 2), Math.Max(0, height - strokeInset * 2));
            var radius = owner switch
            {
                Border border => border.CornerRadius,
                Control control => control.CornerRadius,
                _ => new CornerRadius(8)
            };
            _geometry.CornerRadius = new Vector2(
                Math.Max(0, (float)Math.Min(Math.Max(radius.TopLeft, radius.BottomRight), Math.Min(width, height) / 2)),
                Math.Max(0, (float)Math.Min(Math.Max(radius.TopRight, radius.BottomLeft), Math.Min(width, height) / 2)));
            _shapeVisual.Size = new Vector2(width, height);
        }

        private CompositionRadialGradientBrush CreateUpperLeftGradient()
        {
            var brush = _compositor.CreateRadialGradientBrush();
            brush.MappingMode = CompositionMappingMode.Relative;
            brush.EllipseCenter = Vector2.Zero;
            brush.GradientOriginOffset = Vector2.Zero;
            brush.EllipseRadius = new Vector2(LiquidGlassLighting.RadiusX, LiquidGlassLighting.RadiusY);
            return brush;
        }

        private void SetGradientColors(CompositionRadialGradientBrush brush, bool light, LiquidGlassLightLayer layer)
        {
            brush.ColorStops.Clear();
            foreach (var (offset, color) in LiquidGlassLighting.Stops(light, layer))
                brush.ColorStops.Add(_compositor.CreateColorGradientStop(offset, color));
        }
    }
}
