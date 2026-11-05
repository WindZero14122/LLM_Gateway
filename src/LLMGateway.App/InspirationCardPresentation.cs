namespace LLMGateway.App;

public static class InspirationCardPresentation
{
    public const string AttachmentPreviewTag = "AttachmentPreview";
    public const string AttachmentPreviewElementName = "AttachmentPreviewGrid";

    public static bool ShouldShowActiveReviewingButton(bool isReviewing) => isReviewing;

    public static bool ShouldShowInactiveReviewingButton(bool isReviewing) => !isReviewing;

    public static bool IsAttachmentPreviewTarget(string? elementName, object? tag, bool isAttachedController)
    {
        if (string.Equals(elementName, AttachmentPreviewElementName, StringComparison.Ordinal))
            return true;

        if (tag is string stringTag && string.Equals(stringTag, AttachmentPreviewTag, StringComparison.Ordinal))
            return true;

        return isAttachedController;
    }
}