using System.Globalization;

namespace LLMGateway.App;

internal enum UiFontSelectionKind
{
    SystemDefault = 0,
    BundledMiSans = 1,
    InstalledFamily = 2
}

internal readonly record struct UiFontSelection : IEquatable<UiFontSelection>
{
    public UiFontSelectionKind Kind { get; }
    public string? FamilyName { get; }

    public UiFontSelection(UiFontSelectionKind kind, string? familyName = null)
    {
        Kind = kind;
        FamilyName = kind == UiFontSelectionKind.InstalledFamily && !string.IsNullOrWhiteSpace(familyName)
            ? familyName.Trim()
            : null;
    }

    public static UiFontSelection SystemDefault { get; } = new(UiFontSelectionKind.SystemDefault);
    public static UiFontSelection BundledMiSans { get; } = new(UiFontSelectionKind.BundledMiSans);

    public static UiFontSelection Installed(string familyName)
    {
        var trimmed = familyName?.Trim();
        return UiTypographyPolicy.IsValidInstalledFontFamilyName(trimmed)
            ? new(UiFontSelectionKind.InstalledFamily, trimmed)
            : SystemDefault;
    }

    public bool Equals(UiFontSelection other)
    {
        if (Kind != other.Kind)
            return false;

        return Kind != UiFontSelectionKind.InstalledFamily ||
               string.Equals(FamilyName, other.FamilyName, StringComparison.OrdinalIgnoreCase);
    }

    public override int GetHashCode()
    {
        if (Kind != UiFontSelectionKind.InstalledFamily)
            return (int)Kind;

        return HashCode.Combine(
            Kind,
            FamilyName is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(FamilyName));
    }
}

internal readonly record struct UiTypographyPreference(
    UiFontSelection Font,
    int BaseFontSize)
{
    public static UiTypographyPreference Default { get; } =
        new(UiFontSelection.SystemDefault, UiTypographyPolicy.DefaultBaseFontSize);

    public bool IsDefault =>
        Font.Kind == UiFontSelectionKind.SystemDefault &&
        BaseFontSize == UiTypographyPolicy.DefaultBaseFontSize;
}

internal sealed record InstalledWindowsFontFamily(
    string CanonicalName,
    string DisplayName);

internal readonly record struct UiTypographyScale(
    double Caption,
    double Body,
    double BodyStrong,
    double BodyLarge,
    double Subtitle,
    double Title,
    double Subheader,
    double TitleLarge,
    double Header,
    double Display);

internal static class UiTypographyPolicy
{
    internal const string FontFamilySettingKey = "ui.font.family";
    internal const string FontSizeSettingKey = "ui.font.size";

    internal static readonly IReadOnlyList<string> AllSettingKeys =
    [
        FontFamilySettingKey,
        FontSizeSettingKey
    ];

    internal const string BundledMiSansFontSource = "ms-appx:///Assets/Fonts/MiSansVF.ttf#MiSans VF";
    private const string LegacyBundledMiSansFontSource = "ms-appx:///Assets/Fonts/MiSansVF.ttf#MiSans";

    internal const string SystemDefaultToken = "system";
    internal const string BundledMiSansToken = "bundled:misans";
    internal const string InstalledFamilyPrefix = "installed:";

    internal const int DefaultBaseFontSize = 14;
    internal const int MinBaseFontSize = 12;
    internal const int MaxBaseFontSize = 20;
    internal const int MaxFontFamilyNameLength = 128;

    internal const string SectionHeader = "字体与字号";
    internal const string SectionSubtitle = "自定义本应用的界面字体与基础字号，不会修改 Windows 系统设置；等宽代码字体与图标保持不变。";
    internal const string FontSelectorHeader = "界面字体";
    internal const string SystemFontOptionLabel = "系统默认";
    internal const string MiSansFontOptionLabel = "内置 MiSans";
    internal const string InstalledFontOptionLabel = "已安装的 Windows 字体";
    internal const string InstalledFontPlaceholder = "选择已安装的字体";
    internal const string InstalledFontsLoadingText = "正在读取 Windows 已安装字体…";
    internal const string InstalledFontsEmptyText = "未读取到可用的已安装字体，请稍后重试。";
    internal const string InstalledFontMissingNotice = "当前设备未找到已保存的字体“{0}”，预览与重启后将回退到系统字体，原设置不会被自动覆盖。";
    internal const string BaseFontSizeLabel = "基础字号";
    internal const string HierarchyHint = "字号范围 12–20 px（默认 14 px），各级标题按固定阶梯同步缩放，并继续叠加 Windows 系统文本缩放。";
    internal const string PreviewHeader = "实时预览";
    internal const string RestoreDefaultsLabel = "恢复默认";
    internal const string RestartRequiredNotice = "字体与字号设置已保存，重启 LLM Gateway 后应用于界面。";
    internal const string LoadFailedNotice = "未能读取字体与字号设置，当前使用系统默认与 14 px。";
    internal const string SaveFailedNotice = "未能保存字体与字号设置，已恢复原状态，请重试。";
    internal const string MiSansAttributionText = "内置字体声明：MiSans 字体由小米（Xiaomi）设计提供，内置随本应用分发（仅用于本应用界面，不会安装到 Windows 系统）。";

    private static readonly HashSet<string> ExcludedSymbolFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Segoe MDL2 Assets",
        "Segoe Fluent Icons",
        "Segoe UI Symbol",
        "Segoe UI Emoji",
        "HoloLens MDL2 Assets",
        "Fabric MDL2 Assets",
        "Webdings",
        "Wingdings",
        "Wingdings 2",
        "Wingdings 3",
        "Symbol",
        "Marlett"
    };

    internal static UiFontSelection ParseFontSelection(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return UiFontSelection.SystemDefault;

        var trimmed = stored.Trim();
        if (string.Equals(trimmed, SystemDefaultToken, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "default", StringComparison.OrdinalIgnoreCase))
        {
            return UiFontSelection.SystemDefault;
        }

        if (string.Equals(trimmed, BundledMiSansToken, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, BundledMiSansFontSource, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, LegacyBundledMiSansFontSource, StringComparison.OrdinalIgnoreCase))
        {
            return UiFontSelection.BundledMiSans;
        }

        if (trimmed.StartsWith(InstalledFamilyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = trimmed[InstalledFamilyPrefix.Length..].Trim();
            return IsValidInstalledFontFamilyName(candidate)
                ? new UiFontSelection(UiFontSelectionKind.InstalledFamily, candidate)
                : UiFontSelection.SystemDefault;
        }

        return IsValidInstalledFontFamilyName(trimmed)
            ? new UiFontSelection(UiFontSelectionKind.InstalledFamily, trimmed)
            : UiFontSelection.SystemDefault;
    }

    internal static string SerializeFontSelection(UiFontSelection selection) => selection.Kind switch
    {
        UiFontSelectionKind.BundledMiSans => BundledMiSansToken,
        UiFontSelectionKind.InstalledFamily when IsValidInstalledFontFamilyName(selection.FamilyName)
            => InstalledFamilyPrefix + selection.FamilyName!.Trim(),
        _ => SystemDefaultToken
    };

    internal static bool IsValidInstalledFontFamilyName(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
            return false;

        var trimmed = familyName.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxFontFamilyNameLength || trimmed[0] == '@')
            return false;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch is '#' or ',' or ';' or '/' or '\\' or ':')
                return false;
        }

        return true;
    }

    internal static int ClampBaseFontSize(int size)
        => Math.Clamp(size, MinBaseFontSize, MaxBaseFontSize);

    internal static int ParseBaseFontSize(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return DefaultBaseFontSize;

        var trimmed = stored.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
            return ClampBaseFontSize(intValue);

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) &&
            double.IsFinite(doubleValue))
        {
            var bounded = Math.Clamp(doubleValue, MinBaseFontSize, MaxBaseFontSize);
            return (int)Math.Round(bounded, MidpointRounding.AwayFromZero);
        }

        return DefaultBaseFontSize;
    }

    internal static string SerializeBaseFontSize(int size)
        => ClampBaseFontSize(size).ToString(CultureInfo.InvariantCulture);

    internal static string? ResolveFontFamilySource(UiFontSelection selection) => selection.Kind switch
    {
        UiFontSelectionKind.BundledMiSans => BundledMiSansFontSource,
        UiFontSelectionKind.InstalledFamily when IsValidInstalledFontFamilyName(selection.FamilyName)
            => selection.FamilyName!.Trim(),
        _ => null
    };

    internal static UiTypographyScale ComputeScale(int baseFontSize)
    {
        double s = ClampBaseFontSize(baseFontSize);
        return new UiTypographyScale(
            Caption: s - 2,
            Body: s,
            BodyStrong: s,
            BodyLarge: s + 4,
            Subtitle: s + 6,
            Title: s + 14,
            Subheader: s + 20,
            TitleLarge: s + 26,
            Header: s + 32,
            Display: s + 54);
    }

    internal static bool IsExcludedSymbolOrIconFamily(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
            return true;

        var trimmed = familyName.Trim();
        return ExcludedSymbolFamilies.Contains(trimmed) ||
               trimmed.Contains("MDL2 Assets", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("Fluent Icons", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasPendingRestartChange(UiTypographyPreference current, UiTypographyPreference startupApplied)
        => current != startupApplied;

    internal static string FormatBaseFontSizeText(int size)
    {
        var clamped = ClampBaseFontSize(size);
        return clamped == DefaultBaseFontSize
            ? $"{clamped} px（默认）"
            : $"{clamped} px";
    }

    internal static string GetFontDisplayName(UiFontSelection selection) => selection.Kind switch
    {
        UiFontSelectionKind.BundledMiSans => MiSansFontOptionLabel,
        UiFontSelectionKind.InstalledFamily when !string.IsNullOrWhiteSpace(selection.FamilyName)
            => selection.FamilyName!,
        _ => SystemFontOptionLabel
    };

    internal static string FormatPreviewBadge(UiTypographyPreference preference)
        => $"{GetFontDisplayName(preference.Font)} · {ClampBaseFontSize(preference.BaseFontSize)} px";

    internal static string FormatMissingInstalledFontNotice(string familyName)
        => string.Format(CultureInfo.CurrentCulture, InstalledFontMissingNotice, familyName);
}
