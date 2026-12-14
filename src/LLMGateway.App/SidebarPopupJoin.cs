using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LLMGateway.App;

// The browser toolbar is a Popup, while Files and Projects slide in the window.
// Keep each input/animation host intact and paint its share of one silhouette.
internal sealed class SidebarPopupJoin : IDisposable
{
    private readonly Border _header;
    private readonly Border _panel;
    private readonly Grid _strip;
    private readonly Grid _body;
    private readonly Brush? _stripFill;
    private readonly Brush? _bodyFill;
    private readonly Brush? _headerFill;
    private readonly Brush? _headerEdge;
    private readonly Brush? _panelEdge;
    private readonly Thickness _headerStroke;
    private readonly Thickness _panelStroke;
    private readonly CornerRadius _headerRadius;
    private readonly CornerRadius _panelRadius;
    private readonly Thickness _stripPadding;
    private readonly Thickness _bodyPadding;
    private readonly Color _tint;
    private readonly bool _liquid;
    private readonly bool _light;
    private readonly bool _translucentBrowserPanel;

    internal SidebarPopupJoin(Border header, Border panel, MainWindowBackgroundRenderState state, bool translucentBrowserPanel = false)
    {
        _header = header;
        _panel = panel;
        _strip = (Grid)header.Child;
        _body = (Grid)panel.Child;
        if (translucentBrowserPanel && _body.Children.Count == 2 &&
            _body.Children[0] is Border { Name: "ToolbarBlurLayer" } && _body.Children[1] is Grid foreground)
            _body = foreground;
        _stripPadding = _strip.Padding;
        _bodyPadding = _body.Padding;
        _stripFill = _strip.Background;
        _bodyFill = _body.Background;
        _headerFill = header.Background;
        _headerEdge = header.BorderBrush;
        _panelEdge = panel.BorderBrush;
        _headerStroke = header.BorderThickness;
        _panelStroke = panel.BorderThickness;
        _headerRadius = header.CornerRadius;
        _panelRadius = panel.CornerRadius;
        _light = header.ActualTheme == ElementTheme.Light;
        _liquid = state.EffectiveMaterialStyle == WindowMaterialStyle.LiquidGlass;
        _translucentBrowserPanel = translucentBrowserPanel;

        var radius = _headerRadius.TopLeft;
        header.CornerRadius = new CornerRadius(radius, radius, 0, 0);
        panel.CornerRadius = new CornerRadius(0, 0, radius, radius);
        if (state.EffectiveBackdrop == WindowEffectiveBackdropKind.HighContrastNone) return;

        if (_liquid)
            panel.BorderThickness = new Thickness(1, 0, 1, 1);
        else
            header.BorderBrush = panel.BorderBrush;

        var stroke = panel.BorderThickness;
        header.BorderThickness = new Thickness(stroke.Left, _headerStroke.Top, stroke.Right, 0);
        // Spend padding on the rim, not negative margins: the join must not
        // cover either edge or move the menu button under the pointer.
        _strip.Padding = Compensate(_stripPadding, _headerStroke, header.BorderThickness);
        _body.Padding = Compensate(_bodyPadding, _panelStroke, stroke);

        if (state.EffectiveMaterialStyle == WindowMaterialStyle.Mica)
        {
            if (!translucentBrowserPanel) header.Background = panel.Background;
            return;
        }

        // Acrylic samples different content on each side. Blend just the
        // background through a short, fixed-distance transition at the seam.
        _tint = _liquid
            ? (_light ? Color.FromArgb(242, 226, 234, 246) : Color.FromArgb(242, 41, 52, 75))
            : (_light ? Color.FromArgb(242, 243, 245, 249) : Color.FromArgb(242, 32, 38, 49));
        _panel.SizeChanged += OnSizeChanged;
        _header.SizeChanged += OnSizeChanged;
        UpdateEdges();
    }

    private static Thickness Compensate(Thickness padding, Thickness original, Thickness current) =>
        new(Math.Max(0, padding.Left + original.Left - current.Left), padding.Top,
            Math.Max(0, padding.Right + original.Right - current.Right),
            Math.Max(0, padding.Bottom + original.Bottom - current.Bottom));

    private LinearGradientBrush Blend(bool top, double height)
    {
        var distance = Math.Min(1, 22 / height);
        GradientStop Stop(double offset, byte alpha) => new()
        {
            Offset = offset * distance, Color = Color.FromArgb(alpha, _tint.R, _tint.G, _tint.B)
        };
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, top ? 0 : 1),
            EndPoint = new Point(0, top ? 1 : 0),
            GradientStops =
            {
                Stop(0, _translucentBrowserPanel && top ? (byte)88 : _tint.A),
                Stop(.25, _translucentBrowserPanel && top ? (byte)63 : (byte)204),
                Stop(.75, _translucentBrowserPanel && top ? (byte)20 : (byte)38),
                Stop(1, 0)
            }
        };
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args) => UpdateEdges();

    private void UpdateEdges()
    {
        var h = _header.ActualHeight;
        var p = _panel.ActualHeight;
        if (SidebarJoinMetrics.Measure(h, p, LiquidGlassLighting.RadiusY) is not { } metrics) return;

        _strip.Background = Blend(top: false, h);
        _body.Background = Blend(top: true, p);
        if (!_liquid) return;

        // Map both normalized brushes to the same upper-left light. In panel
        // coordinates the source is above y=0, not a new highlight at the seam.
        var upper = LiquidGlassLighting.CreateXamlBrush(_light, LiquidGlassLightLayer.Edge);
        upper.RadiusY = metrics.HeaderRadiusY;
        var lower = LiquidGlassLighting.CreateXamlBrush(_light, LiquidGlassLightLayer.Edge);
        lower.Center = lower.GradientOrigin = new Point(0, metrics.PanelOriginY);
        lower.RadiusY = metrics.PanelRadiusY;
        _header.BorderBrush = upper;
        _panel.BorderBrush = lower;
    }

    public void Dispose()
    {
        _panel.SizeChanged -= OnSizeChanged;
        _header.SizeChanged -= OnSizeChanged;
        _header.CornerRadius = _headerRadius;
        _panel.CornerRadius = _panelRadius;
        _header.Background = _headerFill;
        _header.BorderBrush = _headerEdge;
        _panel.BorderBrush = _panelEdge;
        _header.BorderThickness = _headerStroke;
        _panel.BorderThickness = _panelStroke;
        _strip.Padding = _stripPadding;
        _body.Padding = _bodyPadding;
        _strip.Background = _stripFill;
        _body.Background = _bodyFill;
    }
}
