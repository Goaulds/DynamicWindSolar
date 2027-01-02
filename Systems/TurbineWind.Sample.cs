using System;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal readonly struct TurbineWind
    {
        private const float BoostStart = 0.002f, BoostEnd = 0.46f;
        internal readonly float Ambient;
        internal readonly float Deficit;
        internal readonly float Gust;
        internal readonly float Difference;
        internal readonly bool Boost;
        internal readonly bool G45;

        internal TurbineWind(float ambient, float deficit, float gust, float difference, bool boost = false, bool g45 = false)
        {
            Ambient = ambient;
            Deficit = deficit;
            Gust = gust;
            Difference = difference;
            Boost = boost;
            G45 = g45;
        }

        internal float StormWind => Ambient * (1f - Deficit);
        internal bool Neutral => Deficit == 0f && Gust == 0f && Difference == 1f;
        internal float Fraction(float rated)
        {
            float fraction = FractionAt(StormWind, rated, Gust, Difference, Boost);
            return G45 && Deficit > 0f && math.isfinite(fraction)
                ? math.max(fraction, 0.55f * UnshadedFraction(rated)) : fraction;
        }

        internal TurbineWind WithoutBoost() => Boost ? new TurbineWind(Ambient, Deficit, Gust, Difference, g45: G45) : this;

        internal static float FractionAt(float wind, float rated, float gust, float difference, bool boost = false)
        {
            float fraction = TurbineSystem.WindFraction(wind * (1f + gust), rated);
            if (!math.isfinite(fraction))
                return float.NaN;
            fraction = math.min(1f, fraction * difference);
            return boost ? WeakWindBoost(fraction) : fraction;
        }

        internal static float WeakWindBoost(float fraction) =>
            fraction + 0.12f * math.smoothstep(BoostStart, 0.014f, fraction) *
                (1f - math.smoothstep(0.12f, BoostEnd, fraction));

        internal float OutputFactor(float rated)
        {
            float baseline = TurbineSystem.WindFraction(Ambient, rated);
            float adjusted = Fraction(rated);
            if (!(baseline > 0f) || !math.isfinite(adjusted))
                return 1f;
            float factor = adjusted / baseline;
            return !Boost || math.isfinite(factor) ? factor : 1f;
        }

        internal bool Lifted(float rated)
        {
            if (!Boost)
                return false;
            float raw = FractionAt(StormWind, rated, Gust, Difference);
            return raw > BoostStart && raw < BoostEnd;
        }

        internal float ShadowLoss(float rated)
        {
            float unshaded = UnshadedFraction(rated);
            return unshaded > 0f ? math.saturate(1f - Fraction(rated) / unshaded) : 0f;
        }

        internal static float ShadowImpact(double unshaded, double shaded)
        {
            if (unshaded == 0 && shaded == 0)
                return 0f;
            return unshaded > 0 ? (float)((unshaded - shaded) / unshaded) : float.NaN;
        }

        internal float UnshadedFraction(float rated) => FractionAt(Ambient, rated, Gust, Difference, Boost);

        internal static bool Enabled(Settings settings) => settings != null &&
            (settings.SmallTurbineDifferences || settings.LocalGusts || settings.WindShadow);

        internal static float SmallDifference(float3 position)
        {
            if (!math.all(math.isfinite(position)))
                return 1f;
            uint hash = math.hash((int3)math.round(position));
            unchecked
            {
                hash = (hash ^ (hash >> 16)) * 0x7feb352du;
                hash = (hash ^ (hash >> 15)) * 0x846ca68bu;
                hash ^= hash >> 16;
            }
            return 0.98f + (hash >> 8) * (0.04f / 16777215f);
        }

        // A bounded sum of spatial waves. Each has zero mean and a slow phase drift in the moving air.
        internal static float LocalGust(float2 position, double2 drift, uint frame)
        {
            double2 point = (double2)position - drift;
            double minutes = frame * (1440.0 / WeatherModel.FramesPerDay);
            float gust = 0.04f * Wave(point, new float2(0.012f, 0.009f), minutes, 29, 0.3f) +
                0.025f * Wave(point, new float2(-0.006f, 0.017f), minutes, 37, 2.1f) +
                0.015f * Wave(point, new float2(0.010f, -0.005f), minutes, 43, 4.7f);
            return math.clamp(0.5f * gust, -0.04f, 0.04f);
        }

        private static float Wave(double2 point, float2 frequency, double minutes, int period, float phase) =>
            math.sin((float)((math.dot(point, (double2)frequency) + minutes % period / period * (2 * Math.PI) + phase) %
                (2 * Math.PI)));
    }

}
