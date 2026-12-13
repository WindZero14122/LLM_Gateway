using System.Globalization;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LLMGateway.App.Controls;

public sealed partial class UsageHeatmapView : UserControl
{
    private const string DateFormat = "yyyy-MM-dd";
    private readonly Dictionary<DateOnly, Button> _dateButtons = [];
    private IReadOnlyDictionary<DateOnly, UsageHeatmapDay> _daysByDate = new Dictionary<DateOnly, UsageHeatmapDay>();
    private IReadOnlyList<long> _thresholds = [];
    private SolidColorBrush[] _heatmapBrushes = [];
    private SolidColorBrush _accentBrush = new(Colors.Green);
    private Color? _cachedAccentColor;
    private DateOnly? _selectedDate;
    private bool _updatingYears;
    private bool? _compactHeader;
    private int? _requestedYear;
    private int _year;
    private int _structureYear;
    private DateOnly _today;

    public event EventHandler<int>? YearRequested;
    public event EventHandler? RefreshRequested;

    public int SelectedYear
        => YearComboBox.SelectedItem is ComboBoxItem { Tag: int year } ? year : _year;

    public UsageHeatmapView()
    {
        InitializeComponent();
        ActualThemeChanged += UsageHeatmapView_ActualThemeChanged;
        _today = GetToday();
    }

    public void ApplySnapshot(
        IEnumerable<int> years,
        int selectedYear,
        IReadOnlyList<UsageHeatmapDay> days)
    {
        ArgumentNullException.ThrowIfNull(years);
        ArgumentNullException.ThrowIfNull(days);

        var yearChanged = _year != selectedYear;
        var availableYears = years.Append(selectedYear).Distinct().OrderDescending().ToArray();
        _updatingYears = true;
        try
        {
            if (!YearItemsMatch(availableYears))
            {
                YearComboBox.Items.Clear();
                foreach (var year in availableYears)
                {
                    YearComboBox.Items.Add(new ComboBoxItem
                    {
                        Content = year.ToString(CultureInfo.InvariantCulture),
                        Tag = year
                    });
                }
            }

            var selectedItem = YearComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is int year && year == selectedYear);
            if (selectedItem is not null && !ReferenceEquals(YearComboBox.SelectedItem, selectedItem))
            {
                YearComboBox.SelectedItem = selectedItem;
            }
        }
        finally
        {
            _updatingYears = false;
        }

        if (yearChanged)
        {
            _selectedDate = null;
        }

        _year = selectedYear;
        _requestedYear = null;
        _daysByDate = days.ToDictionary(static day => day.Date);
        _today = GetToday();
        _thresholds = BuildThresholds(days);
        RefreshBrushCache();
        EnsureCalendarStructure();
        SetLoading(false);
        SetError(null);
        ApplyDayVisuals();
    }

    private bool YearItemsMatch(IReadOnlyList<int> years)
    {
        if (YearComboBox.Items.Count != years.Count)
        {
            return false;
        }

        for (var index = 0; index < years.Count; index++)
        {
            if (YearComboBox.Items[index] is not ComboBoxItem { Tag: int year } || year != years[index])
            {
                return false;
            }
        }

        return true;
    }

    public void RestoreDisplayedYearSelection()
    {
        _requestedYear = null;
        var displayedItem = YearComboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is int year && year == _year);
        if (displayedItem is null || ReferenceEquals(YearComboBox.SelectedItem, displayedItem))
        {
            return;
        }

        _updatingYears = true;
        try
        {
            YearComboBox.SelectedItem = displayedItem;
        }
        finally
        {
            _updatingYears = false;
        }
    }

    public void SetLoading(bool isLoading)
    {
        LoadingPanel.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        CalendarGrid.Opacity = isLoading ? 0.42 : 1;
    }

    public void SetError(string? message)
    {
        ErrorInfoBar.IsOpen = !string.IsNullOrWhiteSpace(message);
        if (!string.IsNullOrWhiteSpace(message))
        {
            ErrorInfoBar.Message = message;
            RestoreDisplayedYearSelection();
        }
    }

    private void YearComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingYears || YearComboBox.SelectedItem is not ComboBoxItem { Tag: int year } || year == _requestedYear)
        {
            return;
        }

        _requestedYear = year;
        YearRequested?.Invoke(this, year);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
        => RefreshRequested?.Invoke(this, EventArgs.Empty);

    private void HeatmapHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 640;
        if (_compactHeader == compact)
        {
            return;
        }

        _compactHeader = compact;
        LegendLevels.RowSpacing = compact ? 6 : 0;
        for (var index = 0; index < LegendLevels.Children.Count; index++)
        {
            var level = (FrameworkElement)LegendLevels.Children[index];
            Grid.SetColumnSpan(level, compact ? 2 : 1);
            Grid.SetColumn(level, compact ? index % 2 * 2 : index);
            Grid.SetRow(level, compact ? index / 2 : 0);
        }

        if (compact)
        {
            HeatmapHeaderGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            HeatmapHeaderGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            HeatmapHeaderGrid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetColumnSpan(HeatmapHeaderText, 2);
            Grid.SetRow(YearComboBox, 1);
            Grid.SetColumn(YearComboBox, 0);
            Grid.SetRow(RefreshHeatmapButton, 1);
            Grid.SetColumn(RefreshHeatmapButton, 1);
            return;
        }

        HeatmapHeaderGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        HeatmapHeaderGrid.ColumnDefinitions[1].Width = GridLength.Auto;
        HeatmapHeaderGrid.ColumnDefinitions[2].Width = GridLength.Auto;
        Grid.SetColumnSpan(HeatmapHeaderText, 1);
        Grid.SetRow(YearComboBox, 0);
        Grid.SetColumn(YearComboBox, 1);
        Grid.SetRow(RefreshHeatmapButton, 0);
        Grid.SetColumn(RefreshHeatmapButton, 2);
    }

    private void UsageHeatmapView_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RefreshBrushCache();
        if (_structureYear != 0)
        {
            ConfigureLegend(_thresholds);
            ApplyCellBrushes();
        }
    }

    private void EnsureCalendarStructure()
    {
        if (CalendarGrid is null || _year == 0 || _structureYear == _year)
        {
            return;
        }

        CalendarGrid.Children.Clear();
        CalendarGrid.RowDefinitions.Clear();
        CalendarGrid.ColumnDefinitions.Clear();
        _dateButtons.Clear();
        _structureYear = _year;

        var firstDay = new DateOnly(_year, 1, 1);
        var lastDay = new DateOnly(_year, 12, 31);
        var gridStart = firstDay.AddDays(-(((int)firstDay.DayOfWeek + 6) % 7));
        var dayCount = lastDay.DayNumber - gridStart.DayNumber + 1;
        var weekCount = (int)Math.Ceiling(dayCount / 7d);

        CalendarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(UsageChartLayout.WeekdayLabelWidth) });
        for (var week = 0; week < weekCount; week++)
        {
            CalendarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(UsageChartLayout.WeekPitch) });
        }

        CalendarGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(24) });
        for (var weekday = 0; weekday < 7; weekday++)
        {
            CalendarGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
        }

        AddMonthLabels(gridStart, weekCount);
        AddWeekdayLabels();
        for (var date = firstDay; date <= lastDay; date = date.AddDays(1))
        {
            var week = (date.DayNumber - gridStart.DayNumber) / 7;
            var weekdayRow = ((int)date.DayOfWeek + 6) % 7 + 1;
            var button = CreateDayButton(date);
            Grid.SetColumn(button, week + 1);
            Grid.SetRow(button, weekdayRow);
            CalendarGrid.Children.Add(button);
            _dateButtons.Add(date, button);
        }
    }

    private void ApplyDayVisuals()
    {
        if (_structureYear != _year || _year == 0)
        {
            return;
        }

        ConfigureLegend(_thresholds);
        foreach (var (date, button) in _dateButtons)
        {
            _daysByDate.TryGetValue(date, out var day);
            var isFuture = date > _today;
            var description = GetDayDescription(date, day, isFuture);
            button.IsEnabled = !isFuture;
            button.Background = GetCellBrush(day, _thresholds);
            button.BorderBrush = GetCellBorder(day, date);
            if (!string.Equals(AutomationProperties.GetName(button), description, StringComparison.Ordinal))
            {
                AutomationProperties.SetName(button, description);
            }

        }

        if (_today.Year < _year)
        {
            _selectedDate = null;
            SelectedDayDetails.Text = "所选年度尚未开始，未来日期不可选择。";
            return;
        }

        if (_selectedDate is not { } selected || selected.Year != _year || selected > _today)
        {
            var lastRecordedDate = _daysByDate.Keys
                .Where(date => date <= _today)
                .OrderDescending()
                .Select(static date => (DateOnly?)date)
                .FirstOrDefault();
            _selectedDate = lastRecordedDate ?? (_today.Year == _year ? _today : new DateOnly(_year, 12, 31));
        }

        SetSelectedDate(_selectedDate.Value, moveFocus: false);
    }

    private void ApplyCellBrushes()
    {
        foreach (var (date, button) in _dateButtons)
        {
            _daysByDate.TryGetValue(date, out var day);
            button.Background = GetCellBrush(day, _thresholds);
            button.BorderBrush = GetCellBorder(day, date);
        }
    }

    private static DateOnly GetToday()
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.Local).DateTime);

    private void AddMonthLabels(DateOnly gridStart, int weekCount)
    {
        for (var month = 1; month <= 12; month++)
        {
            var firstOfMonth = new DateOnly(_year, month, 1);
            var week = (firstOfMonth.DayNumber - gridStart.DayNumber) / 7;
            if (week >= weekCount)
            {
                continue;
            }

            var label = new TextBlock
            {
                Text = firstOfMonth.ToString("MMM", CultureInfo.CurrentCulture),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                FontSize = 14,
                Opacity = 0.8,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 2)
            };
            Grid.SetColumn(label, week + 1);
            Grid.SetColumnSpan(label, 3);
            Grid.SetRow(label, 0);
            CalendarGrid.Children.Add(label);
        }
    }

    private void AddWeekdayLabels()
    {
        string[] labels = ["一", "二", "三", "四", "五", "六", "日"];
        for (var weekday = 0; weekday < labels.Length; weekday++)
        {
            var label = new TextBlock
            {
                Text = labels[weekday],
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                FontSize = 13,
                Opacity = 0.76,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 5, 0)
            };
            Grid.SetColumn(label, 0);
            Grid.SetRow(label, weekday + 1);
            CalendarGrid.Children.Add(label);
        }
    }

    private Button CreateDayButton(DateOnly date)
    {
        var button = new Button
        {
            Style = (Style)Resources["UsageHeatmapCellButtonStyle"],
            Width = UsageChartLayout.DaySize,
            Height = UsageChartLayout.DaySize,
            MinWidth = UsageChartLayout.DaySize,
            MinHeight = UsageChartLayout.DaySize,
            Padding = new Thickness(0),
            Margin = new Thickness(1, 0, 1, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            IsTabStop = false,
            Background = GetHeatmapBrush(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Tag = date
        };
        button.IsEnabled = date <= _today;
        AutomationProperties.SetAutomationId(button, $"UsageHeatmapDay_{date:yyyyMMdd}");
        AutomationProperties.SetName(button, GetDayDescription(date, null, date > _today));
        button.Click += DayButton_Click;
        button.KeyDown += DayButton_KeyDown;
        return button;
    }

    private void DayButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DateOnly date })
        {
            SetSelectedDate(date, moveFocus: false);
        }
    }

    private void DayButton_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not Button { Tag: DateOnly date })
        {
            return;
        }

        var next = e.Key switch
        {
            Windows.System.VirtualKey.Left => date.AddDays(-7),
            Windows.System.VirtualKey.Right => date.AddDays(7),
            Windows.System.VirtualKey.Up => date.AddDays(-1),
            Windows.System.VirtualKey.Down => date.AddDays(1),
            Windows.System.VirtualKey.Home => new DateOnly(_year, 1, 1),
            Windows.System.VirtualKey.End => new DateOnly(_year, 12, 31) > _today ? _today : new DateOnly(_year, 12, 31),
            _ => date
        };

        if (next == date || next.Year != _year || next > _today || !_dateButtons.ContainsKey(next))
        {
            return;
        }

        SetSelectedDate(next, moveFocus: true);
        e.Handled = true;
    }

    private void SetSelectedDate(DateOnly date, bool moveFocus)
    {
        var previous = _selectedDate;
        if (previous is { } previousDate && _dateButtons.TryGetValue(previousDate, out var oldButton))
        {
            oldButton.IsTabStop = false;
            oldButton.BorderThickness = new Thickness(1);
        }

        _selectedDate = date;
        if (previous is { } oldDate && _dateButtons.TryGetValue(oldDate, out var previousButton))
        {
            previousButton.BorderBrush = GetCellBorder(_daysByDate.GetValueOrDefault(oldDate), oldDate);
        }

        if (_dateButtons.TryGetValue(date, out var button))
        {
            button.IsTabStop = true;
            button.BorderThickness = new Thickness(2);
            if (moveFocus)
            {
                button.Focus(FocusState.Programmatic);
            }
        }

        if (_daysByDate.TryGetValue(date, out var selectedDay))
        {
            ShowDetails(selectedDay);
        }
        else
        {
            ShowNoRequests(date);
        }
    }

    private void ShowDetails(UsageHeatmapDay day)
    {
        var total = day.TotalTokens is { } tokens
            ? DisplayFormatters.FormatTokens(tokens, 2, unit: " Token")
            : "未知";
        var recordedInput = DisplayFormatters.FormatTokens(day.InputTokens, 2, unit: " Token");
        var recordedOutput = DisplayFormatters.FormatTokens(day.OutputTokens, 2, unit: " Token");
        var status = day.Status switch
        {
            UsageHeatmapDayStatus.Partial => " · 部分 Token 数据缺失，合计仅包含已记录值",
            UsageHeatmapDayStatus.Unknown => " · Token 用量未知",
            _ => string.Empty
        };
        SelectedDayDetails.Text = $"{day.Date.ToString(DateFormat, CultureInfo.CurrentCulture)} · {day.RequestCount:N0} 个请求 · 输入 {recordedInput} · 输出 {recordedOutput} · 合计 {total}{status}";
    }

    private void ShowNoRequests(DateOnly date)
        => SelectedDayDetails.Text = $"{date.ToString(DateFormat, CultureInfo.CurrentCulture)} · 无请求 · 输入 0 · 输出 0 · 合计 0";

    private static string GetDayDescription(DateOnly date, UsageHeatmapDay? day, bool future)
    {
        var label = date.ToString(DateFormat, CultureInfo.CurrentCulture);
        if (future)
        {
            return $"{label}，未来日期";
        }

        if (day is null)
        {
            return $"{label}，无请求，Token 用量 0";
        }

        var total = day.TotalTokens is { } tokens ? DisplayFormatters.FormatTokens(tokens, 2, unit: " Token") : "未知";
        var missing = day.Status == UsageHeatmapDayStatus.Partial ? "，部分 Token 数据缺失" : string.Empty;
        return $"{label}，请求 {day.RequestCount:N0}，Token 用量 {total}{missing}";
    }

    private SolidColorBrush GetCellBrush(UsageHeatmapDay? day, IReadOnlyList<long> thresholds)
    {
        var level = day?.TotalTokens is { } totalTokens && totalTokens > 0
            ? GetLevel(totalTokens, thresholds)
            : 0;
        var alpha = level switch
        {
            1 => (byte)70,
            2 => (byte)120,
            3 => (byte)180,
            4 => (byte)235,
            _ => (byte)0
        };

        if (day?.Status == UsageHeatmapDayStatus.Unknown)
        {
            alpha = 0;
        }
        else if (day?.Status == UsageHeatmapDayStatus.Partial && alpha < 70)
        {
            alpha = 70;
        }

        return GetHeatmapBrush(alpha);
    }

    private Brush GetCellBorder(UsageHeatmapDay? day, DateOnly date)
    {
        if (_selectedDate == date)
        {
            return GetAccentBrush();
        }

        if (day?.Status == UsageHeatmapDayStatus.Unknown)
        {
            return (Brush)Application.Current.Resources["SystemControlForegroundBaseMediumBrush"];
        }

        if (day?.Status == UsageHeatmapDayStatus.Partial)
        {
            return (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];
        }

        if (day?.Status == UsageHeatmapDayStatus.Complete && day.TotalTokens == 0)
        {
            return GetAccentBrush();
        }

        return (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
    }

    private static Color GetAccentColor()
        => Application.Current.Resources.TryGetValue("SystemAccentColor", out var resource) && resource is Color color
            ? color
            : Colors.Green;

    private SolidColorBrush GetHeatmapBrush(byte alpha)
    {
        var level = alpha switch
        {
            70 => 1,
            120 => 2,
            180 => 3,
            235 => 4,
            _ => 0
        };
        return _heatmapBrushes[level];
    }

    private SolidColorBrush GetAccentBrush() => _accentBrush;

    private void RefreshBrushCache()
    {
        var color = GetAccentColor();
        if (_cachedAccentColor != color || _heatmapBrushes.Length != 5)
        {
            _cachedAccentColor = color;
            byte[] alpha = [0, 70, 120, 180, 235];
            _heatmapBrushes = alpha
                .Select(value => new SolidColorBrush(Color.FromArgb(value, color.R, color.G, color.B)))
                .ToArray();
            _accentBrush = new SolidColorBrush(color);
        }

    }

    private static int GetLevel(long value, IReadOnlyList<long> thresholds)
    {
        if (thresholds.Count == 0)
        {
            return 0;
        }

        for (var index = 0; index < thresholds.Count; index++)
        {
            if (value <= thresholds[index])
            {
                return index + 1;
            }
        }

        return 4;
    }

    private static IReadOnlyList<long> BuildThresholds(IEnumerable<UsageHeatmapDay> days)
    {
        var values = days
            .Where(static day => day.TotalTokens is > 0)
            .Select(static day => day.TotalTokens!.Value)
            .Order()
            .ToArray();
        if (values.Length == 0)
        {
            return [];
        }

        if (values[0] == values[^1])
        {
            return [values[0], values[0], values[0], values[0]];
        }

        var firstLog = Math.Log(values[0]);
        var lastLog = Math.Log(values[^1]);
        return Enumerable.Range(1, 4)
            .Select(quarter => (long)Math.Clamp(
                Math.Ceiling(Math.Exp(firstLog + ((lastLog - firstLog) * quarter / 4d))),
                values[0],
                values[^1]))
            .ToArray();
    }

    private void ConfigureLegend(IReadOnlyList<long> thresholds)
    {
        var brushes = new[] { LegendLevel1, LegendLevel2, LegendLevel3, LegendLevel4 };
        var texts = new[] { LegendText1, LegendText2, LegendText3, LegendText4 };
        for (var index = 0; index < brushes.Length; index++)
        {
            brushes[index].Background = _heatmapBrushes[index + 1];
            brushes[index].BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
            texts[index].Text = thresholds.Count == 4
                ? $"≤ {DisplayFormatters.FormatTokens(thresholds[index], 1, unit: " Token")}"
                : "—";
        }
    }

}
