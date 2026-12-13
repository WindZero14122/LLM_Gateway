using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LLMGateway.App.Controls;

public sealed class AppearanceSettingsControl : UserControl
{
    private readonly MainWindowBackgroundSurface _previewSurface = new();
    private readonly Border _previewCardBorder = new()
    {
        Height = 148,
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
    private readonly TextBlock _previewBadgeText = new() { FontSize = 11 };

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
    private readonly TextBlock _modeDescriptionText = new()
    {
        Opacity = 0.72,
        TextWrapping = TextWrapping.Wrap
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
    private readonly TextBlock _materialDescriptionText = new()
    {
        Opacity = 0.72,
        TextWrapping = TextWrapping.Wrap
    };

    private readonly StackPanel _localImagePanel = new()
    {
        Spacing = 8,
        Visibility = Visibility.Collapsed
    };
    private readonly Button _chooseImageButton = new() { Content = "选择图片…" };
    private readonly Button _clearImageButton = new()
    {
        Content = "清除图片",
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _currentImageText = new() { TextWrapping = TextWrapping.Wrap };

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
        var root = new StackPanel { Spacing = 10 };

        var header = new TextBlock
        {
            Text = MainWindowBackgroundPolicy.SettingsHeader
        };
        if (TryGetResource<Style>("BodyStrongTextBlockStyle", out var strongStyle))
            header.Style = strongStyle;

        root.Children.Add(header);
        root.Children.Add(new TextBlock
        {
            Text = MainWindowBackgroundPolicy.SettingsSubtitle,
            Opacity = 0.68,
            TextWrapping = TextWrapping.Wrap
        });

        _previewCardBorder.Child = BuildPreviewContent();
        root.Children.Add(_previewCardBorder);
        root.Children.Add(_modeSelector);
        root.Children.Add(_modeDescriptionText);

        _localImagePanel.Children.Add(BuildImageButtonsRow());
        _localImagePanel.Children.Add(_currentImageText);
        _localImagePanel.Children.Add(new TextBlock
        {
            Text = MainWindowBackgroundPolicy.BoundedImageHint,
            Opacity = 0.68,
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(_localImagePanel);

        root.Children.Add(_materialSelector);
        root.Children.Add(_materialDescriptionText);

        root.Children.Add(_statusText);
        root.Children.Add(_retryButton);

        Content = root;
    }

    private StackPanel BuildImageButtonsRow()
    {
        var imageButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        imageButtons.Children.Add(_chooseImageButton);
        imageButtons.Children.Add(_clearImageButton);
        return imageButtons;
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
            Text = "LLM Gateway",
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

        var cardStack = new StackPanel { Spacing = 6 };
        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var previewTitle = new TextBlock
        {
            Text = "窗口效果预览",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (TryGetResource<Style>("BodyStrongTextBlockStyle", out var strongStyle))
            previewTitle.Style = strongStyle;
        Grid.SetColumn(previewTitle, 0);
        topRow.Children.Add(previewTitle);

        _previewBadge.Child = _previewBadgeText;
        Grid.SetColumn(_previewBadge, 1);
        topRow.Children.Add(_previewBadge);

        cardStack.Children.Add(topRow);
        cardStack.Children.Add(new TextBlock
        {
            Text = "主窗口与侧边栏同步应用背景与材质，保留清晰对比度。",
            FontSize = 11,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap
        });

        _previewContentCard.Child = cardStack;
        Grid.SetColumn(_previewContentCard, 1);
        bodyGrid.Children.Add(_previewContentCard);

        chrome.Children.Add(bodyGrid);
        container.Children.Add(chrome);
        return container;
    }

    private void WireEvents()
    {
        _modeSelector.SelectionChanged += ModeSelector_SelectionChanged;
        _materialSelector.SelectionChanged += MaterialSelector_SelectionChanged;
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
        SizeChanged += (_, e) => UpdateSelectorColumns(e.NewSize.Width);
        Loaded += (_, _) =>
        {
            _isLoaded = true;
            UpdateSelectorColumns(ActualWidth);
            RefreshThemeResources();
            _previewSurface.SetHostState(_isHostVisible, isWindowMinimized: false, isWindowOffscreen: false);
            Render();
        };
        Unloaded += (_, _) =>
        {
            _isLoaded = false;
            _previewSurface.SetHostState(isHostVisible: false, isWindowMinimized: false, isWindowOffscreen: false);
            Disconnect();
        };
        ActualThemeChanged += (_, _) => RefreshThemeResources();
    }

    private void UpdateSelectorColumns(double width)
    {
        if (width <= 0)
            return;

        var columns = width < 380 ? 1 : 3;
        if (_modeSelector.MaxColumns != columns)
            _modeSelector.MaxColumns = columns;
        if (_materialSelector.MaxColumns != columns)
            _materialSelector.MaxColumns = columns;
    }

    private void ApplyAutomationIds()
    {
        AutomationProperties.SetAutomationId(_previewCardBorder, "MainWindowBackgroundPreview");
        AutomationProperties.SetName(_previewCardBorder, "窗口背景与材质预览");
        AutomationProperties.SetAutomationId(_modeSelector, "MainWindowBackgroundModeSelector");
        AutomationProperties.SetAutomationId(_defaultOption, "BackgroundModeDefaultOption");
        AutomationProperties.SetAutomationId(_liquidRainbowOption, "BackgroundModeLiquidRainbowOption");
        AutomationProperties.SetAutomationId(_localImageOption, "BackgroundModeLocalImageOption");
        AutomationProperties.SetAutomationId(_materialSelector, "WindowMaterialStyleSelector");
        AutomationProperties.SetAutomationId(_micaOption, "MaterialStyleMicaOption");
        AutomationProperties.SetAutomationId(_frostedGlassOption, "MaterialStyleFrostedGlassOption");
        AutomationProperties.SetAutomationId(_liquidGlassOption, "MaterialStyleLiquidGlassOption");
        AutomationProperties.SetAutomationId(_chooseImageButton, "ChooseBackgroundImageButton");
        AutomationProperties.SetAutomationId(_clearImageButton, "ClearBackgroundImageButton");
        AutomationProperties.SetAutomationId(_retryButton, "RetryAppearanceLoadButton");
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
            _previewCardBorder.Background = WindowBackdropCoordinator.CreateInAppFrostedBrush(
                ActualTheme == ElementTheme.Light,
                state.EffectiveMaterialStyle == WindowMaterialStyle.LiquidGlass);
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
            _modeSelector.IsEnabled = controlsEnabled;
            _materialSelector.IsEnabled = controlsEnabled;
            _chooseImageButton.IsEnabled = controlsEnabled;
            _clearImageButton.IsEnabled = controlsEnabled;

            _modeDescriptionText.Text = MainWindowBackgroundPolicy.GetModeDescription(uiMode);
            _materialDescriptionText.Text = MainWindowBackgroundPolicy.GetMaterialStyleDescription(settings.MaterialStyle);

            var showImagePanel = uiMode == MainWindowBackgroundMode.LocalImage || settings.HasStoredImage;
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
        else if (state.EffectiveMode == MainWindowBackgroundEffectiveMode.LiquidRainbow && !state.ShouldAnimateLiquidRainbow && _isHostVisible && _isLoaded)
        {
            message = MainWindowBackgroundPolicy.ReducedMotionNotice;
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
