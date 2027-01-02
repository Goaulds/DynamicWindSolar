using System.Collections.Generic;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal readonly struct ForecastWindScale
    {
        private const double WeakPowerShare = 0.05, GoodPowerShare = 0.45;

        internal readonly float Weak, Good, Slowing, Stop, End;

        private ForecastWindScale(float weak, float good, float slowing, float stop, float end)
        {
            Weak = weak;
            Good = good;
            Slowing = slowing;
            Stop = stop;
            End = end;
        }

        internal string Zone(float speed, bool fullPower = false)
        {
            if (!math.isfinite(speed) || End <= 0f)
                return "ReadingUnavailable";
            if (Stop > 0f && speed >= Stop)
                return "StoppedByStorm";
            if (Slowing > 0f && speed >= Slowing)
                return "SlowingDown";
            if (fullPower)
                return "FullPower";
            if (speed >= Good)
                return "GoodWind";
            return speed >= Weak ? "LowWind" : "WeakWind";
        }

        // Speeds are in the same hub-height km/h as the current and usual readings.
        internal static ForecastWindScale Measure(Dictionary<(float Rated, float CutOut), long> ratings,
            float current, float usual, bool boost = false)
        {
            long total = 0, protectedRating = 0;
            float highestRated = 0, highestStop = 0;
            double weightedStop = 0, weightedSlowing = 0;
            foreach (var entry in ratings)
            {
                var speed = entry.Key;
                long rating = entry.Value;
                total += rating;
                highestRated = math.max(highestRated, speed.Rated);
                if (speed.CutOut <= 0f)
                    continue;
                protectedRating += rating;
                weightedStop += speed.CutOut * (double)rating;
                weightedSlowing += TurbineSystem.ThrottleStart(speed.CutOut) * (double)rating;
                highestStop = math.max(highestStop, speed.CutOut);
            }
            if (total == 0)
                return default;

            float stop = protectedRating == 0 ? 0f : (float)(weightedStop / protectedRating);
            float slowing = protectedRating == 0 ? 0f : (float)(weightedSlowing / protectedRating);
            float end = math.max(highestRated, highestStop);
            end = math.max(end * 1.12f, math.max(math.isfinite(current) ? current : 0f, math.isfinite(usual) ? usual : 0f));
            end = math.ceil(end / 10f) * 10f;
            float weak = RisingLimit(ratings, total * WeakPowerShare, highestRated, boost);
            double goodPower = total * GoodPowerShare;
            float good = RisingLimit(ratings, goodPower, highestRated, boost);
            if (slowing > 0f)
            {
                good = ProtectedGoodLimit(ratings, goodPower, good, slowing, boost);
                weak = math.min(weak, good);
            }
            return new ForecastWindScale(weak, good, slowing, stop, end);
        }

        private static float RisingLimit(Dictionary<(float Rated, float CutOut), long> ratings, double target, float high, bool boost)
        {
            float low = 0f;
            for (int step = 0; step < 16; step++)
            {
                float speed = (low + high) / 2f;
                if (PowerAt(ratings, speed, protectedOutput: false, boost) < target)
                    low = speed;
                else
                    high = speed;
            }
            return high;
        }

        private static float ProtectedGoodLimit(Dictionary<(float Rated, float CutOut), long> ratings,
            double target, float good, float slowing, bool boost)
        {
            if (good >= slowing)
                return slowing;
            if (PowerAt(ratings, good, protectedOutput: true, boost) >= target)
                return good;

            // Some smaller turbines can already be throttling. Look for the first crossing
            // before the city's slowing limit, since aggregate production need not be monotonic.
            const int steps = 64;
            for (int step = 1; step <= steps; step++)
            {
                float high = math.lerp(good, slowing, step / (float)steps);
                if (PowerAt(ratings, high, protectedOutput: true, boost) < target)
                    continue;
                float low = math.lerp(good, slowing, (step - 1) / (float)steps);
                for (int refinement = 0; refinement < 8; refinement++)
                {
                    float middle = (low + high) / 2f;
                    if (PowerAt(ratings, middle, protectedOutput: true, boost) < target)
                        low = middle;
                    else
                        high = middle;
                }
                return high;
            }
            return slowing;
        }

        private static double PowerAt(Dictionary<(float Rated, float CutOut), long> ratings, float speed, bool protectedOutput, bool boost)
        {
            double power = 0;
            foreach (var entry in ratings)
            {
                var turbine = entry.Key;
                float factor = protectedOutput && turbine.CutOut > 0f ? TurbineSystem.StormThrottle(speed, turbine.CutOut) : 1f;
                power += TurbineWind.FractionAt(speed, turbine.Rated, 0f, 1f, boost) * factor * (double)entry.Value;
            }
            return power;
        }
    }

    internal struct ForecastWindUsual
    {
        private double m_Capacity;
        private double m_Output, m_Wind;
        private bool m_Missing;
        internal double? Output => m_Missing || m_Capacity == 0 ? null : m_Output;
        internal float Speed => Output.HasValue ? (float)(m_Wind / m_Capacity) : float.NaN;

        internal void Add(double capacity, WindSiteClimate? site)
        {
            if (capacity <= 0)
                return;
            if (!math.isfinite(capacity) || site is not WindSiteClimate climate || !math.isfinite(climate.Output))
            {
                m_Missing = true;
                return;
            }
            m_Capacity += capacity;
            m_Output += climate.Output * capacity;
            m_Wind += climate.UsualWind * capacity;
        }
    }
}
