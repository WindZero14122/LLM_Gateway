using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ProjectFileVisualsTests
{
    [Theory]
    [InlineData("README.md", ProjectFileCategory.Markdown)]
    [InlineData("CHANGELOG.MD", ProjectFileCategory.Markdown)]
    [InlineData("notes.markdown", ProjectFileCategory.Markdown)]
    [InlineData("output.log", ProjectFileCategory.PlainText)]
    [InlineData("readme.txt", ProjectFileCategory.PlainText)]
    [InlineData("Program.cs", ProjectFileCategory.Code)]
    [InlineData("index.tsx", ProjectFileCategory.Code)]
    [InlineData("main.py", ProjectFileCategory.Code)]
    [InlineData("appsettings.json", ProjectFileCategory.Config)]
    [InlineData("Directory.Build.props", ProjectFileCategory.Config)]
    [InlineData(".gitignore", ProjectFileCategory.Config)]
    [InlineData("build.ps1", ProjectFileCategory.Script)]
    [InlineData("run.sh", ProjectFileCategory.Script)]
    [InlineData("deploy.bat", ProjectFileCategory.Script)]
    [InlineData("logo.png", ProjectFileCategory.Image)]
    [InlineData("photo.JPEG", ProjectFileCategory.Image)]
    [InlineData("spec.pdf", ProjectFileCategory.Pdf)]
    [InlineData("report.docx", ProjectFileCategory.Document)]
    [InlineData("budget.xlsx", ProjectFileCategory.Spreadsheet)]
    [InlineData("data.csv", ProjectFileCategory.Spreadsheet)]
    [InlineData("deck.pptx", ProjectFileCategory.Presentation)]
    [InlineData("bundle.tar.gz", ProjectFileCategory.Archive)]
    [InlineData("release.zip", ProjectFileCategory.Archive)]
    [InlineData("Inter-Regular.ttf", ProjectFileCategory.Font)]
    [InlineData("setup.exe", ProjectFileCategory.Binary)]
    [InlineData("core.dll", ProjectFileCategory.Binary)]
    public void Extension_classification_matches_expected_category(string name, ProjectFileCategory expected) =>
        Assert.Equal(expected, ProjectFileVisuals.ClassifyByName(name));

    [Theory]
    [InlineData("LICENSE")]
    [InlineData("Makefile")]
    [InlineData("unknown.weirdext")]
    [InlineData("archive.")]
    public void Unknown_or_extensionless_names_fall_back_to_unknown(string name) =>
        Assert.Equal(ProjectFileCategory.Unknown, ProjectFileVisuals.ClassifyByName(name));

    [Theory]
    [InlineData(ProjectFileEntryKind.Directory, ProjectFileCategory.Directory)]
    [InlineData(ProjectFileEntryKind.Link, ProjectFileCategory.Link)]
    [InlineData(ProjectFileEntryKind.Unavailable, ProjectFileCategory.Unavailable)]
    [InlineData(ProjectFileEntryKind.LoadMore, ProjectFileCategory.LoadMore)]
    public void Entry_kind_wins_over_extension(ProjectFileEntryKind kind, ProjectFileCategory expected)
    {
        // A directory literally named "folder.md" must not be classified as Markdown.
        var entry = new ProjectFileEntry("folder.md", "folder.md", kind, null, null, null);
        Assert.Equal(expected, ProjectFileVisuals.Classify(entry));
    }

    [Fact]
    public void File_kind_entry_is_classified_by_extension()
    {
        var entry = new ProjectFileEntry("src/app.cs", "app.cs", ProjectFileEntryKind.File, 10, null, null);
        Assert.Equal(ProjectFileCategory.Code, ProjectFileVisuals.Classify(entry));
    }

    [Fact]
    public void Every_category_has_a_distinct_glyph()
    {
        var glyphs = ProjectFileVisuals.Visuals
            .Select(visual => (visual.Category, visual.Glyph))
            .ToArray();

        Assert.Equal(glyphs.Length, glyphs.Select(g => g.Glyph).Distinct(StringComparer.Ordinal).Count());
        foreach (var category in Enum.GetValues<ProjectFileCategory>())
        {
            Assert.Contains(glyphs, g => g.Category == category);
            Assert.False(string.IsNullOrEmpty(ProjectFileVisuals.ResolveGlyph(category)));
            if (category != ProjectFileCategory.Unknown)
                Assert.NotEqual(ProjectFileVisuals.UnknownGlyph, ProjectFileVisuals.ResolveGlyph(category));
        }
    }

    [Fact]
    public void Glyphs_avoid_the_duplicate_pair_observed_in_the_symbol_fonts()
    {
        // U+E7C3 and U+E8A5 render identically in both Segoe Fluent Icons and
        // Segoe MDL2 Assets, so Markdown must not reuse them.
        Assert.Equal("\uE8A1", ProjectFileVisuals.MarkdownGlyph);
        Assert.Equal("\uE8A5", ProjectFileVisuals.PlainTextGlyph);
        Assert.NotEqual(ProjectFileVisuals.MarkdownGlyph, ProjectFileVisuals.PlainTextGlyph);
    }

    [Fact]
    public void Accessible_name_appends_category_and_keeps_status_when_present()
    {
        var code = new ProjectFileEntry("app.cs", "app.cs", ProjectFileEntryKind.File, 1, null, null);
        Assert.Equal("app.cs，源代码", ProjectFileVisuals.ResolveAccessibleName(code));

        var broken = new ProjectFileEntry("gone.txt", "gone.txt", ProjectFileEntryKind.Unavailable, null, null, "条目不可访问");
        Assert.Equal("gone.txt，条目不可访问", ProjectFileVisuals.ResolveAccessibleName(broken));
    }

    [Fact]
    public void Load_more_accessible_name_stays_plain()
    {
        var entry = new ProjectFileEntry("src", "显示更多（还有 5 项）", ProjectFileEntryKind.LoadMore, null, null, null);
        Assert.Equal(entry.Name, ProjectFileVisuals.ResolveAccessibleName(entry));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1_048_576, "1 MB")]
    public void File_size_formatting_is_stable(long bytes, string expected) =>
        Assert.Equal(expected, ProjectFileVisuals.FormatFileSize(bytes));

    [Fact]
    public void Negative_size_is_reported_as_unknown() =>
        Assert.Equal("未知", ProjectFileVisuals.FormatFileSize(-1));

    [Fact]
    public void Icon_category_is_independent_from_external_open_permission()
    {
        // .ps1 is previewable text but blocked from the shell; the tree must still
        // show the script glyph while the menu disables "open".
        var entry = new ProjectFileEntry("build.ps1", "build.ps1", ProjectFileEntryKind.File, 1, null, null);
        Assert.Equal(ProjectFileCategory.Script, ProjectFileVisuals.Classify(entry));
        Assert.False(ProjectFileAccessPolicy.CanOpenExternally(entry.Name));
    }
}
