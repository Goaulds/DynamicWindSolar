using System;
using System.Collections.Generic;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private readonly struct WindForecastStep
        {
            internal readonly float Strength;
            internal readonly float StormStrength;
            internal readonly float Angle;
            internal readonly long WindFrame;
            internal readonly long ReadFrame;
            internal readonly bool FutureRead;

            internal WindForecastStep(float strength, float stormStrength, float angle, long windFrame, long readFrame,
                bool futureRead)
            {
                Strength = strength;
                StormStrength = stormStrength;
                Angle = WindFarm.ForecastAngle(angle);
                WindFrame = windFrame;
                ReadFrame = readFrame;
                FutureRead = futureRead;
            }

            internal TurbineWind Wind(Turbine turbine, float deficit) =>
                new TurbineWind(turbine.BaseWind * Strength, deficit, 0f, turbine.Difference);
        }

        private struct PlacementStep
        {
            internal WindForecastStep Weather;
            internal bool Hourly;
            internal float[] Activity;
        }

        internal struct PlacementOutlook
        {
            internal double AverageOutput;
            internal double MaxOutput;
            internal float AverageWind;
            internal float MaxWind;
            internal float AverageShadow;
            internal bool StormStop;
        }

        private readonly PlacementStep[] m_PlacementSteps = new PlacementStep[MaxScanSamples];
        private readonly List<int> m_PlacementNeighbours = new List<int>();
        private int m_PlacementSampleCount;
        private bool m_PlacementReady;
        private bool m_PlacementRequested;
        private uint m_PlacementFarm;
        private uint m_PlacementVersion;
        internal uint PlacementSettingsVersion { get; private set; }

        internal uint? RequestPlacementOutlook(uint farmRevision)
        {
            if (!m_Loaded || FeatureFailures.Disabled(Feature.Forecast))
                return null;
            if (m_PlacementFarm != farmRevision)
            {
                m_PlacementFarm = farmRevision;
                m_PlacementReady = false;
            }
            m_PlacementRequested = true;
            return m_PlacementReady ? m_PlacementVersion : null;
        }

        private void CachePlacementStep(WindForecastStep weather, bool hourly)
        {
            // Keep the published farm's wake activity. The cursor changes only the proposed receiver.
            ref var step = ref m_PlacementSteps[m_PlacementSampleCount++];
            step.Weather = weather;
            step.Hourly = hourly;
            if (!m_PredictShadow || m_Turbines.Count == 0)
                return;
            if (step.Activity == null || step.Activity.Length < m_Turbines.Count)
                Array.Resize(ref step.Activity, m_PredictedWakeActivity.Length);
            Array.Copy(m_PredictedWakeActivity, step.Activity, m_Turbines.Count);
        }

        internal PlacementOutlook? GetPlacementOutlook(Settings settings, WindFarm.Site site, float baseWind,
            WindPoweredData rated, float heightMultiplier, float cutOut, Entity original, HashSet<Entity> deleting)
        {
            if (!m_Loaded || FeatureFailures.Disabled(Feature.Forecast) || !m_PlacementReady || !math.isfinite(baseWind))
                return null;

            var turbine = new Turbine
            {
                BaseWind = baseWind,
                RatedWind = rated.m_MaximumWind,
                RatedPower = rated.m_Production,
                Difference = m_TurbineSystem.LocalWindEnabled(settings) && settings.SmallTurbineDifferences
                    ? TurbineWind.SmallDifference(site.Position) : 1f,
                Efficiency = 1f,
                CutOut = cutOut,
                RestartWind = TurbineSystem.RestartWind(cutOut),
                Storm = original == Entity.Null ? TurbineSystem.StormState.Running : m_TurbineSystem.GetStormState(original)
            };
            var unshadedTurbine = turbine;
            unshadedTurbine.Storm = m_TurbineSystem.GetUnshadedStorm(original);
            m_PlacementNeighbours.Clear();
            if (m_PredictShadow)
            {
                foreach (int i in m_PredictedFarm.Nearby(site))
                {
                    Entity entity = m_PredictedFarm[i].Entity;
                    if (entity != original && !deleting.Contains(entity))
                        m_PlacementNeighbours.Add(i);
                }
            }

            var outlook = new PlacementOutlook();
            double unshadedEnergy = 0;
            float shadowStrength = WindFarm.Strength(settings);
            var previous = m_PlacementSteps[0].Weather;
            int hours = 0;
            for (int i = 0; i < m_PlacementSampleCount; i++)
            {
                var sample = m_PlacementSteps[i];
                var step = sample.Weather;
                float squared = 0f;
                float2 direction = WindFarm.Rotate(site.Direction, step.Angle);
                foreach (int source in m_PlacementNeighbours)
                {
                    float activity = sample.Activity[source];
                    if (activity <= 0f)
                        continue;
                    float wake = WindFarm.PairDeficit(m_PredictedFarm[source], site, direction) * activity;
                    squared += wake * wake;
                }
                float deficit = WindFarm.CombineDeficits(squared, shadowStrength);
                var wind = step.Wind(turbine, deficit);
                if (i == 0 && math.isfinite(cutOut) && cutOut > 0f)
                {
                    turbine.Storm = TurbineSystem.AdvanceStorm(turbine.Storm, wind.StormWind, cutOut, unchecked((uint)step.ReadFrame));
                    unshadedTurbine.Storm = TurbineSystem.AdvanceStorm(unshadedTurbine.Storm, wind.Ambient, cutOut, unchecked((uint)step.ReadFrame));
                }
                float storm = AdvanceForecastStorm(settings, ref turbine, step, previous.WindFrame, deficit, out _, previous.StormStrength);
                float unshadedStorm = AdvanceForecastStorm(settings, ref unshadedTurbine, step, previous.WindFrame, 0f,
                    out _, previous.StormStrength);
                previous = step;
                turbine.Deficit = deficit;
                outlook.StormStop |= turbine.Storm.Stopped;
                if (!sample.Hourly)
                    continue;

                double output = WindGeneration(turbine, wind.Fraction(turbine.RatedWind), storm);
                double unshaded = WindGeneration(unshadedTurbine, wind.UnshadedFraction(turbine.RatedWind), unshadedStorm);
                float speed = WindSystemExtension.ToKilometresPerHour(wind.StormWind * heightMultiplier);
                if (!math.isfinite(output) || !math.isfinite(unshaded) || !math.isfinite(speed))
                    return null;

                hours++;
                outlook.AverageOutput += output;
                outlook.MaxOutput = math.max(outlook.MaxOutput, output);
                outlook.AverageWind += speed;
                outlook.MaxWind = math.max(outlook.MaxWind, speed);
                unshadedEnergy += unshaded;
            }
            if (hours != ChartSteps - 1)
                return null;
            outlook.AverageShadow = TurbineWind.ShadowImpact(unshadedEnergy, outlook.AverageOutput);
            outlook.AverageOutput /= hours * UnitsPerMegawatt;
            outlook.MaxOutput /= UnitsPerMegawatt;
            outlook.AverageWind /= hours;
            return outlook;
        }

        private static long FindPlacementRestartFrame(Turbine turbine, long previousFrame, WindForecastStep step,
            float deficit, float previousStrength)
        {
            // Locate the crossing between cached samples and align it to the forecast wind reads.
            float before = turbine.BaseWind * previousStrength * (1f - turbine.Deficit);
            float after = turbine.BaseWind * step.StormStrength * (1f - deficit);
            if (!math.isfinite(before) || before <= turbine.RestartWind || step.WindFrame <= previousFrame)
                return step.ReadFrame;
            const int interval = WindSystemExtension.UpdateInterval;
            double framesBefore = (step.WindFrame - previousFrame) * (turbine.RestartWind - after) / (before - after);
            return step.ReadFrame - (long)Math.Floor(framesBefore / interval) * interval;
        }
    }
}
