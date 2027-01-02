using System;

namespace DynamicWindSolar.Systems
{
    internal static class ForecastBands
    {
        internal const double FrontRise = 0.02;
        internal const double FrontDecay = 0.13;
        private const float FloatRoundoff = 1f / (1 << 24);

        internal readonly struct Front
        {
            internal readonly double Start, Hold, Allowance;
            internal readonly float PeakStrength, PeakClouds;

            internal Front(double start, double hold, double allowance, float peakStrength, float peakClouds)
            {
                Start = start;
                Hold = hold;
                Allowance = allowance;
                PeakStrength = peakStrength;
                PeakClouds = peakClouds;
            }
        }

        internal static (float Low, float High) IntensityRange(double target, Front front)
        {
            double earliestAge = target - (front.Start + front.Allowance);
            double latestAge = target - (front.Start - front.Allowance);
            float first = Intensity(earliestAge, front.Hold);
            float last = Intensity(latestAge, front.Hold);
            // Rising and falling ramps are monotone, with full strength between them.
            float high = latestAge >= FrontRise && earliestAge <= FrontRise + front.Hold
                ? 1f : Math.Max(first, last);
            return (Math.Min(first, last), high);
        }

        internal static ((float Low, float High) Wind, (float Low, float High) Clouds) Weather(
            double target, float weight, float background, float cover, float predictedFrontClouds, float cloudShift,
            bool cloudError, Front[] fronts, Front? scripted, WindBalance balance,
            float predictedSlowNoise = 0f, float slowWeight = 0f)
        {
            // Invert the error on the raw background. A corrected calm can hide a range of raw values.
            // The correction and both limits are monotone, so they preserve the wind interval.
            var (slow, fast) = InverseRelative(background, ForecastRun.WindErrorLimit * weight);
            if (slowWeight > 0f)
            {
                float minMix = 1f, maxMix = 1f;
                if (scripted is Front scriptWind)
                    IncludeSlowMix(scriptWind);
                else
                    foreach (var front in fronts)
                        IncludeSlowMix(front);

                float first = WeatherModel.SlowWindNoise(target, minMix);
                float last = WeatherModel.SlowWindNoise(target, maxMix);
                slow += Math.Min(0f, (Math.Min(first, last) - predictedSlowNoise) * slowWeight);
                fast += Math.Max(0f, (Math.Max(first, last) - predictedSlowNoise) * slowWeight);

                void IncludeSlowMix(Front front)
                {
                    double age = target - front.Start;
                    double firstAge = age - front.Allowance, lastAge = age + front.Allowance;
                    double firstDistance = WeatherModel.WindPhaseDistance(firstAge, front.Hold);
                    double lastDistance = WeatherModel.WindPhaseDistance(lastAge, front.Hold);
                    double nearest = firstAge <= FrontRise + front.Hold + FrontDecay && lastAge >= 0
                        ? 0 : Math.Min(firstDistance, lastDistance);
                    minMix = Math.Min(minMix, WeatherModel.SlowWindMix(nearest));
                    maxMix = Math.Min(maxMix, WeatherModel.SlowWindMix(Math.Max(firstDistance, lastDistance)));
                }
            }
            float windLow = float.PositiveInfinity, windHigh = float.NegativeInfinity;
            float frontCloudLow = float.PositiveInfinity, frontCloudHigh = float.NegativeInfinity;
            if (scripted is Front script)
                IncludeFront(script);
            else
                foreach (var front in fronts)
                    IncludeFront(front);

            if (float.IsPositiveInfinity(windLow))
            {
                windLow = balance.Limit(slow);
                windHigh = balance.Limit(fast);
                frontCloudLow = frontCloudHigh = 0f;
            }

            var clouds = cloudError
                ? CloudRange(cover, weight, predictedFrontClouds, cloudShift, frontCloudLow, frontCloudHigh)
                : (cover, cover);
            return ((windLow, windHigh), clouds);

            void IncludeFront(Front front)
            {
                var (low, high) = IntensityRange(target, front);
                if (high == 0f)
                    return;

                float error = (float)(ForecastRun.FrontStrengthErrorLimit * front.Allowance / ForecastRun.MaxFrontShift);
                var (peakLow, peakHigh) = InverseRelative(front.PeakStrength, error, 1f);
                // A scripted front can weaken wind. Its strength cap is the background cap.
                windLow = Math.Min(windLow, Strength(slow, peakLow < 1f ? high : low, peakLow, balance));
                windHigh = Math.Max(windHigh, Strength(fast, peakHigh < 1f ? low : high, peakHigh, balance));
                frontCloudLow = Math.Min(frontCloudLow, low * front.PeakClouds);
                frontCloudHigh = Math.Max(frontCloudHigh, high * front.PeakClouds);
            }
        }

        private static (float Low, float High) InverseRelative(float prediction, float error, float origin = 0f)
        {
            if (error == 0f)
                return (prediction, prediction);

            double change = (double)prediction - origin;
            double first = origin + change / (1f + error);
            double last = origin + change / (1f - error);
            // Round outward for the forward model's float operations.
            double padding = 4 * FloatRoundoff * Math.Max(Math.Abs(first), Math.Abs(last));
            return ((float)(Math.Min(first, last) - padding), (float)(Math.Max(first, last) + padding));
        }

        private static (float Low, float High) CloudRange(float cover, float weight, float predictedFront,
            float shift, float frontLow, float frontHigh)
        {
            bool fixedFrontClouds = frontLow == predictedFront && frontHigh == predictedFront;
            if (weight == 0f && fixedFrontClouds)
                return (cover, cover);

            // Both c + a*c*(1-c) envelopes are increasing (|a| <= 0.8).
            // Allow for rounding in the forward cloud error and layer sums.
            const float rounding = 4 * FloatRoundoff;
            double a = 4.0 * ForecastRun.CloudErrorScale * weight;
            float low = InverseCloud(Saturate(cover - rounding), a);
            float high = InverseCloud(Saturate(cover + rounding), -a);
            if (fixedFrontClouds)
                return (low, high);

            // Undo the seasonal shift and both saturations before replacing the
            // predicted front. A saturated endpoint leaves that side unbounded.
            float sumLow = low <= 0f ? 0f : Saturate(low - shift - rounding);
            float sumHigh = high >= 1f ? 1f : Saturate(high - shift + rounding);
            float backgroundLow = sumLow <= 0f ? float.NegativeInfinity : sumLow - predictedFront - rounding;
            float backgroundHigh = sumHigh >= 1f ? float.PositiveInfinity : sumHigh - predictedFront + rounding;
            return (Math.Min(low, Saturate(Saturate(backgroundLow + frontLow) + shift)),
                Math.Max(high, Saturate(Saturate(backgroundHigh + frontHigh) + shift)));
        }

        private static float InverseCloud(float cover, double a) =>
            (float)(2 * cover / (1 + a + Math.Sqrt((1 + a) * (1 + a) - 4 * a * cover)));

        // The power curve is increasing up to this point and decreasing to shutdown.
        internal static float PeakWindSpeed(float rated, float throttleStart, float cutOut)
        {
            if (cutOut <= 0f || rated <= throttleStart)
                return rated;

            // Inside a ramp that overlaps the cubic region, solve the derivative of
            // speed^3 * (1 - smoothstep(t)) for its one interior maximum.
            double width = (double)cutOut - throttleStart;
            double b = 2 * throttleStart / width - 1;
            double t = 2 / (Math.Sqrt(b * b + 16) + b);
            return Math.Min(rated, (float)(throttleStart + width * t));
        }

        internal static (float Low, float High) WindPower(float lowSpeed, float highSpeed, float peakSpeed,
            float predicted, Func<float, float> power)
        {
            float first = power(lowSpeed), last = power(highSpeed);
            float high = Math.Max(first, last);
            if (lowSpeed < peakSpeed && peakSpeed < highSpeed)
                high = Math.Max(high, power(peakSpeed));
            return (Math.Min(predicted, Math.Min(first, last)), Math.Max(predicted, high));
        }

        internal static (float Low, float High) SolarPower((float Low, float High) clouds, float usualSun,
            float predicted, float penalty, Func<float, float, float, float> power) =>
            usualSun == 0f ? (0f, 0f) :
                (Math.Min(predicted, power(usualSun, clouds.High, penalty)),
                 Math.Max(predicted, power(usualSun, clouds.Low, penalty)));

        private static float Intensity(double age, double hold) =>
            Smooth(Saturate((float)(age / FrontRise))) *
            (1f - Smooth(Saturate((float)((age - FrontRise - hold) / FrontDecay))));

        private static float Strength(float background, float intensity, float peak, WindBalance balance)
        {
            float strength = background * (1f + (peak - 1f) * intensity);
            float cap = 2f + 0.5f * (intensity * Saturate((peak - 1f) / (1.9f - 1f)));
            return balance.Limit(strength, cap);
        }

        private static float Smooth(float value) => value * value * (3f - 2f * value);
        private static float Saturate(float value) => Math.Max(0f, Math.Min(1f, value));
    }
}
