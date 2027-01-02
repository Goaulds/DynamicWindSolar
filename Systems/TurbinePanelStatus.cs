namespace DynamicWindSolar.Systems
{
    internal static class TurbinePanelStatus
    {
        // Compare both output losses as fractions of rated wind output.
        internal static bool HasDominantWindShadow(float relativeShadowLoss, float shadowOutputLoss, float freeWindFraction) =>
            relativeShadowLoss >= 0.1f && shadowOutputLoss > 1f - freeWindFraction;
    }
}
