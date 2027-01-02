using System;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private const float RestartFrames = 0.01f * WeatherModel.FramesPerDay;
        private const float MaxRotorSpeedMultiplier = 3.5f;
        private const float MaxRotorBoneFactor = 100f;
        private const float MaxBrakingRotorBoneFactor = 250f;
        private const float RotorFinalBrakeEfficiency = 0.005f;

        internal struct StormState
        {
            public float Factor;
            public bool Stopped;
            public uint? RestartFrame;

            public static StormState Running => new StormState { Factor = 1f };
        }

        // Callers handle missing readings before advancing the storm state.
        internal static StormState AdvanceStorm(StormState state, float wind, float cutOut, uint frame)
        {
            if (wind >= cutOut)
            {
                state.Stopped = true;
                state.RestartFrame = null;
                state.Factor = 0f;
                return state;
            }
            if (state.Stopped)
            {
                if (wind >= RestartWind(cutOut))
                    return state;

                state.Stopped = false;
                state.RestartFrame = frame;
            }

            state.Factor = StormThrottle(wind, cutOut);
            if (state.RestartFrame.HasValue)
            {
                float progress = (frame - state.RestartFrame.Value) / RestartFrames;
                state.Factor = math.min(state.Factor, math.saturate(progress));
                if (progress >= 1f)
                    state.RestartFrame = null;
            }
            return state;
        }

        internal static long SampledRestartFrame(float before, float after, float restartWind, long elapsed,
            long readFrame, int readInterval)
        {
            // Search the aligned reads, comparing the interpolated reading at float precision.
            if (!math.isfinite(before) || before < restartWind || elapsed <= 0)
                return readFrame;
            long first = 0, last = elapsed / readInterval;
            while (first < last)
            {
                long middle = first + (last - first + 1) / 2;
                long passed = elapsed - middle * readInterval;
                float reading = (float)(before + (after - (double)before) * passed / elapsed);
                if (reading < restartWind)
                    first = middle;
                else
                    last = middle - 1;
            }
            return readFrame - first * readInterval;
        }

        internal static float RestartWind(float cutOut) => cutOut * 0.85f;

        internal static float ThrottleStart(float cutOut) => cutOut * 0.90f;

        internal static float StormThrottle(float wind, float cutOut) =>
            1f - math.smoothstep(ThrottleStart(cutOut), cutOut, wind);

        // Wind and cut-out are expressed as multiples of the base rated wind.
        internal static float RotorSpeedMultiplier(float wind, float cutOut)
        {
            if (!math.isfinite(wind) || !math.isfinite(cutOut))
                return 1f;
            if (wind <= 0f)
                return 0f;
            if (wind < 1f)
                return math.lerp(0.35f, 1f, wind) * math.saturate(wind / 0.1f);
            if (wind == 1f || cutOut <= 1f)
                return 1f;
            if (wind >= cutOut)
                return MaxRotorSpeedMultiplier;
            return math.pow(MaxRotorSpeedMultiplier, (wind - 1f) / (cutOut - 1f));
        }

        internal static float RotorTargetSpeed(float wind, float cutOut, StormState state)
        {
            float target = RotorSpeedMultiplier(wind, cutOut);
            if (state.RestartFrame.HasValue)
                return target * state.Factor;
            // Fade to zero while the rounded visual efficiency is still at its 1% floor.
            return IsRotorStormBraking(wind, state)
                ? target * math.smoothstep(0f, RotorFinalBrakeEfficiency, state.Factor) : target;
        }

        internal static bool IsRotorStormBraking(float wind, StormState state) =>
            wind > 1f && state.Factor < 1f && !state.RestartFrame.HasValue;

        internal static bool CanUseWindOnlyRotor(bool active, float visualEfficiency, StormState state, bool readable) =>
            readable && active && math.isfinite(visualEfficiency) && visualEfficiency > 0f &&
            !state.Stopped && math.isfinite(state.Factor) && state.Factor >= 1f && !state.RestartFrame.HasValue;

        internal static float SmoothRotorSpeed(float previous, float target) =>
            math.abs(previous - target) < 0.0001f ? target : math.lerp(previous, target, 0.5f);

        internal static float RoundVisualEfficiency(float product)
        {
            if (!math.isfinite(product))
                return float.NaN;
            if (product <= 0f)
                return 0f;

            float percent = product * 100f;
            return math.isfinite(percent) ? math.max(0.01f, math.round(percent) / 100f) : product;
        }

        internal static float RotorBoneFactor(double totalTarget, double totalRaw, double maxTarget, double maxRaw,
            bool stormBraking = false)
        {
            if (!math.isfinite(totalTarget) || !math.isfinite(totalRaw) || !math.isfinite(maxTarget) ||
                !math.isfinite(maxRaw) || totalTarget < 0 || totalRaw <= 0 || maxTarget < 0 || maxRaw <= 0)
                return 1f;

            double meshCap = 1.3 * (maxTarget / maxRaw);
            // The final positive efficiency step needs more than 100x compensation at cut-out.
            float compensationCap = stormBraking ? MaxBrakingRotorBoneFactor : MaxRotorBoneFactor;
            return (float)math.min(compensationCap, math.min(totalTarget / totalRaw, meshCap));
        }

        internal static float WindFraction(float wind, float ratedWind)
        {
            if (!math.isfinite(wind) || wind < 0f || !math.isfinite(ratedWind) || ratedWind <= 0f)
                return float.NaN;
            float ratio = math.saturate(wind / ratedWind);
            return ratio * ratio * ratio;
        }
    }

    internal struct WindOutputAverage
    {
        internal double Energy { get; private set; }
        internal double WindSum { get; private set; }
        internal int Count { get; private set; }
        internal double Output => Energy / Count;
        internal float Wind => (float)(WindSum / Count);

        internal void Add(double output, float wind)
        {
            Energy += output;
            WindSum += wind;
            Count++;
        }
    }
}
