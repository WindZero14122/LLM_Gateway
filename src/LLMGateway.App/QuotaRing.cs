using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using LLMGateway.Core.Quota;

namespace LLMGateway.App;

/// <summary>
/// 限额参考圆环：固定尺寸、纯代码构建（不依赖第三方图表）。
/// 颜色由用量百分比决定：&lt;50% 绿、50-80% 黄、≥80% 红、无法估算灰；
/// 超过 100% 时画满一圈，真实百分比仍由中心文字展示。
/// </summary>
public sealed class QuotaRing : Grid
{
    private const double StrokeThickness = 7;
    private readonly Ellipse _track = new();
    // 用完全限定名：ImplicitUsings 引入 System.IO，与 XAML 的 Path 类型二义（CS0104）。
    private readonly Microsoft.UI.Xaml.Shapes.Path _progress = new();
    private readonly TextBlock _center = new();
    private double _fraction;

    public QuotaRing()
    {
        _track.StrokeThickness = StrokeThickness;
        _track.Opacity = 0.32;
        _track.Stroke = ResolveTrackBrush();
        _progress.StrokeThickness = StrokeThickness;
        _progress.StrokeStartLineCap = PenLineCap.Round;
        _progress.StrokeEndLineCap = PenLineCap.Round;
        _center.HorizontalAlignment = HorizontalAlignment.Center;
        _center.VerticalAlignment = VerticalAlignment.Center;
        _center.FontSize = 13;
        _center.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        _center.Text = "—";
        Children.Add(_track);
        Children.Add(_progress);
        Children.Add(_center);
        // 构造即绘制灰态轨道，避免「刚启用方案、尚未刷新用量」时圆环完全不可见。
        SizeChanged += (_, _) => Redraw();
        Redraw();
    }

    /// <summary>更新圆环。fraction ∈ [0,1]（>1 按满圈绘制），centerText 显示在圆心。</summary>
    public void Update(double fraction, QuotaRingState state, string centerText)
    {
        _center.Text = centerText;
        _progress.Stroke = ResolveStateBrush(state);
        _track.Stroke = ResolveTrackBrush();
        _fraction = Math.Clamp(fraction, 0d, 1d);
        Redraw();
    }

    private void Redraw()
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= StrokeThickness * 2)
        {
            _track.Width = _track.Height = 0;
            _progress.Data = null;
            return;
        }

        var radius = (size - StrokeThickness) / 2 - 1;
        var diameter = radius * 2;
        _track.Width = diameter;
        _track.Height = diameter;

        var center = size / 2;
        if (_fraction >= 0.999)
        {
            _progress.Data = new EllipseGeometry
            {
                Center = new Windows.Foundation.Point(center, center),
                RadiusX = radius,
                RadiusY = radius
            };
        }
        else if (_fraction <= 0.001)
        {
            _progress.Data = null;
        }
        else
        {
            // 从 12 点方向顺时针画弧；扫过角度 > 180° 时启用大弧标记。
            var angle = _fraction * 2 * Math.PI;
            var endPoint = new Windows.Foundation.Point(
                center + radius * Math.Sin(angle),
                center - radius * Math.Cos(angle));
            var figure = new PathFigure
            {
                StartPoint = new Windows.Foundation.Point(center, center - radius),
                IsClosed = false,
                IsFilled = false
            };
            figure.Segments.Add(new ArcSegment
            {
                Point = endPoint,
                Size = new Windows.Foundation.Size(radius, radius),
                IsLargeArc = angle > Math.PI,
                SweepDirection = SweepDirection.Clockwise
            });
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            _progress.Data = geometry;
        }
    }

    private static Brush ResolveStateBrush(QuotaRingState state) => state switch
    {
        QuotaRingState.Green => ResolveBrush("SystemFillColorSuccessBrush", Color.FromArgb(255, 0x0F, 0x7B, 0x0F)),
        QuotaRingState.Yellow => ResolveBrush("SystemFillColorCautionBrush", Color.FromArgb(255, 0x9D, 0x5D, 0x00)),
        QuotaRingState.Red => ResolveBrush("SystemFillColorCriticalBrush", Color.FromArgb(255, 0xC4, 0x2B, 0x1C)),
        _ => ResolveTrackBrush()
    };

    private static Brush ResolveTrackBrush() => ResolveBrush("SystemFillColorNeutralBrush", Color.FromArgb(255, 0x8A, 0x8A, 0x8A));

    private static Brush ResolveBrush(string key, Color fallback)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
