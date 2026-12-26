using System.ComponentModel;
using System.Runtime.CompilerServices;
using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace LLMGateway.App;

public sealed record SkillBadgeVisuals(Brush Background, Brush Foreground, Brush Accent);

public sealed record SkillHarnessPillTheme(
    Brush EnabledBackground,
    Brush EnabledForeground,
    Brush EnabledBorder,
    Brush DisabledBackground,
    Brush DisabledForeground,
    Brush DisabledBorder,
    Brush WarningBackground,
    Brush WarningForeground,
    Brush WarningBorder);

public sealed class SkillHarnessChipViewModel : INotifyPropertyChanged
{
    private SkillHarnessPillTheme _theme;
    private string _skillTitle;
    private readonly string _harnessLabel;
    private HarnessSkillEnablementStatus _status;
    private bool? _enabled;
    private bool _canToggle;
    private string _tooltip;
    private bool _isBusy;

    public SkillHarnessChipViewModel(
        SkillHarnessKind harness,
        string skillTitle,
        bool skillIsValid,
        bool hasConfigSnapshot,
        HarnessSkillEnablement enablement,
        SkillHarnessPillTheme theme)
    {
        Harness = harness;
        _skillTitle = skillTitle;
        _harnessLabel = harness switch
        {
            SkillHarnessKind.Codex => "Codex",
            SkillHarnessKind.Antigravity => "Antigravity",
            SkillHarnessKind.Dsh => "DSH",
            _ => harness.ToString(),
        };
        _status = enablement.Status;
        _enabled = enablement.Enabled;
        _theme = theme;
        _canToggle = skillIsValid && hasConfigSnapshot && enablement.CanToggle;
        _tooltip = BuildTooltip(_harnessLabel, skillIsValid, hasConfigSnapshot, enablement);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SkillHarnessKind Harness { get; }
    public string Label => _harnessLabel;
    public bool CanToggle => _canToggle;
    public string Tooltip => _tooltip;

    public bool IsEnabled => _enabled == true;

    public bool IsInteractive => _canToggle && !_isBusy;

    public string Glyph => _status is HarnessSkillEnablementStatus.Shadowed
        or HarnessSkillEnablementStatus.Conflict
        or HarnessSkillEnablementStatus.InvalidConfiguration
        ? "\uE7BA"
        : _enabled == true
            ? "\uE73E"
            : "\uE711";

    public Brush Background => _status is HarnessSkillEnablementStatus.Shadowed
        or HarnessSkillEnablementStatus.Conflict
        or HarnessSkillEnablementStatus.InvalidConfiguration
        ? _theme.WarningBackground
        : _enabled == true
            ? _theme.EnabledBackground
            : _theme.DisabledBackground;

    public Brush Foreground => _status is HarnessSkillEnablementStatus.Shadowed
        or HarnessSkillEnablementStatus.Conflict
        or HarnessSkillEnablementStatus.InvalidConfiguration
        ? _theme.WarningForeground
        : _enabled == true
            ? _theme.EnabledForeground
            : _theme.DisabledForeground;

    public Brush BorderBrush => _status is HarnessSkillEnablementStatus.Shadowed
        or HarnessSkillEnablementStatus.Conflict
        or HarnessSkillEnablementStatus.InvalidConfiguration
        ? _theme.WarningBorder
        : _enabled == true
            ? _theme.EnabledBorder
            : _theme.DisabledBorder;

    public string AccessibleName => _status is HarnessSkillEnablementStatus.Shadowed
        or HarnessSkillEnablementStatus.Conflict
        or HarnessSkillEnablementStatus.InvalidConfiguration
        ? $"{_skillTitle} {_harnessLabel} 配置需要注意"
        : _enabled == true
            ? $"{_skillTitle} {_harnessLabel} 已启用，点击禁用"
            : $"{_skillTitle} {_harnessLabel} 已禁用，点击启用";

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsInteractive));
        }
    }

    public void SetDisplayEnabled(bool? enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(Background));
        OnPropertyChanged(nameof(Foreground));
        OnPropertyChanged(nameof(BorderBrush));
        OnPropertyChanged(nameof(AccessibleName));
    }

    public void UpdateFrom(
        string skillTitle,
        bool skillIsValid,
        bool hasHarnessConfig,
        HarnessSkillEnablement enablement,
        SkillHarnessPillTheme theme)
    {
        var priorGlyph = Glyph;
        var priorBackground = Background;
        var priorForeground = Foreground;
        var priorBorder = BorderBrush;
        var priorAccessibleName = AccessibleName;
        var priorEnabled = IsEnabled;
        var priorInteractive = IsInteractive;
        var priorTooltip = _tooltip;
        var priorCanToggle = _canToggle;

        _skillTitle = skillTitle;
        _status = enablement.Status;
        _enabled = enablement.Enabled;
        _theme = theme;
        _canToggle = skillIsValid && hasHarnessConfig && enablement.CanToggle;
        _tooltip = BuildTooltip(_harnessLabel, skillIsValid, hasHarnessConfig, enablement);

        if (_canToggle != priorCanToggle) OnPropertyChanged(nameof(CanToggle));
        if (IsInteractive != priorInteractive) OnPropertyChanged(nameof(IsInteractive));
        if (!string.Equals(_tooltip, priorTooltip, StringComparison.Ordinal)) OnPropertyChanged(nameof(Tooltip));
        if (IsEnabled != priorEnabled) OnPropertyChanged(nameof(IsEnabled));
        if (!string.Equals(Glyph, priorGlyph, StringComparison.Ordinal)) OnPropertyChanged(nameof(Glyph));
        if (!ReferenceEquals(Background, priorBackground)) OnPropertyChanged(nameof(Background));
        if (!ReferenceEquals(Foreground, priorForeground)) OnPropertyChanged(nameof(Foreground));
        if (!ReferenceEquals(BorderBrush, priorBorder)) OnPropertyChanged(nameof(BorderBrush));
        if (!string.Equals(AccessibleName, priorAccessibleName, StringComparison.Ordinal)) OnPropertyChanged(nameof(AccessibleName));
    }

    private static string BuildTooltip(
        string harnessLabel,
        bool skillIsValid,
        bool hasConfigSnapshot,
        HarnessSkillEnablement enablement)
        => !skillIsValid
            ? $"{harnessLabel}：技能清单存在错误，修复后可切换。"
            : !hasConfigSnapshot
                ? $"{harnessLabel}：无法读取配置，暂不可切换。"
                : (enablement.Message ?? $"{harnessLabel}：点击切换启用状态。");

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class SkillCardViewModel : INotifyPropertyChanged
{
    private double _cardWidth = 320;

    public SkillCardViewModel(
        SkillListItem item,
        bool hasCodexConfig,
        bool hasAntigravityConfig,
        bool hasDshConfig,
        string descriptionFallback,
        SkillBadgeVisuals visuals,
        SkillHarnessPillTheme pillTheme,
        double cardWidth)
    {
        Item = item;
        StatusKind = SkillPagePresentation.ClassifyStatus(item);
        StatusGlyph = SkillPagePresentation.ResolveStatusGlyph(StatusKind);
        StatusBadgeText = item.ShortStatusBadge;
        VersionText = SkillPagePresentation.FormatVersionBadge(item.Version) ?? string.Empty;
        HasVersion = !string.IsNullOrEmpty(VersionText);
        DescriptionText = !item.IsValid
            ? (item.Error ?? descriptionFallback)
            : string.IsNullOrWhiteSpace(item.Description)
                ? descriptionFallback
                : item.Description;
        BadgeBackground = visuals.Background;
        BadgeForeground = visuals.Foreground;
        AccentBrush = visuals.Accent;
        Codex = new SkillHarnessChipViewModel(SkillHarnessKind.Codex, item.Title, item.IsValid, hasCodexConfig, item.Codex, pillTheme);
        Antigravity = new SkillHarnessChipViewModel(SkillHarnessKind.Antigravity, item.Title, item.IsValid, hasAntigravityConfig, item.Antigravity, pillTheme);
        Dsh = new SkillHarnessChipViewModel(SkillHarnessKind.Dsh, item.Title, item.IsValid, hasDshConfig, item.Dsh, pillTheme);
        _cardWidth = cardWidth;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SkillListItem Item { get; private set; }
    public SkillStatusKind StatusKind { get; private set; }
    public string Title => Item.Title;
    public string DirectoryName => Item.DirectoryName;
    public string DescriptionText { get; private set; }
    public string StatusBadgeText { get; private set; }
    public string StatusGlyph { get; private set; }
    public string VersionText { get; private set; }
    public bool HasVersion { get; private set; }
    public Brush BadgeBackground { get; private set; }
    public Brush BadgeForeground { get; private set; }
    public Brush AccentBrush { get; private set; }
    public SkillHarnessChipViewModel Codex { get; }
    public SkillHarnessChipViewModel Antigravity { get; }
    public SkillHarnessChipViewModel Dsh { get; }

    public Visibility VersionVisibility => HasVersion ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MismatchVisibility => Item.IsValid && !Item.DirectoryNameMatches ? Visibility.Visible : Visibility.Collapsed;

    public void UpdateFrom(
        SkillListItem item,
        bool hasCodexConfig,
        bool hasAntigravityConfig,
        bool hasDshConfig,
        string descriptionFallback,
        SkillBadgeVisuals visuals,
        SkillHarnessPillTheme pillTheme,
        double cardWidth)
    {
        var priorTitle = Title;
        var priorDirectoryName = DirectoryName;
        var priorVersionVisibility = VersionVisibility;
        var priorMismatchVisibility = MismatchVisibility;

        var nextStatusKind = SkillPagePresentation.ClassifyStatus(item);
        var nextStatusGlyph = SkillPagePresentation.ResolveStatusGlyph(nextStatusKind);
        var nextStatusBadgeText = item.ShortStatusBadge;
        var nextVersionText = SkillPagePresentation.FormatVersionBadge(item.Version) ?? string.Empty;
        var nextHasVersion = !string.IsNullOrEmpty(nextVersionText);
        var nextDescriptionText = !item.IsValid
            ? (item.Error ?? descriptionFallback)
            : string.IsNullOrWhiteSpace(item.Description)
                ? descriptionFallback
                : item.Description;

        Item = item;
        OnPropertyChanged(nameof(Item));

        if (!string.Equals(Title, priorTitle, StringComparison.Ordinal)) OnPropertyChanged(nameof(Title));
        if (!string.Equals(DirectoryName, priorDirectoryName, StringComparison.Ordinal)) OnPropertyChanged(nameof(DirectoryName));
        if (StatusKind != nextStatusKind) { StatusKind = nextStatusKind; OnPropertyChanged(nameof(StatusKind)); }
        if (!string.Equals(StatusGlyph, nextStatusGlyph, StringComparison.Ordinal)) { StatusGlyph = nextStatusGlyph; OnPropertyChanged(nameof(StatusGlyph)); }
        if (!string.Equals(StatusBadgeText, nextStatusBadgeText, StringComparison.Ordinal)) { StatusBadgeText = nextStatusBadgeText; OnPropertyChanged(nameof(StatusBadgeText)); }
        if (!string.Equals(VersionText, nextVersionText, StringComparison.Ordinal)) { VersionText = nextVersionText; OnPropertyChanged(nameof(VersionText)); }
        if (HasVersion != nextHasVersion) { HasVersion = nextHasVersion; OnPropertyChanged(nameof(HasVersion)); }
        if (VersionVisibility != priorVersionVisibility) OnPropertyChanged(nameof(VersionVisibility));
        if (MismatchVisibility != priorMismatchVisibility) OnPropertyChanged(nameof(MismatchVisibility));
        if (!string.Equals(DescriptionText, nextDescriptionText, StringComparison.Ordinal)) { DescriptionText = nextDescriptionText; OnPropertyChanged(nameof(DescriptionText)); }
        if (!ReferenceEquals(BadgeBackground, visuals.Background)) { BadgeBackground = visuals.Background; OnPropertyChanged(nameof(BadgeBackground)); }
        if (!ReferenceEquals(BadgeForeground, visuals.Foreground)) { BadgeForeground = visuals.Foreground; OnPropertyChanged(nameof(BadgeForeground)); }
        if (!ReferenceEquals(AccentBrush, visuals.Accent)) { AccentBrush = visuals.Accent; OnPropertyChanged(nameof(AccentBrush)); }

        Codex.UpdateFrom(item.Title, item.IsValid, hasCodexConfig, item.Codex, pillTheme);
        Antigravity.UpdateFrom(item.Title, item.IsValid, hasAntigravityConfig, item.Antigravity, pillTheme);
        Dsh.UpdateFrom(item.Title, item.IsValid, hasDshConfig, item.Dsh, pillTheme);
        CardWidth = cardWidth;
    }

    public double CardWidth
    {
        get => _cardWidth;
        set
        {
            if (Math.Abs(_cardWidth - value) < 0.5) return;
            _cardWidth = value;
            OnPropertyChanged();
        }
    }

    public SkillHarnessChipViewModel GetChip(SkillHarnessKind harness) => harness switch
    {
        SkillHarnessKind.Codex => Codex,
        SkillHarnessKind.Antigravity => Antigravity,
        SkillHarnessKind.Dsh => Dsh,
        _ => Codex,
    };

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class SkillResourceItemViewModel
{
    public SkillResourceItemViewModel(SkillResourceRow row)
    {
        Row = row;
    }

    public SkillResourceRow Row { get; }
    public string RelativePath => Row.RelativePath;
    public string DisplayName => Row.DisplayName;
    public string Glyph => Row.Glyph;
    public string SizeText => Row.SizeText;
    public bool IsSelectable => Row.IsSelectable;
    public bool IsDirectory => Row.IsDirectory;
    public SkillFileEntry Entry => Row.Entry;
    public Thickness IndentMargin => new(Row.Depth * 14, 0, 0, 0);
    public Visibility SizeVisibility => string.IsNullOrEmpty(Row.SizeText) ? Visibility.Collapsed : Visibility.Visible;
    public double RowOpacity => Row.IsSelectable ? 1.0 : 0.72;
    public FontWeight RowFontWeight => Row.IsManifest || Row.IsDirectory ? FontWeights.SemiBold : FontWeights.Normal;
}
