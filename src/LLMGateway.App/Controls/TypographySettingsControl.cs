using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App.Controls;

public sealed class TypographySettingsControl : UserControl
{
    private sealed record FontComboOption(string CanonicalName, string DisplayName, bool IsMissing)
    {
        public override string ToString() => DisplayName;
    }

    private readonly TextBlock _headerText = new()
    {
        Text = UiTypographyPolicy.SectionHeader,
        TextWrapping = TextWrapping.Wrap
    };

    private readonly RadioButtons _fontModeSelector = new()
    {
        Header = UiTypographyPolicy.FontSelectorHeader,
        MaxColumns = 3
    };
    private readonly RadioButton _systemFontOption = new()
    {
        Content = UiTypographyPolicy.SystemFontOptionLabel,
        Tag = UiFontSelectionKind.SystemDefault
    };
    private readonly RadioButton _miSansFontOption = new()
    {
        Content = UiTypographyPolicy.MiSansFontOptionLabel,
        Tag = UiFontSelectionKind.BundledMiSans
    };
    private readonly RadioButton _installedFontOption = new()
    {
        Content = UiTypographyPolicy.InstalledFontOptionLabel,
        Tag = UiFontSelectionKind.InstalledFamily
    };

    private readonly StackPanel _installedFontPanel = new()
    {
        Spacing = 6,
        Visibility = Visibility.Collapsed
    };
    private readonly ComboBox _installedFontComboBox = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        PlaceholderText = UiTypographyPolicy.InstalledFontPlaceholder
    };
    private readonly TextBlock _installedFontHintText = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed
    };

    private readonly Grid _sizeHeaderGrid = new();
    private readonly TextBlock _sizeLabelText = new()
    {
        Text = UiTypographyPolicy.BaseFontSizeLabel,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _sizeValueText = new()
    {
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Grid _sizeActionsGrid = new() { ColumnSpacing = 12, RowSpacing = 6 };
    private readonly Grid _sizeControlGrid = new() { ColumnSpacing = 8 };
    private readonly Button _decreaseSizeButton = new()
    {
        Content = "−",
        MinWidth = 36,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Slider _sizeSlider = new()
    {
        Minimum = UiTypographyPolicy.MinBaseFontSize,
        Maximum = UiTypographyPolicy.MaxBaseFontSize,
        StepFrequency = 1,
        TickFrequency = 1,
        SnapsTo = SliderSnapsTo.StepValues,
        IsThumbToolTipEnabled = true,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button _increaseSizeButton = new()
    {
        Content = "+",
        MinWidth = 36,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly TextBlock _weightValueText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider _weightSlider = new()
    {
        Minimum = UiTypographyPolicy.MinBaseFontWeight,
        Maximum = UiTypographyPolicy.MaxBaseFontWeight,
        StepFrequency = UiTypographyPolicy.BaseFontWeightStep,
        SmallChange = UiTypographyPolicy.BaseFontWeightStep,
        LargeChange = 100,
        SnapsTo = SliderSnapsTo.StepValues,
        IsThumbToolTipEnabled = true
    };

    private readonly Button _restoreDefaultsButton = new()
    {
        Content = UiTypographyPolicy.RestoreDefaultsLabel,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly Border _previewBorder = new()
    {
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(12, 10, 12, 10)
    };
    private readonly TextBlock _previewHeaderText = new()
    {
        Text = UiTypographyPolicy.PreviewHeader
    };
    private readonly TextBlock _previewBadgeText = new()
    {
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _previewTitleSample = new()
    {
        Text = "设置与路由概览",
        FontWeight = FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _previewBodySample = new()
    {
        Text = "LLM Gateway 界面字体预览 · 1234567890",
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _previewCaptionSample = new()
    {
        Text = "辅助说明文本保持层次清晰，并跟随 Windows 文本缩放。",
        TextWrapping = TextWrapping.Wrap
    };
    private readonly Border _previewPreservedRowBorder = new()
    {
        CornerRadius = new CornerRadius(6),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 6, 8, 6)
    };
    private readonly FontIcon _previewPreservedIcon = new()
    {
        Glyph = "\uE790",
        FontSize = 14,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _previewMonospaceSample = new()
    {
        Text = "GET /v1/models · 200 OK",
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly InfoBar _restartNoticeBar = new()
    {
        Severity = InfoBarSeverity.Informational,
        IsClosable = false,
        Message = UiTypographyPolicy.RestartRequiredNotice,
        IsOpen = false,
        Visibility = Visibility.Collapsed
    };
    private readonly InfoBar _statusInfoBar = new()
    {
        Severity = InfoBarSeverity.Error,
        IsClosable = false,
        IsOpen = false,
        Visibility = Visibility.Collapsed
    };
    private readonly Button _retryLoadButton = new()
    {
        Content = "重试"
    };
    private readonly TextBlock _attributionText = new()
    {
        Text = UiTypographyPolicy.MiSansAttributionText,
        TextWrapping = TextWrapping.Wrap
    };

    private readonly Grid _editorGrid = new();
    private readonly List<InstalledWindowsFontFamily> _installedFonts = [];
    private readonly DispatcherQueueTimer _sizeSaveTimer;

    private UiTypographySettings? _settings;
    private Func<IReadOnlyList<InstalledWindowsFontFamily>>? _loadInstalledFonts;
    private bool _rendering;
    private bool _loadingInstalledFonts;
    private bool _installedFontsLoaded;
    private bool _installedFontsLoadFailed;
    private int? _draftSize;
    private int? _draftWeight;
    private bool _draftInstalledMode;
    private string? _lastInstalledFamilyName;

    public TypographySettingsControl()
    {
        _sizeSaveTimer = DispatcherQueue.CreateTimer();
        _sizeSaveTimer.Interval = TimeSpan.FromMilliseconds(250);
        _sizeSaveTimer.IsRepeating = false;
        _sizeSaveTimer.Tick += (_, _) => FlushPendingSliderSave();

        _fontModeSelector.Items.Add(_systemFontOption);
        _fontModeSelector.Items.Add(_miSansFontOption);
        _fontModeSelector.Items.Add(_installedFontOption);

        _statusInfoBar.ActionButton = _retryLoadButton;

        BuildLayout();
        WireEvents();
        ApplyAutomationIds();
        RefreshThemeResources();
        UpdatePreview(UiTypographyPreference.Default);
    }

    internal void Connect(
        UiTypographySettings settings,
        Func<IReadOnlyList<InstalledWindowsFontFamily>>? loadInstalledFonts = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var loaderChanged = !ReferenceEquals(_loadInstalledFonts, loadInstalledFonts);
        if (ReferenceEquals(_settings, settings) && !loaderChanged)
        {
            Render();
            return;
        }

        Disconnect();
        _settings = settings;
        _loadInstalledFonts = loadInstalledFonts;
        if (loaderChanged)
        {
            _installedFonts.Clear();
            _installedFontsLoaded = false;
            _installedFontsLoadFailed = false;
            _loadingInstalledFonts = false;
        }
        _draftInstalledMode = false;
        _draftSize = null;
        _draftWeight = null;
        _lastInstalledFamilyName = settings.Current.Font.Kind == UiFontSelectionKind.InstalledFamily
            ? settings.Current.Font.FamilyName
            : null;
        settings.Changed += OnSettingsChanged;

        if (!settings.IsLoaded && !settings.LoadFailed)
            _ = UiAsyncEventGuard.RunSafeAsync(settings.LoadAsync, "TypographySettings.InitialLoad");

        if (settings.Current.Font.Kind == UiFontSelectionKind.InstalledFamily)
            EnsureInstalledFontsLoaded();

        Render();
    }

    private void Disconnect()
    {
        FlushPendingSliderSave();
        if (_settings is not null)
            _settings.Changed -= OnSettingsChanged;
        _settings = null;
    }

    private void BuildLayout()
    {
        var root = new StackPanel { Spacing = 12 };

        if (TryGetResource<Style>("BodyStrongTextBlockStyle", out var bodyStrong))
            _headerText.Style = bodyStrong;
        if (TryGetResource<Style>("CaptionTextBlockStyle", out var caption))
        {
            _installedFontHintText.Style = caption;
            _previewHeaderText.Style = caption;
            _previewBadgeText.Style = caption;
            _attributionText.Style = caption;
        }
        root.Children.Add(_headerText);

        var options = new StackPanel { Spacing = 12 };
        options.Children.Add(_fontModeSelector);

        _installedFontPanel.Children.Add(_installedFontComboBox);
        _installedFontPanel.Children.Add(_installedFontHintText);
        options.Children.Add(_installedFontPanel);

        var sizePanel = new StackPanel { Spacing = 4 };
        _sizeHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _sizeHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _sizeHeaderGrid.Children.Add(_sizeLabelText);
        Grid.SetColumn(_sizeValueText, 1);
        _sizeHeaderGrid.Children.Add(_sizeValueText);
        sizePanel.Children.Add(_sizeHeaderGrid);

        _sizeControlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _sizeControlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _sizeControlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _sizeControlGrid.Children.Add(_decreaseSizeButton);
        Grid.SetColumn(_sizeSlider, 1);
        _sizeControlGrid.Children.Add(_sizeSlider);
        Grid.SetColumn(_increaseSizeButton, 2);
        _sizeControlGrid.Children.Add(_increaseSizeButton);
        _sizeActionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _sizeActionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _sizeActionsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _sizeActionsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _sizeActionsGrid.Children.Add(_sizeControlGrid);
        Grid.SetColumn(_restoreDefaultsButton, 1);
        _sizeActionsGrid.Children.Add(_restoreDefaultsButton);
        sizePanel.Children.Add(_sizeActionsGrid);
        options.Children.Add(sizePanel);

        var weightHeader = new Grid { ColumnSpacing = 8 };
        weightHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        weightHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        weightHeader.Children.Add(new TextBlock { Text = UiTypographyPolicy.BaseFontWeightLabel });
        Grid.SetColumn(_weightValueText, 1);
        weightHeader.Children.Add(_weightValueText);
        var weightPanel = new StackPanel { Spacing = 4 };
        weightPanel.Children.Add(weightHeader);
        weightPanel.Children.Add(_weightSlider);
        options.Children.Add(weightPanel);

        _previewBorder.Child = BuildPreviewContent();

        _editorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _editorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _editorGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _editorGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _editorGrid.Children.Add(options);
        Grid.SetRow(_previewBorder, 1);
        _editorGrid.Children.Add(_previewBorder);
        root.Children.Add(_editorGrid);

        root.Children.Add(_restartNoticeBar);
        root.Children.Add(_statusInfoBar);
        root.Children.Add(_attributionText);

        Content = root;
    }

    private StackPanel BuildPreviewContent()
    {
        var panel = new StackPanel { Spacing = 8 };

        var headerRow = new Grid { ColumnSpacing = 8 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(_previewHeaderText);
        Grid.SetColumn(_previewBadgeText, 1);
        headerRow.Children.Add(_previewBadgeText);
        panel.Children.Add(headerRow);

        panel.Children.Add(_previewTitleSample);
        panel.Children.Add(_previewBodySample);
        panel.Children.Add(_previewCaptionSample);

        var preservedRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        preservedRow.Children.Add(_previewPreservedIcon);
        preservedRow.Children.Add(_previewMonospaceSample);
        _previewPreservedRowBorder.Child = preservedRow;
        panel.Children.Add(_previewPreservedRowBorder);

        return panel;
    }

    private void WireEvents()
    {
        _fontModeSelector.SelectionChanged += FontModeSelector_SelectionChanged;
        _installedFontComboBox.SelectionChanged += InstalledFontComboBox_SelectionChanged;
        _sizeSlider.ValueChanged += SizeSlider_ValueChanged;
        _weightSlider.ValueChanged += WeightSlider_ValueChanged;
        _decreaseSizeButton.Click += (_, _) => AdjustBaseFontSize(-1);
        _increaseSizeButton.Click += (_, _) => AdjustBaseFontSize(1);
        _restoreDefaultsButton.Click += (_, _) => RestoreDefaults();
        _retryLoadButton.Click += (_, _) =>
        {
            if (_settings is { } settings)
                _ = UiAsyncEventGuard.RunSafeAsync(settings.LoadAsync, "TypographySettings.RetryLoad");
        };
        SizeChanged += (_, e) => UpdateLayoutForWidth(e.NewSize.Width);
        Loaded += (_, _) =>
        {
            UpdateLayoutForWidth(ActualWidth);
            RefreshThemeResources();
            Render();
        };
        Unloaded += (_, _) =>
        {
            Disconnect();
        };
        ActualThemeChanged += (_, _) => RefreshThemeResources();
    }

    private void UpdateLayoutForWidth(double width)
    {
        if (width <= 0)
            return;

        const double previewWidth = 280;
        const double gap = 16;
        var sideBySide = width >= 680;
        Grid.SetColumn(_previewBorder, sideBySide ? 1 : 0);
        Grid.SetRow(_previewBorder, sideBySide ? 0 : 1);
        _previewBorder.Width = sideBySide ? previewWidth : double.NaN;
        _previewBorder.Margin = sideBySide ? new Thickness(gap, 0, 0, 0) : new Thickness(0, 4, 0, 0);

        var inlineSizeActions = width - (sideBySide ? previewWidth + gap : 0) >= 340;
        Grid.SetColumnSpan(_sizeControlGrid, inlineSizeActions ? 1 : 2);
        Grid.SetColumn(_restoreDefaultsButton, inlineSizeActions ? 1 : 0);
        Grid.SetColumnSpan(_restoreDefaultsButton, inlineSizeActions ? 1 : 2);
        Grid.SetRow(_restoreDefaultsButton, inlineSizeActions ? 0 : 1);

        var columns = width >= 440 ? 3 : width >= 280 ? 2 : 1;
        if (_fontModeSelector.MaxColumns != columns)
            _fontModeSelector.MaxColumns = columns;
    }

    private void ApplyAutomationIds()
    {
        AutomationProperties.SetAutomationId(_fontModeSelector, "TypographyFontModeSelector");
        AutomationProperties.SetName(_fontModeSelector, UiTypographyPolicy.FontSelectorHeader);
        AutomationProperties.SetAutomationId(_systemFontOption, "TypographyFontSystemOption");
        AutomationProperties.SetAutomationId(_miSansFontOption, "TypographyFontMiSansOption");
        AutomationProperties.SetAutomationId(_installedFontOption, "TypographyFontInstalledOption");
        AutomationProperties.SetAutomationId(_installedFontComboBox, "TypographyInstalledFontComboBox");
        AutomationProperties.SetName(_installedFontComboBox, UiTypographyPolicy.InstalledFontOptionLabel);
        AutomationProperties.SetAutomationId(_decreaseSizeButton, "TypographyFontSizeDecreaseButton");
        AutomationProperties.SetName(_decreaseSizeButton, "减小基础字号");
        AutomationProperties.SetAutomationId(_sizeSlider, "TypographyFontSizeSlider");
        AutomationProperties.SetName(_sizeSlider, UiTypographyPolicy.BaseFontSizeLabel);
        AutomationProperties.SetAutomationId(_weightSlider, "TypographyFontWeightSlider");
        AutomationProperties.SetName(_weightSlider, UiTypographyPolicy.BaseFontWeightLabel);
        AutomationProperties.SetAutomationId(_weightValueText, "TypographyBaseFontWeightValueText");
        AutomationProperties.SetAutomationId(_increaseSizeButton, "TypographyFontSizeIncreaseButton");
        AutomationProperties.SetName(_increaseSizeButton, "增大基础字号");
        AutomationProperties.SetAutomationId(_sizeValueText, "TypographyBaseFontSizeValueText");
        AutomationProperties.SetAutomationId(_restoreDefaultsButton, "TypographyRestoreDefaultsButton");
        AutomationProperties.SetName(_restoreDefaultsButton, UiTypographyPolicy.RestoreDefaultsLabel);
        AutomationProperties.SetAutomationId(_previewBorder, "TypographySamplePreview");
        AutomationProperties.SetName(_previewBorder, UiTypographyPolicy.PreviewHeader);
        AutomationProperties.SetAutomationId(_restartNoticeBar, "TypographyRestartNoticeBar");
        AutomationProperties.SetAutomationId(_statusInfoBar, "TypographyStatusInfoBar");
        AutomationProperties.SetLiveSetting(_statusInfoBar, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_retryLoadButton, "TypographyRetryLoadButton");
        AutomationProperties.SetAutomationId(_attributionText, "TypographyMiSansAttributionText");
    }

    private void RefreshThemeResources()
    {
        if (TryGetResource<Brush>("CardStrokeColorDefaultBrush", out var stroke))
        {
            _previewBorder.BorderBrush = stroke;
            _previewPreservedRowBorder.BorderBrush = stroke;
        }

        if (TryGetResource<Brush>("LayerFillColorDefaultBrush", out var layerBrush))
            _previewBorder.Background = layerBrush;

        if (TryGetResource<Brush>("CardBackgroundFillColorDefaultBrush", out var cardBrush))
            _previewPreservedRowBorder.Background = cardBrush;

        if (TryGetResource<Brush>("TextFillColorSecondaryBrush", out var secondaryBrush))
        {
            _installedFontHintText.Foreground = secondaryBrush;
            _previewHeaderText.Foreground = secondaryBrush;
            _previewBadgeText.Foreground = secondaryBrush;
            _previewCaptionSample.Foreground = secondaryBrush;
            _attributionText.Foreground = secondaryBrush;
        }
    }

    private void OnSettingsChanged()
    {
        if (_settings is null)
            return;

        if (DispatcherQueue.HasThreadAccess)
            HandleSettingsChanged();
        else
            DispatcherQueue.TryEnqueue(HandleSettingsChanged);
    }

    private void HandleSettingsChanged()
    {
        if (_settings is { } settings && !settings.IsSaving)
        {
            if (settings.SaveFailed)
            {
                _draftSize = null;
                _draftWeight = null;
                _sizeSaveTimer.Stop();
            }
            else if (!_sizeSaveTimer.IsRunning && (_draftSize is not null || _draftWeight is not null))
            {
                FlushPendingSliderSave();
            }
        }

        Render();
    }

    private void FontModeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        if (_fontModeSelector.SelectedItem is not RadioButton { Tag: UiFontSelectionKind kind })
            return;

        if (kind == UiFontSelectionKind.SystemDefault)
        {
            _draftInstalledMode = false;
            _ = UiAsyncEventGuard.RunSafeAsync(() => settings.SetFontAsync(UiFontSelection.SystemDefault), "TypographySettings.SetSystemFont");
            Render();
            return;
        }

        if (kind == UiFontSelectionKind.BundledMiSans)
        {
            _draftInstalledMode = false;
            _ = UiAsyncEventGuard.RunSafeAsync(() => settings.SetFontAsync(UiFontSelection.BundledMiSans), "TypographySettings.SetMiSansFont");
            Render();
            return;
        }

        _draftInstalledMode = true;
        EnsureInstalledFontsLoaded();

        var targetFamily = _lastInstalledFamilyName;
        if (string.IsNullOrWhiteSpace(targetFamily) &&
            settings.Current.Font.Kind == UiFontSelectionKind.InstalledFamily)
        {
            targetFamily = settings.Current.Font.FamilyName;
        }

        if (!string.IsNullOrWhiteSpace(targetFamily) &&
            UiTypographyPolicy.IsValidInstalledFontFamilyName(targetFamily))
        {
            _ = UiAsyncEventGuard.RunSafeAsync(
                () => settings.SetFontAsync(UiFontSelection.Installed(targetFamily)),
                "TypographySettings.SetInstalledFont");
        }

        Render();
    }

    private void InstalledFontComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        if (_installedFontComboBox.SelectedItem is not FontComboOption option)
            return;

        _draftInstalledMode = false;
        _lastInstalledFamilyName = option.CanonicalName;
        if (!option.IsMissing)
        {
            _ = UiAsyncEventGuard.RunSafeAsync(
                () => settings.SetFontAsync(UiFontSelection.Installed(option.CanonicalName)),
                "TypographySettings.ChangeInstalledFont");
        }

        UpdatePreview(GetPreviewPreference(settings));
    }

    private void SizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_rendering || _settings is not { IsLoaded: true } settings)
            return;

        var nextSize = UiTypographyPolicy.ClampBaseFontSize((int)Math.Round(e.NewValue, MidpointRounding.AwayFromZero));
        _draftSize = nextSize;
        _sizeValueText.Text = UiTypographyPolicy.FormatBaseFontSizeText(nextSize);
        UpdatePreview(GetPreviewPreference(settings));
        ScheduleSliderSave();
    }

    private void WeightSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_rendering || _settings is not { IsLoaded: true } settings)
            return;

        var weight = UiTypographyPolicy.NormalizeBaseFontWeight((int)Math.Round(e.NewValue));
        _draftWeight = weight;
        _weightValueText.Text = FormatWeight(weight);
        UpdatePreview(GetPreviewPreference(settings));
        ScheduleSliderSave();
    }

    private static string FormatWeight(int weight)
        => weight == UiTypographyPolicy.DefaultBaseFontWeight ? $"{weight}（默认）" : $"{weight}";

    private void AdjustBaseFontSize(int delta)
    {
        if (_settings is not { IsLoaded: true } settings)
            return;

        var current = _draftSize ?? settings.Current.BaseFontSize;
        var nextSize = UiTypographyPolicy.ClampBaseFontSize(current + delta);
        if (nextSize == current)
            return;

        _rendering = true;
        try
        {
            _sizeSlider.Value = nextSize;
        }
        finally
        {
            _rendering = false;
        }

        _draftSize = nextSize;
        _sizeValueText.Text = UiTypographyPolicy.FormatBaseFontSizeText(nextSize);
        UpdatePreview(GetPreviewPreference(settings));
        ScheduleSliderSave();
    }

    private void ScheduleSliderSave()
    {
        _sizeSaveTimer.Stop();
        _sizeSaveTimer.Start();
    }

    private void FlushPendingSliderSave()
    {
        _sizeSaveTimer.Stop();
        if (_settings is not { IsLoaded: true, IsSaving: false } settings ||
            (_draftSize is null && _draftWeight is null))
            return;

        var (size, weight) = (_draftSize, _draftWeight);
        _draftSize = null;
        _draftWeight = null;
        _ = UiAsyncEventGuard.RunSafeAsync(
            () => settings.SetBaseTypographyAsync(size, weight),
            "TypographySettings.SetBaseTypography");
    }

    private void RestoreDefaults()
    {
        if (_settings is not { IsLoaded: true, IsSaving: false } settings)
            return;

        _sizeSaveTimer.Stop();
        _draftSize = null;
        _draftWeight = null;
        _draftInstalledMode = false;
        Render();
        _ = UiAsyncEventGuard.RunSafeAsync(settings.RestoreDefaultsAsync, "TypographySettings.RestoreDefaults");
    }

    private void EnsureInstalledFontsLoaded()
    {
        if (_installedFontsLoaded || _loadingInstalledFonts)
            return;

        _loadingInstalledFonts = true;
        _installedFontsLoadFailed = false;
        RenderInstalledFontList();

        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            var loader = _loadInstalledFonts ?? (() => WindowsFontCatalog.GetInstalledFamilies());
            IReadOnlyList<InstalledWindowsFontFamily> loaded;
            try
            {
                loaded = await Task.Run(loader);
            }
            catch
            {
                loaded = [];
            }

            _installedFonts.Clear();
            _installedFonts.AddRange(loaded);
            _loadingInstalledFonts = false;
            _installedFontsLoaded = true;
            _installedFontsLoadFailed = loaded.Count == 0;
            Render();
        }, "TypographySettings.LoadInstalledFonts");
    }

    private void Render()
    {
        if (_settings is not { } settings)
            return;

        _rendering = true;
        try
        {
            if (settings.Current.Font.Kind == UiFontSelectionKind.InstalledFamily)
            {
                _draftInstalledMode = false;
                _lastInstalledFamilyName = settings.Current.Font.FamilyName;
            }

            var uiKind = _draftInstalledMode
                ? UiFontSelectionKind.InstalledFamily
                : settings.Current.Font.Kind;

            _fontModeSelector.SelectedIndex = uiKind switch
            {
                UiFontSelectionKind.BundledMiSans => 1,
                UiFontSelectionKind.InstalledFamily => 2,
                _ => 0
            };

            _installedFontPanel.Visibility = uiKind == UiFontSelectionKind.InstalledFamily
                ? Visibility.Visible
                : Visibility.Collapsed;

            RenderInstalledFontList();

            var displaySize = _draftSize ?? settings.Current.BaseFontSize;
            var displayWeight = _draftWeight ?? settings.Current.BaseFontWeight;
            _sizeSlider.Value = displaySize;
            _sizeValueText.Text = UiTypographyPolicy.FormatBaseFontSizeText(displaySize);
            _weightSlider.Value = displayWeight;
            _weightValueText.Text = FormatWeight(displayWeight);

            var controlsEnabled = settings.IsLoaded && !settings.IsSaving;
            _fontModeSelector.IsEnabled = controlsEnabled;
            _installedFontComboBox.IsEnabled = controlsEnabled && !_loadingInstalledFonts;
            _sizeSlider.IsEnabled = controlsEnabled;
            _weightSlider.IsEnabled = controlsEnabled;
            _decreaseSizeButton.IsEnabled = controlsEnabled && displaySize > UiTypographyPolicy.MinBaseFontSize;
            _increaseSizeButton.IsEnabled = controlsEnabled && displaySize < UiTypographyPolicy.MaxBaseFontSize;

            var canRestore = controlsEnabled &&
                             (!settings.Current.IsDefault || _draftSize is not null || _draftWeight is not null || _draftInstalledMode || settings.SaveFailed);
            _restoreDefaultsButton.IsEnabled = canRestore;

            var showError = settings.LoadFailed || settings.SaveFailed ||
                            (settings.IsStatusError && !string.IsNullOrWhiteSpace(settings.StatusMessage));
            _statusInfoBar.IsOpen = showError;
            _statusInfoBar.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
            _statusInfoBar.Message = showError ? (settings.StatusMessage ?? string.Empty) : string.Empty;
            _retryLoadButton.Visibility = settings.LoadFailed ? Visibility.Visible : Visibility.Collapsed;

            var showRestart = !showError && settings.RequiresRestartForGlobalEffect;
            _restartNoticeBar.IsOpen = showRestart;
            _restartNoticeBar.Visibility = showRestart ? Visibility.Visible : Visibility.Collapsed;

            UpdatePreview(GetPreviewPreference(settings));
        }
        finally
        {
            _rendering = false;
        }
    }

    private void RenderInstalledFontList()
    {
        var savedFamily = _settings?.Current.Font.Kind == UiFontSelectionKind.InstalledFamily
            ? _settings.Current.Font.FamilyName
            : null;
        var selectedFamily = savedFamily ?? _lastInstalledFamilyName;

        var options = new List<FontComboOption>(_installedFonts.Count + 1);
        var savedExistsInList = false;
        foreach (var item in _installedFonts)
        {
            options.Add(new FontComboOption(item.CanonicalName, item.DisplayName, IsMissing: false));
            if (selectedFamily is not null &&
                string.Equals(item.CanonicalName, selectedFamily, StringComparison.OrdinalIgnoreCase))
            {
                savedExistsInList = true;
            }
        }

        string? hint = null;
        if (_loadingInstalledFonts)
        {
            hint = UiTypographyPolicy.InstalledFontsLoadingText;
        }
        else if (_installedFontsLoadFailed)
        {
            hint = UiTypographyPolicy.InstalledFontsEmptyText;
        }

        if (_installedFontsLoaded && !string.IsNullOrWhiteSpace(savedFamily) && !savedExistsInList)
        {
            options.Insert(0, new FontComboOption(savedFamily, $"{savedFamily}（当前设备未安装）", IsMissing: true));
            hint = UiTypographyPolicy.FormatMissingInstalledFontNotice(savedFamily);
        }

        _installedFontComboBox.ItemsSource = options;
        if (selectedFamily is not null)
        {
            var matchIndex = options.FindIndex(option =>
                string.Equals(option.CanonicalName, selectedFamily, StringComparison.OrdinalIgnoreCase));
            _installedFontComboBox.SelectedIndex = matchIndex;
        }
        else
        {
            _installedFontComboBox.SelectedIndex = -1;
        }

        _installedFontHintText.Text = hint ?? string.Empty;
        _installedFontHintText.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
    }

    private UiTypographyPreference GetPreviewPreference(UiTypographySettings settings)
    {
        var size = _draftSize ?? settings.Current.BaseFontSize;
        var font = _draftInstalledMode && settings.Current.Font.Kind != UiFontSelectionKind.InstalledFamily
            ? (!string.IsNullOrWhiteSpace(_lastInstalledFamilyName)
                ? UiFontSelection.Installed(_lastInstalledFamilyName)
                : UiFontSelection.SystemDefault)
            : settings.Current.Font;
        return new UiTypographyPreference(font, size, _draftWeight ?? settings.Current.BaseFontWeight);
    }

    private void UpdatePreview(UiTypographyPreference preference)
    {
        var fontSource = UiTypographyPolicy.ResolveFontFamilySource(preference.Font);
        var previewFont = fontSource is null
            ? FontFamily.XamlAutoFontFamily
            : new FontFamily(fontSource);
        var scale = UiTypographyPolicy.ComputeScale(preference.BaseFontSize);

        _previewBadgeText.Text = UiTypographyPolicy.FormatPreviewBadge(preference);

        _previewTitleSample.FontFamily = previewFont;
        _previewTitleSample.FontSize = scale.Subtitle;
        _previewTitleSample.FontWeight = AppTypographyResources.ResolveWeight(FontWeights.SemiBold, preference.BaseFontWeight);

        _previewBodySample.FontFamily = previewFont;
        _previewBodySample.FontSize = scale.Body;
        _previewBodySample.FontWeight = AppTypographyResources.ResolveWeight(FontWeights.Normal, preference.BaseFontWeight);

        _previewCaptionSample.FontFamily = previewFont;
        _previewCaptionSample.FontSize = scale.Caption;
        _previewCaptionSample.FontWeight = AppTypographyResources.ResolveWeight(FontWeights.Normal, preference.BaseFontWeight);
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
