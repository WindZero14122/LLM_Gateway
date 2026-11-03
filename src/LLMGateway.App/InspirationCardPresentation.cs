namespace LLMGateway.App;

public static class InspirationCardPresentation
{
    public static bool ShouldShowActiveReviewingButton(bool isReviewing) => isReviewing;

    public static bool ShouldShowInactiveReviewingButton(bool isReviewing) => !isReviewing;
}
