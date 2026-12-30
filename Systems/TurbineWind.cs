using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal readonly struct TurbineWind
    {
        internal readonly float Ambient;
        internal readonly float Deficit;
        internal readonly float Gust;
        internal readonly float Difference;

        internal TurbineWind(float ambient, float deficit, float gust, float difference)
        {
            Ambient = ambient;
            Deficit = deficit;
            Gust = gust;
            Difference = difference;
        }

        internal float StormWind => Ambient * (1f - Deficit);
        internal bool Neutral => Deficit == 0f && Gust == 0f && Difference == 1f;
        internal float Fraction(float rated) => FractionAt(StormWind, rated, Gust, Difference);

        internal static float FractionAt(float wind, float rated, float gust, float difference)
        {
            float fraction = TurbineSystem.WindFraction(wind * (1f + gust), rated);
            return math.isfinite(fraction) ? math.min(1f, fraction * difference) : float.NaN;
        }

        internal float OutputFactor(float rated)
        {
            float baseline = TurbineSystem.WindFraction(Ambient, rated);
            float adjusted = Fraction(rated);
            return baseline > 0f && math.isfinite(adjusted) ? adjusted / baseline : 1f;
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

        internal float UnshadedFraction(float rated) => FractionAt(Ambient, rated, Gust, Difference);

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
            double minutes = frame * (1440.0 / WindSystemExtension.FramesPerDay);
            float gust = 0.04f * Wave(point, new float2(0.012f, 0.009f), minutes, 29, 0.3f) +
                0.025f * Wave(point, new float2(-0.006f, 0.017f), minutes, 37, 2.1f) +
                0.015f * Wave(point, new float2(0.010f, -0.005f), minutes, 43, 4.7f);
            return math.clamp(0.5f * gust, -0.04f, 0.04f);
        }

        private static float Wave(double2 point, float2 frequency, double minutes, int period, float phase) =>
            math.sin((float)((math.dot(point, (double2)frequency) + minutes % period / period * (2 * Math.PI) + phase) %
                (2 * Math.PI)));
    }

    internal sealed class WindFarm
    {
        private const float Expansion = 0.075f;
        private const float GridSize = 256f;
        private const float TurnStep = 3f;
        private static readonly float s_DirectionThreshold = math.cos(math.radians(TurnStep));

        internal readonly struct Site
        {
            internal readonly Entity Entity;
            internal readonly float3 Position;
            internal readonly float Hub;
            internal readonly float Diameter;
            internal readonly float2 Direction;

            internal Site(Entity entity, float3 position, (float Height, float Diameter) dimensions,
                float2 wind, float mapAngle)
            {
                Entity = entity;
                Position = position;
                Hub = position.y + dimensions.Height;
                Diameter = math.all(math.isfinite(position)) ? dimensions.Diameter : 0f;
                Direction = math.all(math.isfinite(wind)) ? Rotate(math.normalizesafe(wind), -mapAngle) : default;
            }
        }

        private struct Pair
        {
            internal int Source;
            internal float2 Offset;
            internal float HeightOffset;
        }

        internal readonly struct Wake
        {
            internal readonly int Source;
            internal readonly float Deficit;

            internal Wake(int source, float deficit)
            {
                Source = source;
                Deficit = deficit;
            }
        }

        internal sealed class Geometry
        {
            internal readonly int[] Order;
            internal readonly List<Wake>[] Incoming;

            internal Geometry(int count)
            {
                Order = new int[count];
                Incoming = new List<Wake>[count];
            }

            internal float Deficit(int index, float[] activity, float strength) =>
                CombineDeficits(SquaredDeficits(index, activity), strength);

            internal float SquaredDeficits(int index, float[] activity)
            {
                var wakes = Incoming[index];
                if (wakes == null)
                    return 0f;
                float squared = 0f;
                foreach (var wake in wakes)
                {
                    float deficit = wake.Deficit * activity[wake.Source];
                    squared += deficit * deficit;
                }
                return squared;
            }
        }

        private readonly List<Site> m_Sites = new List<Site>();
        private readonly List<Site> m_Candidates = new List<Site>();
        private readonly Dictionary<int2, List<int>> m_Grid = new Dictionary<int2, List<int>>();
        private float m_MaxReach;
        private List<Pair>[] m_Pairs;
        private readonly Dictionary<int, Geometry> m_Forecast = new Dictionary<int, Geometry>();
        private Geometry m_Live;
        private float m_LiveAngle;

        internal void Begin() => m_Candidates.Clear();
        internal void Add(Site site) => m_Candidates.Add(site);

        internal void AddMapSource(Site site)
        {
            IndexSource(site, m_Sites.Count);
            m_Sites.Add(site);
        }

        internal void Clear()
        {
            m_Candidates.Clear();
            m_Sites.Clear();
            m_Grid.Clear();
            m_MaxReach = 0f;
            m_Pairs = null;
            InvalidateDirections();
        }

        internal void Update()
        {
            bool moved = m_Pairs == null || m_Sites.Count != m_Candidates.Count;
            bool turned = false;
            if (!moved)
            {
                for (int i = 0; i < m_Sites.Count; i++)
                {
                    var site = m_Candidates[i];
                    var old = m_Sites[i];
                    if (site.Entity != old.Entity || site.Diameter != old.Diameter ||
                        (site.Diameter > 0f && (!site.Position.Equals(old.Position) || site.Hub != old.Hub)))
                    {
                        moved = true;
                        break;
                    }
                    if (site.Diameter > 0f &&
                        (math.lengthsq(site.Direction) == 0f || math.lengthsq(old.Direction) == 0f
                            ? !site.Direction.Equals(old.Direction)
                            : math.dot(site.Direction, old.Direction) < s_DirectionThreshold))
                        turned = true;
                }
            }
            if (!moved && !turned)
                return;
            if (moved)
                m_Pairs = BuildPairs();
            m_Sites.Clear();
            m_Sites.AddRange(m_Candidates);
            InvalidateDirections();
        }

        private void InvalidateDirections()
        {
            m_Live = null;
            m_Forecast.Clear();
        }

        internal Geometry Live(float angle)
        {
            if (m_Live == null || math.cos(math.radians(angle - m_LiveAngle)) < s_DirectionThreshold)
            {
                m_Live = BuildGeometry(angle);
                m_LiveAngle = angle;
            }
            return m_Live;
        }

        internal Geometry Forecast(float angle)
        {
            int sector = ForecastSector(angle);
            if (!m_Forecast.TryGetValue(sector, out var geometry))
                m_Forecast.Add(sector, geometry = BuildGeometry(sector * TurnStep));
            return geometry;
        }

        internal static float ForecastAngle(float angle) => ForecastSector(angle) * TurnStep;

        private static int ForecastSector(float angle)
        {
            const int sectors = (int)(360f / TurnStep);
            int sector = (int)math.round(angle / TurnStep) % sectors;
            return sector < 0 ? sector + sectors : sector;
        }

        private List<Pair>[] BuildPairs()
        {
            m_Grid.Clear();
            m_MaxReach = 0f;
            var pairs = new List<Pair>[m_Candidates.Count];
            for (int i = 0; i < m_Candidates.Count; i++)
            {
                var site = m_Candidates[i];
                if (site.Diameter <= 0f)
                    continue;
                IndexSource(site, i);
            }
            for (int source = 0; source < m_Candidates.Count; source++)
            {
                var site = m_Candidates[source];
                if (site.Diameter <= 0f)
                    continue;
                float reach = Reach(site.Diameter);
                foreach (int receiver in Nearby(site.Position.xz, reach))
                {
                    if (source == receiver)
                        continue;
                    var target = m_Candidates[receiver];
                    float2 offset = target.Position.xz - site.Position.xz;
                    if (math.lengthsq(offset) > reach * reach)
                        continue;
                    pairs[receiver] ??= new List<Pair>();
                    pairs[receiver].Add(new Pair { Source = source, Offset = offset, HeightOffset = target.Hub - site.Hub });
                }
            }
            return pairs;
        }

        private void IndexSource(Site site, int index)
        {
            int2 cell = Cell(site.Position.xz);
            if (!m_Grid.TryGetValue(cell, out var occupants))
                m_Grid.Add(cell, occupants = new List<int>());
            occupants.Add(index);
            m_MaxReach = math.max(m_MaxReach, Reach(site.Diameter));
        }

        private Geometry BuildGeometry(float angle)
        {
            int count = m_Sites.Count;
            var geometry = new Geometry(count);
            float2 prevailing = default;
            foreach (var site in m_Sites)
                if (site.Diameter > 0f)
                    prevailing += site.Direction;
            prevailing = Rotate(math.normalizesafe(prevailing, new float2(0f, 1f)), angle);

            var projection = new float[count];
            var starts = new int[count];
            for (int i = 0; i < count; i++)
            {
                starts[i] = i;
                projection[i] = m_Sites[i].Diameter > 0f ? math.dot(m_Sites[i].Position.xz, prevailing) : 0f;
            }
            Array.Sort(projection, starts);

            for (int receiver = 0; receiver < count; receiver++)
            {
                if (m_Pairs[receiver] == null)
                    continue;
                var target = m_Sites[receiver];
                float2 direction = Rotate(target.Direction, angle);
                foreach (var pair in m_Pairs[receiver])
                {
                    float diameter = m_Sites[pair.Source].Diameter;
                    float deficit = PairDeficit(pair.Offset, pair.HeightOffset, diameter, target.Diameter, direction);
                    if (deficit > 0f)
                    {
                        geometry.Incoming[receiver] ??= new List<Wake>();
                        geometry.Incoming[receiver].Add(new Wake(pair.Source, deficit));
                    }
                }
            }
            var visited = new byte[count];
            int next = 0;
            foreach (int index in starts)
                OrderWakes(geometry, index, visited, ref next);
            return geometry;
        }

        internal Site this[int index] => m_Sites[index];

        internal IEnumerable<int> Nearby(Site site) =>
            Nearby(site.Position.xz, math.max(m_MaxReach, Reach(site.Diameter)));

        private IEnumerable<int> Nearby(float2 point, float reach)
        {
            if (m_Grid.Count == 0)
                yield break;
            int2 low = Cell(point - reach);
            int2 high = Cell(point + reach);
            for (int z = low.y; z <= high.y; z++)
            for (int x = low.x; x <= high.x; x++)
                if (m_Grid.TryGetValue(new int2(x, z), out var occupants))
                    foreach (int occupant in occupants)
                        yield return occupant;
        }

        internal static float PairDeficit(Site source, Site target, float angle) =>
            PairDeficit(source, target, Rotate(target.Direction, angle));

        internal static float PairDeficit(Site source, Site target, float2 direction)
        {
            float2 offset = target.Position.xz - source.Position.xz;
            float reach = Reach(source.Diameter);
            if (source.Diameter <= 0f || target.Diameter <= 0f || math.lengthsq(offset) > reach * reach)
                return 0f;
            return PairDeficit(offset, target.Hub - source.Hub, source.Diameter, target.Diameter, direction);
        }

        private static float PairDeficit(float2 offset, float height, float diameter, float targetDiameter, float2 direction)
        {
            float x = math.dot(offset, direction);
            if (x <= 0f)
                return 0f;
            float across = math.dot(offset, new float2(-direction.y, direction.x));
            float separation = math.length(new float2(across, height));
            float radius = 0.5f * diameter + Expansion * x;
            float overlap = RotorOverlap(radius, 0.5f * targetDiameter, separation);
            if (overlap == 0f)
                return 0f;
            float spread = 1f + 2f * Expansion * x / diameter;
            float fade = math.smoothstep(0f, 0.5f * diameter, x) *
                (1f - math.smoothstep(11f * diameter, Reach(diameter), math.length(offset)));
            return 0.45f * overlap * fade / (spread * spread);
        }

        internal static float RotorOverlap(float wakeRadius, float rotorRadius, float separation)
        {
            double wake = wakeRadius, rotor = rotorRadius, distance = separation;
            if (distance >= wake + rotor)
                return 0f;
            if (distance <= Math.Abs(wake - rotor))
                return wake >= rotor ? 1f : (float)(wake * wake / (rotor * rotor));

            double wakeSquared = wake * wake, rotorSquared = rotor * rotor, distanceSquared = distance * distance;
            double wakeAngle = Math.Acos(math.clamp((distanceSquared + wakeSquared - rotorSquared) / (2 * distance * wake), -1, 1));
            double rotorAngle = Math.Acos(math.clamp((distanceSquared + rotorSquared - wakeSquared) / (2 * distance * rotor), -1, 1));
            double triangle = 0.5 * Math.Sqrt(Math.Max(0, (-distance + wake + rotor) *
                (distance + wake - rotor) * (distance - wake + rotor) * (distance + wake + rotor)));
            return (float)math.saturate((wakeSquared * wakeAngle + rotorSquared * rotorAngle - triangle) /
                (Math.PI * rotorSquared));
        }

#if TESTCONTROL
        internal static void CheckRotorOverlap()
        {
            Check(2f, 2f, 0f, 1f);
            Check(2f, 2f, 4f, 0f);
            Check(1f, 1f, 1f, (float)(2.0 / 3.0 - Math.Sqrt(3) / (2 * Math.PI)));
            Check(1f, 2f, 0.5f, 0.25f);
            Check(2f, 1f, 0.5f, 1f);

            static void Check(float wake, float rotor, float distance, float expected)
            {
                float actual = RotorOverlap(wake, rotor, distance);
                if (!math.isfinite(actual) || math.abs(actual - expected) > 0.00001f)
                    throw new InvalidOperationException($"Rotor overlap ({wake}, {rotor}, {distance}): expected {expected}, got {actual}.");
            }
        }
#endif

        internal static float Reach(float diameter) => 12f * diameter;

        internal static float WakeWidth(float diameter, float distance) => diameter + 2f * Expansion * distance;

        internal static float CombineDeficits(float squared, float strength) =>
            math.min(0.4f, strength * math.sqrt(squared));

        private static void OrderWakes(Geometry geometry, int index, byte[] visited, ref int next)
        {
            if (visited[index] == 2)
                return;
            visited[index] = 1;
            var incoming = geometry.Incoming[index];
            if (incoming != null)
            {
                for (int edge = incoming.Count - 1; edge >= 0; edge--)
                {
                    int source = incoming[edge].Source;
                    // Opposing local winds can close a loop. Drop the edge back to the turbine already being visited.
                    if (visited[source] == 1)
                        incoming.RemoveAt(edge);
                    else
                        OrderWakes(geometry, source, visited, ref next);
                }
            }
            visited[index] = 2;
            geometry.Order[next++] = index;
        }

        private static int2 Cell(float2 point) => (int2)math.floor(point / GridSize);

        internal static float2 Rotate(float2 wind, float degrees)
        {
            math.sincos(math.radians(degrees), out float sine, out float cosine);
            return new float2(wind.x * cosine + wind.y * sine, wind.y * cosine - wind.x * sine);
        }

        internal static float Strength(Settings settings) => math.clamp(settings.WindShadowStrength, 10, 100) / 100f;
    }
}
