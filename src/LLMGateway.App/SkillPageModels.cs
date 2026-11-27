using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace LLMGateway.App;

public sealed record SkillBadgeVisuals(Brush Background, Brush Foreground, Brush Accent);

public sealed class SkillCardViewModel : INotifyPropertyChanged
{
    private bool _isCodexEnabled;
    private bool _isToggleBusy;
    private double _cardWidth = 320;

    public SkillCardViewModel(
        SkillListItem item,
        bool hasCodexConfig,
        string descriptionFallback,
        SkillBadgeVisuals visuals,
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
        CanToggleCodex = item.IsValid && hasCodexConfig &&
            item.CodexStatus is Core.CodexSkillEnablementStatus.Enabled
                or Core.CodexSkillEnablementStatus.Disabled
                or Core.CodexSkillEnablementStatus.Unconfigured;
        BadgeBackground = visuals.Background;
        BadgeForeground = visuals.Foreground;
        AccentBrush = visuals.Accent;
        _isCodexEnabled = item.CodexEnabled == true;
        _cardWidth = cardWidth;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SkillListItem Item { get; }
    public SkillStatusKind StatusKind { get; }
    public string Title => Item.Title;
    public string DirectoryName => Item.DirectoryName;
    public string DescriptionText { get; }
    public string StatusBadgeText { get; }
    public string StatusGlyph { get; }
    public string VersionText { get; }
    public bool HasVersion { get; }
    public bool CanToggleCodex { get; }
    public Brush BadgeBackground { get; }
    public Brush BadgeForeground { get; }
    public Brush AccentBrush { get; }

    public Visibility VersionVisibility => HasVersion ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MismatchVisibility => Item.IsValid && !Item.DirectoryNameMatches ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVisibility => CanToggleCodex ? Visibility.Visible : Visibility.Collapsed;
    public bool IsToggleInteractive => CanToggleCodex && !_isToggleBusy;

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

    public bool IsCodexEnabled
    {
        get => _isCodexEnabled;
        set
        {
            if (_isCodexEnabled == value) return;
            _isCodexEnabled = value;
            OnPropertyChanged();
        }
    }

    public bool IsToggleBusy
    {
        get => _isToggleBusy;
        set
        {
            if (_isToggleBusy == value) return;
            _isToggleBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsToggleInteractive));
        }
    }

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
