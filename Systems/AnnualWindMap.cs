using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal sealed class AnnualWindClasses
    {
        private const int StrengthBands = 24;
        private const int BandCount = WindFarm.ForecastSectors * StrengthBands;
        private const int PowerBins = 512;
        internal const int StormBlockSize = 64;
        private readonly AnnualWind m_Year;
        private readonly int[] m_SampleBands;
        private readonly float[] m_Gusts;
        private readonly float[] m_BandEnergy = new float[BandCount];
        internal readonly Band[] Bands = new Band[BandCount];
        internal readonly List<int> Occupied = new();
        internal readonly List<DirectionClass> Directions = new();
        internal readonly WindFarm.MapOverlap Overlap = new();
        internal readonly (int Count, double Wind)[] PowerHistogram = new (int, double)[PowerBins];
        internal readonly float[] StormBlockMax;
        internal int SampleCount => m_SampleBands.Length - AnnualWind.StepsPerMonth;

        internal sealed class SourceActivity
        {
            internal readonly float[] Squared = new float[BandCount];
        }

        internal struct Band
        {
            internal int Count, StormRow;
            internal float Strength, PowerStrength;
        }

        internal readonly struct DirectionClass
        {
            internal readonly float2 Rotation;
            internal readonly int First, End;

            internal DirectionClass(int sector, int first, int end)
            {
                Rotation = WindFarm.Rotate(new float2(0f, 1f), WindFarm.SectorAngle(sector));
                First = first;
                End = end;
            }
        }

        internal AnnualWindClasses(AnnualWind year)
        {
            m_Year = year;
            m_SampleBands = new int[year.Weather.Length];
            m_Gusts = year.Drift == null ? null : new float[year.Weather.Length];
            StormBlockMax = new float[(year.Weather.Length + StormBlockSize - 1) / StormBlockSize];
        }

        internal int SampleBand(int sample) => m_SampleBands[sample];
        internal float Gust(int sample) => m_Gusts?[sample] ?? 0f;

        internal IEnumerator<int> Build()
        {
            foreach (int step in Overlap.Build())
                yield return step;
            float range = math.max(0.0001f, m_Year.MaxStrength - m_Year.MinStrength);
            float minPower = 0.96f * m_Year.MinStrength;
            float powerRange = 1.04f * m_Year.MaxStrength - minPower;
            for (int i = 0; i < m_SampleBands.Length; i++)
            {
                if ((i & 127) == 0)
                    yield return 0;
                float gust = m_Gusts == null ? 0f : (m_Gusts[i] =
                    TurbineWind.LocalGust(default, m_Year.Drift[i], (uint)i * AnnualWind.StepFrames));
                float strength = m_Year.Weather[i].Strength;
                int block = i / StormBlockSize;
                StormBlockMax[block] = math.max(StormBlockMax[block], strength);
                if (i < AnnualWind.StepsPerMonth)
                    continue;
                float power = strength * (1f + gust);
                int powerBin = math.clamp((int)((power - minPower) / powerRange * PowerBins), 0, PowerBins - 1);
                PowerHistogram[powerBin].Count++;
                PowerHistogram[powerBin].Wind += power;
                int strengthBand = math.clamp((int)((strength - m_Year.MinStrength) / range * StrengthBands), 0, StrengthBands - 1);
                int index = WindFarm.ForecastSector(m_Year.WakeAngles[i]) * StrengthBands + strengthBand;
                m_SampleBands[i] = index;
                var band = Bands[index];
                band.Count++;
                band.Strength += strength;
                band.PowerStrength += power;
                Bands[index] = band;
                m_BandEnergy[index] += strength * strength * strength;
            }
            for (int sector = 0; sector < WindFarm.ForecastSectors; sector++)
            {
                int first = Occupied.Count;
                for (int i = sector * StrengthBands; i < (sector + 1) * StrengthBands; i++)
                {
                    if (Bands[i].Count == 0)
                        continue;
                    Bands[i].Strength /= Bands[i].Count;
                    Bands[i].PowerStrength /= Bands[i].Count;
                    Bands[i].StormRow = Occupied.Count;
                    Occupied.Add(i);
                }
                if (Occupied.Count > first)
                    Directions.Add(new DirectionClass(sector, first, Occupied.Count));
            }
        }

        internal IEnumerator<int> BuildActivity(float sourceWind, float sourceRated, Func<int, float> history, SourceActivity activity)
        {
            if (history != null)
            {
                for (int i = AnnualWind.StepsPerMonth; i < m_SampleBands.Length; i++)
                {
                    if ((i & 255) == 0)
                        yield return 0;
                    float strength = m_Year.Weather[i].Strength;
                    float value = history(i);
                    activity.Squared[m_SampleBands[i]] += value * value * strength * strength * strength;
                }
            }
            foreach (int i in Occupied)
            {
                float steady = WindFarm.WakeActivity(1f, sourceWind * Bands[i].Strength, sourceRated, m_Year.G45);
                activity.Squared[i] = history == null ? steady * steady : activity.Squared[i] / m_BandEnergy[i];
            }
        }
    }

    internal sealed class AnnualWindCurve
    {
        private const int PowerIntervals = 80;
        private const int StormIntervals = 64;
        private const int StormStride = StormIntervals + 1;
        private const int CoarseStormStep = 8;
        private const float LowDifference = 0.98f, HighDifference = 1.02f;
        private readonly AnnualWind m_Year;
        private readonly float m_Rated, m_InverseRated, m_CutOut;
        private readonly float m_PowerScale, m_StormStart, m_StormEnd, m_StormRange;
        private readonly bool m_Differences;
        private readonly (float Low, float High)[] m_Power = new (float, float)[PowerIntervals + 1];
        private readonly (float Low, float High)[] m_StormLoss = new (float, float)[StormStride];
        private readonly float[] m_ClassStormLoss;
        internal int StormSamplesVisited { get; private set; }
        internal bool HasStormTable => m_ClassStormLoss != null;
        internal int CoarseSampleLimit => m_ClassStormLoss == null ? 0 :
            (StormIntervals / CoarseStormStep - 1) * m_Year.Weather.Length;

        internal AnnualWindCurve(AnnualWind year, AnnualWindClasses classes, float rated, float cutOut, bool differences)
        {
            m_Year = year;
            m_Rated = rated;
            m_InverseRated = 1f / rated;
            m_CutOut = cutOut;
            m_Differences = differences;
            float powerEnd = 1.05f * rated / (0.96f * year.MinStrength);
            m_PowerScale = PowerIntervals * (1f + rated / powerEnd);
            if (cutOut > 0f)
            {
                m_StormStart = TurbineSystem.ThrottleStart(cutOut) / year.MaxStrength;
                m_StormEnd = cutOut / year.MinStrength;
                m_StormRange = cutOut / m_StormStart - year.MinStrength;
                if (year.MinStrength != year.MaxStrength)
                    m_ClassStormLoss = new float[classes.Occupied.Count * StormStride];
            }
        }

        internal IEnumerator<int> Build(AnnualWindClasses classes)
        {
            using var coarse = BuildCoarse(classes);
            while (coarse.MoveNext())
                yield return 0;
            using var fine = Refine(classes);
            while (fine.MoveNext())
                yield return 0;
        }

        internal IEnumerator<int> BuildCoarse(AnnualWindClasses classes)
        {
            for (int p = 1; p <= PowerIntervals; p++)
            {
                float t = p / m_PowerScale;
                float wind = m_Rated * t / (1f - t);
                double low = 0, high = 0;
                foreach (var bin in classes.PowerHistogram)
                {
                    if (bin.Count == 0)
                        continue;
                    float raw = Cubic(wind * (float)(bin.Wind / bin.Count));
                    low += bin.Count * Fraction(raw, m_Differences ? LowDifference : 1f);
                    if (m_Differences)
                        high += bin.Count * Fraction(raw, HighDifference);
                }
                m_Power[p] = ((float)(low / classes.SampleCount), (float)((m_Differences ? high : low) / classes.SampleCount));
                if ((p & 3) == 0)
                    yield return 0;
            }

            if (m_ClassStormLoss != null)
                for (int row = 0; row < classes.Occupied.Count; row++)
                    m_ClassStormLoss[row * StormStride + StormIntervals] = 1f;
            using var storm = BuildStorm(classes, coarse: true);
            while (storm.MoveNext())
                yield return 0;
        }

        internal IEnumerator<int> Refine(AnnualWindClasses classes) => BuildStorm(classes, coarse: false);

        private IEnumerator<int> BuildStorm(AnnualWindClasses classes, bool coarse)
        {
            if (m_ClassStormLoss == null)
                yield break;
            float firstThreshold = m_CutOut / m_StormStart;
            float throttleStart = TurbineSystem.ThrottleStart(m_CutOut);
            int step = coarse ? CoarseStormStep : 1;
            for (int p = step; p < StormIntervals; p += step)
            {
                if (!coarse && p % CoarseStormStep == 0)
                    continue;
                float wind = m_CutOut / (firstThreshold - m_StormRange * p / StormIntervals);
                var storm = new AnnualWind.Storm(m_CutOut);
                double low = 0, high = 0;
                int visited = 0;
                for (int i = 0; i < m_Year.Weather.Length; i++)
                {
                    const int block = AnnualWindClasses.StormBlockSize;
                    if (i % block == 0)
                    {
                        if (i % 256 == 0)
                            yield return 0;
                        if (!storm.Stopped && !storm.Restarting && wind * classes.StormBlockMax[i / block] < throttleStart)
                        {
                            i += block - 1;
                            continue;
                        }
                    }
                    visited++;
                    float speed = wind * m_Year.Weather[i].Strength;
                    if (speed < throttleStart && !storm.Stopped && !storm.Restarting)
                        continue;
                    float loss = 1f - storm.Advance(speed, i);
                    if (i < AnnualWind.StepsPerMonth || loss <= 0f)
                        continue;
                    var band = classes.Bands[classes.SampleBand(i)];
                    m_ClassStormLoss[band.StormRow * StormStride + p] += loss;
                    float raw = Cubic(speed * (1f + classes.Gust(i)));
                    low += loss * Fraction(raw, m_Differences ? LowDifference : 1f);
                    if (m_Differences)
                        high += loss * Fraction(raw, HighDifference);
                }
                StormSamplesVisited += visited;
                m_StormLoss[p] = ((float)(low / classes.SampleCount), (float)((m_Differences ? high : low) / classes.SampleCount));
                foreach (int bandIndex in classes.Occupied)
                {
                    var band = classes.Bands[bandIndex];
                    m_ClassStormLoss[band.StormRow * StormStride + p] /= band.Count;
                }
                yield return 0;
            }
        }

        internal float Output(float wind, float difference, bool coarse = false)
        {
            float mix = math.saturate(math.unlerp(LowDifference, HighDifference, difference));
            float power = Interpolate(m_Power, math.min(PowerIntervals, m_PowerScale * (wind / (wind + m_Rated))), mix);
            if (wind <= m_StormStart || m_CutOut <= 0f)
                return power;
            if (wind >= m_StormEnd)
                return 0f;
            if (m_ClassStormLoss == null)
                return power * TurbineSystem.StormThrottle(wind * m_Year.MinStrength, m_CutOut);
            float position = StormPosition(wind);
            int step = coarse ? CoarseStormStep : 1;
            int i = math.min((int)(position / step) * step, StormIntervals - step);
            // The final knot is fully stopped, even if rated wind exceeds cut-out.
            float high = i + step == StormIntervals ? power : Mix(m_StormLoss[i + step], mix);
            float loss = math.lerp(Mix(m_StormLoss[i], mix), high, (position - i) / step);
            return math.saturate(power - loss);
        }

        internal float ShadeDelta(AnnualWindClasses.Band band, float wind, float difference, float deficit, bool coarse)
        {
            float sheltered = wind * (1f - deficit);
            float free = Fraction(Cubic(wind * band.PowerStrength), difference);
            float shaded = Fraction(Cubic(sheltered * band.PowerStrength), difference);
            if (m_Year.G45)
                shaded = math.max(shaded, 0.55f * free);
            // Condition stop and restart on both weather and sheltered speed. This preserves the
            // correlation of the weather sequence with the wake, including relief at cut-out.
            return band.Count * (shaded * StormFactor(sheltered, band.StormRow, coarse) - free * StormFactor(wind, band.StormRow, coarse));
        }

        private float StormFactor(float wind, int row, bool coarse)
        {
            if (m_CutOut <= 0f || wind <= m_StormStart)
                return 1f;
            if (wind >= m_StormEnd)
                return 0f;
            if (m_ClassStormLoss == null)
                return TurbineSystem.StormThrottle(wind * m_Year.MinStrength, m_CutOut);
            float position = StormPosition(wind);
            int step = coarse ? CoarseStormStep : 1;
            int i = math.min((int)(position / step) * step, StormIntervals - step);
            int index = row * StormStride + i;
            return 1f - math.lerp(m_ClassStormLoss[index], m_ClassStormLoss[index + step], (position - i) / step);
        }

        private float StormPosition(float wind) => StormIntervals *
            math.saturate((m_CutOut / m_StormStart - m_CutOut / wind) / m_StormRange);

        private float Cubic(float wind)
        {
            float ratio = math.saturate(wind * m_InverseRated);
            return ratio * ratio * ratio;
        }

        private float Fraction(float raw, float difference)
        {
            float fraction = math.min(1f, raw * difference);
            return m_Year.Boost ? TurbineWind.WeakWindBoost(fraction) : fraction;
        }

        private static float Interpolate((float Low, float High)[] curve, float position, float difference)
        {
            int i = math.min((int)position, curve.Length - 2);
            return math.lerp(Mix(curve[i], difference), Mix(curve[i + 1], difference), position - i);
        }

        private static float Mix((float Low, float High) point, float difference) => math.lerp(point.Low, point.High, difference);
    }

    internal sealed class AnnualWindMapEstimator
    {
        private readonly struct Contribution
        {
            internal readonly float DeficitSquared;
            internal readonly float[] ActivitySquared;

            internal Contribution(float deficit, AnnualWindClasses.SourceActivity activity)
            {
                DeficitSquared = deficit * deficit;
                ActivitySquared = activity.Squared;
            }
        }

        private readonly List<Contribution>[] m_Wakes = new List<Contribution>[WindFarm.ForecastSectors];
        private readonly float2[] m_Directions = new float2[WindFarm.ForecastSectors];
        internal readonly List<int> Nearby = new();

        internal void FindNeighbours(WindFarm farm, WindFarm.Site target, Entity original, HashSet<Entity> deleting)
        {
            Nearby.Clear();
            if (!(target.Diameter > 0f))
                return;
            foreach (int i in farm.Nearby(target))
            {
                var source = farm[i];
                float reach = WindFarm.Reach(source.Diameter, farm.G45);
                if (math.distancesq(target.Position.xz, source.Position.xz) < reach * reach &&
                    source.Entity != original && deleting?.Contains(source.Entity) != true)
                    Nearby.Add(i);
            }
        }

        internal float Output(WindFarm farm, WindFarm.Site target, AnnualWindClasses classes, AnnualWindCurve curve,
            List<AnnualWindClasses.SourceActivity> activity, float wind, float difference, float shadow, bool coarse = false)
        {
            float unshaded = curve.Output(wind, difference, coarse);
            if (Nearby.Count == 0 || shadow <= 0f || math.lengthsq(target.Direction) == 0f)
                return unshaded;
            var directions = classes.Directions;
            for (int i = 0; i < directions.Count; i++)
            {
                float2 rotation = directions[i].Rotation;
                float2 heading = target.Direction;
                m_Directions[i] = new float2(heading.x * rotation.y + heading.y * rotation.x,
                    heading.y * rotation.y - heading.x * rotation.x);
                m_Wakes[i]?.Clear();
            }
            foreach (int source in Nearby)
            {
                var pair = new WindFarm.MapWake(farm[source], target, farm.G45);
                for (int i = 0; i < directions.Count; i++)
                {
                    float deficit = pair.Deficit(m_Directions[i], classes.Overlap);
                    if (deficit > 0f)
                        (m_Wakes[i] ??= new List<Contribution>()).Add(new Contribution(deficit, activity[source]));
                }
            }

            float delta = 0f;
            for (int i = 0; i < directions.Count; i++)
            {
                var wakes = m_Wakes[i];
                if (wakes == null || wakes.Count == 0)
                    continue;
                var direction = directions[i];
                for (int j = direction.First; j < direction.End; j++)
                {
                    int band = classes.Occupied[j];
                    float squared = 0f;
                    for (int k = 0; k < wakes.Count; k++)
                    {
                        var wake = wakes[k];
                        squared += wake.DeficitSquared * wake.ActivitySquared[band];
                    }
                    if (squared > 0f)
                        delta += curve.ShadeDelta(classes.Bands[band], wind, difference, WindFarm.CombineDeficits(squared, shadow), coarse);
                }
            }
            return math.saturate(unshaded + delta / classes.SampleCount);
        }
    }
}
