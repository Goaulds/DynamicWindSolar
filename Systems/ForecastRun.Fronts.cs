using System;

namespace DynamicWindSolar.Systems
{
    internal readonly partial struct ForecastRun
    {
        private const double FrontSeparation = 1e-9;

        internal double FrontAllowance(WeatherModel.Front front, bool trial = false) =>
            front.Scripted ? 0 : MaxFrontShift * m_Uncertainty * Lead(FrontTimingStart(front.RealStartDay, trial));

        internal (int From, int To)? ArrivalWindow(WeatherModel.Front front, double clockOrigin, bool trial = false)
        {
            double allowance = FrontAllowance(front, trial);
            if (allowance == 0)
                return null;

            return (30 * (int)Math.Floor((front.StartDay - allowance - clockOrigin) * 48),
                30 * (int)Math.Ceiling((front.StartDay + allowance - clockOrigin) * 48));
        }

        internal WeatherModel.Front PredictFront(WeatherModel.Front front, bool trial = false)
        {
            double allowance = FrontAllowance(front, trial);
            if (allowance == 0)
                return front;

            float strengthError = (float)(FrontStrengthErrorLimit * allowance / MaxFrontShift) * Noise(front.Slot, 0x9aa579e1u);
            float peak = 1f + (front.PeakStrength - 1f) * (1f + strengthError);
            return new WeatherModel.Front(front.Slot, PredictedStart(front, allowance), front.Turn, peak, front.PeakClouds,
                front.Hold, front.RealStartDay);
        }

        internal WeatherModel.Front PredictFrontForSlot(uint slot, bool trial = false) =>
            PredictFront(WeatherModel.FrontForSlot(slot, m_Seed), trial);

        // The slow-noise transition must still use exact timing if it has already started in the exact window.
        private static double FrontTimingStart(double start, bool trial) => trial ? start - WeatherModel.SlowWindTransition : start;

        private double PredictedStart(WeatherModel.Front front, double allowance)
        {
            double start = front.RealStartDay;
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

        internal WeatherModel.Sample EvaluateWeather(double day, float date, Settings settings, float clouds,
            SeasonalClimate climate, WindBalance balance, float weight)
        {
            if (weight == 0f)
                return WeatherModel.Evaluate(day, date, settings, clouds, climate, balance, m_Seed);

            WeatherModel.Front? active = null, windFront = null;
            if (settings.WeatherFronts)
                active = FrontAt(day, balance.UsesTrialF(settings), out windFront);
            return WeatherModel.Evaluate(day, date, settings, clouds, climate, balance, active,
                1f + WindError(day, weight), Unity.Mathematics.math.radians(DirectionError(day, weight)), windFront);
        }

        private WeatherModel.Front? FrontAt(double day, bool trial, out WeatherModel.Front? windFront)
        {
            windFront = null;
#if TESTCONTROL
            if (trial && TestControl.TryGetWindFront(day, out var padded))
                windFront = padded;
            if (TestControl.TryGetFront(day, out var scripted))
                return scripted;
            if (!TestControl.AutomaticFronts)
                return null;
#endif
            double margin = MaxFrontShift + (trial ? WeatherModel.SlowWindTransition : 0);
            uint first = (uint)Math.Max(0, Math.Floor((day - margin) / WeatherModel.FrontSpacing));
            uint last = (uint)Math.Max(0, Math.Floor((day + margin) / WeatherModel.FrontSpacing));
            WeatherModel.Front? active = null;
            for (uint slot = first; slot <= last; slot++)
            {
                var front = WeatherModel.FrontForSlot(slot, m_Seed);
                if (day < front.StartDay - margin || day >= front.StartDay + front.Duration + margin)
                    continue;
                front = PredictFront(front, trial);
                if (day >= front.StartDay && day < front.StartDay + front.Duration)
                    active ??= front;
                if (trial && !windFront.HasValue &&
                    WeatherModel.WindPhaseDistance(day - front.StartDay, front.Hold) < WeatherModel.SlowWindTransition)
                    windFront = front;
                if (!trial && active.HasValue)
                    break;
            }
            return active;
        }
    }
}
