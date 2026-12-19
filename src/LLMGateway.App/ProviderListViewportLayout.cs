namespace LLMGateway.App;

internal static class ProviderListViewportLayout
{
    private const double MaximumContentWidth = 1120;

    internal static double ResolveContentInset(double viewportWidth, double responsiveInset)
    {
        // Match the smaller of (viewport minus the old outer margins) and the old
        // maximum width. Both sides remain centered in the current content pane.
        return Math.Max(responsiveInset, (viewportWidth - MaximumContentWidth) / 2);
    }
}
