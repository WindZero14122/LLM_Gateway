using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class UiTypographyTests
{
    [Theory]
    [InlineData(null, 14)]
    [InlineData("NaN", 14)]
    [InlineData("11", 12)]
    [InlineData("21", 20)]
    [InlineData("1e100", 20)]
    [InlineData("-1e100", 12)]
    [InlineData("16", 16)]
    public void ReadsBoundedBaseSize(string? value, int expected)
    {
        Assert.Equal(expected, UiTypographyPolicy.ParseBaseFontSize(value));
        var scale = UiTypographyPolicy.ComputeScale(expected);
        Assert.Equal(expected, scale.Body);
        Assert.True(scale.Caption < scale.Body && scale.Title > scale.Body);
    }

    [Theory]
    [InlineData("installed:C:\\Fonts\\other.ttf#Other")]
    [InlineData("installed:Arial, Segoe UI")]
    [InlineData("https://example.test/font.ttf#Other")]
    public void InstalledFontSelectionCannotLoadExternalFilesOrLists(string value)
    {
        Assert.Equal(UiFontSelection.SystemDefault, UiTypographyPolicy.ParseFontSelection(value));
    }

    [Fact]
    public void FontSelectionsRoundTripWithoutCollidingWithInstalledMiSans()
    {
        var builtIn = UiFontSelection.BundledMiSans;
        var installed = UiFontSelection.Installed("MiSans VF");
        Assert.NotEqual(builtIn, installed);
        Assert.Equal(builtIn, UiTypographyPolicy.ParseFontSelection(UiTypographyPolicy.SerializeFontSelection(builtIn)));
        Assert.Equal(installed, UiTypographyPolicy.ParseFontSelection(UiTypographyPolicy.SerializeFontSelection(installed)));
        Assert.EndsWith("/MiSansVF.ttf#MiSans VF", UiTypographyPolicy.ResolveFontFamilySource(builtIn));
    }

    [Fact]
    public async Task SaveReloadAndRestoreDistinguishSavedFromStartupTypography()
    {
        var store = new Dictionary<string, string?>();
        var settings = CreateSettings(store);
        settings.ApplyStartupSnapshot(store);

        Assert.True(await settings.SetFontAsync(UiFontSelection.BundledMiSans));
        Assert.True(await settings.SetBaseTypographyAsync(20, 525));
        Assert.True(settings.RequiresRestartForGlobalEffect);

        var reloaded = CreateSettings(store);
        reloaded.ApplyStartupSnapshot(store);
        Assert.Equal(new UiTypographyPreference(UiFontSelection.BundledMiSans, 20, 550), reloaded.Current);
        Assert.False(reloaded.RequiresRestartForGlobalEffect);

        Assert.True(await reloaded.RestoreDefaultsAsync());
        Assert.Equal(UiTypographyPreference.Default, reloaded.Current);
        Assert.True(reloaded.RequiresRestartForGlobalEffect);
        Assert.Equal("system", store[UiTypographyPolicy.FontFamilySettingKey]);
        Assert.Equal("14", store[UiTypographyPolicy.FontSizeSettingKey]);
        Assert.Equal("400", store[UiTypographyPolicy.FontWeightSettingKey]);
    }

    [Fact]
    public void Missing_weight_uses_regular_and_custom_weight_preserves_the_title_hierarchy()
    {
        Assert.Equal(400, UiTypographyPolicy.ParseBaseFontWeight(null));
        Assert.Equal(500, UiTypographyPolicy.ResolveFontWeight(400, 500));
        Assert.Equal(700, UiTypographyPolicy.ResolveFontWeight(600, 500));
        Assert.Equal(900, UiTypographyPolicy.ResolveFontWeight(800, 600));
    }

    [Fact]
    public async Task FailedSaveRestoresPreviousSelectionAndReportsError()
    {
        var settings = new UiTypographySettings(_ => throw new InvalidOperationException(),
            _ => Task.FromException(new IOException("test fixture")));
        settings.ApplyStartupSnapshot(new Dictionary<string, string?>());

        Assert.False(await settings.SetFontAsync(UiFontSelection.BundledMiSans));
        Assert.Equal(UiTypographyPreference.Default, settings.Current);
        Assert.False(settings.IsSaving);
        Assert.True(settings.IsStatusError);
        Assert.False(settings.RequiresRestartForGlobalEffect);
    }

    private static UiTypographySettings CreateSettings(Dictionary<string, string?> store)
        => new(_ => Task.FromResult<IReadOnlyDictionary<string, string?>>(store), values =>
        {
            foreach (var (key, value) in values)
                store[key] = value;
            return Task.CompletedTask;
        });
}
