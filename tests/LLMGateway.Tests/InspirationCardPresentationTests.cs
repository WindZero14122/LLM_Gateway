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
}
