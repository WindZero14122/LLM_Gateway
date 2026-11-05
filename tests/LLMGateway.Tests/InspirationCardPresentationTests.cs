using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class InspirationCardPresentationTests
{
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