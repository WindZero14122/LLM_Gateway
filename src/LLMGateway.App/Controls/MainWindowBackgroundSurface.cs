using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LLMGateway.App.Controls;

public sealed class MainWindowBackgroundSurface : UserControl
{
    private const double MinFrameIntervalSeconds = 1.0 / 32.0;
    private const double MaxFrameDeltaSeconds = 0.1;

    private readonly Grid _rootGrid = new() { IsHitTestVisible = false };
    private readonly RectangleGeometry _rootClip = new();

    private readonly Grid _liquidRainbowLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Rectangle _liquidBaseRect = new() { IsHitTestVisible = false };
    private readonly Canvas _liquidCanvas = new() { IsHitTestVisible = false };
    private const int OrbSize = LiquidRainbowFieldModel.TextureSize;
    private const int DitherPixels = 512;
    private readonly Canvas _ditherLayer = new() { IsHitTestVisible = false };
    private WriteableBitmap? _ditherTile;
    private readonly List<(Grid Host, Image From, Image To, MatrixTransform Transform)> _orbs = new(LiquidRainbowFieldModel.LobeCount);
    private readonly Rectangle _veilRect = new() { IsHitTestVisible = false };
    private readonly LinearGradientBrush _veilBrush = new();

    private readonly Grid _localImageLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Rectangle _imageBackdropRect = new() { IsHitTestVisible = false };
    private readonly Image _localImage = new()
    {
        Stretch = Stretch.UniformToFill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    private readonly Grid _scrimLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Rectangle _scrimBaseRect = new() { IsHitTestVisible = false };

    private readonly Rectangle _frostedGlassLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Grid _liquidGlassLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Rectangle _liquidGlassBlurRect = new() { IsHitTestVisible = false };
    private readonly Rectangle _liquidGlassSheenRect = new() { IsHitTestVisible = false };

    private AccessibilitySettings? _accessibilitySettings;
    private UISettings? _uiSettings;
    private AppearanceSettingsSubscriptions? _systemListeners;

    private MainWindowBackgroundSettings? _settings;
    private MainWindowBackgroundImageStore? _imageStore;
    private MainWindowBackgroundMode? _overrideMode;
    private WindowMaterialStyle? _overrideMaterialStyle;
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
    private bool? _appliedLightPalette;

    private readonly Stopwatch _frameStopwatch = new();
    private bool _isRenderingSubscribed;
    private double _accumulatedPhaseSeconds;
    private double _lastRenderElapsedSeconds;
    private double _lastFrameStampSeconds;

    internal Func<bool>? AnimationsEnabledOverride { get; set; }
    internal Func<bool>? HighContrastOverride { get; set; }
    internal MainWindowBackgroundRenderState CurrentRenderState { get; private set; }
    internal Rectangle FrostedGlassLayerForTest => _frostedGlassLayer;
    internal Rectangle ScrimBaseRectForTest => _scrimBaseRect;
    internal Grid ScrimLayerForTest => _scrimLayer;
    internal Rectangle LiquidGlassBlurRectForTest => _liquidGlassBlurRect;
    internal Grid LiquidGlassLayerForTest => _liquidGlassLayer;
    internal FrameworkElement? LensSource => CurrentRenderState.ShowLiquidGlassOverlay
        ? CurrentRenderState.ShowLiquidRainbow ? _liquidRainbowLayer
        : CurrentRenderState.ShowLocalImage ? _localImageLayer : null
        : null;

    internal event Action<MainWindowBackgroundRenderState>? RenderStateChanged;

    public MainWindowBackgroundSurface()
    {
        IsHitTestVisible = false;
        IsTabStop = false;

        _rootGrid.Clip = _rootClip;
        BuildLiquidRainbowVisuals();
        BuildLocalImageVisuals();
        BuildScrimVisuals();
        BuildMaterialOverlayVisuals();

        _rootGrid.Children.Add(_liquidRainbowLayer);
        _rootGrid.Children.Add(_localImageLayer);
        _rootGrid.Children.Add(_scrimLayer);
        _rootGrid.Children.Add(_frostedGlassLayer);
        _rootGrid.Children.Add(_liquidGlassLayer);
        _rootGrid.Children.Add(_ditherLayer);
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

    internal void SetOverrideMaterialStyle(WindowMaterialStyle? overrideStyle)
    {
        if (_overrideMaterialStyle == overrideStyle)
            return;

        _overrideMaterialStyle = overrideStyle;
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

    internal void ForceEvaluateForTest()
    {
        ApplyThemePalette(force: true);
        EvaluateAndApply();
    }

    private void DetachCore(bool clearAttachments)
    {
        _detached = true;
        UpdateDitherLayer(false);
        _imageLoadGeneration++;
        StopAndResetLiquidAnimation();
        ReleaseLocalImageSource();

        if (_settings is not null)
        {
            _settings.Changed -= OnSettingsChanged;
        }

        _systemListeners?.Dispose();
        _systemListeners = null;
        _accessibilitySettings = null;
        _uiSettings = null;

        if (clearAttachments)
        {
            _settings = null;
            _imageStore = null;
            _overrideMode = null;
            _overrideMaterialStyle = null;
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
        UpdateSurfaceBounds();
        ApplyThemePalette(force: true);
        EvaluateAndApply();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        PauseLiquidAnimation();
        ReleaseLocalImageSource();
        EvaluateAndApply();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSurfaceBounds();
        EvaluateAndApply();
        if (CurrentRenderState.ShowLiquidRainbow)
        {
            var phase = ReadAnimationsEnabled()
                ? _accumulatedPhaseSeconds
                : LiquidRainbowFieldModel.StaticCanonicalPhaseSeconds;
            RenderLiquidRainbowFrame(phase);
        }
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
        if (_systemListeners is not null) return;
        var listeners = _systemListeners = new AppearanceSettingsSubscriptions(MarshalSystemRefresh);
        _accessibilitySettings = AppearanceSettingsSubscriptions.Read<AccessibilitySettings?>(() => new(), null);
        if (_accessibilitySettings is { } accessibility)
        {
            TypedEventHandler<AccessibilitySettings, object> contrast = listeners.Changed;
            listeners.Listen(() => accessibility.HighContrastChanged += contrast,
                () => accessibility.HighContrastChanged -= contrast);
        }

        _uiSettings = AppearanceSettingsSubscriptions.Read<UISettings?>(() => new(), null);
        if (_uiSettings is { } ui)
        {
            TypedEventHandler<UISettings, object> colors = listeners.Changed;
            listeners.Listen(() => ui.ColorValuesChanged += colors, () => ui.ColorValuesChanged -= colors);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
                AppearanceSettingsSubscriptions.Read(() => ApiInformation.IsEventPresent(
                    "Windows.UI.ViewManagement.UISettings", "AnimationsEnabledChanged"), false))
            {
                TypedEventHandler<UISettings, UISettingsAnimationsEnabledChangedEventArgs> animations = listeners.Changed;
                listeners.Listen(
                    () =>
                    {
                        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                            ui.AnimationsEnabledChanged += animations;
                    },
                    () =>
                    {
                        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                            ui.AnimationsEnabledChanged -= animations;
                    });
            }
        }
    }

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

    private void UpdateSurfaceBounds()
    {
        var width = Math.Max(0, ActualWidth);
        var height = Math.Max(0, ActualHeight);
        _rootClip.Rect = new Rect(0, 0, width, height);
        _liquidCanvas.Width = width;
        _liquidCanvas.Height = height;
    }

    private bool ReadIsHighContrast()
    {
        if (HighContrastOverride is { } overrideFn)
        {
            return overrideFn();
        }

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
        if (AnimationsEnabledOverride is { } overrideFn)
        {
            return overrideFn();
        }

        try
        {
            return _uiSettings?.AnimationsEnabled ?? true;
        }
        catch (Exception)
        {
            return true;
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
                IsHighContrast: ReadIsHighContrast(),
                IsLightTheme: IsLightTheme(),
                SystemAnimationsEnabled: false,
                IsHostVisible: false,
                IsWindowMinimized: false,
                IsWindowOffscreen: false,
                IsSurfaceLoaded: _isLoaded,
                HasNonZeroBounds: ActualWidth > 0 && ActualHeight > 0,
                RequestedMaterialStyle: _overrideMaterialStyle ?? WindowMaterialStyle.Mica)));
            return;
        }

        var requestedMode = _overrideMode ?? _settings.Mode;
        var requestedStyle = _overrideMaterialStyle ?? _settings.MaterialStyle;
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
            HasNonZeroBounds: ActualWidth > 0 && ActualHeight > 0,
            RequestedMaterialStyle: requestedStyle,
            RequestedBlurStrength: _settings.BlurStrength));

        ApplyVisualState(state);
    }

    private void ApplyVisualState(MainWindowBackgroundRenderState state)
    {
        var previous = CurrentRenderState;
        UpdateDitherLayer(state.ShowLiquidRainbow);
        CurrentRenderState = state;

        ApplyThemePalette(force: false);

        _liquidRainbowLayer.Visibility = state.ShowLiquidRainbow ? Visibility.Visible : Visibility.Collapsed;
        _localImageLayer.Visibility = state.ShowLocalImage ? Visibility.Visible : Visibility.Collapsed;
        _scrimLayer.Visibility = state.ShowContrastScrim ? Visibility.Visible : Visibility.Collapsed;
        _scrimBaseRect.Opacity = state.ContrastScrimOpacity;

        var hasCustomBackdrop = state.ShowLiquidRainbow || state.ShowLocalImage;
        var showBlur = hasCustomBackdrop && state.BlurOverlayOpacity > 0.0;
        _frostedGlassLayer.Visibility = state.ShowFrostedGlassOverlay && showBlur
            ? Visibility.Visible
            : Visibility.Collapsed;
        _frostedGlassLayer.Opacity = state.ShowFrostedGlassOverlay && showBlur
            ? state.BlurOverlayOpacity
            : 0.0;
        _liquidGlassLayer.Visibility = state.ShowLiquidGlassOverlay
            ? Visibility.Visible
            : Visibility.Collapsed;
        _liquidGlassBlurRect.Visibility = state.ShowLiquidGlassOverlay && showBlur
            ? Visibility.Visible
            : Visibility.Collapsed;
        _liquidGlassBlurRect.Opacity = state.ShowLiquidGlassOverlay && showBlur
            ? state.BlurOverlayOpacity
            : 0.0;

        if (state.ShowLiquidRainbow)
        {
            if (state.ShouldAnimateLiquidRainbow)
            {
                StartOrResumeLiquidAnimation();
            }
            else if (!ReadAnimationsEnabled())
            {
                ShowStaticCanonicalLiquidFrame();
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
        RenderLiquidRainbowFrame(_accumulatedPhaseSeconds);
        if (_isRenderingSubscribed)
            return;

        _frameStopwatch.Restart();
        _lastFrameStampSeconds = 0.0;
        _lastRenderElapsedSeconds = -1.0;
        _isRenderingSubscribed = true;
        CompositionTarget.Rendering += OnCompositionTargetRendering;
    }

    private void PauseLiquidAnimation()
    {
        if (_isRenderingSubscribed)
        {
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
            _isRenderingSubscribed = false;
        }
        _frameStopwatch.Stop();
        if (CurrentRenderState.ShowLiquidRainbow)
        {
            RenderLiquidRainbowFrame(_accumulatedPhaseSeconds);
        }
    }

    private void ShowStaticCanonicalLiquidFrame()
    {
        if (_isRenderingSubscribed)
        {
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
            _isRenderingSubscribed = false;
        }
        _frameStopwatch.Stop();
        RenderLiquidRainbowFrame(LiquidRainbowFieldModel.StaticCanonicalPhaseSeconds);
    }

    private void StopAndResetLiquidAnimation()
    {
        if (_isRenderingSubscribed)
        {
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
            _isRenderingSubscribed = false;
        }
        _frameStopwatch.Stop();
        // Dropping the mode (unlike temporarily pausing it) also releases
        // the ten cached sprite bitmaps held by this surface.
        foreach (var orb in _orbs)
            _liquidCanvas.Children.Remove(orb.Host);
        _orbs.Clear();
        _accumulatedPhaseSeconds = 0.0;
        _lastFrameStampSeconds = 0.0;
        _lastRenderElapsedSeconds = 0.0;
    }

    private void OnCompositionTargetRendering(object? sender, object e)
    {
        if (_detached || !CurrentRenderState.ShouldAnimateLiquidRainbow)
        {
            PauseLiquidAnimation();
            return;
        }

        var now = _frameStopwatch.Elapsed.TotalSeconds;
        var dt = now - _lastFrameStampSeconds;
        if (dt <= 0.0)
            return;

        if (_lastRenderElapsedSeconds >= 0.0 && (now - _lastRenderElapsedSeconds) < MinFrameIntervalSeconds)
            return;

        _lastFrameStampSeconds = now;
        _lastRenderElapsedSeconds = now;
        _accumulatedPhaseSeconds += Math.Min(dt, MaxFrameDeltaSeconds);

        RenderLiquidRainbowFrame(_accumulatedPhaseSeconds);
    }

    private void RenderLiquidRainbowFrame(double phaseSeconds)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        var isLight = IsLightTheme();
        var frame = LiquidRainbowFieldModel.Evaluate(phaseSeconds, isLight);
        // Mica has no in-app acrylic tint to soften the brightest overlaps.
        // Attenuate just the moving bands, keeping the blue floor unchanged.
        var intensity = !isLight && CurrentRenderState.EffectiveMaterialStyle == WindowMaterialStyle.Mica ? 0.90 : 1.0;
        UpdateBaseGradient(frame);
        if (_orbs.Count == 0) CreateLobeVisuals(frame);

        for (var i = 0; i < _orbs.Count && i < frame.Lobes.Length; i++)
        {
            var lobe = frame.Lobes[i];
            var orb = _orbs[i];
            var p = lobe.Project(width, height);
            orb.Transform.Matrix = new Matrix(
                p.XX / OrbSize, p.XY / OrbSize, p.YX / OrbSize, p.YY / OrbSize,
                p.X - (p.XX + p.YX) / 2, p.Y - (p.XY + p.YY) / 2);
            orb.Host.Opacity = lobe.Opacity * intensity;
            orb.From.Opacity = lobe.FromWeight;
            orb.To.Opacity = lobe.Mix;
        }

        _veilRect.Width = width;
        _veilRect.Height = height;
        _veilRect.Opacity = frame.Veil.Opacity;
        _veilBrush.StartPoint = new Point(frame.Veil.StartX, frame.Veil.StartY);
        _veilBrush.EndPoint = new Point(frame.Veil.EndX, frame.Veil.EndY);
        _veilBrush.GradientStops[0].Color = Color.FromArgb(0, frame.Veil.ColorA.R, frame.Veil.ColorA.G, frame.Veil.ColorA.B);
        _veilBrush.GradientStops[1].Color = Color.FromArgb(148, frame.Veil.ColorA.R, frame.Veil.ColorA.G, frame.Veil.ColorA.B);
        _veilBrush.GradientStops[2].Color = Color.FromArgb(148, frame.Veil.ColorB.R, frame.Veil.ColorB.G, frame.Veil.ColorB.B);
        _veilBrush.GradientStops[3].Color = Color.FromArgb(118, frame.Veil.ColorC.R, frame.Veil.ColorC.G, frame.Veil.ColorC.B);
        _veilBrush.GradientStops[4].Color = Color.FromArgb(0, frame.Veil.ColorC.R, frame.Veil.ColorC.G, frame.Veil.ColorC.B);
    }

    private void CreateLobeVisuals(LiquidRainbowFrame frame)
    {
        static Image Sprite(LiquidRgb color)
        {
            var bitmap = new WriteableBitmap(OrbSize, OrbSize);
            using var buffer = bitmap.PixelBuffer.AsStream();
            buffer.Write(LiquidRainbowFieldModel.CreateTexture(color));
            bitmap.Invalidate();
            return new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
        }

        foreach (var lobe in frame.Lobes)
        {
            var transform = new MatrixTransform();
            var host = new Grid { Width = OrbSize, Height = OrbSize, RenderTransform = transform, IsHitTestVisible = false };
            var from = Sprite(lobe.From);
            var to = Sprite(lobe.To);
            host.Children.Add(from);
            host.Children.Add(to);
            _liquidCanvas.Children.Insert(_orbs.Count, host);
            _orbs.Add((host, from, to, transform));
        }
    }

    private void UpdateBaseGradient(LiquidRainbowFrame frame)
    {
        if (_liquidBaseRect.Fill is not LinearGradientBrush baseBrush || baseBrush.GradientStops.Count != 3)
        {
            baseBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            baseBrush.GradientStops.Add(new GradientStop { Offset = 0.0 });
            baseBrush.GradientStops.Add(new GradientStop { Offset = 0.5 });
            baseBrush.GradientStops.Add(new GradientStop { Offset = 1.0 });
            _liquidBaseRect.Fill = baseBrush;
        }

        baseBrush.GradientStops[0].Color = Color.FromArgb(255, frame.BaseStart.R, frame.BaseStart.G, frame.BaseStart.B);
        baseBrush.GradientStops[1].Color = Color.FromArgb(255, frame.BaseMid.R, frame.BaseMid.G, frame.BaseMid.B);
        baseBrush.GradientStops[2].Color = Color.FromArgb(255, frame.BaseEnd.R, frame.BaseEnd.G, frame.BaseEnd.B);
    }

    private void BuildLiquidRainbowVisuals()
    {
        _liquidRainbowLayer.Children.Add(_liquidBaseRect);

        _veilBrush.GradientStops.Add(new GradientStop { Offset = 0.0 });
        _veilBrush.GradientStops.Add(new GradientStop { Offset = 0.22 });
        _veilBrush.GradientStops.Add(new GradientStop { Offset = 0.52 });
        _veilBrush.GradientStops.Add(new GradientStop { Offset = 0.80 });
        _veilBrush.GradientStops.Add(new GradientStop { Offset = 1.0 });
        _veilRect.Fill = _veilBrush;
        Canvas.SetLeft(_veilRect, 0);
        Canvas.SetTop(_veilRect, 0);
        _liquidCanvas.Children.Add(_veilRect);

        _liquidRainbowLayer.Children.Add(_liquidCanvas);
    }

    // Static, viewport-anchored 8-bit dither. Premultiplied BGRA ranges from
    // black to white at 3/255 alpha, with balanced pairs to suppress grain.
    // Reuse one tile after the material blur, behind all content and text.
    private static WriteableBitmap CreateDitherTile()
    {
        var tile = new WriteableBitmap(DitherPixels, DitherPixels);
        using var buffer = tile.PixelBuffer.AsStream();
        LiquidRainbowFieldModel.WriteDither(buffer, DitherPixels);
        tile.Invalidate();
        return tile;
    }

    private void UpdateDitherLayer(bool show)
    {
        if (!show || !_isLoaded || ActualWidth <= 0 || ActualHeight <= 0)
        {
            _ditherLayer.Children.Clear();
            _ditherTile = null;
            return;
        }

        var size = DitherPixels / (XamlRoot?.RasterizationScale ?? 1);
        var cols = (int)Math.Ceiling(ActualWidth / size);
        var rows = (int)Math.Ceiling(ActualHeight / size);
        _ditherTile ??= CreateDitherTile();
        var tiles = _ditherLayer.Children;
        while (tiles.Count > rows * cols) tiles.RemoveAt(tiles.Count - 1);
        for (var i = 0; i < rows * cols; i++)
        {
            if (i == tiles.Count)
                tiles.Add(new Image { Source = _ditherTile, Stretch = Stretch.Fill, IsHitTestVisible = false });
            var image = (Image)tiles[i];
            image.Width = image.Height = size;
            Canvas.SetLeft(image, (i % cols) * size);
            Canvas.SetTop(image, (i / cols) * size);
        }
    }

    private void BuildLocalImageVisuals()
    {
        _localImageLayer.Children.Add(_imageBackdropRect);
        _localImageLayer.Children.Add(_localImage);
    }

    private void BuildScrimVisuals()
    {
        _scrimLayer.Children.Add(_scrimBaseRect);
    }

    private void BuildMaterialOverlayVisuals()
    {
        _liquidGlassLayer.Children.Add(_liquidGlassBlurRect);
        _liquidGlassLayer.Children.Add(_liquidGlassSheenRect);
    }

    private void ApplyThemePalette(bool force)
    {
        var isLight = IsLightTheme();
        if (!force && _appliedLightPalette == isLight)
            return;

        _appliedLightPalette = isLight;

        _imageBackdropRect.Fill = new SolidColorBrush(isLight
            ? Color.FromArgb(255, 245, 245, 245)
            : Color.FromArgb(255, 18, 18, 18));
        _scrimBaseRect.Fill = new SolidColorBrush(isLight
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(255, 0, 0, 0));

        _frostedGlassLayer.Fill = WindowBackdropCoordinator.CreateWindowFrostedBackgroundBrush(isLight);
        _liquidGlassBlurRect.Fill = WindowBackdropCoordinator.CreateWindowLiquidGlassBackgroundBrush(isLight);

        _liquidGlassSheenRect.Fill = LiquidGlassLighting.CreateXamlBrush(isLight, LiquidGlassLightLayer.Sheen);

        if (CurrentRenderState.ShowLiquidRainbow)
        {
            var phase = ReadAnimationsEnabled()
                ? _accumulatedPhaseSeconds
                : LiquidRainbowFieldModel.StaticCanonicalPhaseSeconds;
            RenderLiquidRainbowFrame(phase);
        }
    }
}
