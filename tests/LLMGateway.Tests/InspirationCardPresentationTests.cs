using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class InspirationCardPresentationTests
{
    [Fact]
    public void Review_rim_cannot_size_list_rows_or_intercept_attachment_and_selection_taps()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "LLMGateway.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var page = XDocument.Load(Path.Combine(root.FullName, "src", "LLMGateway.App", "InspirationPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var rim = page.Descendants().Single(element => element.Attribute(x + "Name")?.Value == "ReviewStatusGlow");

        // A square Image directly in the Grid forces virtualized rows to grow to the card width.
        Assert.Equal("Canvas", rim.Parent?.Name.LocalName);
        Assert.Equal("False", rim.Parent?.Attribute("IsHitTestVisible")?.Value);
        Assert.Equal("ReviewGlowHost_SizeChanged", rim.Parent?.Attribute("SizeChanged")?.Value);
        Assert.Equal("Collapsed", rim.Attribute("Visibility")?.Value);
        Assert.Equal("11", rim.Attribute("NineGrid")?.Value);
        Assert.Equal("{x:Bind CardGlowSource, Mode=OneWay}", rim.Attribute("Source")?.Value);
    }

    [Theory]
    [InlineData(62, 185, 88)]
    [InlineData(237, 184, 32)]
    [InlineData(58, 132, 255)]
    public void Status_rim_is_soft_premultiplied_and_leaves_the_card_center_clear(int red, int green, int blue)
    {
        var pixels = InspirationCardPresentation.CreateStatusRim((byte)red, (byte)green, (byte)blue);
        const int size = InspirationCardPresentation.RimSize;
        const int middle = size / 2;
        int Alpha(int x, int y) => pixels[(y * size + x) * 4 + 3];

        Assert.Equal(0, Alpha(0, 0));
        Assert.InRange(Alpha(middle, 1), 65, 100);
        Assert.InRange(Alpha(middle, 0), 1, Alpha(middle, 1) - 1);
        for (var d = 2; d <= 7; d++)
            Assert.True(Alpha(middle, d) < Alpha(middle, d - 1));
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var a = Alpha(x, y);
            Assert.Equal(a, Alpha(size - x - 1, y));
            Assert.Equal(a, Alpha(y, x));
            if (x >= 8 && y >= 8 && x < size - 8 && y < size - 8) Assert.Equal(0, a);
            var i = (y * size + x) * 4;
            Assert.InRange(Math.Abs(pixels[i] - blue * a / 255.0), 0, 0.5);
            Assert.InRange(Math.Abs(pixels[i + 1] - green * a / 255.0), 0, 0.5);
            Assert.InRange(Math.Abs(pixels[i + 2] - red * a / 255.0), 0, 0.5);
        }
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public void Reviewing_button_visibility_rules_toggle_accurately(
        bool isReviewing,
        bool expectedActive,
        bool expectedInactive)
    {
        Assert.Equal(expectedActive, InspirationCardPresentation.ShouldShowActiveReviewingButton(isReviewing));
        Assert.Equal(expectedInactive, InspirationCardPresentation.ShouldShowInactiveReviewingButton(isReviewing));
    }

    [Theory]
    [InlineData("AttachmentPreviewGrid", null, false, true)]
    [InlineData(null, "AttachmentPreview", false, true)]
    [InlineData("Other", "AttachmentPreview", false, true)]
    [InlineData("Other", null, true, true)]
    [InlineData(null, null, true, true)]
    [InlineData(null, null, false, false)]
    [InlineData("Other", "RandomTag", false, false)]
    public void Attachment_preview_target_detection_matches_expected_sources(
        string? elementName,
        object? tag,
        bool isAttachedController,
        bool expectedResult)
    {
        Assert.Equal(
            expectedResult,
            InspirationCardPresentation.IsAttachmentPreviewTarget(elementName, tag, isAttachedController));
    }
}