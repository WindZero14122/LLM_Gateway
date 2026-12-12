using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;
using PathShape = Microsoft.UI.Xaml.Shapes.Path;

namespace LLMGateway.App.Controls;

public sealed class MainWindowBackgroundSurface : UserControl
{
    private enum StoryboardPlaybackState
    {
        Stopped = 0,
        Running = 1,
        Paused = 2
    }

    private readonly Grid _rootGrid = new() { IsHitTestVisible = false };
    private readonly RectangleGeometry _rootClip = new();

    private readonly Grid _liquidRainbowLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Rectangle _liquidBaseRect = new();
    private readonly List<Ellipse> _orbs = new(5);
    private readonly List<PathShape> _ribbons = new(2);
    private readonly List<CompositeTransform> _animatedTransforms = new(7);
    private readonly Storyboard _liquidStoryboard = new()
    {
        RepeatBehavior = RepeatBehavior.Forever,
        AutoReverse = true
    };

    private readonly Grid _localImageLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Rectangle _imageBackdropRect = new();
    private readonly Image _localImage = new()
    {
        Stretch = Stretch.UniformToFill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly Grid _scrimLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Rectangle _scrimBaseRect = new();
    private readonly Rectangle _scrimEdgeRect = new();

    private AccessibilitySettings? _accessibilitySettings;
    private UISettings? _uiSettings;
    private bool _hasAnimationsEnabledChangedEvent;

    private MainWindowBackgroundSettings? _settings;
    private MainWindowBackgroundImageStore? _imageStore;
    private MainWindowBackgroundMode? _overrideMode;
    private bool _isPreviewMode;
    private bool _isLoaded;
    private bool _detached;
    private bool _isHostVisible = true;
    private bool _isWindowMinimized;
    private bool _isWindowOffscreen;
    private bool _localPreviewImageFailed;
    private long _lastPreviewRevision = -1;
    private long _loadedImageRevision = -1;
    private string? _loadedFileName;
    private long _imageLoadGeneration;
    private StoryboardPlaybackState _storyboardState = StoryboardPlaybackState.Stopped;
    private bool? _appliedLightPalette;

    internal MainWindowBackgroundRenderState CurrentRenderState { get; private set; }
    internal event Action<MainWindowBackgroundRenderState>? RenderStateChanged;

    public MainWindowBackgroundSurface()
    {
        IsHitTestVisible = false;
        IsTabStop = false;

        _rootGrid.Clip = _rootClip;
        BuildLiquidRainbowVisuals();
        BuildLocalImageVisuals();
        BuildScrimVisuals();

        _rootGrid.Children.Add(_liquidRainbowLayer);
        _rootGrid.Children.Add(_localImageLayer);
        _rootGrid.Children.Add(_scrimLayer);
        Content = _rootGrid;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        ActualThemeChanged += OnActualThemeChanged;
    }

    internal void Attach(
        MainWindowBackgroundSettings settings,
        MainWindowBackgroundImageStore imageStore,
        bool isPreviewMode = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(imageStore);

        if (ReferenceEquals(_settings, settings) &&
            ReferenceEquals(_imageStore, imageStore) &&
            _isPreviewMode == isPreviewMode &&
            !_detached)
        {
            EvaluateAndApply();
            return;
        }

        DetachCore(clearAttachments: false);

        _detached = false;
        _settings = settings;
        _imageStore = imageStore;
        _isPreviewMode = isPreviewMode;
        _lastPreviewRevision = settings.ImageRevision;
        _localPreviewImageFailed = false;
        _settings.Changed += OnSettingsChanged;

        EnsureSystemListeners();
        ApplyThemePalette(force: true);
        EvaluateAndApply();
    }

    internal void Detach()
    {
        DetachCore(clearAttachments: true);
    }

    internal void SetOverrideMode(MainWindowBackgroundMode? overrideMode)
    {
        if (_overrideMode == overrideMode)
            return;

        _overrideMode = overrideMode;
        EvaluateAndApply();
    }

    internal void SetHostState(bool isHostVisible, bool isWindowMinimized, bool isWindowOffscreen)
    {
        if (_isHostVisible == isHostVisible &&
            _isWindowMinimized == isWindowMinimized &&
            _isWindowOffscreen == isWindowOffscreen)
        {
            return;
        }

        _isHostVisible = isHostVisible;
        _isWindowMinimized = isWindowMinimized;
        _isWindowOffscreen = isWindowOffscreen;
        EvaluateAndApply();
    }

    private void DetachCore(bool clearAttachments)
    {
        _detached = true;
        _imageLoadGeneration++;
        StopAndResetLiquidAnimation();
        ReleaseLocalImageSource();

        if (_settings is not null)
        {
            _settings.Changed -= OnSettingsChanged;
        }

        if (_accessibilitySettings is not null)
        {
            _accessibilitySettings.HighContrastChanged -= OnAccessibilityHighContrastChanged;
            _accessibilitySettings = null;
        }

        if (_uiSettings is not null)
        {
            if (_hasAnimationsEnabledChangedEvent && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                try
                {
                    _uiSettings.AnimationsEnabledChanged -= OnAnimationsEnabledChanged;
                }
                catch (Exception)
                {
                    // Ignore teardown errors on older OS builds.
                }
            }
            _uiSettings.ColorValuesChanged -= OnColorValuesChanged;
            _uiSettings = null;
            _hasAnimationsEnabledChangedEvent = false;
        }

        if (clearAttachments)
        {
            _settings = null;
            _imageStore = null;
            _overrideMode = null;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        if (_settings is not null)
        {
            _detached = false;
            EnsureSystemListeners();
        }
        UpdateClipBounds();
        ApplyThemePalette(force: true);
        EvaluateAndApply();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        StopAndResetLiquidAnimation();
        ReleaseLocalImageSource();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateClipBounds();
        EvaluateAndApply();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyThemePalette(force: true);
        EvaluateAndApply();
    }

    private void OnSettingsChanged()
    {
        if (_detached || _settings is null)
            return;

        if (_isPreviewMode && _lastPreviewRevision != _settings.ImageRevision)
        {
            _lastPreviewRevision = _settings.ImageRevision;
            _localPreviewImageFailed = false;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            EvaluateAndApply();
        }
        else
        {
            DispatcherQueue.TryEnqueue(EvaluateAndApply);
        }
    }

    private void EnsureSystemListeners()
    {
        if (_accessibilitySettings is null)
        {
            try
            {
                _accessibilitySettings = new AccessibilitySettings();
                _accessibilitySettings.HighContrastChanged += OnAccessibilityHighContrastChanged;
            }
            catch (Exception)
            {
                _accessibilitySettings = null;
            }
        }

        if (_uiSettings is null)
        {
            try
            {
                _uiSettings = new UISettings();
                _uiSettings.ColorValuesChanged += OnColorValuesChanged;
                _hasAnimationsEnabledChangedEvent =
                    OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
                    ApiInformation.IsEventPresent(
                        "Windows.UI.ViewManagement.UISettings",
                        "AnimationsEnabledChanged");
                if (_hasAnimationsEnabledChangedEvent && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                {
                    _uiSettings.AnimationsEnabledChanged += OnAnimationsEnabledChanged;
                }
            }
            catch (Exception)
            {
                _uiSettings = null;
                _hasAnimationsEnabledChangedEvent = false;
            }
        }
    }

    private void OnAccessibilityHighContrastChanged(AccessibilitySettings sender, object args)
        => MarshalSystemRefresh();

    private void OnAnimationsEnabledChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args)
        => MarshalSystemRefresh();

    private void OnColorValuesChanged(UISettings sender, object args)
        => MarshalSystemRefresh();

    private void MarshalSystemRefresh()
    {
        if (_detached)
            return;

        var queue = DispatcherQueue;
        if (queue is null)
            return;

        queue.TryEnqueue(() =>
        {
            if (_detached)
                return;
            ApplyThemePalette(force: true);
            EvaluateAndApply();
        });
    }

    private void UpdateClipBounds()
    {
        _rootClip.Rect = new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight));
    }

    private bool ReadIsHighContrast()
    {
        try
        {
            return _accessibilitySettings?.HighContrast == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool ReadAnimationsEnabled()
    {
        try
        {
            return _uiSettings?.AnimationsEnabled ?? true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool IsLightTheme() => ActualTheme == ElementTheme.Light;

    private void EvaluateAndApply()
    {
        if (_settings is null)
        {
            ApplyVisualState(MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
                MainWindowBackgroundMode.Default,
                HasUsableLocalImage: false,
                ImageLoadFailed: false,
                IsHighContrast: false,
                IsLightTheme: IsLightTheme(),
                SystemAnimationsEnabled: false,
                IsHostVisible: false,
                IsWindowMinimized: false,
                IsWindowOffscreen: false,
                IsSurfaceLoaded: _isLoaded,
                HasNonZeroBounds: ActualWidth > 0 && ActualHeight > 0)));
            return;
        }

        var requestedMode = _overrideMode ?? _settings.Mode;
        var hasUsableImage = _settings.HasStoredImage &&
                             !string.IsNullOrEmpty(_settings.ImageFileName) &&
                             _imageStore?.TryResolveStoredImagePath(_settings.ImageFileName) is not null;
        var imageLoadFailed = _isPreviewMode
            ? _localPreviewImageFailed
            : _settings.RuntimeImageLoadFailed;

        var state = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            RequestedMode: requestedMode,
            HasUsableLocalImage: hasUsableImage,
            ImageLoadFailed: imageLoadFailed,
            IsHighContrast: ReadIsHighContrast(),
            IsLightTheme: IsLightTheme(),
            SystemAnimationsEnabled: ReadAnimationsEnabled(),
            IsHostVisible: _isHostVisible,
            IsWindowMinimized: _isWindowMinimized,
            IsWindowOffscreen: _isWindowOffscreen,
            IsSurfaceLoaded: _isLoaded,
            HasNonZeroBounds: ActualWidth > 0 && ActualHeight > 0));

        ApplyVisualState(state);
    }

    private void ApplyVisualState(MainWindowBackgroundRenderState state)
    {
        var previous = CurrentRenderState;
        CurrentRenderState = state;

        ApplyThemePalette(force: false);

        _liquidRainbowLayer.Visibility = state.ShowLiquidRainbow ? Visibility.Visible : Visibility.Collapsed;
        _localImageLayer.Visibility = state.ShowLocalImage ? Visibility.Visible : Visibility.Collapsed;
        _scrimLayer.Visibility = state.ShowContrastScrim ? Visibility.Visible : Visibility.Collapsed;
        _scrimBaseRect.Opacity = state.ContrastScrimOpacity;

        if (state.ShowLiquidRainbow)
        {
            if (state.ShouldAnimateLiquidRainbow)
            {
                StartOrResumeLiquidAnimation();
            }
            else if (!ReadAnimationsEnabled())
            {
                StopAndResetLiquidAnimation();
            }
            else
            {
                PauseLiquidAnimation();
            }
        }
        else
        {
            StopAndResetLiquidAnimation();
        }

        if (state.ShowLocalImage && _settings is not null && _imageStore is not null)
        {
            var targetFile = _settings.ImageFileName;
            var targetRevision = _settings.ImageRevision;
            if (!string.IsNullOrEmpty(targetFile) &&
                (_loadedImageRevision != targetRevision ||
                 !string.Equals(_loadedFileName, targetFile, StringComparison.Ordinal) ||
                 _localImage.Source is null))
            {
                _ = UiAsyncEventGuard.RunSafeAsync(
                    () => LoadLocalImageAsync(targetFile, targetRevision),
                    "MainWindowBackgroundSurface.LoadImage");
            }
        }
        else
        {
            ReleaseLocalImageSource();
        }

        if (previous != state)
        {
            RenderStateChanged?.Invoke(state);
        }
    }

    private async Task LoadLocalImageAsync(string fileName, long revision)
    {
        if (_detached || _imageStore is null)
            return;

        var generation = ++_imageLoadGeneration;
        byte[]? bytes;
        try
        {
            bytes = await _imageStore.TryReadValidatedStoredImageBytesAsync(fileName);
        }
        catch (Exception)
        {
            bytes = null;
        }

        if (_detached || generation != _imageLoadGeneration)
            return;

        if (bytes is null || bytes.Length == 0)
        {
            HandleImageLoadFailure(revision);
            return;
        }

        try
        {
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = _isPreviewMode
                    ? MainWindowBackgroundImageStore.PreviewDecodePixelWidth
                    : MainWindowBackgroundImageStore.WindowDecodePixelWidth,
                DecodePixelType = DecodePixelType.Logical
            };

            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);

            if (_detached || generation != _imageLoadGeneration)
                return;

            _localImage.Source = bitmap;
            _loadedFileName = fileName;
            _loadedImageRevision = revision;

            if (!_isPreviewMode)
            {
                _settings?.ReportRuntimeImageLoadResult(revision, succeeded: true);
            }
            else if (_localPreviewImageFailed)
            {
                _localPreviewImageFailed = false;
                EvaluateAndApply();
            }
        }
        catch (Exception)
        {
            if (_detached || generation != _imageLoadGeneration)
                return;

            HandleImageLoadFailure(revision);
        }
    }

    private void HandleImageLoadFailure(long revision)
    {
        ReleaseLocalImageSource();
        if (_isPreviewMode)
        {
            _localPreviewImageFailed = true;
            EvaluateAndApply();
        }
        else
        {
            _settings?.ReportRuntimeImageLoadResult(revision, succeeded: false);
        }
    }

    private void ReleaseLocalImageSource()
    {
        _imageLoadGeneration++;
        _localImage.Source = null;
        _loadedFileName = null;
        _loadedImageRevision = -1;
    }

    private void StartOrResumeLiquidAnimation()
    {
        if (_storyboardState == StoryboardPlaybackState.Running)
            return;

        if (_storyboardState == StoryboardPlaybackState.Paused)
        {
            _liquidStoryboard.Resume();
            _storyboardState = StoryboardPlaybackState.Running;
            return;
        }

        _liquidStoryboard.Begin();
        _storyboardState = StoryboardPlaybackState.Running;
    }

    private void PauseLiquidAnimation()
    {
        if (_storyboardState != StoryboardPlaybackState.Running)
            return;

        _liquidStoryboard.Pause();
        _storyboardState = StoryboardPlaybackState.Paused;
    }

    private void StopAndResetLiquidAnimation()
    {
        if (_storyboardState != StoryboardPlaybackState.Stopped)
        {
            _liquidStoryboard.Stop();
            _storyboardState = StoryboardPlaybackState.Stopped;
        }

        foreach (var transform in _animatedTransforms)
        {
            transform.TranslateX = 0;
            transform.TranslateY = 0;
            transform.ScaleX = 1;
            transform.ScaleY = 1;
            transform.Rotation = 0;
        }
    }

    private void BuildLiquidRainbowVisuals()
    {
        _liquidRainbowLayer.Children.Add(_liquidBaseRect);

        var canvas = new Canvas
        {
            Width = 1200,
            Height = 800,
            IsHitTestVisible = false
        };

        // Five layered Gemini-aurora-inspired fluid orbs with staggered phases.
        AddFluidOrb(canvas, left: -180, top: -160, width: 760, height: 640, dx: 92, dy: 58, sx: 1.12, sy: 0.94, rot: 14, seconds: 16);
        AddFluidOrb(canvas, left: 460, top: -210, width: 820, height: 660, dx: -104, dy: 64, sx: 0.92, sy: 1.10, rot: -16, seconds: 19);
        AddFluidOrb(canvas, left: 260, top: 140, width: 740, height: 620, dx: 76, dy: -72, sx: 1.14, sy: 1.06, rot: 18, seconds: 21);
        AddFluidOrb(canvas, left: -120, top: 320, width: 700, height: 560, dx: 84, dy: -62, sx: 1.08, sy: 0.92, rot: -12, seconds: 23);
        AddFluidOrb(canvas, left: 580, top: 280, width: 720, height: 580, dx: -82, dy: -56, sx: 0.94, sy: 1.12, rot: 15, seconds: 25);

        // Two original swept silk ribbons weaving across the aurora field.
        AddSilkRibbon(
            canvas,
            BuildPrimaryRibbonGeometry(),
            dx: 48,
            dy: -28,
            sx: 1.04,
            sy: 1.02,
            rot: 4.5,
            seconds: 17);
        AddSilkRibbon(
            canvas,
            BuildSecondaryRibbonGeometry(),
            dx: -44,
            dy: 32,
            sx: 1.03,
            sy: 1.04,
            rot: -5.0,
            seconds: 22);

        var viewbox = new Viewbox
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Child = canvas
        };
        _liquidRainbowLayer.Children.Add(viewbox);
    }

    private void AddFluidOrb(
        Canvas canvas,
        double left,
        double top,
        double width,
        double height,
        double dx,
        double dy,
        double sx,
        double sy,
        double rot,
        double seconds)
    {
        var transform = new CompositeTransform();
        var orb = new Ellipse
        {
            Width = width,
            Height = height,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = transform
        };
        Canvas.SetLeft(orb, left);
        Canvas.SetTop(orb, top);
        canvas.Children.Add(orb);

        _orbs.Add(orb);
        _animatedTransforms.Add(transform);
        AddTransformAnimations(transform, dx, dy, sx, sy, rot, seconds);
    }

    private void AddSilkRibbon(
        Canvas canvas,
        Geometry geometry,
        double dx,
        double dy,
        double sx,
        double sy,
        double rot,
        double seconds)
    {
        var transform = new CompositeTransform();
        var ribbon = new PathShape
        {
            Width = 1200,
            Height = 800,
            Data = geometry,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = transform
        };
        canvas.Children.Add(ribbon);

        _ribbons.Add(ribbon);
        _animatedTransforms.Add(transform);
        AddTransformAnimations(transform, dx, dy, sx, sy, rot, seconds);
    }

    private void AddTransformAnimations(
        CompositeTransform transform,
        double dx,
        double dy,
        double sx,
        double sy,
        double rot,
        double seconds)
    {
        var duration = new Duration(TimeSpan.FromSeconds(seconds));
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };

        AddDoubleAnimation(transform, "TranslateX", 0, dx, duration, ease);
        AddDoubleAnimation(transform, "TranslateY", 0, dy, duration, ease);
        AddDoubleAnimation(transform, "ScaleX", 1.0, sx, duration, ease);
        AddDoubleAnimation(transform, "ScaleY", 1.0, sy, duration, ease);
        AddDoubleAnimation(transform, "Rotation", 0, rot, duration, ease);
    }

    private void AddDoubleAnimation(
        CompositeTransform target,
        string propertyPath,
        double from,
        double to,
        Duration duration,
        EasingFunctionBase ease)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, propertyPath);
        _liquidStoryboard.Children.Add(animation);
    }

    private static PathGeometry BuildPrimaryRibbonGeometry()
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(-140, 560),
            IsClosed = true
        };
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(210, 260),
            Point2 = new Point(620, 470),
            Point3 = new Point(1340, 120)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(1340, 320) });
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(690, 620),
            Point2 = new Point(250, 410),
            Point3 = new Point(-140, 720)
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static PathGeometry BuildSecondaryRibbonGeometry()
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(-120, 210),
            IsClosed = true
        };
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(310, 40),
            Point2 = new Point(740, 590),
            Point3 = new Point(1320, 390)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(1320, 560) });
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(700, 740),
            Point2 = new Point(290, 210),
            Point3 = new Point(-120, 380)
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private void BuildLocalImageVisuals()
    {
        _localImageLayer.Children.Add(_imageBackdropRect);
        _localImageLayer.Children.Add(_localImage);
    }

    private void BuildScrimVisuals()
    {
        _scrimLayer.Children.Add(_scrimBaseRect);
        _scrimLayer.Children.Add(_scrimEdgeRect);
    }

    private void ApplyThemePalette(bool force)
    {
        var isLight = IsLightTheme();
        if (!force && _appliedLightPalette == isLight)
            return;

        _appliedLightPalette = isLight;

        if (isLight)
        {
            _liquidBaseRect.Fill = CreateLinearGradient(
                new Point(0, 0),
                new Point(1, 1),
                (0.0, Color.FromArgb(255, 244, 248, 255)),
                (0.5, Color.FromArgb(255, 239, 243, 255)),
                (1.0, Color.FromArgb(255, 248, 242, 252)));

            _orbs[0].Fill = CreateOrbGradient(Color.FromArgb(200, 66, 133, 244), Color.FromArgb(95, 118, 174, 255));
            _orbs[1].Fill = CreateOrbGradient(Color.FromArgb(185, 146, 108, 248), Color.FromArgb(85, 186, 148, 255));
            _orbs[2].Fill = CreateOrbGradient(Color.FromArgb(170, 34, 204, 198), Color.FromArgb(75, 106, 232, 224));
            _orbs[3].Fill = CreateOrbGradient(Color.FromArgb(165, 238, 108, 182), Color.FromArgb(75, 248, 162, 210));
            _orbs[4].Fill = CreateOrbGradient(Color.FromArgb(155, 250, 176, 114), Color.FromArgb(65, 255, 212, 168));

            _ribbons[0].Fill = CreateLinearGradient(
                new Point(0, 0),
                new Point(1, 1),
                (0.0, Color.FromArgb(0, 96, 165, 250)),
                (0.35, Color.FromArgb(92, 92, 152, 252)),
                (0.7, Color.FromArgb(88, 168, 128, 252)),
                (1.0, Color.FromArgb(0, 236, 138, 196)));
            _ribbons[1].Fill = CreateLinearGradient(
                new Point(0, 1),
                new Point(1, 0),
                (0.0, Color.FromArgb(0, 56, 210, 198)),
                (0.45, Color.FromArgb(82, 56, 210, 198)),
                (0.8, Color.FromArgb(74, 246, 166, 130)),
                (1.0, Color.FromArgb(0, 246, 166, 130)));

            _imageBackdropRect.Fill = new SolidColorBrush(Color.FromArgb(255, 243, 246, 252));
            _scrimBaseRect.Fill = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
            _scrimEdgeRect.Fill = CreateLinearGradient(
                new Point(0, 0),
                new Point(1, 1),
                (0.0, Color.FromArgb(96, 255, 255, 255)),
                (0.45, Color.FromArgb(46, 250, 252, 255)),
                (1.0, Color.FromArgb(18, 246, 249, 255)));
        }
        else
        {
            _liquidBaseRect.Fill = CreateLinearGradient(
                new Point(0, 0),
                new Point(1, 1),
                (0.0, Color.FromArgb(255, 11, 16, 30)),
                (0.5, Color.FromArgb(255, 15, 18, 36)),
                (1.0, Color.FromArgb(255, 21, 16, 34)));

            _orbs[0].Fill = CreateOrbGradient(Color.FromArgb(195, 56, 124, 246), Color.FromArgb(88, 38, 92, 214));
            _orbs[1].Fill = CreateOrbGradient(Color.FromArgb(185, 134, 92, 248), Color.FromArgb(82, 98, 62, 214));
            _orbs[2].Fill = CreateOrbGradient(Color.FromArgb(170, 26, 196, 198), Color.FromArgb(72, 18, 134, 156));
            _orbs[3].Fill = CreateOrbGradient(Color.FromArgb(165, 228, 86, 164), Color.FromArgb(68, 166, 52, 138));
            _orbs[4].Fill = CreateOrbGradient(Color.FromArgb(145, 244, 148, 92), Color.FromArgb(58, 192, 94, 72));

            _ribbons[0].Fill = CreateLinearGradient(
                new Point(0, 0),
                new Point(1, 1),
                (0.0, Color.FromArgb(0, 56, 124, 246)),
                (0.35, Color.FromArgb(86, 72, 148, 255)),
                (0.7, Color.FromArgb(82, 156, 108, 255)),
                (1.0, Color.FromArgb(0, 228, 96, 174)));
            _ribbons[1].Fill = CreateLinearGradient(
                new Point(0, 1),
                new Point(1, 0),
                (0.0, Color.FromArgb(0, 32, 206, 198)),
                (0.45, Color.FromArgb(76, 32, 206, 198)),
                (0.8, Color.FromArgb(68, 242, 154, 102)),
                (1.0, Color.FromArgb(0, 242, 154, 102)));

            _imageBackdropRect.Fill = new SolidColorBrush(Color.FromArgb(255, 18, 22, 30));
            _scrimBaseRect.Fill = new SolidColorBrush(Color.FromArgb(255, 11, 15, 23));
            _scrimEdgeRect.Fill = CreateLinearGradient(
                new Point(0, 0),
                new Point(1, 1),
                (0.0, Color.FromArgb(108, 11, 15, 23)),
                (0.45, Color.FromArgb(54, 12, 16, 26)),
                (1.0, Color.FromArgb(20, 12, 16, 26)));
        }
    }

    private static RadialGradientBrush CreateOrbGradient(Color centerColor, Color midColor)
    {
        var transparentEdge = Color.FromArgb(0, midColor.R, midColor.G, midColor.B);
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = centerColor });
        brush.GradientStops.Add(new GradientStop { Offset = 0.45, Color = midColor });
        brush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = transparentEdge });
        return brush;
    }

    private static LinearGradientBrush CreateLinearGradient(
        Point start,
        Point end,
        params (double Offset, Color Color)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = start,
            EndPoint = end
        };
        foreach (var (offset, color) in stops)
        {
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = color });
        }
        return brush;
    }
}
