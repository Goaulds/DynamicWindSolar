using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal readonly struct SolarLight
    {
        internal const float MaxTrackingFactor = 4f;
        internal const float TurbineGain = 1.25f;

        internal readonly float Sine, Intensity;
        internal readonly (float Plant, float Turbine) K;
        private readonly bool m_FixedDaylight;

        internal SolarLight(float sine, float intensity, (float, float)? k = null, bool fixedDaylight = false)
        {
            Sine = sine;
            Intensity = intensity;
            K = k ?? (float.NaN, float.NaN);
            m_FixedDaylight = fixedDaylight;
        }

        internal float Fixed => Sine * Intensity;

        internal float Tracked(bool turbine = false)
        {
            if (m_FixedDaylight)
                return turbine ? math.saturate(Fixed * TurbineGain) : Fixed;
            float k = turbine ? K.Turbine : K.Plant;
            float fixedSun = Fixed;
            return fixedSun > 0f && math.isfinite(k)
                ? TrackingLight(fixedSun, TrackingCap(fixedSun), k * Intensity, turbine) : fixedSun;
        }

        internal static float TrackingCap(float fixedSun) => math.min(1f, fixedSun * MaxTrackingFactor);
        internal static float TrackingLight(float fixedSun, float cap, float scaledIntensity, bool turbine)
        {
            float tracked = math.min(cap, scaledIntensity);
            return turbine ? math.max(fixedSun, tracked) : tracked;
        }

        internal double ClearOutput(long rated, float trackedShare, bool turbine) =>
            rated * (double)math.saturate(Combined(trackedShare, turbine));

        internal float Combined(float share, bool turbine) =>
            share > 0f ? math.lerp(Fixed, Tracked(turbine), share) : Fixed;
    }
}
