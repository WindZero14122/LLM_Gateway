namespace LLMGateway.App;

public sealed partial class OAuthQuotaReferenceView
{
    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        ApplyCardAppearance(card =>
        {
            MaterialSurface.Apply(card, state, floating: false);
            // The previous brush may predate a light/dark switch while glass was active.
            if (state.EffectiveMaterialStyle == WindowMaterialStyle.Mica)
                card.Background = CardSecondaryBrush();
        });
    }
}
