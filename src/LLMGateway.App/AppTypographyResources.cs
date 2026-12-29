using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace LLMGateway.App;

/// <summary>Applies app-only startup typography overrides without altering system text scaling or icons.</summary>
internal static class AppTypographyResources
{
    private static readonly string[] ThemeDictionaryKeys = ["Light", "Dark", "HighContrast"];

    private static readonly string[] AppFontFamilyKeys =
    [
        "ContentControlThemeFontFamily",
        "PivotHeaderItemFontFamily",
        "PivotTitleFontFamily",
        "KeyTipFontFamily",
        "MTCMediaFontFamily"
    ];

    internal static UiTypographySettings InitializeStartup(
        ResourceDictionary resources,
        Func<IReadOnlyList<string>, Task<IReadOnlyDictionary<string, string?>>> readSettings,
        Func<IReadOnlyDictionary<string, string>, Task> writeSettings,
        Action<Exception>? reportError = null)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(readSettings);
        ArgumentNullException.ThrowIfNull(writeSettings);

        var settings = new UiTypographySettings(readSettings, writeSettings, reportError);
        try
        {
            var values = Task.Run(() => readSettings(UiTypographyPolicy.AllSettingKeys))
                .GetAwaiter()
                .GetResult();
            settings.ApplyStartupSnapshot(values);
        }
        catch (Exception exception)
        {
            settings.MarkStartupLoadFailed(exception);
        }

        ApplyStartupOverrides(resources, settings.StartupApplied);
        return settings;
    }

    internal static void ApplyStartupOverrides(ResourceDictionary resources, UiTypographyPreference preference)
    {
        ArgumentNullException.ThrowIfNull(resources);
        if (preference.IsDefault)
            return;

        var fontSource = UiTypographyPolicy.ResolveFontFamilySource(preference.Font);
        var customFont = fontSource is null ? null : new FontFamily(fontSource);
        var effectiveFont = customFont ?? new FontFamily("XamlAutoFontFamily");
        var hasCustomSize = preference.BaseFontSize != UiTypographyPolicy.DefaultBaseFontSize;
        var scale = UiTypographyPolicy.ComputeScale(preference.BaseFontSize);

        ApplyThemeScalarOverrides(resources, customFont, hasCustomSize, scale);
        foreach (var themeKey in ThemeDictionaryKeys)
        {
            var dict = GetOrCreateThemeDictionary(resources, themeKey);
            ApplyThemeScalarOverrides(dict, customFont, hasCustomSize, scale);
        }

        if (hasCustomSize)
        {
            resources["CaptionTextBlockFontSize"] = scale.Caption;
            resources["BodyTextBlockFontSize"] = scale.Body;
            resources["BodyStrongTextBlockFontSize"] = scale.BodyStrong;
            resources["BodyLargeTextBlockFontSize"] = scale.BodyLarge;
            resources["SubtitleTextBlockFontSize"] = scale.Subtitle;
            resources["TitleTextBlockFontSize"] = scale.Title;
            resources["TitleLargeTextBlockFontSize"] = scale.TitleLarge;
            resources["DisplayTextBlockFontSize"] = scale.Display;
        }

        ApplyStandardTypographyStyles(resources, effectiveFont, scale);
        ExtendExistingStyle(resources, "GatewayPageTitleStyle", customFont, hasCustomSize ? scale.Title : null);
        ExtendExistingStyle(resources, "GatewayContentDialogStyle", customFont, hasCustomSize ? scale.Body : null);
    }

    internal static void ApplyToWindowRoot(
        UiTypographyPreference preference,
        Control? titleBar,
        params Control?[] contentRoots)
    {
        if (preference.IsDefault)
            return;

        var fontSource = UiTypographyPolicy.ResolveFontFamilySource(preference.Font);
        var customFont = fontSource is null ? null : new FontFamily(fontSource);
        var hasCustomSize = preference.BaseFontSize != UiTypographyPolicy.DefaultBaseFontSize;
        var bodySize = UiTypographyPolicy.ComputeScale(preference.BaseFontSize).Body;

        if (titleBar is not null && customFont is not null)
            titleBar.FontFamily = customFont;

        foreach (var root in contentRoots)
        {
            if (root is null)
                continue;

            if (customFont is not null)
                root.FontFamily = customFont;
            if (hasCustomSize)
                root.FontSize = bodySize;
        }
    }

    private static void ApplyThemeScalarOverrides(
        ResourceDictionary target,
        FontFamily? customFont,
        bool hasCustomSize,
        UiTypographyScale scale)
    {
        // Never override SymbolThemeFontFamily or specialized monospace fonts.
        if (customFont is not null)
        {
            foreach (var key in AppFontFamilyKeys)
                target[key] = customFont;
        }

        if (hasCustomSize)
        {
            target["ControlContentThemeFontSize"] = scale.Body;
            target["ContentControlFontSize"] = scale.Body;
            target["PivotTitleFontSize"] = scale.Body;
            target["ToolTipContentThemeFontSize"] = scale.Caption;
            target["KeyTipContentThemeFontSize"] = scale.Caption;
            target["MTCMediaFontSize"] = scale.Caption;
        }
    }

    private static ResourceDictionary GetOrCreateThemeDictionary(ResourceDictionary resources, string themeKey)
    {
        if (resources.ThemeDictionaries.TryGetValue(themeKey, out var existing) &&
            existing is ResourceDictionary dictionary)
        {
            return dictionary;
        }

        var created = new ResourceDictionary();
        resources.ThemeDictionaries[themeKey] = created;
        return created;
    }

    private static void ApplyStandardTypographyStyles(
        ResourceDictionary resources,
        FontFamily font,
        UiTypographyScale scale)
    {
        var baseTextStyle = CreateBaseTextBlockStyle(font, scale.Body);
        resources["BaseTextBlockStyle"] = baseTextStyle;
        resources["BodyTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, weight: FontWeights.Normal);
        resources["BodyStrongTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.BodyStrong);
        resources["CaptionTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.Caption, weight: FontWeights.Normal);
        resources["BodyLargeTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.BodyLarge, weight: FontWeights.Normal, trimSideBearings: true);
        resources["BodyLargeStrongTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.BodyLarge, trimSideBearings: true);
        resources["SubtitleTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.Subtitle, trimSideBearings: true);
        resources["TitleTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.Title, trimSideBearings: true);
        resources["TitleLargeTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.TitleLarge, trimSideBearings: true);
        resources["SubheaderTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.Subheader, weight: FontWeights.Light, trimSideBearings: true);
        resources["HeaderTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.Header, weight: FontWeights.Light, trimSideBearings: true);
        resources["DisplayTextBlockStyle"] = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.Display, trimSideBearings: true);

        var navHeaderStyle = CreateDerivedTextBlockStyle(baseTextStyle, fontSize: scale.BodyStrong, weight: FontWeights.SemiBold, trimSideBearings: true);
        navHeaderStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
        resources["NavigationViewItemHeaderTextStyle"] = navHeaderStyle;

        var navTitleStyle = new Style(typeof(ContentControl));
        navTitleStyle.Setters.Add(new Setter(Control.FontFamilyProperty, font));
        navTitleStyle.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        navTitleStyle.Setters.Add(new Setter(Control.FontSizeProperty, scale.Title));
        resources["NavigationViewTitleHeaderContentControlTextStyle"] = navTitleStyle;

        var baseRichStyle = new Style(typeof(RichTextBlock));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.FontFamilyProperty, font));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.FontWeightProperty, FontWeights.SemiBold));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.FontSizeProperty, scale.Body));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.TextTrimmingProperty, TextTrimming.None));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.TextWrappingProperty, TextWrapping.Wrap));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.LineStackingStrategyProperty, LineStackingStrategy.MaxHeight));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.TextLineBoundsProperty, TextLineBounds.Full));
        baseRichStyle.Setters.Add(new Setter(RichTextBlock.OpticalMarginAlignmentProperty, OpticalMarginAlignment.TrimSideBearings));
        resources["BaseRichTextBlockStyle"] = baseRichStyle;

        var bodyRichStyle = new Style(typeof(RichTextBlock)) { BasedOn = baseRichStyle };
        bodyRichStyle.Setters.Add(new Setter(RichTextBlock.FontWeightProperty, FontWeights.Normal));
        resources["BodyRichTextBlockStyle"] = bodyRichStyle;
    }

    private static Style CreateBaseTextBlockStyle(FontFamily font, double bodySize)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.FontFamilyProperty, font));
        style.Setters.Add(new Setter(TextBlock.FontSizeProperty, bodySize));
        style.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        style.Setters.Add(new Setter(TextBlock.LineStackingStrategyProperty, LineStackingStrategy.MaxHeight));
        style.Setters.Add(new Setter(TextBlock.TextLineBoundsProperty, TextLineBounds.Full));
        return style;
    }

    private static Style CreateDerivedTextBlockStyle(
        Style baseStyle,
        double? fontSize = null,
        FontWeight? weight = null,
        bool trimSideBearings = false)
    {
        var style = new Style(typeof(TextBlock)) { BasedOn = baseStyle };
        if (fontSize is { } size)
            style.Setters.Add(new Setter(TextBlock.FontSizeProperty, size));
        if (weight is { } fontWeight)
            style.Setters.Add(new Setter(TextBlock.FontWeightProperty, fontWeight));
        if (trimSideBearings)
            style.Setters.Add(new Setter(TextBlock.OpticalMarginAlignmentProperty, OpticalMarginAlignment.TrimSideBearings));
        return style;
    }

    private static void ExtendExistingStyle(
        ResourceDictionary resources,
        string key,
        FontFamily? customFont,
        double? fontSize)
    {
        if (customFont is null && fontSize is null)
            return;
        if (!resources.TryGetValue(key, out var raw) || raw is not Style existing)
            return;

        // Extend with BasedOn so existing {ThemeResource} setters remain theme-reactive.
        var extended = new Style(existing.TargetType) { BasedOn = existing };
        if (existing.TargetType == typeof(TextBlock))
        {
            if (customFont is not null)
                extended.Setters.Add(new Setter(TextBlock.FontFamilyProperty, customFont));
            if (fontSize is { } size)
                extended.Setters.Add(new Setter(TextBlock.FontSizeProperty, size));
        }
        else if (typeof(Control).IsAssignableFrom(existing.TargetType))
        {
            if (customFont is not null)
                extended.Setters.Add(new Setter(Control.FontFamilyProperty, customFont));
            if (fontSize is { } size)
                extended.Setters.Add(new Setter(Control.FontSizeProperty, size));
        }

        resources[key] = extended;
    }
}
