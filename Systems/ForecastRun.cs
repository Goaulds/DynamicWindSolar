using System;

namespace DynamicWindSolar.Systems
{
    internal readonly partial struct ForecastRun
    {
        private const int RunsPerDay = 8;
        internal const double Interval = 1.0 / RunsPerDay;
        private const int RunsPerNoiseKnot = 4;
        internal const double MaxFrontShift = 3.0 / 24;
        internal const float WindErrorLimit = 0.20f;
        internal const float CloudErrorScale = 0.20f;
        internal const double FrontStrengthErrorLimit = 0.15;
        private readonly double m_IssueDay;
        private readonly float m_Uncertainty;
        private readonly uint m_Seed;
        private readonly uint m_LeftSeed;
        private readonly uint m_RightSeed;
        private readonly float m_RunBlend;

        internal readonly long Index;
        internal int Minute => (int)(Index & (RunsPerDay - 1)) * (1440 / RunsPerDay);
        internal int NextMinute => (Minute + 1440 / RunsPerDay) % 1440;
        internal bool Uncertain => m_Uncertainty > 0;

        // The simulation day supplies the day count while the local clock supplies the issue hour.
        internal static long IndexAt(double day, double clock) =>
            (long)Math.Ceiling(day - clock - 1e-6) * RunsPerDay + (int)(clock * RunsPerDay);

        internal ForecastRun(long index, double day, double clock, uint seed, int uncertainty) :
            this(index, day - clock + (index & (RunsPerDay - 1)) * Interval, seed,
                Math.Max(0, Math.Min(100, uncertainty)) / 100f)
        {
        }

        private ForecastRun(long index, double issueDay, uint seed, float uncertainty)
        {
            Index = index;
            m_IssueDay = issueDay;
            m_Uncertainty = uncertainty;
            m_Seed = seed;
            long knot = (long)Math.Floor(index / (double)RunsPerNoiseKnot);
            m_RunBlend = Smooth((float)(index / (double)RunsPerNoiseKnot - knot));
            m_LeftSeed = Mix(unchecked(seed + (uint)knot * 0x9e3779b9u));
            m_RightSeed = Mix(unchecked(seed + (uint)(knot + 1) * 0x9e3779b9u));
        }

        // Keep targets in the current run exact so each fixed prediction can stay put until the next run.
        private double Lead(double day) => Math.Max(0, Math.Min(1, (day - (m_IssueDay + Interval)) / (1 - Interval)));
        internal float Weight(double day) => m_Uncertainty * Smooth((float)Lead(day));

        internal float WindError(double day, float weight) => WindErrorLimit * weight * Noise(day * 3, 0x73c6e5bu);
        internal float DirectionError(double day, float weight) => 25f * weight * Noise(day * 3, 0xf1ed009bu);

        internal static float CloudErrorLimit(float clouds) => CloudErrorScale * (4f * clouds * (1f - clouds));

        internal float CloudCover(double day, float clouds, float weight)
        {
            if (weight == 0)
                return clouds;

            float range = CloudErrorLimit(clouds);
            return Math.Max(0f, Math.Min(1f, clouds + range * weight * Noise(day * 3, 0x464aa21fu)));
        }

        internal double PredictedFrontAllowance(double predictedStart, bool trial = false)
        {
            double maximum = MaxFrontShift * m_Uncertainty;
            // Lead can grow by at most 1 / (1 - Interval) per day. Bound even the
            // latest possible start using only the predicted start and that slope.
            return Math.Min(maximum, maximum * Lead(FrontTimingStart(predictedStart, trial)) / (1 - maximum / (1 - Interval)));
        }

        private float Noise(double target, uint channel)
        {
            double knot = Math.Floor(target);
            uint left = unchecked((uint)(long)knot * 0x85ebca6bu + channel);
            uint right = unchecked(left + 0x85ebca6bu);
            float blend = Smooth((float)(target - knot));
            return Lerp(Lerp(Signed(m_LeftSeed ^ left), Signed(m_LeftSeed ^ right), blend),
                Lerp(Signed(m_RightSeed ^ left), Signed(m_RightSeed ^ right), blend), m_RunBlend);
        }

        private static float Smooth(float value) => value * value * (3f - 2f * value);
        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float Signed(uint value) => (Mix(value) >> 9) * (2f / 8388607f) - 1f;

        private static uint Mix(uint value)
        {
            unchecked
            {
                value = (value ^ (value >> 16)) * 0x7feb352du;
                value = (value ^ (value >> 15)) * 0x846ca68bu;
                return value ^ (value >> 16);
            }
        }
    }
}
