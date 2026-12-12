using System.Diagnostics;
using LLMGateway.Core.Quota;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LLMGateway.App;

/// <summary>
/// 限额参考圆环：固定尺寸、纯代码构建（不依赖第三方图表）。
/// 常规限额参考按绿/黄/红/灰分段显示；OAuth 限额可启用随剩余比例平滑过渡的连续色标，
/// 并在确认跨周期重置回充时执行一次受减弱动态偏好约束的回充动画。
/// </summary>
public sealed class QuotaRing : Grid
{
    private const double StrokeThickness = 7;
    private static readonly TimeSpan ChargeAnimationDuration = TimeSpan.FromMilliseconds(650);

    private readonly Ellipse _track = new();
    // 用完全限定名：ImplicitUsings 引入 System.IO，与 XAML 的 Path 类型二义（CS0104）。
    private readonly Microsoft.UI.Xaml.Shapes.Path _progress = new();
    private readonly TextBlock _center = new();
    private readonly SolidColorBrush _continuousProgressBrush = new();
    private readonly Stopwatch _animationWatch = new();

    private double _displayedFraction;
    private double _targetFraction;
    private double _chargeFromFraction;
    private QuotaRingState _state = QuotaRingState.Unknown;
    private bool _continuousColor;
    private bool _isAnimating;

    internal Func<bool>? AnimationsEnabledOverride { get; set; }
    internal bool IsChargingAnimationActive => _isAnimating;
    internal int ChargingAnimationCount { get; private set; }
    internal double DisplayedFraction => _displayedFraction;
    internal Color? CurrentProgressColor => (_progress.Stroke as SolidColorBrush)?.Color;

    public QuotaRing()
    {
        _track.StrokeThickness = StrokeThickness;
        _track.Opacity = 0.32;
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
        ActualThemeChanged += (_, _) => UpdateBrushes();
        Unloaded += (_, _) => StopAnimation();
        // 构造即绘制灰态轨道，避免「刚启用方案、尚未刷新用量」时圆环完全不可见。
        SizeChanged += (_, _) => Redraw();
        UpdateBrushes();
        Redraw();
    }

    /// <summary>更新圆环。fraction ∈ [0,1]（>1 按满圈绘制），centerText 显示在圆心。</summary>
    public void Update(double fraction, QuotaRingState state, string centerText)
        => Update(fraction, state, centerText, continuousColor: false);

    public void Update(
        double fraction,
        QuotaRingState state,
        string centerText,
        bool continuousColor,
        bool animateCharge = false,
        double? chargeFromFraction = null)
    {
        StopAnimation();

        var clampedTarget = double.IsNaN(fraction) || double.IsInfinity(fraction)
            ? 0d
            : Math.Clamp(fraction, 0d, 1d);
        var fromFraction = chargeFromFraction is { } explicitFrom &&
                           !double.IsNaN(explicitFrom) &&
                           !double.IsInfinity(explicitFrom)
            ? Math.Clamp(explicitFrom, 0d, 1d)
            : _displayedFraction;

        _state = state;
        _continuousColor = continuousColor;
        _targetFraction = clampedTarget;
        _center.Text = centerText;
        AutomationProperties.SetName(
            this,
            string.IsNullOrWhiteSpace(centerText) || centerText == "—"
                ? "额度未知"
                : "剩余额度 " + centerText);

        var shouldAnimate = animateCharge &&
                            state != QuotaRingState.Unknown &&
                            IsLoaded &&
                            ResolveAnimationsEnabled() &&
                            (clampedTarget - fromFraction) >= OAuthQuotaRolloverTracker.MinimumChargeDelta;

        if (shouldAnimate)
        {
            _chargeFromFraction = fromFraction;
            _displayedFraction = fromFraction;
            _isAnimating = true;
            ChargingAnimationCount++;
            _animationWatch.Restart();
            UpdateBrushes();
            Redraw();
            CompositionTarget.Rendering += OnCompositionTargetRendering;
            return;
        }

        _displayedFraction = clampedTarget;
        UpdateBrushes();
        Redraw();
    }

    public void StopAnimation()
    {
        if (!_isAnimating)
        {
            return;
        }

        _isAnimating = false;
        _animationWatch.Stop();
        CompositionTarget.Rendering -= OnCompositionTargetRendering;
    }

    private void OnCompositionTargetRendering(object? sender, object e)
    {
        if (!_isAnimating)
        {
            return;
        }

        var progress = Math.Clamp(
            _animationWatch.Elapsed.TotalMilliseconds / ChargeAnimationDuration.TotalMilliseconds,
            0d,
            1d);
        var eased = 1d - Math.Pow(1d - progress, 3d);
        _displayedFraction = _chargeFromFraction + (_targetFraction - _chargeFromFraction) * eased;
        UpdateBrushes();
        Redraw();

        if (progress >= 1d)
        {
            _displayedFraction = _targetFraction;
            StopAnimation();
            UpdateBrushes();
            Redraw();
        }
    }

    private void UpdateBrushes()
    {
        _track.Stroke = ResolveTrackBrush();
        _center.Foreground = ResolveBrush("TextFillColorPrimaryBrush", IsDarkTheme()
            ? Color.FromArgb(255, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(255, 0x1A, 0x1A, 0x1A));

        if (_continuousColor && _state != QuotaRingState.Unknown && !IsHighContrast())
        {
            var rgb = QuotaRingColorScale.SampleRemainingColor(_displayedFraction, IsDarkTheme());
            _continuousProgressBrush.Color = Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
            _progress.Stroke = _continuousProgressBrush;
            return;
        }

        _progress.Stroke = ResolveStateBrush(_state);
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
        if (_displayedFraction >= 0.999)
        {
            _progress.Data = new EllipseGeometry
            {
                Center = new Windows.Foundation.Point(center, center),
                RadiusX = radius,
                RadiusY = radius
            };
        }
        else if (_displayedFraction <= 0.001)
        {
            _progress.Data = null;
        }
        else
        {
            // 从 12 点方向顺时针画弧；扫过角度 > 180° 时启用大弧标记。
            var angle = _displayedFraction * 2 * Math.PI;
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

    private bool IsDarkTheme()
        => ActualTheme == ElementTheme.Dark ||
           (ActualTheme == ElementTheme.Default && Application.Current?.RequestedTheme == ApplicationTheme.Dark);

    private bool ResolveAnimationsEnabled()
    {
        if (AnimationsEnabledOverride is { } overrideFn)
        {
            return overrideFn();
        }

        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHighContrast()
    {
        try
        {
            return new AccessibilitySettings().HighContrast;
        }
        catch
        {
            return false;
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
