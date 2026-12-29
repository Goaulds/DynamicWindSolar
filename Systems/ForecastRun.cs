using System;

namespace DynamicWindSolar.Systems
{
    internal readonly struct ForecastRun
    {
        private const int RunsPerDay = 8;
        internal const double Interval = 1.0 / RunsPerDay;
        private const int RunsPerNoiseKnot = 4;
        private const double MaxFrontShift = 3.0 / 24;
        private const double FrontSeparation = 1e-9;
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

        internal float WindError(double day, float weight) => 0.20f * weight * Noise(day * 3, 0x73c6e5bu);
        internal float DirectionError(double day, float weight) => 25f * weight * Noise(day * 3, 0xf1ed009bu);

        internal float CloudCover(double day, float clouds, float weight)
        {
            if (weight == 0)
                return clouds;

            float range = 0.20f * (4f * clouds * (1f - clouds));
            return Math.Max(0f, Math.Min(1f, clouds + range * weight * Noise(day * 3, 0x464aa21fu)));
        }

        internal double FrontAllowance(WeatherModel.Front front) =>
            front.Scripted ? 0 : MaxFrontShift * m_Uncertainty * Lead(front.RealStartDay);

        internal (int From, int To)? ArrivalWindow(WeatherModel.Front front, double clockOrigin)
        {
            double allowance = FrontAllowance(front);
            if (allowance == 0)
                return null;

            return (30 * (int)Math.Floor((front.StartDay - allowance - clockOrigin) * 48),
                30 * (int)Math.Ceiling((front.StartDay + allowance - clockOrigin) * 48));
        }

        internal WeatherModel.Front PredictFront(WeatherModel.Front front)
        {
            double allowance = FrontAllowance(front);
            if (allowance == 0)
                return front;

            float strengthError = (float)(0.15 * allowance / MaxFrontShift) * Noise(front.Slot, 0x9aa579e1u);
            float peak = 1f + (front.PeakStrength - 1f) * (1f + strengthError);
            return new WeatherModel.Front(front.Slot, PredictedStart(front), front.Turn, peak, front.PeakClouds,
                front.Hold, front.RealStartDay);
        }

        private double PredictedStart(WeatherModel.Front front)
        {
            double start = front.RealStartDay;
            double allowance = FrontAllowance(front);
            if (allowance == 0)
                return start;

            double shift = allowance * Noise(front.Slot, 0x54f83101u);
            // Leave room for rounding when two fronts use opposite halves of the same gap.
            if (shift < 0)
            {
                var previous = front.Slot > 0 ? WeatherModel.FrontForSlot(front.Slot - 1, m_Seed) : default;
                double gap = front.Slot > 0 ? start - (previous.StartDay + previous.Duration) : 2 * start;
                shift = Math.Max(shift, Math.Min(0, -0.5 * gap + FrontSeparation));
            }
            else if (shift > 0)
            {
                var next = WeatherModel.FrontForSlot(front.Slot + 1, m_Seed);
                double gap = next.StartDay - (start + front.Duration);
                shift = Math.Min(shift, Math.Max(0, 0.5 * gap - FrontSeparation));
            }
            return start + shift;
        }

        internal WeatherModel.Front? ActiveFront(double day)
        {
#if TESTCONTROL
            if (TestControl.TryGetFront(day, out var scripted))
                return scripted;
            if (!TestControl.AutomaticFronts)
                return null;
#endif
            uint first = (uint)Math.Max(0, Math.Floor((day - MaxFrontShift) / WeatherModel.FrontSpacing));
            uint last = (uint)Math.Max(0, Math.Floor((day + MaxFrontShift) / WeatherModel.FrontSpacing));
            for (uint slot = first; slot <= last; slot++)
            {
                var front = WeatherModel.FrontForSlot(slot, m_Seed);
                if (day < front.StartDay - MaxFrontShift || day >= front.StartDay + front.Duration + MaxFrontShift)
                    continue;
                front = PredictFront(front);
                if (day >= front.StartDay && day < front.StartDay + front.Duration)
                    return front;
            }
            return null;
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
