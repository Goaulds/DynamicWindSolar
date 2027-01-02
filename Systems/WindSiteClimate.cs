using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal enum SiteRating { Poor, Fair, Good, Excellent }
    internal enum SiteRatingTone { Error, Warning, Success, Info }

    internal readonly struct WindSiteClimate
    {
        internal const int FairFrom = 15, GoodFrom = 35, ExcellentFrom = 58;
        internal const string PoorColor = "#ff8e88", FairColor = "#ffda79", GoodColor = "#a7e58d", ExcellentColor = "#70d6f1";

        internal readonly double Output;
        internal readonly float UsualWind, StrongestWind, CutOut;
        internal readonly double StoppedHours;
        internal readonly bool FrequentStops;
        internal readonly int TerrainTradeoff;
        internal readonly float ShadowLoss;

        internal int OutputPercent => RoundPercent(Output * 100);
        internal static int RoundPercent(double percent) => (int)Math.Round(Math.Round(percent, 6), MidpointRounding.AwayFromZero);

        internal (SiteRating Rating, string Color, SiteRatingTone Tone) RatingBand => BandAt(OutputPercent);
        internal static (SiteRating Rating, string Color, SiteRatingTone Tone) BandAt(int percent) =>
            percent switch
            {
                >= ExcellentFrom => (SiteRating.Excellent, ExcellentColor, SiteRatingTone.Info),
                >= GoodFrom => (SiteRating.Good, GoodColor, SiteRatingTone.Success),
                >= FairFrom => (SiteRating.Fair, FairColor, SiteRatingTone.Warning),
                _ => (SiteRating.Poor, PoorColor, SiteRatingTone.Error)
            };

        internal SiteRating Rating => RatingBand.Rating;

        internal WindSiteClimate(double output, float usualWind, float strongestWind, float cutOut, double stoppedHours,
            bool frequentStops, int terrainTradeoff, float shadowLoss = 0f)
        {
            Output = output;
            UsualWind = usualWind;
            StrongestWind = strongestWind;
            CutOut = cutOut;
            StoppedHours = stoppedHours;
            FrequentStops = frequentStops;
            TerrainTradeoff = terrainTradeoff;
            ShadowLoss = shadowLoss;
        }
    }

    internal sealed class AnnualWind
    {
        internal enum Measurement { Site, Reference, Output }

        // Eight continuous synthetic years, with a five-to-six-minute step and a month of spin-up.
        internal const int StepsPerMonth = 256;
        internal const uint StepFrames = (uint)WeatherModel.FramesPerDay / StepsPerMonth;
        private const int Months = 8 * WindClimateData.Months;
        private const uint SyntheticFrontSeed = 0x315e3du;
        internal readonly WeatherModel.Sample[] Weather = new WeatherModel.Sample[(Months + 1) * StepsPerMonth];
        internal readonly float[] WakeAngles = new float[(Months + 1) * StepsPerMonth];
        internal readonly double2[] Drift;
        private readonly bool m_Boost;
        private readonly bool m_G45;
        private IEnumerator<int> m_Build;
        internal bool Ready => m_Build == null;
        internal bool Boost => m_Boost;
        internal bool G45 => m_G45;
        internal float MinStrength { get; private set; } = float.PositiveInfinity;
        internal float MaxStrength { get; private set; }
        internal float MeanStrength { get; private set; }
        internal float PrevailingAngle { get; private set; }

        internal AnnualWind(Settings settings, SeasonalClimate climate, WindBalance balance, bool gusts, float2 direction,
            Func<float, float> sampleClouds = null, bool defer = false, bool? boost = null)
        {
            m_Boost = boost ?? balance.UsesTrialF(settings);
            m_G45 = settings.WindBalance != WindBalanceMode.Classic;
            if (gusts)
                Drift = new double2[Weather.Length];
            m_Build = Build(settings, climate, balance, direction, sampleClouds).GetEnumerator();
            if (!defer)
                while (Advance()) { }
        }

        internal bool Advance()
        {
            if (m_Build == null)
                return false;
            if (m_Build.MoveNext())
                return true;
            m_Build.Dispose();
            m_Build = null;
            return false;
        }

        private IEnumerable<int> Build(Settings settings, SeasonalClimate climate, WindBalance balance, float2 direction,
            Func<float, float> sampleClouds)
        {
            const int yearSteps = WindClimateData.Months * StepsPerMonth;
            var clouds = sampleClouds != null ? new float[yearSteps] : null;
            double strength = 0;
            double2 headingSum = default;
            for (int i = 0; i < Weather.Length; i++)
            {
                double day = i / (double)StepsPerMonth;
                float date = SeasonalClimate.WrapDate((day - 1) / WindClimateData.Months);
                int cloudIndex = i % yearSteps;
                if (clouds != null && i < yearSteps)
                    clouds[cloudIndex] = sampleClouds(date);
                var sample = Weather[i] = WeatherModel.Evaluate(day, date, settings, clouds?[cloudIndex] ?? climate.Sample(date).z,
                    climate, balance, SyntheticFrontSeed, synthetic: true);
                MinStrength = math.min(MinStrength, sample.Strength);
                MaxStrength = math.max(MaxStrength, sample.Strength);
                WakeAngles[i] = WindFarm.ForecastAngle(math.degrees(sample.Angle));
                math.sincos(sample.Angle, out float sine, out float cosine);
                if (i >= StepsPerMonth)
                {
                    strength += sample.Strength;
                    headingSum += new double2(sine, cosine);
                }
                if (Drift != null && i > 0)
                {
                    var heading = new float2(direction.x * cosine + direction.y * sine,
                        direction.y * cosine - direction.x * sine);
                    Drift[i] = Drift[i - 1] + (double2)heading * (25.0 * 1440 / StepsPerMonth);
                }
                if ((i + 1) % 64 == 0)
                    yield return i;
            }
            MeanStrength = (float)(strength / (Weather.Length - StepsPerMonth));
            PrevailingAngle = math.degrees(math.atan2((float)headingSum.x, (float)headingSum.y));
        }

        internal WindSiteClimate Measure(float baseWind, float rated, float cutOut, float speedScale, float difference,
            float flatWind, Func<int, float> deficitAt = null, Func<int, float> gustAt = null, bool allowBoost = true)
        {
            WindSiteClimate result = default;
            using var work = MeasureBatches(baseWind, rated, cutOut, speedScale, difference, flatWind,
                deficitAt, gustAt, allowBoost, value => result = value);
            while (work.MoveNext()) { }
            return result;
        }

        internal IEnumerator<int> MeasureBatches(float baseWind, float rated, float cutOut, float speedScale, float difference,
            float flatWind, Func<int, float> deficitAt, Func<int, float> gustAt, bool allowBoost,
            Action<WindSiteClimate> completed, Measurement measurement = Measurement.Site)
        {
            var average = new WindOutputAverage();
            var storm = new Storm(cutOut);
            var unshadedStorm = new Storm(cutOut);
            bool boost = m_Boost && allowBoost;
            bool fullSite = measurement == Measurement.Site;
            bool measureSpeed = measurement != Measurement.Output;
            bool measureShadow = fullSite && boost && deficitAt != null;
            int stopped = 0, cutOutSamples = 0, flatCutOutSamples = 0;
            double potential = 0, stoppedEnergy = 0, unshadedEnergy = 0;
            var peaks = fullSite ? new float[Months] : null;
            for (int i = 0; i < Weather.Length; i++)
            {
                if (i > 0 && (i & 63) == 0)
                    yield return i;
                float strength = Weather[i].Strength;
                float deficit = deficitAt?.Invoke(i) ?? 0f;
                float gust = gustAt?.Invoke(i) ?? 0f;
                var wind = new TurbineWind(baseWind * strength, deficit, gust, difference, boost, m_G45);
                float factor = storm.Advance(wind.StormWind, i);
                if (measureShadow)
                {
                    float unshadedFactor = unshadedStorm.Advance(wind.Ambient, i);
                    if (i >= StepsPerMonth)
                        unshadedEnergy += wind.UnshadedFraction(rated) * unshadedFactor;
                }
                if (i < StepsPerMonth)
                    continue;

                float output = wind.Fraction(rated);
                float speed = measureSpeed ? wind.StormWind * speedScale : 0f;
                average.Add(output * factor, speed * (1f + gust));
                if (!fullSite)
                    continue;
                potential += output;
                if (storm.Stopped || storm.Restarting)
                    stoppedEnergy += output * (1f - factor);
                if (storm.Stopped)
                    stopped++;
                if (cutOut > 0f)
                {
                    if (wind.StormWind >= cutOut)
                        cutOutSamples++;
                    if (flatWind * strength * (1f - deficit) >= cutOut)
                        flatCutOutSamples++;
                }
                int month = i / StepsPerMonth - 1;
                peaks[month] = math.max(peaks[month], speed);
            }

            if (!fullSite)
            {
                completed(new WindSiteClimate(average.Output, average.Wind, 0f, 0f, 0, false, 0));
                yield break;
            }
            Array.Sort(peaks);
            float peak = (peaks[(Months - 1) / 2] + peaks[Months / 2]) * 0.5f;
            int tradeoff = baseWind > flatWind && cutOutSamples > flatCutOutSamples ? 1 :
                baseWind < flatWind && cutOutSamples < flatCutOutSamples ? -1 : 0;
            completed(new WindSiteClimate(average.Output, average.Wind, peak, cutOut * speedScale,
                24.0 * stopped / average.Count, stopped > 0 && stoppedEnergy >= 0.05 * potential, tradeoff,
                measureShadow ? TurbineWind.ShadowImpact(unshadedEnergy, average.Energy) : 0f));
        }

        internal struct Storm
        {
            private readonly float m_CutOut;
            private TurbineSystem.StormState m_State;
            private float m_PreviousWind;

            internal Storm(float cutOut)
            {
                m_CutOut = cutOut;
                m_State = TurbineSystem.StormState.Running;
                m_PreviousWind = float.NaN;
            }

            internal bool Stopped => m_State.Stopped;
            internal bool Restarting => m_State.RestartFrame.HasValue;

            internal float Advance(float wind, int sample)
            {
                if (!(m_CutOut > 0f))
                    return 1f;
                uint frame = (uint)sample * StepFrames;
                float restartWind = TurbineSystem.RestartWind(m_CutOut);
                if (m_State.Stopped && wind < restartWind)
                {
                    long start = TurbineSystem.SampledRestartFrame(m_PreviousWind, wind, restartWind, StepFrames,
                        frame, WeatherModel.WindReadInterval);
                    m_State = TurbineSystem.AdvanceStorm(m_State, wind, m_CutOut, (uint)start);
                }
                m_State = TurbineSystem.AdvanceStorm(m_State, wind, m_CutOut, frame);
                m_PreviousWind = wind;
                return m_State.Factor;
            }
        }
    }
}
