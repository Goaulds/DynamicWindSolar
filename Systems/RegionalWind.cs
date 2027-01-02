using Game.Prefabs;

namespace DynamicWindSolar.Systems
{
    internal static class RegionalWind
    {
        private const float HubHeight = 145f;

        // Use the original threshold. Hub height can change the runtime ECS threshold.
        internal static WindPowered ReferenceTurbine(PrefabSystem prefabs) =>
            prefabs.TryGetPrefab(new PrefabID(nameof(BuildingPrefab), "WindTurbine01"), out var prefab) &&
            prefab.TryGet<WindPowered>(out var wind) ? wind : null;

        internal static float RotorWind(float weatherStrength) =>
            WindSystemExtension.ReferenceMapWind * weatherStrength * TurbineSystem.WindHeightMultiplier(HubHeight);

        internal static float PowerFraction(float rotorWind, float ratedWind, float cutOutMultiplier, bool boost = false)
        {
            float fraction = TurbineWind.FractionAt(rotorWind, ratedWind, 0f, 1f, boost);
            return cutOutMultiplier > 0f
                ? fraction * TurbineSystem.StormThrottle(rotorWind, ratedWind * cutOutMultiplier)
                : fraction;
        }
    }
}
