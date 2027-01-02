using System.Buffers.Binary;
using LLMGateway.App;
using LLMGateway.Core.Sync;

namespace LLMGateway.Tests;

public sealed class MainWindowBackgroundTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "llmgw-bg-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort temp cleanup.
        }
    }

    [Theory]
    [InlineData((int)WindowMaterialStyle.FrostedGlass, (int)WindowEffectiveBackdropKind.DesktopAcrylic, true, 0.90)]
    [InlineData((int)WindowMaterialStyle.FrostedGlass, (int)WindowEffectiveBackdropKind.DesktopAcrylic, false, 0.68)]
    [InlineData((int)WindowMaterialStyle.FrostedGlass, (int)WindowEffectiveBackdropKind.HighContrastNone, true, 0.68)]
    [InlineData((int)WindowMaterialStyle.LiquidGlass, (int)WindowEffectiveBackdropKind.DesktopAcrylic, true, 0.68)]
    [InlineData((int)WindowMaterialStyle.Mica, (int)WindowEffectiveBackdropKind.SystemMica, true, 0.68)]
    public void MutedHintOpacityChangesOnlyForLightFrosted(
        int style, int backdrop, bool isLight, double expected)
    {
        var state = default(MainWindowBackgroundRenderState) with
        {
            EffectiveMaterialStyle = (WindowMaterialStyle)style,
            EffectiveBackdrop = (WindowEffectiveBackdropKind)backdrop
        };
        Assert.Equal(expected, MainWindowBackgroundPolicy.ResolveFrostedHintOpacity(state, isLight, 0.68));
        Assert.Equal(0.95, MainWindowBackgroundPolicy.ResolveFrostedHintOpacity(state, isLight, 0.95));
    }

    [Theory]
    [InlineData(null, "Default")]
    [InlineData("", "Default")]
    [InlineData("default", "Default")]
    [InlineData("DEFAULT", "Default")]
    [InlineData("liquid-rainbow", "LiquidRainbow")]
    [InlineData("  Liquid-Rainbow  ", "LiquidRainbow")]
    [InlineData("local-image", "LocalImage")]
    [InlineData("unknown-mode", "Default")]
    public void Parses_and_serializes_background_modes_safely(string? raw, string expectedModeName)
    {
        var expected = Enum.Parse<MainWindowBackgroundMode>(expectedModeName);
        var parsed = MainWindowBackgroundPolicy.ParseMode(raw);
        Assert.Equal(expected, parsed);

        var serialized = MainWindowBackgroundPolicy.SerializeMode(parsed);
        Assert.Equal(parsed, MainWindowBackgroundPolicy.ParseMode(serialized));
    }

    [Theory]
    [InlineData(null, "Mica")]
    [InlineData("", "Mica")]
    [InlineData("mica", "Mica")]
    [InlineData("  MICA  ", "Mica")]
    [InlineData("frosted-glass", "FrostedGlass")]
    [InlineData("liquid-glass", "LiquidGlass")]
    [InlineData("unknown-style", "Mica")]
    public void Parses_and_serializes_material_styles_safely(string? raw, string expectedStyleName)
    {
        var expected = Enum.Parse<WindowMaterialStyle>(expectedStyleName);
        var parsed = MainWindowBackgroundPolicy.ParseMaterialStyle(raw);
        Assert.Equal(expected, parsed);

        var serialized = MainWindowBackgroundPolicy.SerializeMaterialStyle(parsed);
        Assert.Equal(parsed, MainWindowBackgroundPolicy.ParseMaterialStyle(serialized));
    }

    [Fact]
    public void Policy_resolves_default_liquid_rainbow_and_local_image_scrim_and_motion()
    {
        var defaultState = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.Default,
            HasUsableLocalImage: true,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));

        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, defaultState.EffectiveMode);
        Assert.Equal(WindowMaterialStyle.Mica, defaultState.EffectiveMaterialStyle);
        Assert.Equal(WindowEffectiveBackdropKind.SystemMica, defaultState.EffectiveBackdrop);
        Assert.False(defaultState.ShowCustomSurface);
        Assert.False(defaultState.ShowFrostedGlassOverlay);
        Assert.False(defaultState.ShowLiquidGlassOverlay);
        Assert.False(defaultState.ShowContrastScrim);
        Assert.False(defaultState.ShouldAnimateLiquidRainbow);
        Assert.False(defaultState.UseTransparentContentBackdrop);

        var rainbowDark = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LiquidRainbow,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));

        Assert.Equal(MainWindowBackgroundEffectiveMode.LiquidRainbow, rainbowDark.EffectiveMode);
        Assert.True(rainbowDark.ShowLiquidRainbow);
        Assert.True(rainbowDark.ShowContrastScrim);
        Assert.Equal(0.28, rainbowDark.ContrastScrimOpacity);
        Assert.True(rainbowDark.ShouldAnimateLiquidRainbow);
        Assert.True(rainbowDark.UseTransparentContentBackdrop);

        var rainbowLightState = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LiquidRainbow,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: true,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));
        Assert.Equal(0.30, rainbowLightState.ContrastScrimOpacity);

        var localLight = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LocalImage,
            HasUsableLocalImage: true,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: true,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));

        Assert.Equal(MainWindowBackgroundEffectiveMode.LocalImage, localLight.EffectiveMode);
        Assert.True(localLight.ShowLocalImage);
        Assert.True(localLight.ShowContrastScrim);
        Assert.Equal(0.56, localLight.ContrastScrimOpacity);
        Assert.False(localLight.ShouldAnimateLiquidRainbow);
        Assert.True(localLight.UseTransparentContentBackdrop);
    }

    [Theory]
    [InlineData("Mica", "SystemMica", false, false, false)]
    [InlineData("FrostedGlass", "DesktopAcrylic", true, false, true)]
    [InlineData("LiquidGlass", "DesktopAcrylic", false, true, true)]
    public void Policy_separates_material_styles_from_background_choice(
        string styleName,
        string expectedBackdropName,
        bool expectFrosted,
        bool expectLiquidGlass,
        bool expectTransparentContentOnDefault)
    {
        var style = Enum.Parse<WindowMaterialStyle>(styleName);
        var expectedBackdrop = Enum.Parse<WindowEffectiveBackdropKind>(expectedBackdropName);

        var defaultWithStyle = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.Default,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true,
            RequestedMaterialStyle: style));

        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, defaultWithStyle.EffectiveMode);
        Assert.Equal(style, defaultWithStyle.EffectiveMaterialStyle);
        Assert.Equal(expectedBackdrop, defaultWithStyle.EffectiveBackdrop);
        Assert.Equal(expectFrosted, defaultWithStyle.ShowFrostedGlassOverlay);
        Assert.Equal(expectLiquidGlass, defaultWithStyle.ShowLiquidGlassOverlay);
        Assert.Equal(expectTransparentContentOnDefault, defaultWithStyle.UseTransparentContentBackdrop);

        var rainbowWithStyle = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LiquidRainbow,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: true,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true,
            RequestedMaterialStyle: style));

        Assert.Equal(MainWindowBackgroundEffectiveMode.LiquidRainbow, rainbowWithStyle.EffectiveMode);
        Assert.Equal(style, rainbowWithStyle.EffectiveMaterialStyle);
        Assert.Equal(expectedBackdrop, rainbowWithStyle.EffectiveBackdrop);
        Assert.Equal(expectFrosted, rainbowWithStyle.ShowFrostedGlassOverlay);
        Assert.Equal(expectLiquidGlass, rainbowWithStyle.ShowLiquidGlassOverlay);
        Assert.True(rainbowWithStyle.ShouldAnimateLiquidRainbow);
        Assert.True(rainbowWithStyle.UseTransparentContentBackdrop);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiquidRainbowFieldModel_moves_two_cool_bands_and_only_warms_the_edge(bool isLightTheme)
    {
        var frames = Enumerable.Range(0, 128).Select(i =>
            LiquidRainbowFieldModel.Evaluate(i * 0.25, isLightTheme)).ToArray();
        foreach (var frame in frames)
        {
            Assert.All(new[] { frame.BaseStart, frame.BaseMid, frame.BaseEnd },
                c => Assert.True(c.B > c.R && c.G > c.R));
            Assert.Equal(5, frame.Lobes.Length);
            Assert.All(frame.Lobes.Take(4), lobe =>
            {
                Assert.True(lobe.From.B > lobe.From.R && lobe.To.B > lobe.To.R);
                Assert.True(lobe.WidthNorm > lobe.HeightNorm);
            });
            var accent = frame.Lobes[^1];
            Assert.True(accent.From.R > accent.From.G && accent.From.G > accent.From.B);
            Assert.True(accent.To.R > accent.To.G && accent.To.G > accent.To.B);
            Assert.True(accent.CenterXNorm >= 0.89 && accent.WidthNorm * accent.HeightNorm < 0.21);
            Assert.All(frame.Lobes, lobe =>
            {
                Assert.InRange(lobe.Mix, 0, 1);
                Assert.InRange(lobe.FromWeight, 0, 1);
                Assert.InRange(lobe.Opacity, 0, 1);
            });
        }
        Assert.Contains(frames, f => f.Lobes[^1].Opacity < 0.01);
        Assert.Contains(frames, f => f.Lobes[^1].Opacity > 0.5);
        Assert.Contains(frames, f => f.Lobes[1].CenterXNorm < 0.15 && f.Lobes[1].CenterYNorm < 0.20);
        Assert.Contains(frames, f => f.Lobes[1].CenterXNorm > 0.6 && f.Lobes[1].CenterYNorm > 0.45);
        Assert.True(frames[0].Lobes[3].CenterYNorm - frames[18].Lobes[3].CenterYNorm > 0.35);
    }

    [Theory]
    [InlineData(352, 780)]
    [InlineData(1080, 648)]
    public void LiquidRainbowFieldModel_projects_rotation_in_normalized_viewport_space(double width, double height)
    {
        foreach (var lobe in LiquidRainbowFieldModel.Evaluate(2.4, false).Lobes)
        {
            var p = lobe.Project(width, height);
            Assert.Equal(lobe.CenterXNorm, p.X / width, 8);
            Assert.Equal(lobe.CenterYNorm, p.Y / height, 8);
            Assert.Equal(lobe.WidthNorm, Math.Sqrt(Math.Pow(p.XX / width, 2) + Math.Pow(p.XY / height, 2)), 8);
            Assert.Equal(lobe.HeightNorm, Math.Sqrt(Math.Pow(p.YX / width, 2) + Math.Pow(p.YY / height, 2)), 8);
            Assert.Equal(0, p.XX * p.YX / (width * width) + p.XY * p.YY / (height * height), 8);
        }
    }

    [Fact]
    public void LiquidRainbow_sprite_has_smooth_symmetric_falloff_and_premultiplied_pixels()
    {
        var pixels = LiquidRainbowFieldModel.CreateTexture(new(7, 184, 225));
        const int size = LiquidRainbowFieldModel.TextureSize;
        int Channel(int x, int channel) => pixels[(size / 2 * size + x) * 4 + channel];
        Assert.Equal(232, Channel(size / 2, 3));
        Assert.Equal(0, Channel(size - 1, 3));
        for (var x = size / 2; x < size; x++)
        {
            var alpha = Channel(x, 3);
            Assert.Equal(alpha, Channel(size - x - 1, 3));
            Assert.InRange(Channel(x - 1, 3) - alpha, 0, 3);
            for (var c = 0; c < 3; c++)
                Assert.InRange(Channel(x, c), 0, alpha);
        }
    }

    [Fact]
    public void LiquidRainbow_dither_is_static_neutral_and_balanced_without_crawling_noise()
    {
        using var first = new MemoryStream();
        using var second = new MemoryStream();
        LiquidRainbowFieldModel.WriteDither(first, 32);
        LiquidRainbowFieldModel.WriteDither(second, 32);
        var data = first.ToArray();
        Assert.Equal(data, second.ToArray());
        Assert.Equal(32 * 32 * 4, data.Length);
        for (var i = 0; i < data.Length; i += 4)
        {
            Assert.Equal(3, data[i + 3]);
            Assert.Equal(data[i], data[i + 1]);
            Assert.Equal(data[i], data[i + 2]);
            Assert.InRange(data[i], (byte)0, (byte)3);
            if (i % 8 == 0) Assert.Equal(3, data[i] + data[i + 4]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiquidRainbowFieldModel_produces_distinct_timed_frames_with_real_motion_and_hue_shift(bool isLightTheme)
    {
        var f0 = LiquidRainbowFieldModel.Evaluate(0.0, isLightTheme);
        var f1 = LiquidRainbowFieldModel.Evaluate(1.0, isLightTheme);
        var f2 = LiquidRainbowFieldModel.Evaluate(2.0, isLightTheme);

        Assert.Equal(5, f0.Lobes.Length);
        double TotalDisplacement(LiquidRainbowFrame a, LiquidRainbowFrame b)
        {
            double sum = 0;
            for (var i = 0; i < a.Lobes.Length; i++)
            {
                sum += Math.Abs(a.Lobes[i].CenterXNorm - b.Lobes[i].CenterXNorm) +
                       Math.Abs(a.Lobes[i].CenterYNorm - b.Lobes[i].CenterYNorm);
            }
            return sum;
        }

        double TotalHueShift(LiquidRainbowFrame a, LiquidRainbowFrame b)
            => a.Lobes.Zip(b.Lobes, (left, right) => Math.Abs(left.Mix - right.Mix)).Sum();

        Assert.True(TotalDisplacement(f0, f1) > 0.15, "Expected visible lobe motion from t=0s to t=1s.");
        Assert.True(TotalDisplacement(f1, f2) > 0.15, "Expected visible lobe motion from t=1s to t=2s.");
        Assert.True(TotalHueShift(f0, f1) > 0.25, "Expected visible hue/color evolution from t=0s to t=1s.");
        Assert.True(TotalHueShift(f1, f2) > 0.25, "Expected visible hue/color evolution from t=1s to t=2s.");

        // Static canonical frame is deterministic when reduced motion is active.
        var staticA = LiquidRainbowFieldModel.Evaluate(LiquidRainbowFieldModel.StaticCanonicalPhaseSeconds, isLightTheme);
        var staticB = LiquidRainbowFieldModel.Evaluate(LiquidRainbowFieldModel.StaticCanonicalPhaseSeconds, isLightTheme);
        Assert.Equal(staticA.BaseStart, staticB.BaseStart);
        Assert.Equal(staticA.Veil, staticB.Veil);
        Assert.True(staticA.Lobes.SequenceEqual(staticB.Lobes));
    }

    [Theory]
    [InlineData("LiquidRainbow")]
    [InlineData("LocalImage")]
    public void Policy_falls_back_to_default_in_high_contrast(string modeName)
    {
        var mode = Enum.Parse<MainWindowBackgroundMode>(modeName);
        var state = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            mode,
            HasUsableLocalImage: true,
            ImageLoadFailed: false,
            IsHighContrast: true,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));

        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, state.EffectiveMode);
        Assert.Equal(MainWindowBackgroundFallbackReason.HighContrast, state.FallbackReason);
        Assert.Equal(WindowMaterialStyle.Mica, state.EffectiveMaterialStyle);
        Assert.Equal(WindowEffectiveBackdropKind.HighContrastNone, state.EffectiveBackdrop);
        Assert.False(state.ShowCustomSurface);
        Assert.False(state.ShowLiquidRainbow);
        Assert.False(state.ShowLocalImage);
        Assert.False(state.ShowFrostedGlassOverlay);
        Assert.False(state.ShowLiquidGlassOverlay);
        Assert.False(state.ShowContrastScrim);
        Assert.False(state.ShouldAnimateLiquidRainbow);
        Assert.False(state.UseTransparentContentBackdrop);
    }

    [Theory]
    [InlineData(false, true, false, false, true, true)]   // Reduced motion
    [InlineData(true, false, false, false, true, true)]   // Hidden to tray / invisible
    [InlineData(true, true, true, false, true, true)]     // Minimized
    [InlineData(true, true, false, true, true, true)]     // Offscreen
    [InlineData(true, true, false, false, false, true)]   // Unloaded
    [InlineData(true, true, false, false, true, false)]   // Zero bounds
    public void Policy_pauses_liquid_rainbow_when_reduced_motion_or_offscreen(
        bool animationsEnabled,
        bool hostVisible,
        bool minimized,
        bool offscreen,
        bool surfaceLoaded,
        bool nonZeroBounds)
    {
        var state = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LiquidRainbow,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: false,
            SystemAnimationsEnabled: animationsEnabled,
            IsHostVisible: hostVisible,
            IsWindowMinimized: minimized,
            IsWindowOffscreen: offscreen,
            IsSurfaceLoaded: surfaceLoaded,
            HasNonZeroBounds: nonZeroBounds));

        Assert.Equal(MainWindowBackgroundEffectiveMode.LiquidRainbow, state.EffectiveMode);
        Assert.True(state.ShowLiquidRainbow);
        Assert.True(state.ShowContrastScrim);
        Assert.False(state.ShouldAnimateLiquidRainbow);
    }

    [Fact]
    public void Policy_falls_back_safely_when_local_image_is_missing_or_unreadable()
    {
        var missing = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LocalImage,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));

        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, missing.EffectiveMode);
        Assert.Equal(MainWindowBackgroundFallbackReason.MissingImage, missing.FallbackReason);
        Assert.False(missing.ShowLocalImage);

        var failed = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LocalImage,
            HasUsableLocalImage: true,
            ImageLoadFailed: true,
            IsHighContrast: false,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));

        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, failed.EffectiveMode);
        Assert.Equal(MainWindowBackgroundFallbackReason.ImageLoadFailed, failed.FallbackReason);
        Assert.False(failed.ShowLocalImage);
    }

    [Fact]
    public void ImageStore_parses_png_jpeg_webp_and_bmp_headers()
    {
        var png = BuildMinimalPngHeader(1280, 720);
        var pngHeader = MainWindowBackgroundImageStore.InspectImageHeader(png);
        Assert.True(pngHeader.IsValid);
        Assert.Equal(1280, pngHeader.Width);
        Assert.Equal(720, pngHeader.Height);
        Assert.Equal(".png", pngHeader.CanonicalExtension);

        var jpg = BuildMinimalJpegHeader(1920, 1080);
        var jpgHeader = MainWindowBackgroundImageStore.InspectImageHeader(jpg);
        Assert.True(jpgHeader.IsValid);
        Assert.Equal(1920, jpgHeader.Width);
        Assert.Equal(1080, jpgHeader.Height);
        Assert.Equal(".jpg", jpgHeader.CanonicalExtension);

        var webpVp8l = BuildMinimalWebpVp8lHeader(800, 600);
        var webpLHeader = MainWindowBackgroundImageStore.InspectImageHeader(webpVp8l);
        Assert.True(webpLHeader.IsValid);
        Assert.Equal(800, webpLHeader.Width);
        Assert.Equal(600, webpLHeader.Height);
        Assert.Equal(".webp", webpLHeader.CanonicalExtension);

        var webpVp8x = BuildMinimalWebpVp8xHeader(2560, 1440);
        var webpXHeader = MainWindowBackgroundImageStore.InspectImageHeader(webpVp8x);
        Assert.True(webpXHeader.IsValid);
        Assert.Equal(2560, webpXHeader.Width);
        Assert.Equal(1440, webpXHeader.Height);
        Assert.Equal(".webp", webpXHeader.CanonicalExtension);

        var bmp = BuildMinimalBmpHeader(640, 480);
        var bmpHeader = MainWindowBackgroundImageStore.InspectImageHeader(bmp);
        Assert.True(bmpHeader.IsValid);
        Assert.Equal(640, bmpHeader.Width);
        Assert.Equal(480, bmpHeader.Height);
        Assert.Equal(".bmp", bmpHeader.CanonicalExtension);
    }

    [Fact]
    public async Task ImageStore_rejects_empty_oversize_spoofed_and_dimension_bomb_images()
    {
        Directory.CreateDirectory(_tempRoot);
        var store = new MainWindowBackgroundImageStore(Path.Combine(_tempRoot, "appearance"));

        var emptyPath = Path.Combine(_tempRoot, "empty.png");
        await File.WriteAllBytesAsync(emptyPath, []);
        var emptyResult = await store.ImportAsync(emptyPath);
        Assert.False(emptyResult.Succeeded);
        Assert.Equal(MainWindowBackgroundImageError.EmptyFile, emptyResult.Error);

        var spoofedPath = Path.Combine(_tempRoot, "not-an-image.png");
        await File.WriteAllTextAsync(spoofedPath, "<html>not a png</html>");
        var spoofedResult = await store.ImportAsync(spoofedPath);
        Assert.False(spoofedResult.Succeeded);
        Assert.Equal(MainWindowBackgroundImageError.UnsupportedFormat, spoofedResult.Error);

        var dimensionBomb = BuildMinimalPngHeader(9000, 100);
        var bombPath = Path.Combine(_tempRoot, "too-wide.png");
        await File.WriteAllBytesAsync(bombPath, dimensionBomb);
        var bombResult = await store.ImportAsync(bombPath);
        Assert.False(bombResult.Succeeded);
        Assert.Equal(MainWindowBackgroundImageError.DimensionsOutOfRange, bombResult.Error);

        var pixelBomb = BuildMinimalPngHeader(7000, 7000); // 49 MP > 36 MP limit
        var pixelPath = Path.Combine(_tempRoot, "too-many-pixels.png");
        await File.WriteAllBytesAsync(pixelPath, pixelBomb);
        var pixelResult = await store.ImportAsync(pixelPath);
        Assert.False(pixelResult.Succeeded);
        Assert.Equal(MainWindowBackgroundImageError.DimensionsOutOfRange, pixelResult.Error);

        var oversizePath = Path.Combine(_tempRoot, "oversize.png");
        await using (var fs = File.Create(oversizePath))
        {
            var header = BuildMinimalPngHeader(100, 100);
            await fs.WriteAsync(header);
            fs.SetLength(MainWindowBackgroundImageStore.MaxImageBytes + 1);
        }
        var oversizeResult = await store.ImportAsync(oversizePath);
        Assert.False(oversizeResult.Succeeded);
        Assert.Equal(MainWindowBackgroundImageError.FileTooLarge, oversizeResult.Error);
    }

    [Fact]
    public async Task ImageStore_imports_sanitizes_resolves_and_rejects_traversal()
    {
        Directory.CreateDirectory(_tempRoot);
        var appearanceDir = Path.Combine(_tempRoot, "appearance");
        var store = new MainWindowBackgroundImageStore(appearanceDir);

        var sourceDir = Path.Combine(_tempRoot, "user-pictures", "nested");
        Directory.CreateDirectory(sourceDir);
        var sourceFile = Path.Combine(sourceDir, "my-wallpaper.png");
        await File.WriteAllBytesAsync(sourceFile, BuildMinimalPngHeader(128, 128));

        var imported = await store.ImportAsync(sourceFile);
        Assert.True(imported.Succeeded);
        Assert.NotNull(imported.FileName);
        Assert.StartsWith(MainWindowBackgroundImageStore.ManagedFilePrefix, imported.FileName!, StringComparison.Ordinal);
        Assert.Equal("my-wallpaper.png", imported.DisplayName);
        Assert.DoesNotContain(sourceDir, imported.DisplayName!, StringComparison.OrdinalIgnoreCase);

        var resolved = store.TryResolveStoredImagePath(imported.FileName);
        Assert.NotNull(resolved);
        Assert.True(File.Exists(resolved));

        var readBytes = await store.TryReadValidatedStoredImageBytesAsync(imported.FileName);
        Assert.NotNull(readBytes);

        // Path traversal / unsafe names must always fail closed.
        Assert.Null(store.TryResolveStoredImagePath("../other.png"));
        Assert.Null(store.TryResolveStoredImagePath("..\\other.png"));
        Assert.Null(store.TryResolveStoredImagePath("C:\\Windows\\win.ini"));
        Assert.Null(store.TryResolveStoredImagePath("sub/bg.png"));
        Assert.Null(store.TryResolveStoredImagePath("background-invalid.exe"));

        var secondFile = Path.Combine(sourceDir, "second.png");
        await File.WriteAllBytesAsync(secondFile, BuildMinimalPngHeader(256, 256));
        var secondImported = await store.ImportAsync(secondFile);
        Assert.True(secondImported.Succeeded);

        var unrelated = Path.Combine(store.AppearanceDirectory, "background-personal.png");
        await File.WriteAllBytesAsync(unrelated, BuildMinimalPngHeader(128, 128));
        store.CleanupUnusedFiles(secondImported.FileName);
        Assert.True(File.Exists(unrelated));
        Assert.Null(store.TryResolveStoredImagePath(imported.FileName));
        Assert.NotNull(store.TryResolveStoredImagePath(secondImported.FileName));
    }

    [Fact]
    public async Task Settings_loads_persists_keeps_device_local_and_rolls_back_on_failure()
    {
        foreach (var key in MainWindowBackgroundPolicy.AllSettingKeys)
            Assert.False(SyncScopePolicy.IsAllowedSetting(key));

        Directory.CreateDirectory(_tempRoot);
        var store = new MainWindowBackgroundImageStore(Path.Combine(_tempRoot, "appearance"));

        var sourceImage = Path.Combine(_tempRoot, "sample.png");
        await File.WriteAllBytesAsync(sourceImage, BuildMinimalPngHeader(320, 200));

        var db = new Dictionary<string, string>(StringComparer.Ordinal);
        var failWrites = false;
        var errors = new List<Exception>();

        var settings = new MainWindowBackgroundSettings(
            keys => Task.FromResult<IReadOnlyDictionary<string, string?>>(
                keys.ToDictionary(k => k, k => db.TryGetValue(k, out var v) ? v : null, StringComparer.Ordinal)),
            values =>
            {
                if (failWrites)
                    return Task.FromException(new IOException("db write failed"));
                foreach (var (k, v) in values)
                    db[k] = v;
                return Task.CompletedTask;
            },
            store,
            errors.Add);

        Assert.False(settings.IsLoaded);
        Assert.Equal(MainWindowBackgroundMode.Default, settings.Mode);

        await settings.LoadAsync();
        Assert.True(settings.IsLoaded);
        Assert.Equal(MainWindowBackgroundMode.Default, settings.Mode);
        Assert.Equal(WindowMaterialStyle.Mica, settings.MaterialStyle);

        // Switch to LiquidRainbow and LiquidGlass and persist both independently.
        Assert.True(await settings.SetModeAsync(MainWindowBackgroundMode.LiquidRainbow));
        Assert.Equal(MainWindowBackgroundMode.LiquidRainbow, settings.Mode);
        Assert.Equal(MainWindowBackgroundPolicy.LiquidRainbowModeToken, db[MainWindowBackgroundPolicy.ModeSettingKey]);
        Assert.True(await settings.SetMaterialStyleAsync(WindowMaterialStyle.LiquidGlass));
        Assert.Equal(WindowMaterialStyle.LiquidGlass, settings.MaterialStyle);
        Assert.Equal(MainWindowBackgroundPolicy.LiquidGlassStyleToken, db[MainWindowBackgroundPolicy.MaterialStyleSettingKey]);
        Assert.Equal(MainWindowBackgroundMode.LiquidRainbow, settings.Mode);

        // Choose invalid image: previous state remains intact.
        var badPath = Path.Combine(_tempRoot, "bad.png");
        await File.WriteAllTextAsync(badPath, "bad");
        Assert.False(await settings.ChooseLocalImageAsync(badPath));
        Assert.Equal(MainWindowBackgroundMode.LiquidRainbow, settings.Mode);
        Assert.False(settings.HasStoredImage);
        Assert.False(string.IsNullOrWhiteSpace(settings.StatusMessage));

        // Choose valid image: updates mode, file, display name.
        Assert.True(await settings.ChooseLocalImageAsync(sourceImage));
        Assert.Equal(MainWindowBackgroundMode.LocalImage, settings.Mode);
        Assert.True(settings.HasStoredImage);
        Assert.Equal("sample.png", settings.ImageDisplayName);
        var savedFile = settings.ImageFileName!;
        Assert.NotNull(store.TryResolveStoredImagePath(savedFile));

        // Hiding the image controls is not a request to clear the saved image.
        Assert.True(await settings.SetModeAsync(MainWindowBackgroundMode.LiquidRainbow));
        Assert.True(settings.HasStoredImage);
        Assert.Equal(savedFile, db[MainWindowBackgroundPolicy.ImageFileSettingKey]);
        Assert.NotNull(store.TryResolveStoredImagePath(savedFile));
        Assert.True(await settings.SetModeAsync(MainWindowBackgroundMode.LocalImage));
        Assert.Equal(savedFile, settings.ImageFileName);

        // Simulate DB write failure on mode/style switch -> rolls back cleanly.
        failWrites = true;
        Assert.False(await settings.SetModeAsync(MainWindowBackgroundMode.Default));
        Assert.Equal(MainWindowBackgroundMode.LocalImage, settings.Mode);
        Assert.True(settings.SaveFailed);
        Assert.Single(errors);
        Assert.False(await settings.SetMaterialStyleAsync(WindowMaterialStyle.FrostedGlass));
        Assert.Equal(WindowMaterialStyle.LiquidGlass, settings.MaterialStyle);

        // Simulate DB write failure on choosing a new image -> rolls back and cleans up orphan file.
        var secondImage = Path.Combine(_tempRoot, "second.png");
        await File.WriteAllBytesAsync(secondImage, BuildMinimalPngHeader(400, 300));
        Assert.False(await settings.ChooseLocalImageAsync(secondImage));
        Assert.Equal(savedFile, settings.ImageFileName);
        Assert.Equal("sample.png", settings.ImageDisplayName);
        var filesInAppearance = Directory.GetFiles(store.AppearanceDirectory);
        Assert.Single(filesInAppearance);
        Assert.Equal(savedFile, Path.GetFileName(filesInAppearance[0]));

        // Reload in a fresh instance to verify persistence.
        failWrites = false;
        var reloaded = new MainWindowBackgroundSettings(
            keys => Task.FromResult<IReadOnlyDictionary<string, string?>>(
                keys.ToDictionary(k => k, k => db.TryGetValue(k, out var v) ? v : null, StringComparer.Ordinal)),
            values => Task.CompletedTask,
            store);
        await reloaded.LoadAsync();
        Assert.Equal(MainWindowBackgroundMode.LocalImage, reloaded.Mode);
        Assert.Equal(WindowMaterialStyle.LiquidGlass, reloaded.MaterialStyle);
        Assert.True(reloaded.HasStoredImage);
        Assert.Equal(savedFile, reloaded.ImageFileName);
        Assert.Equal("sample.png", reloaded.ImageDisplayName);

        // Clear local image resets to Default and removes stored file.
        Assert.True(await settings.ClearLocalImageAsync());
        Assert.Equal(MainWindowBackgroundMode.Default, settings.Mode);
        Assert.False(settings.HasStoredImage);
        Assert.Null(store.TryResolveStoredImagePath(savedFile));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("invalid", 0)]
    [InlineData("system", 0)]
    [InlineData(" LIGHT ", 1)]
    [InlineData("dark", 2)]
    public void Theme_saved_values_are_bounded_and_missing_values_keep_system(string? stored, int expectedMode)
    {
        var expected = (WindowThemeMode)expectedMode;
        Assert.Equal(expected, MainWindowBackgroundPolicy.ParseTheme(stored));
        Assert.Equal(expected, MainWindowBackgroundPolicy.ParseTheme(MainWindowBackgroundPolicy.SerializeTheme(expected)));
    }

    [Fact]
    public void System_theme_tracks_windows_but_manual_preferences_and_high_contrast_win()
    {
        Assert.False(MainWindowBackgroundPolicy.IsLightWindowsForeground(10, 12, 15));
        Assert.True(MainWindowBackgroundPolicy.IsLightWindowsForeground(245, 250, 252));
        Assert.Equal(WindowThemeMode.Light, MainWindowBackgroundPolicy.ResolveTheme(WindowThemeMode.System, false, false));
        Assert.Equal(WindowThemeMode.Dark, MainWindowBackgroundPolicy.ResolveTheme(WindowThemeMode.System, false, true));
        Assert.Equal(WindowThemeMode.System, MainWindowBackgroundPolicy.ResolveTheme(WindowThemeMode.System, false, null));
        Assert.Equal(WindowThemeMode.Light, MainWindowBackgroundPolicy.ResolveTheme(WindowThemeMode.Light, false, true));
        Assert.Equal(WindowThemeMode.Dark, MainWindowBackgroundPolicy.ResolveTheme(WindowThemeMode.Dark, false, false));
        Assert.Equal(WindowThemeMode.System, MainWindowBackgroundPolicy.ResolveTheme(WindowThemeMode.Dark, true, true));
    }

    [Fact]
    public async Task Theme_applies_before_save_and_rolls_back_without_writing_background_fields()
    {
        var persisted = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MainWindowBackgroundPolicy.ModeSettingKey] = MainWindowBackgroundPolicy.LiquidRainbowModeToken,
            [MainWindowBackgroundPolicy.MaterialStyleSettingKey] = MainWindowBackgroundPolicy.LiquidGlassStyleToken
        };
        Task<IReadOnlyDictionary<string, string?>> Read(IReadOnlyList<string> keys) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(keys.ToDictionary(
                key => key, key => persisted.GetValueOrDefault(key), StringComparer.Ordinal));
        var writeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var imageStore = new MainWindowBackgroundImageStore(Path.Combine(_tempRoot, "appearance"));
        var settings = new MainWindowBackgroundSettings(Read, async values =>
        {
            var value = Assert.Single(values);
            Assert.Equal(MainWindowBackgroundPolicy.ThemeSettingKey, value.Key);
            await writeGate.Task;
            persisted[value.Key] = value.Value;
        }, imageStore);

        await settings.LoadAsync();
        Assert.Equal(WindowThemeMode.System, settings.Theme);
        var dark = settings.SetThemeAsync(WindowThemeMode.Dark);
        Assert.Equal(WindowThemeMode.Dark, settings.Theme);
        Assert.False(dark.IsCompleted);
        Assert.False(await settings.SetThemeAsync(WindowThemeMode.Light));
        writeGate.SetResult();
        Assert.True(await dark);

        var failedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writeGate = failedWrite;
        var light = settings.SetThemeAsync(WindowThemeMode.Light);
        Assert.Equal(WindowThemeMode.Light, settings.Theme);
        failedWrite.SetException(new IOException("fixture write failure"));
        Assert.False(await light);
        Assert.Equal(WindowThemeMode.Dark, settings.Theme);
        Assert.True(settings.SaveFailed);

        var reloaded = new MainWindowBackgroundSettings(Read, _ => Task.CompletedTask, imageStore);
        await reloaded.LoadAsync();
        Assert.Equal(WindowThemeMode.Dark, reloaded.Theme);
        Assert.Equal(MainWindowBackgroundMode.LiquidRainbow, reloaded.Mode);
        Assert.Equal(WindowMaterialStyle.LiquidGlass, reloaded.MaterialStyle);
        Assert.False(SyncScopePolicy.IsAllowedSetting(MainWindowBackgroundPolicy.ThemeSettingKey));
    }

    [Fact]
    public void Theme_picker_and_shared_windows_use_the_same_preference_and_native_resources()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        string Read(string path) => File.ReadAllText(Path.Combine(app, path));
        var control = Read(Path.Combine("Controls", "AppearanceSettingsControl.cs"));
        Assert.Contains("AppearanceThemeLight", control, StringComparison.Ordinal);
        Assert.Contains("AppearanceThemeDark", control, StringComparison.Ordinal);
        Assert.Contains("AppearanceThemeSystem", control, StringComparison.Ordinal);
        Assert.Contains("_themeSelector.MaxColumns = columns", control, StringComparison.Ordinal);
        Assert.Contains("new WindowThemeBinding(WindowRootGrid, app.MainWindowBackgroundPreferences)", Read("MainWindow.xaml.cs"), StringComparison.Ordinal);
        Assert.Contains("new WindowThemeBinding(WindowRoot, appearanceApp.MainWindowBackgroundPreferences)", Read("InspirationWindow.xaml.cs"), StringComparison.Ordinal);
        var binding = Read("WindowThemeBinding.cs");
        Assert.Contains("colors.ColorValuesChanged += colorChanged", binding, StringComparison.Ordinal);
        Assert.Contains("accessibility.HighContrastChanged += contrastChanged", binding, StringComparison.Ordinal);
        Assert.Contains("_root.RequestedTheme = requested", binding, StringComparison.Ordinal);
        Assert.DoesNotContain("Application.Current.RequestedTheme =", binding, StringComparison.Ordinal);
        Assert.Contains("dialog.RequestedTheme = owner.ActualTheme", Read("WindowBackdropCoordinator.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_load_failure_can_be_retried_and_missing_disk_image_falls_back()
    {
        Directory.CreateDirectory(_tempRoot);
        var store = new MainWindowBackgroundImageStore(Path.Combine(_tempRoot, "appearance"));
        var reads = 0;

        var settings = new MainWindowBackgroundSettings(
            _ =>
            {
                reads++;
                if (reads == 1)
                    return Task.FromException<IReadOnlyDictionary<string, string?>>(new IOException("transient"));

                return Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>
                {
                    [MainWindowBackgroundPolicy.ModeSettingKey] = MainWindowBackgroundPolicy.LocalImageModeToken,
                    [MainWindowBackgroundPolicy.ImageFileSettingKey] = "background-deleted1234.png",
                    [MainWindowBackgroundPolicy.ImageDisplayNameSettingKey] = "deleted.png"
                });
            },
            _ => Task.CompletedTask,
            store);

        await settings.LoadAsync();
        Assert.True(settings.LoadFailed);
        Assert.False(settings.IsLoaded);

        await settings.LoadAsync();
        Assert.False(settings.LoadFailed);
        Assert.True(settings.IsLoaded);
        Assert.Equal(MainWindowBackgroundMode.LocalImage, settings.Mode);
        Assert.False(settings.HasStoredImage);

        var resolved = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            settings.Mode,
            HasUsableLocalImage: settings.HasStoredImage,
            ImageLoadFailed: settings.RuntimeImageLoadFailed,
            IsHighContrast: false,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true));

        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, resolved.EffectiveMode);
        Assert.Equal(MainWindowBackgroundFallbackReason.MissingImage, resolved.FallbackReason);
    }

    [Fact]
    public void MainWindow_and_InspirationWindow_wire_background_surface_and_keep_mica_and_icon_intact()
    {
        var repoRoot = FindRepositoryRoot();
        var mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainWindow.xaml"));
        var mainWindowCs = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainWindow.xaml.cs"));
        var mainPageXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var inspirationWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml"));
        var inspirationWindowCs = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml.cs"));
        var surfaceCs = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "Controls", "MainWindowBackgroundSurface.cs"));
        var appCs = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "App.xaml.cs"));

        Assert.Contains("<MicaBackdrop />", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("Assets/AppIcon.ico", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("MainWindowBackgroundSurface", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("IsHitTestVisible=\"False\"", mainWindowXaml, StringComparison.Ordinal);

        Assert.Contains("BackgroundSurface.Attach", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("BackgroundSurface.Detach", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("BackgroundSurface.SetHostState", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("WindowBackdropCoordinator.Apply", mainWindowCs, StringComparison.Ordinal);

        Assert.Contains("MainWindowBackgroundSurface", inspirationWindowXaml, StringComparison.Ordinal);
        Assert.Contains("BackgroundSurface.Attach", inspirationWindowCs, StringComparison.Ordinal);
        Assert.Contains("BackgroundSurface.Detach", inspirationWindowCs, StringComparison.Ordinal);
        Assert.Contains("BackgroundSurface.SetHostState", inspirationWindowCs, StringComparison.Ordinal);
        Assert.Contains("WindowBackdropCoordinator.Apply", inspirationWindowCs, StringComparison.Ordinal);

        // Liquid rainbow uses CompositionTarget.Rendering + LiquidRainbowFieldModel, not frozen Storyboard transforms.
        Assert.Contains("CompositionTarget.Rendering", surfaceCs, StringComparison.Ordinal);
        Assert.Contains("LiquidRainbowFieldModel.Evaluate", surfaceCs, StringComparison.Ordinal);

        Assert.Contains("AppearanceSettingsControl", mainPageXaml, StringComparison.Ordinal);
        Assert.Contains("AppearanceSettingsCard", mainPageXaml, StringComparison.Ordinal);

        Assert.Contains("MainWindowBackgroundPreferences", appCs, StringComparison.Ordinal);
        Assert.Contains("MainWindowBackgroundImageStore", appCs, StringComparison.Ordinal);
    }

    [Fact]
    public void Window_backdrop_coordinator_uses_neutral_desktop_acrylic_without_luminosity_or_color_tint()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var coordinatorCs = File.ReadAllText(Path.Combine(appDir, "WindowBackdropCoordinator.cs"));
        var policyCs = File.ReadAllText(Path.Combine(appDir, "MainWindowBackgroundPolicy.cs"));

        Assert.Contains("sealed class NeutralDesktopAcrylicBackdrop : SystemBackdrop", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("new NeutralDesktopAcrylicBackdrop()", coordinatorCs, StringComparison.Ordinal);
        Assert.DoesNotContain("new DesktopAcrylicBackdrop()", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("controller.TintOpacity = 0.0f;", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("controller.LuminosityOpacity = 0.0f;", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("Color.FromArgb(255, 255, 255, 255)", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("Color.FromArgb(255, 0, 0, 0)", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("Color.FromArgb(255, 245, 245, 245)", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("Color.FromArgb(255, 24, 24, 24)", coordinatorCs, StringComparison.Ordinal);
        Assert.DoesNotContain("FrostedDesktopAcrylicBackdrop", coordinatorCs, StringComparison.Ordinal);
        Assert.DoesNotContain("DesktopAcrylicKind.Thin", coordinatorCs, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveFrostedGlassSystemBackdrop", policyCs, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveFrostedGlassSystemBackdrop", coordinatorCs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "LiquidRainbow", 0.12, 0.20, 0.56, 0.62)]
    [InlineData(true, "LiquidRainbow", 0.14, 0.22, 0.58, 0.72)]
    [InlineData(false, "LocalImage", 0.34, 0.42, 0.56, 0.62)]
    [InlineData(true, "LocalImage", 0.38, 0.48, 0.58, 0.72)]
    public void Frosted_glass_custom_backdrop_stack_is_neutral_zero_luminosity_and_preserves_fallback(
        bool isLightTheme,
        string modeName,
        double expectedScrim,
        double oldScrim,
        double oldOverlayTint,
        double oldOverlayLuminosity)
    {
        var mode = Enum.Parse<MainWindowBackgroundMode>(modeName);
        var state = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            mode,
            HasUsableLocalImage: true,
            ImageLoadFailed: false,
            IsHighContrast: false,
            IsLightTheme: isLightTheme,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true,
            RequestedMaterialStyle: WindowMaterialStyle.FrostedGlass));

        Assert.Equal(WindowMaterialStyle.FrostedGlass, state.EffectiveMaterialStyle);
        Assert.Equal(WindowEffectiveBackdropKind.DesktopAcrylic, state.EffectiveBackdrop);
        Assert.True(state.ShowFrostedGlassOverlay);
        Assert.False(state.ShowLiquidGlassOverlay);
        Assert.True(state.ShowContrastScrim);
        Assert.True(state.UseTransparentContentBackdrop);
        Assert.Equal(expectedScrim, state.ContrastScrimOpacity);

        var overlay = MainWindowBackgroundPolicy.ResolveFrostedGlassCustomOverlay(isLightTheme);
        Assert.True(overlay.FallbackA >= 96);
        Assert.Equal(0.0, overlay.LuminosityOpacity);
        Assert.InRange(overlay.TintOpacity, 0.04, 0.08);
        Assert.Equal(overlay.TintR, overlay.TintG);
        Assert.Equal(overlay.TintG, overlay.TintB);
        Assert.Equal(overlay.FallbackR, overlay.FallbackG);
        Assert.Equal(overlay.FallbackG, overlay.FallbackB);

        var liquidOverlay = MainWindowBackgroundPolicy.ResolveLiquidGlassCustomOverlay(isLightTheme);
        Assert.Equal(0.0, liquidOverlay.LuminosityOpacity);
        Assert.InRange(liquidOverlay.TintOpacity, 0.04, 0.08);
        Assert.Equal(liquidOverlay.TintR, liquidOverlay.TintG);
        Assert.Equal(liquidOverlay.TintG, liquidOverlay.TintB);
        Assert.Equal(liquidOverlay.FallbackR, liquidOverlay.FallbackG);
        Assert.Equal(liquidOverlay.FallbackG, liquidOverlay.FallbackB);

        var cardMaterial = MainWindowBackgroundPolicy.ResolveFrostedCardMaterial(isLightTheme);
        Assert.Equal(0.0, cardMaterial.FloatingLuminosityOpacity);

        var stackedTint = 1.0 - (1.0 - state.ContrastScrimOpacity) * (1.0 - overlay.TintOpacity);
        var oldStackedTint = 1.0 - (1.0 - oldScrim) * (1.0 - oldOverlayTint);
        Assert.True(stackedTint < oldStackedTint - 0.15, $"Expected stacked tint {stackedTint:F3} < {oldStackedTint:F3} - 0.15.");

        var stackedLuminosity = 1.0 - (1.0 - state.ContrastScrimOpacity) * (1.0 - overlay.LuminosityOpacity);
        var oldStackedLuminosity = 1.0 - (1.0 - oldScrim) * (1.0 - oldOverlayLuminosity);
        Assert.True(stackedLuminosity < oldStackedLuminosity - 0.15, $"Expected stacked luminosity {stackedLuminosity:F3} < {oldStackedLuminosity:F3} - 0.15.");
    }

    [Fact]
    public void Mica_liquid_glass_and_frosted_fallbacks_remain_unchanged()
    {
        MainWindowBackgroundRenderState Resolve(MainWindowBackgroundMode mode, WindowMaterialStyle style, bool isLight, bool isHighContrast = false, bool hasImage = true, bool imageFailed = false) =>
            MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
                mode,
                HasUsableLocalImage: hasImage,
                ImageLoadFailed: imageFailed,
                IsHighContrast: isHighContrast,
                IsLightTheme: isLight,
                SystemAnimationsEnabled: true,
                IsHostVisible: true,
                IsWindowMinimized: false,
                IsWindowOffscreen: false,
                IsSurfaceLoaded: true,
                HasNonZeroBounds: true,
                RequestedMaterialStyle: style));

        // Mica scrims unchanged.
        Assert.Equal(0.30, Resolve(MainWindowBackgroundMode.LiquidRainbow, WindowMaterialStyle.Mica, isLight: true).ContrastScrimOpacity);
        Assert.Equal(0.28, Resolve(MainWindowBackgroundMode.LiquidRainbow, WindowMaterialStyle.Mica, isLight: false).ContrastScrimOpacity);
        Assert.Equal(0.56, Resolve(MainWindowBackgroundMode.LocalImage, WindowMaterialStyle.Mica, isLight: true).ContrastScrimOpacity);
        Assert.Equal(0.50, Resolve(MainWindowBackgroundMode.LocalImage, WindowMaterialStyle.Mica, isLight: false).ContrastScrimOpacity);

        // Liquid Glass scrims unchanged.
        Assert.Equal(0.18, Resolve(MainWindowBackgroundMode.LiquidRainbow, WindowMaterialStyle.LiquidGlass, isLight: true).ContrastScrimOpacity);
        Assert.Equal(0.16, Resolve(MainWindowBackgroundMode.LiquidRainbow, WindowMaterialStyle.LiquidGlass, isLight: false).ContrastScrimOpacity);
        Assert.Equal(0.48, Resolve(MainWindowBackgroundMode.LocalImage, WindowMaterialStyle.LiquidGlass, isLight: true).ContrastScrimOpacity);
        Assert.Equal(0.42, Resolve(MainWindowBackgroundMode.LocalImage, WindowMaterialStyle.LiquidGlass, isLight: false).ContrastScrimOpacity);

        // HighContrast fallback disables Frosted Glass completely.
        var frostedHighContrast = Resolve(MainWindowBackgroundMode.LiquidRainbow, WindowMaterialStyle.FrostedGlass, isLight: false, isHighContrast: true);
        Assert.Equal(WindowEffectiveBackdropKind.HighContrastNone, frostedHighContrast.EffectiveBackdrop);
        Assert.Equal(MainWindowBackgroundFallbackReason.HighContrast, frostedHighContrast.FallbackReason);
        Assert.False(frostedHighContrast.ShowFrostedGlassOverlay);
        Assert.False(frostedHighContrast.ShowLiquidGlassOverlay);
        Assert.False(frostedHighContrast.ShowContrastScrim);

        // Missing or failed local image falls back to Default while preserving Frosted Glass backdrop.
        var missingImage = Resolve(MainWindowBackgroundMode.LocalImage, WindowMaterialStyle.FrostedGlass, isLight: false, hasImage: false);
        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, missingImage.EffectiveMode);
        Assert.Equal(MainWindowBackgroundFallbackReason.MissingImage, missingImage.FallbackReason);
        Assert.Equal(WindowEffectiveBackdropKind.DesktopAcrylic, missingImage.EffectiveBackdrop);
        Assert.False(missingImage.ShowLocalImage);
        Assert.False(missingImage.ShowContrastScrim);

        var failedImage = Resolve(MainWindowBackgroundMode.LocalImage, WindowMaterialStyle.FrostedGlass, isLight: true, hasImage: true, imageFailed: true);
        Assert.Equal(MainWindowBackgroundEffectiveMode.Default, failedImage.EffectiveMode);
        Assert.Equal(MainWindowBackgroundFallbackReason.ImageLoadFailed, failedImage.FallbackReason);
        Assert.Equal(WindowEffectiveBackdropKind.DesktopAcrylic, failedImage.EffectiveBackdrop);
        Assert.False(failedImage.ShowLocalImage);
        Assert.False(failedImage.ShowContrastScrim);
    }

    [Fact]
    public void Frosted_glass_keeps_neutral_backdrop_with_separate_window_and_card_recipes()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var coordinatorCs = File.ReadAllText(Path.Combine(appDir, "WindowBackdropCoordinator.cs"));
        var mainWindowCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml.cs"));
        var inspirationWindowCs = File.ReadAllText(Path.Combine(appDir, "InspirationWindow.xaml.cs"));
        var surfaceCs = File.ReadAllText(Path.Combine(appDir, "Controls", "MainWindowBackgroundSurface.cs"));
        var appearanceControlCs = File.ReadAllText(Path.Combine(appDir, "Controls", "AppearanceSettingsControl.cs"));
        var materialSurfaceCs = File.ReadAllText(Path.Combine(appDir, "MaterialSurface.cs"));
        var dropdownGlassCs = File.ReadAllText(Path.Combine(appDir, "DropdownGlass.cs"));

        Assert.DoesNotContain("FrostedDesktopAcrylicBackdrop", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("new NeutralDesktopAcrylicBackdrop()", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("CreateWindowFrostedBackgroundBrush", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("CreateWindowLiquidGlassBackgroundBrush", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("CreateFrostedFloatingCardBrush", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("CreateInAppFrostedBrush", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("TintOpacity = isLightTheme ? 0.58 : 0.56", coordinatorCs, StringComparison.Ordinal);
        Assert.Contains("TintLuminosityOpacity = 0.0", coordinatorCs, StringComparison.Ordinal);

        Assert.Contains("WindowBackdropCoordinator.Apply(this, BackgroundSurface.CurrentRenderState.EffectiveBackdrop);", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("WindowBackdropCoordinator.Apply(this, state.EffectiveBackdrop);", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("WindowBackdropCoordinator.Apply(this, state.EffectiveBackdrop);", inspirationWindowCs, StringComparison.Ordinal);

        Assert.Contains("_frostedGlassLayer.Fill = WindowBackdropCoordinator.CreateWindowFrostedBackgroundBrush(isLight);", surfaceCs, StringComparison.Ordinal);
        Assert.Contains("_liquidGlassBlurRect.Fill = WindowBackdropCoordinator.CreateWindowLiquidGlassBackgroundBrush(isLight);", surfaceCs, StringComparison.Ordinal);

        Assert.Contains("WindowBackdropCoordinator.CreateWindowFrostedBackgroundBrush(isLight)", appearanceControlCs, StringComparison.Ordinal);
        Assert.Contains("WindowBackdropCoordinator.CreateWindowLiquidGlassBackgroundBrush(isLight)", appearanceControlCs, StringComparison.Ordinal);

        Assert.Contains("WindowBackdropCoordinator.CreateFrostedFloatingCardBrush(light)", materialSurfaceCs, StringComparison.Ordinal);
        Assert.Contains("WindowBackdropCoordinator.CreateInAppFrostedBrush(light, isLiquidGlass: true)", materialSurfaceCs, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateWindowFrostedBackgroundBrush", materialSurfaceCs, StringComparison.Ordinal);

        Assert.Contains("spec.LuminosityOpacity <= 0.0 ? 0.0", dropdownGlassCs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData("", 100)]
    [InlineData("   ", 100)]
    [InlineData("invalid", 100)]
    [InlineData("-15", 0)]
    [InlineData("0", 0)]
    [InlineData("42", 42)]
    [InlineData("100", 100)]
    [InlineData("180", 100)]
    public void Blur_strength_parse_clamp_and_serialize_round_trip(string? stored, int expected)
    {
        var parsed = MainWindowBackgroundPolicy.ParseBlurStrength(stored);
        Assert.Equal(expected, parsed);
        Assert.Equal(expected, MainWindowBackgroundPolicy.ClampBlurStrength(expected));
        Assert.Equal(expected.ToString(System.Globalization.CultureInfo.InvariantCulture),
            MainWindowBackgroundPolicy.SerializeBlurStrength(expected));
    }

    [Theory]
    [InlineData("FrostedGlass", false, 0, 0.0)]
    [InlineData("FrostedGlass", false, 40, 0.4)]
    [InlineData("FrostedGlass", false, 100, 1.0)]
    [InlineData("LiquidGlass", false, 40, 0.4)]
    [InlineData("Mica", false, 40, 0.0)]
    [InlineData("FrostedGlass", true, 100, 0.0)]
    public void Resolve_sets_blur_overlay_opacity_for_glass_styles_only(
        string styleName,
        bool isHighContrast,
        int blurStrength,
        double expectedOpacity)
    {
        var style = Enum.Parse<WindowMaterialStyle>(styleName);
        var state = MainWindowBackgroundPolicy.Resolve(new MainWindowBackgroundRenderInput(
            MainWindowBackgroundMode.LiquidRainbow,
            HasUsableLocalImage: false,
            ImageLoadFailed: false,
            IsHighContrast: isHighContrast,
            IsLightTheme: false,
            SystemAnimationsEnabled: true,
            IsHostVisible: true,
            IsWindowMinimized: false,
            IsWindowOffscreen: false,
            IsSurfaceLoaded: true,
            HasNonZeroBounds: true,
            RequestedMaterialStyle: style,
            RequestedBlurStrength: blurStrength));

        Assert.Equal(expectedOpacity, state.BlurOverlayOpacity, 3);
    }

    [Fact]
    public async Task Blur_strength_previews_persists_excludes_sync_and_rolls_back_on_write_failure()
    {
        Assert.False(SyncScopePolicy.IsAllowedSetting(MainWindowBackgroundPolicy.BlurStrengthSettingKey));

        Directory.CreateDirectory(_tempRoot);
        var store = new MainWindowBackgroundImageStore(Path.Combine(_tempRoot, "appearance-blur"));
        var db = new Dictionary<string, string>(StringComparer.Ordinal);
        var failWrites = false;
        var errors = new List<Exception>();

        var settings = new MainWindowBackgroundSettings(
            keys => Task.FromResult<IReadOnlyDictionary<string, string?>>(
                keys.ToDictionary(k => k, k => db.TryGetValue(k, out var v) ? v : null, StringComparer.Ordinal)),
            values =>
            {
                if (failWrites)
                    return Task.FromException(new IOException("blur write failed"));
                foreach (var (k, v) in values)
                    db[k] = v;
                return Task.CompletedTask;
            },
            store,
            errors.Add);

        await settings.LoadAsync();
        Assert.Equal(100, settings.BlurStrength);

        var notifications = 0;
        settings.Changed += () => notifications++;

        settings.PreviewBlurStrength(130);
        Assert.Equal(100, settings.BlurStrength);
        Assert.Equal(0, notifications);

        settings.PreviewBlurStrength(45);
        Assert.Equal(45, settings.BlurStrength);
        Assert.Equal(1, notifications);
        Assert.False(db.ContainsKey(MainWindowBackgroundPolicy.BlurStrengthSettingKey));

        Assert.True(await settings.SetBlurStrengthAsync(45));
        Assert.Equal("45", db[MainWindowBackgroundPolicy.BlurStrengthSettingKey]);

        failWrites = true;
        settings.PreviewBlurStrength(15);
        Assert.Equal(15, settings.BlurStrength);
        Assert.False(await settings.SetBlurStrengthAsync(15));
        Assert.Equal(45, settings.BlurStrength);
        Assert.True(settings.SaveFailed);
        Assert.Single(errors);
    }

    private static byte[] BuildMinimalPngHeader(int width, int height)
    {
        var bytes = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 13);
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), (uint)height);
        return bytes;
    }

    private static byte[] BuildMinimalJpegHeader(int width, int height)
    {
        var bytes = new byte[11];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xC0;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4, 2), 7);
        bytes[6] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(7, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(9, 2), (ushort)width);
        return bytes;
    }

    private static byte[] BuildMinimalWebpVp8lHeader(int width, int height)
    {
        var bytes = new byte[25];
        "RIFF"u8.CopyTo(bytes.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 17);
        "WEBP"u8.CopyTo(bytes.AsSpan(8, 4));
        "VP8L"u8.CopyTo(bytes.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 5);
        bytes[20] = 0x2F;
        uint packed = (uint)(width - 1) | ((uint)(height - 1) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(21, 4), packed);
        return bytes;
    }

    private static byte[] BuildMinimalWebpVp8xHeader(int width, int height)
    {
        var bytes = new byte[30];
        "RIFF"u8.CopyTo(bytes.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 22);
        "WEBP"u8.CopyTo(bytes.AsSpan(8, 4));
        "VP8X"u8.CopyTo(bytes.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 10);
        uint wm1 = (uint)(width - 1);
        uint hm1 = (uint)(height - 1);
        bytes[24] = (byte)(wm1 & 0xFF);
        bytes[25] = (byte)((wm1 >> 8) & 0xFF);
        bytes[26] = (byte)((wm1 >> 16) & 0xFF);
        bytes[27] = (byte)(hm1 & 0xFF);
        bytes[28] = (byte)((hm1 >> 8) & 0xFF);
        bytes[29] = (byte)((hm1 >> 16) & 0xFF);
        return bytes;
    }

    private static byte[] BuildMinimalBmpHeader(int width, int height)
    {
        var bytes = new byte[26];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(2, 4), 26);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22, 4), height);
        return bytes;
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }

        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
