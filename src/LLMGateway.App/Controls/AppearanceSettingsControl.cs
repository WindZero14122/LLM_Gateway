using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LLMGateway.App.Controls;

public sealed class AppearanceSettingsControl : UserControl
{
    private readonly MainWindowBackgroundSurface _previewSurface = new();
    private readonly Border _previewCardBorder = new()
    {
        Height = 112,
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1)
    };
    private readonly Border _previewNavMockup = new()
    {
        Margin = new Thickness(6, 4, 4, 6),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(6),
        BorderThickness = new Thickness(1)
    };
    private readonly Border _previewContentCard = new()
    {
        Margin = new Thickness(4, 4, 8, 8),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 8, 10, 8),
        BorderThickness = new Thickness(1)
    };
    private readonly Border _previewBadge = new()
    {
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2, 6, 2),
        BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _previewBadgeText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

    private readonly RadioButtons _themeSelector = new()
    {
        Header = MainWindowBackgroundPolicy.ThemeSelectorHeader,
        MaxColumns = 3
    };
    private readonly RadioButton _lightThemeOption = new()
    {
        Content = MainWindowBackgroundPolicy.LightThemeLabel,
        Tag = WindowThemeMode.Light
    };
    private readonly RadioButton _darkThemeOption = new()
    {
        Content = MainWindowBackgroundPolicy.DarkThemeLabel,
        Tag = WindowThemeMode.Dark
    };
    private readonly RadioButton _systemThemeOption = new()
    {
        Content = MainWindowBackgroundPolicy.SystemThemeLabel,
        Tag = WindowThemeMode.System
    };

    private readonly RadioButtons _modeSelector = new()
    {
        Header = MainWindowBackgroundPolicy.ModeSelectorHeader,
        MaxColumns = 3
    };
    private readonly RadioButton _defaultOption = new()
    {
        Content = MainWindowBackgroundPolicy.DefaultOptionLabel,
        Tag = MainWindowBackgroundMode.Default
    };
    private readonly RadioButton _liquidRainbowOption = new()
    {
        Content = MainWindowBackgroundPolicy.LiquidRainbowOptionLabel,
        Tag = MainWindowBackgroundMode.LiquidRainbow
    };
    private readonly RadioButton _localImageOption = new()
    {
        Content = MainWindowBackgroundPolicy.LocalImageOptionLabel,
        Tag = MainWindowBackgroundMode.LocalImage
    };

    private readonly RadioButtons _materialSelector = new()
    {
        Header = MainWindowBackgroundPolicy.MaterialSelectorHeader,
        MaxColumns = 3
    };
    private readonly RadioButton _micaOption = new()
    {
        Content = MainWindowBackgroundPolicy.MicaStyleLabel,
        Tag = WindowMaterialStyle.Mica
    };
    private readonly RadioButton _frostedGlassOption = new()
    {
        Content = MainWindowBackgroundPolicy.FrostedGlassStyleLabel,
        Tag = WindowMaterialStyle.FrostedGlass
    };
    private readonly RadioButton _liquidGlassOption = new()
    {
        Content = MainWindowBackgroundPolicy.LiquidGlassStyleLabel,
        Tag = WindowMaterialStyle.LiquidGlass
    };

    private readonly StackPanel _blurStrengthPanel = new() { Spacing = 4 };
    private readonly TextBlock _blurLabelText = new()
    {
        Text = MainWindowBackgroundPolicy.BlurStrengthLabel,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _blurValueText = new()
    {
        Text = $"{MainWindowBackgroundPolicy.DefaultBlurStrength}%",
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button _blurResetButton = new()
    {
        Content = MainWindowBackgroundPolicy.BlurStrengthResetLabel,
        Padding = new Thickness(8, 2, 8, 2),
        MinHeight = 0,
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Slider _blurSlider = new()
    {
        Minimum = MainWindowBackgroundPolicy.MinBlurStrength,
        Maximum = MainWindowBackgroundPolicy.MaxBlurStrength,
        StepFrequency = 1,
        SmallChange = 5,
        LargeChange = 10,
        SnapsTo = SliderSnapsTo.StepValues,
        IsThumbToolTipEnabled = true,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _blurHintText = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Opacity = 0.72
    };
    private DispatcherQueueTimer? _blurSaveTimer;

    private readonly StackPanel _localImagePanel = new()
    {
        Spacing = 8,
        Visibility = Visibility.Collapsed
    };
    private readonly StackPanel _imageButtons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button _chooseImageButton = new() { Content = "选择图片…" };
    private readonly Button _clearImageButton = new()
    {
        Content = "清除图片",
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _currentImageText = new() { TextWrapping = TextWrapping.Wrap };

    private readonly Expander _usageExpander = new()
    {
        Header = "使用说明",
        IsExpanded = false,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _statusText = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed
    };
    private readonly Button _retryButton = new()
    {
        Content = "重试",
        Visibility = Visibility.Collapsed
    };

    private MainWindowBackgroundSettings? _settings;
    private MainWindowBackgroundImageStore? _imageStore;
    private bool _rendering;
    private bool _pickingImage;
    private bool _draftLocalImageSelected;
    private bool _isHostVisible = true;
    private bool _isLoaded;

    internal MainWindowBackgroundSurface PreviewSurfaceForTest => _previewSurface;

    public AppearanceSettingsControl()
    {
        _themeSelector.Items.Add(_lightThemeOption);
        _themeSelector.Items.Add(_darkThemeOption);
        _themeSelector.Items.Add(_systemThemeOption);

        _modeSelector.Items.Add(_defaultOption);
        _modeSelector.Items.Add(_liquidRainbowOption);
        _modeSelector.Items.Add(_localImageOption);

        _materialSelector.Items.Add(_micaOption);
        _materialSelector.Items.Add(_frostedGlassOption);
        _materialSelector.Items.Add(_liquidGlassOption);

        BuildLayout();
        WireEvents();
        ApplyAutomationIds();
        RefreshThemeResources();
    }

    internal void Connect(MainWindowBackgroundSettings settings, MainWindowBackgroundImageStore imageStore)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(imageStore);

        if (ReferenceEquals(_settings, settings) && ReferenceEquals(_imageStore, imageStore))
        {
            Render();
            return;
        }

        Disconnect();
        _settings = settings;
        _imageStore = imageStore;
        _draftLocalImageSelected = false;

        settings.Changed += OnSettingsChanged;
        _previewSurface.Attach(settings, imageStore, isPreviewMode: true);
        _previewSurface.SetHostState(_isHostVisible && _isLoaded, isWindowMinimized: false, isWindowOffscreen: false);
        settings.RefreshStoredImageAvailability();
        Render();
    }

    internal void SetHostVisible(bool isVisible)
    {
        _isHostVisible = isVisible;
        _previewSurface.SetHostState(_isHostVisible && _isLoaded, isWindowMinimized: false, isWindowOffscreen: false);
    }

    private void Disconnect()
    {
        if (_settings is not null)
        {
            _settings.Changed -= OnSettingsChanged;
        }

        _settings = null;
        _imageStore = null;
        _previewSurface.Detach();
    }

    private void BuildLayout()
    {
        var root = new StackPanel { Spacing = 12 };

        var options = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        options.Children.Add(_themeSelector);
        options.Children.Add(_modeSelector);
        options.Children.Add(_materialSelector);
        options.Children.Add(BuildBlurStrengthSection());

        // Move the live preview between cells without detaching its animation host.
        var editor = new Grid();
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        editor.Children.Add(options);
        _previewCardBorder.Child = BuildPreviewContent();
        Grid.SetRow(_previewCardBorder, 1);
        editor.Children.Add(_previewCardBorder);
        root.Children.Add(editor);

        _imageButtons.Children.Add(_chooseImageButton);
        _imageButtons.Children.Add(_clearImageButton);
        _localImagePanel.Children.Add(_imageButtons);
        _localImagePanel.Children.Add(_currentImageText);
        root.Children.Add(_localImagePanel);

        // Errors and recovery actions must stay visible while help is collapsed.
        root.Children.Add(_statusText);
        root.Children.Add(_retryButton);
        _usageExpander.Content = BuildUsageNotes();
        root.Children.Add(_usageExpander);
        Content = root;
    }

    private StackPanel BuildBlurStrengthSection()
    {
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(_blurLabelText);
        Grid.SetColumn(_blurValueText, 1);
        header.Children.Add(_blurValueText);
        Grid.SetColumn(_blurResetButton, 2);
        header.Children.Add(_blurResetButton);

        if (TryGetResource<Style>("CaptionTextBlockStyle", out var captionStyle))
            _blurHintText.Style = captionStyle;

        _blurStrengthPanel.Children.Add(header);
        _blurStrengthPanel.Children.Add(_blurSlider);
        _blurStrengthPanel.Children.Add(_blurHintText);
        return _blurStrengthPanel;
    }

    private static StackPanel BuildUsageNotes()
    {
        var notes = new StackPanel { Spacing = 8 };
        foreach (var text in new[]
        {
            "选好后，主窗口和侧边栏会一起变化。外观设置和背景图片只保存在这台电脑上。",
            "主题可以固定为亮色或暗色，也可以跟随 Windows；不会改变系统设置。",
            "系统云母、毛玻璃和液态玻璃可独立选择。毛玻璃会模糊背景，液态玻璃更通透，边缘带有高光。",
            "窗口隐藏或最小化时，液态彩虹会暂停。关闭系统动画后，彩虹会保持静止。",
            "本地图片会自动裁剪以铺满窗口。切换到其他背景不会删除已选图片。",
            MainWindowBackgroundPolicy.BoundedImageHint
        })
        {
            notes.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        }
        return notes;
    }

    private Grid BuildPreviewContent()
    {
        var container = new Grid();
        container.Children.Add(_previewSurface);

        var chrome = new Grid { IsHitTestVisible = false };
        chrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        chrome.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var miniTitle = new TextBlock
        {
            Text = "效果预览",
            FontSize = 11,
            Margin = new Thickness(10, 6, 10, 2)
        };
        if (TryGetResource<Style>("CaptionTextBlockStyle", out var captionStyle))
            miniTitle.Style = captionStyle;
        Grid.SetRow(miniTitle, 0);
        chrome.Children.Add(miniTitle);

        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(bodyGrid, 1);

        var navBars = new StackPanel { Spacing = 5 };
        for (var i = 0; i < 3; i++)
        {
            navBars.Children.Add(new Border
            {
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Opacity = i == 0 ? 0.55 : 0.25,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Gray)
            });
        }
        _previewNavMockup.Child = navBars;
        Grid.SetColumn(_previewNavMockup, 0);
        bodyGrid.Children.Add(_previewNavMockup);

        _previewBadge.Child = _previewBadgeText;
        _previewBadge.HorizontalAlignment = HorizontalAlignment.Left;
        _previewContentCard.Child = _previewBadge;
        Grid.SetColumn(_previewContentCard, 1);
        bodyGrid.Children.Add(_previewContentCard);

        chrome.Children.Add(bodyGrid);
        container.Children.Add(chrome);
        return container;
    }

    private void WireEvents()
    {
        _themeSelector.SelectionChanged += ThemeSelector_SelectionChanged;
        _modeSelector.SelectionChanged += ModeSelector_SelectionChanged;
        _materialSelector.SelectionChanged += MaterialSelector_SelectionChanged;
        _blurSlider.ValueChanged += BlurSlider_ValueChanged;
        _blurResetButton.Click += BlurResetButton_Click;
        _chooseImageButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(ChooseImageAsync, "AppearanceSettings.ChooseImage");
        _clearImageButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(ClearImageAsync, "AppearanceSettings.ClearImage");
        _retryButton.Click += (_, _) =>
        {
            if (_settings is { } settings)
                _ = UiAsyncEventGuard.RunSafeAsync(settings.LoadAsync, "AppearanceSettings.RetryLoad");
        };
        _previewSurface.RenderStateChanged += _ =>
        {
            if (!_rendering)
                RenderStatusAndPreviewBadge();
        };
        SizeChanged += (_, e) => UpdateLayoutForWidth(e.NewSize.Width);
        Loaded += (_, _) =>
        {
            _isLoaded = true;
            UpdateLayoutForWidth(ActualWidth);
            RefreshThemeResources();
            _previewSurface.SetHostState(_isHostVisible, isWindowMinimized: false, isWindowOffscreen: false);
            Render();
        };
        Unloaded += (_, _) =>
        {
            _isLoaded = false;
            FlushPendingBlurSave();
            _previewSurface.SetHostState(isHostVisible: false, isWindowMinimized: false, isWindowOffscreen: false);
            Disconnect();
        };
        ActualThemeChanged += (_, _) => RefreshThemeResources();
    }

    private void UpdateLayoutForWidth(double width)
    {
        if (width <= 0)
            return;

        const double previewWidth = 260;
        const double gap = 16;
        const double threeColumnsWidth = 380;
        var sideBySide = width >= threeColumnsWidth + previewWidth + gap;
        Grid.SetColumn(_previewCardBorder, sideBySide ? 1 : 0);
        Grid.SetRow(_previewCardBorder, sideBySide ? 0 : 1);
        _previewCardBorder.Width = sideBySide ? previewWidth : double.NaN;
        _previewCardBorder.Margin = sideBySide ? new Thickness(gap, 0, 0, 0) : new Thickness(0, 12, 0, 0);

        _imageButtons.Orientation = width < 250 ? Orientation.Vertical : Orientation.Horizontal;
        var columns = width >= threeColumnsWidth ? 3 : width >= 260 ? 2 : 1;
        if (_themeSelector.MaxColumns != columns)
            _themeSelector.MaxColumns = columns;
        if (_modeSelector.MaxColumns != columns)
            _modeSelector.MaxColumns = columns;
        if (_materialSelector.MaxColumns != columns)
            _materialSelector.MaxColumns = columns;
    }

    private void ApplyAutomationIds()
    {
        AutomationProperties.SetAutomationId(_previewCardBorder, "MainWindowBackgroundPreview");
        AutomationProperties.SetName(_previewCardBorder, "窗口背景与材质预览");
        AutomationProperties.SetAutomationId(_themeSelector, "AppearanceThemeSelector");
        AutomationProperties.SetAutomationId(_lightThemeOption, "AppearanceThemeLight");
        AutomationProperties.SetAutomationId(_darkThemeOption, "AppearanceThemeDark");
        AutomationProperties.SetAutomationId(_systemThemeOption, "AppearanceThemeSystem");
        AutomationProperties.SetAutomationId(_modeSelector, "MainWindowBackgroundModeSelector");
        AutomationProperties.SetAutomationId(_defaultOption, "BackgroundModeDefaultOption");
        AutomationProperties.SetAutomationId(_liquidRainbowOption, "BackgroundModeLiquidRainbowOption");
        AutomationProperties.SetAutomationId(_localImageOption, "BackgroundModeLocalImageOption");
        AutomationProperties.SetAutomationId(_materialSelector, "WindowMaterialStyleSelector");
        AutomationProperties.SetAutomationId(_micaOption, "MaterialStyleMicaOption");
        AutomationProperties.SetAutomationId(_frostedGlassOption, "MaterialStyleFrostedGlassOption");
        AutomationProperties.SetAutomationId(_liquidGlassOption, "MaterialStyleLiquidGlassOption");
        AutomationProperties.SetAutomationId(_blurSlider, "BackgroundBlurStrengthSlider");
        AutomationProperties.SetName(_blurSlider, MainWindowBackgroundPolicy.BlurStrengthLabel);
        AutomationProperties.SetAutomationId(_blurValueText, "BackgroundBlurStrengthValue");
        AutomationProperties.SetAutomationId(_blurResetButton, "BackgroundBlurStrengthResetButton");
        AutomationProperties.SetAutomationId(_chooseImageButton, "ChooseBackgroundImageButton");
        AutomationProperties.SetAutomationId(_clearImageButton, "ClearBackgroundImageButton");
        AutomationProperties.SetAutomationId(_retryButton, "RetryAppearanceLoadButton");
        AutomationProperties.SetAutomationId(_localImagePanel, "BackgroundImageActions");
        AutomationProperties.SetAutomationId(_usageExpander, "AppearanceUsageExpander");
        AutomationProperties.SetName(_usageExpander, "使用说明");
        AutomationProperties.SetAutomationId(_statusText, "AppearanceSettingsStatus");
        AutomationProperties.SetLiveSetting(_statusText, AutomationLiveSetting.Polite);
    }

    private void RefreshThemeResources()
    {
        if (TryGetResource<Brush>("CardStrokeColorDefaultBrush", out var stroke))
        {
            _previewCardBorder.BorderBrush = stroke;
            _previewNavMockup.BorderBrush = stroke;
            _previewContentCard.BorderBrush = stroke;
            _previewBadge.BorderBrush = stroke;
        }

        var state = _previewSurface.CurrentRenderState;
        if (state.EffectiveBackdrop == WindowEffectiveBackdropKind.DesktopAcrylic)
        {
            var isLight = ActualTheme == ElementTheme.Light;
            _previewCardBorder.Background = state.EffectiveMaterialStyle == WindowMaterialStyle.FrostedGlass
                ? WindowBackdropCoordinator.CreateWindowFrostedBackgroundBrush(isLight)
                : WindowBackdropCoordinator.CreateWindowLiquidGlassBackgroundBrush(isLight);
        }
        else if (TryGetResource<Brush>("SolidBackgroundFillColorBaseBrush", out var baseBrush))
        {
            _previewCardBorder.Background = baseBrush;
        }

        if (TryGetResource<Brush>("LayerFillColorDefaultBrush", out var layerBrush))
            _previewNavMockup.Background = layerBrush;

        if (TryGetResource<Brush>("CardBackgroundFillColorDefaultBrush", out var cardBrush))
            _previewContentCard.Background = cardBrush;

        if (TryGetResource<Brush>("ControlFillColorDefaultBrush", out var controlBrush))
            _previewBadge.Background = controlBrush;

        LiquidGlassSurface.Apply(
            _previewCardBorder,
            state.EffectiveMaterialStyle == WindowMaterialStyle.LiquidGlass);
    }

    private void OnSettingsChanged()
    {
        if (_settings is null)
            return;

        if (DispatcherQueue.HasThreadAccess)
        {
            Render();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Render);
        }
    }

    private void ThemeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _pickingImage || _settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        if (_themeSelector.SelectedItem is RadioButton { Tag: WindowThemeMode theme })
            _ = UiAsyncEventGuard.RunSafeAsync(() => settings.SetThemeAsync(theme), "AppearanceSettings.ChangeTheme");
    }

    private void ModeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _pickingImage || _settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        if (_modeSelector.SelectedItem is not RadioButton { Tag: MainWindowBackgroundMode selectedMode })
            return;

        if (selectedMode == MainWindowBackgroundMode.LocalImage && !settings.HasStoredImage)
        {
            _draftLocalImageSelected = true;
            _previewSurface.SetOverrideMode(MainWindowBackgroundMode.LocalImage);
            Render();
            return;
        }

        _draftLocalImageSelected = false;
        _previewSurface.SetOverrideMode(null);
        // Leaving an empty image selection for the saved mode is a no-op in
        // SetModeAsync. Refresh the panel even when no Changed event will fire.
        if (selectedMode == settings.Mode)
            Render();

        _ = UiAsyncEventGuard.RunSafeAsync(() => settings.SetModeAsync(selectedMode), "AppearanceSettings.ChangeMode");
    }

    private void MaterialSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _pickingImage || _settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        if (_materialSelector.SelectedItem is not RadioButton { Tag: WindowMaterialStyle selectedStyle })
            return;

        _ = UiAsyncEventGuard.RunSafeAsync(() => settings.SetMaterialStyleAsync(selectedStyle), "AppearanceSettings.ChangeMaterialStyle");
    }

    private void BlurSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_rendering || _pickingImage || _settings is not { IsLoaded: true } settings)
            return;

        var value = MainWindowBackgroundPolicy.ClampBlurStrength((int)Math.Round(e.NewValue));
        _blurValueText.Text = $"{value}%";
        settings.PreviewBlurStrength(value);
        ScheduleBlurSave();
    }

    private void BlurResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rendering || _pickingImage || _settings is not { IsLoaded: true } settings)
            return;

        StopBlurSaveTimer();
        _ = UiAsyncEventGuard.RunSafeAsync(
            () => settings.SetBlurStrengthAsync(MainWindowBackgroundPolicy.DefaultBlurStrength),
            "AppearanceSettings.ResetBlurStrength");
    }

    private void ScheduleBlurSave()
    {
        if (_blurSaveTimer is null)
        {
            _blurSaveTimer = DispatcherQueue.CreateTimer();
            _blurSaveTimer.Interval = TimeSpan.FromMilliseconds(220);
            _blurSaveTimer.IsRepeating = false;
            _blurSaveTimer.Tick += (_, _) =>
            {
                StopBlurSaveTimer();
                _ = UiAsyncEventGuard.RunSafeAsync(CommitBlurStrengthAsync, "AppearanceSettings.SaveBlurStrength");
            };
        }

        _blurSaveTimer.Stop();
        _blurSaveTimer.Start();
    }

    private void StopBlurSaveTimer() => _blurSaveTimer?.Stop();

    private void FlushPendingBlurSave()
    {
        if (_blurSaveTimer is not { IsRunning: true })
            return;

        _blurSaveTimer.Stop();
        _ = UiAsyncEventGuard.RunSafeAsync(CommitBlurStrengthAsync, "AppearanceSettings.FlushBlurStrength");
    }

    private Task<bool> CommitBlurStrengthAsync()
    {
        if (_settings is not { IsLoaded: true } settings)
            return Task.FromResult(false);

        var value = MainWindowBackgroundPolicy.ClampBlurStrength((int)Math.Round(_blurSlider.Value));
        return settings.SetBlurStrengthAsync(value);
    }

    private async Task ChooseImageAsync()
    {
        if (_pickingImage || _settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        var hwnd = (Application.Current as App)?.MainWindowHandle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        _pickingImage = true;
        Render();

        try
        {
            var picker = new FileOpenPicker();
            foreach (var ext in MainWindowBackgroundImageStore.AllowedExtensions)
                picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path))
                return;

            var succeeded = await settings.ChooseLocalImageAsync(file.Path);
            if (succeeded)
            {
                _draftLocalImageSelected = false;
                _previewSurface.SetOverrideMode(null);
            }
        }
        finally
        {
            _pickingImage = false;
            Render();
        }
    }

    private async Task ClearImageAsync()
    {
        if (_pickingImage || _settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        _draftLocalImageSelected = false;
        _previewSurface.SetOverrideMode(null);
        await settings.ClearLocalImageAsync();
    }

    private void Render()
    {
        if (_settings is not { } settings)
            return;

        _rendering = true;
        try
        {
            if (settings.HasStoredImage && settings.Mode == MainWindowBackgroundMode.LocalImage)
                _draftLocalImageSelected = false;

            var uiMode = _draftLocalImageSelected && !settings.HasStoredImage
                ? MainWindowBackgroundMode.LocalImage
                : settings.Mode;

            _previewSurface.SetOverrideMode(_draftLocalImageSelected && !settings.HasStoredImage
                ? MainWindowBackgroundMode.LocalImage
                : null);

            _themeSelector.SelectedIndex = settings.Theme switch
            {
                WindowThemeMode.Light => 0,
                WindowThemeMode.Dark => 1,
                _ => 2
            };

            _modeSelector.SelectedIndex = uiMode switch
            {
                MainWindowBackgroundMode.LiquidRainbow => 1,
                MainWindowBackgroundMode.LocalImage => 2,
                _ => 0
            };

            _materialSelector.SelectedIndex = settings.MaterialStyle switch
            {
                WindowMaterialStyle.FrostedGlass => 1,
                WindowMaterialStyle.LiquidGlass => 2,
                _ => 0
            };

            var controlsEnabled = settings.IsLoaded && !settings.IsSaving && !_pickingImage;
            _themeSelector.IsEnabled = controlsEnabled;
            _modeSelector.IsEnabled = controlsEnabled;
            _materialSelector.IsEnabled = controlsEnabled;
            _chooseImageButton.IsEnabled = controlsEnabled;
            _clearImageButton.IsEnabled = controlsEnabled;

            if (Math.Abs(_blurSlider.Value - settings.BlurStrength) > 0.01)
                _blurSlider.Value = settings.BlurStrength;
            _blurValueText.Text = $"{settings.BlurStrength}%";
            var isGlassMaterial = settings.MaterialStyle != WindowMaterialStyle.Mica;
            var blurSavePending = _blurSaveTimer?.IsRunning == true;
            _blurSlider.IsEnabled = (controlsEnabled || blurSavePending) && !_pickingImage && settings.IsLoaded && isGlassMaterial;
            _blurResetButton.IsEnabled = controlsEnabled && isGlassMaterial &&
                settings.BlurStrength != MainWindowBackgroundPolicy.DefaultBlurStrength;
            _blurHintText.Text = !isGlassMaterial
                ? MainWindowBackgroundPolicy.BlurStrengthMicaHint
                : uiMode == MainWindowBackgroundMode.Default
                    ? MainWindowBackgroundPolicy.BlurStrengthDefaultModeHint
                    : MainWindowBackgroundPolicy.BlurStrengthCustomModeHint;

            var showImagePanel = uiMode == MainWindowBackgroundMode.LocalImage;
            _localImagePanel.Visibility = showImagePanel ? Visibility.Visible : Visibility.Collapsed;
            _clearImageButton.Visibility = settings.HasStoredImage ? Visibility.Visible : Visibility.Collapsed;

            _currentImageText.Text = settings.HasStoredImage && !string.IsNullOrWhiteSpace(settings.ImageDisplayName)
                ? $"当前图片：{settings.ImageDisplayName}"
                : MainWindowBackgroundPolicy.NoImageSelectedHint;

            _retryButton.Visibility = settings.LoadFailed ? Visibility.Visible : Visibility.Collapsed;
            RenderStatusAndPreviewBadge();
        }
        finally
        {
            _rendering = false;
        }
    }

    private void RenderStatusAndPreviewBadge()
    {
        var state = _previewSurface.CurrentRenderState;
        _previewBadgeText.Text = MainWindowBackgroundPolicy.GetPreviewBadgeText(state);
        RefreshThemeResources();

        if (_settings is not { } settings)
        {
            _statusText.Text = string.Empty;
            _statusText.Visibility = Visibility.Collapsed;
            return;
        }

        string message;
        if (!string.IsNullOrWhiteSpace(settings.StatusMessage))
        {
            message = settings.StatusMessage;
        }
        else if (state.FallbackReason == MainWindowBackgroundFallbackReason.HighContrast)
        {
            message = MainWindowBackgroundPolicy.HighContrastFallbackNotice;
        }
        else if (state.FallbackReason == MainWindowBackgroundFallbackReason.ImageLoadFailed)
        {
            message = MainWindowBackgroundPolicy.ImageLoadFailedFallbackNotice;
        }
        else if (state.FallbackReason == MainWindowBackgroundFallbackReason.MissingImage && settings.Mode == MainWindowBackgroundMode.LocalImage)
        {
            message = MainWindowBackgroundPolicy.MissingImageFallbackNotice;
        }
        else
        {
            message = string.Empty;
        }

        _statusText.Text = message;
        _statusText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool TryGetResource<T>(string key, out T value) where T : class
    {
        if (Application.Current?.Resources.TryGetValue(key, out var raw) == true && raw is T typed)
        {
            value = typed;
            return true;
        }

        value = null!;
        return false;
    }
}
