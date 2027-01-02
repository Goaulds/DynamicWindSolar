using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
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

        // The Average map projects the same pair into every occupied direction class.
        internal readonly struct MapWake
        {
            private readonly float2 m_Offset;
            private readonly float m_HeightSquared, m_SourceRadius, m_TargetRadius, m_Spread, m_Fade;

            internal MapWake(Site source, Site target, bool g45)
            {
                m_Offset = target.Position.xz - source.Position.xz;
                m_HeightSquared = math.square(target.Hub - source.Hub);
                m_SourceRadius = 0.5f * source.Diameter;
                m_TargetRadius = 0.5f * target.Diameter;
                m_Spread = 2f * Expansion / source.Diameter;
                m_Fade = 0.45f * (1f - math.smoothstep((g45 ? 9f : 11f) * source.Diameter,
                    Reach(source.Diameter, g45), math.length(m_Offset)));
            }

            internal float Deficit(float2 direction, MapOverlap table)
            {
                float downwind = math.dot(m_Offset, direction);
                if (downwind <= 0f)
                    return 0f;
                float across = m_Offset.y * direction.x - m_Offset.x * direction.y;
                float separationSquared = across * across + m_HeightSquared;
                float radius = m_SourceRadius + Expansion * downwind;
                if (separationSquared >= math.square(radius + m_TargetRadius))
                    return 0f;
                float overlap = radius >= m_TargetRadius && separationSquared <= math.square(radius - m_TargetRadius)
                    ? 1f : table.Read(radius, m_TargetRadius, math.sqrt(separationSquared));
                float spread = 1f + m_Spread * downwind;
                return m_Fade * math.smoothstep(0f, m_SourceRadius, downwind) * overlap / (spread * spread);
            }
        }

        internal sealed class MapOverlap
        {
            private const int Intervals = 48;
            private const int Stride = Intervals + 1;
            private readonly float[] m_Overlap = new float[Stride * Stride];

            internal IEnumerable<int> Build()
            {
                for (int row = 0; row <= Intervals; row++)
                {
                    float small = row / (float)Intervals;
                    m_Overlap[row * Stride] = 1f;
                    for (int col = 1; col < Intervals; col++)
                    {
                        float t = col / (float)Intervals;
                        // The first row is the limiting area of a unit circle cut by a straight line.
                        float line = 2f * t - 1f;
                        m_Overlap[row * Stride + col] = row == 0
                            ? (float)((Math.Acos(line) - line * Math.Sqrt(1f - line * line)) / Math.PI)
                            : RotorOverlap(1f, small, 1f - small + 2f * small * t);
                    }
                    yield return 0;
                }
            }

            internal float Read(float wake, float rotor, float distance)
            {
                float small = math.min(wake, rotor), large = math.max(wake, rotor);
                float ratio = small / large;
                float row = ratio * Intervals;
                float col = math.saturate((distance - (large - small)) / (2f * small)) * Intervals;
                int y = math.min((int)row, Intervals - 1), x = math.min((int)col, Intervals - 1);
                int index = y * Stride + x;
                float low = math.lerp(m_Overlap[index], m_Overlap[index + 1], col - x);
                float high = math.lerp(m_Overlap[index + Stride], m_Overlap[index + Stride + 1], col - x);
                return math.lerp(low, high, row - y) * (wake < rotor ? ratio * ratio : 1f);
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

        internal bool G45 { get; private set; }

        internal void Begin(bool g45)
        {
            if (G45 != g45)
            {
                Clear();
                G45 = g45;
            }
            m_Candidates.Clear();
        }
        internal void Add(Site site) => m_Candidates.Add(site);

        internal void AddMapSource(Site site)
        {
            IndexSource(site, m_Sites.Count);
            m_Sites.Add(site);
        }

        internal IEnumerator<int> BuildIndexedPairs()
        {
            m_Pairs = new List<Pair>[m_Sites.Count];
            for (int source = 0; source < m_Sites.Count; source++)
            {
                var site = m_Sites[source];
                if (site.Diameter <= 0f)
                    continue;
                float reach = Reach(site.Diameter, G45);
                foreach (int receiver in Nearby(site.Position.xz, reach))
                {
                    if (source != receiver)
                    {
                        var target = m_Sites[receiver];
                        float2 offset = target.Position.xz - site.Position.xz;
                        if (target.Diameter > 0f && math.lengthsq(offset) <= reach * reach)
                        {
                            m_Pairs[receiver] ??= new List<Pair>();
                            m_Pairs[receiver].Add(new Pair { Source = source, Offset = offset, HeightOffset = target.Hub - site.Hub });
                        }
                    }
                    yield return 0;
                }
            }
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

        internal bool TryForecastGeometry(float angle, out Geometry geometry) =>
            m_Forecast.TryGetValue(ForecastSector(angle), out geometry);

        internal IEnumerator<int> PrepareForecast(float angle)
        {
            int sector = ForecastSector(angle);
            if (m_Forecast.ContainsKey(sector))
                yield break;
            var geometry = new Geometry(m_Sites.Count);
            foreach (int step in BuildGeometryBatches(SectorAngle(sector), geometry))
                yield return step;
            if (!m_Forecast.ContainsKey(sector))
                m_Forecast.Add(sector, geometry);
        }

        internal static float ForecastAngle(float angle) => ForecastSector(angle) * TurnStep;

        internal const int ForecastSectors = (int)(360f / TurnStep);
        internal static float SectorAngle(int sector) => sector * TurnStep;

        internal static int ForecastSector(float angle)
        {
            int sector = (int)math.round(angle / TurnStep) % ForecastSectors;
            return sector < 0 ? sector + ForecastSectors : sector;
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
                float reach = Reach(site.Diameter, G45);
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
            m_MaxReach = math.max(m_MaxReach, Reach(site.Diameter, G45));
        }

        private Geometry BuildGeometry(float angle)
        {
            var geometry = new Geometry(m_Sites.Count);
            foreach (int _ in BuildGeometryBatches(angle, geometry)) { }
            return geometry;
        }

        private IEnumerable<int> BuildGeometryBatches(float angle, Geometry geometry)
        {
            int count = m_Sites.Count;
            float2 prevailing = default;
            for (int i = 0; i < count; i++)
            {
                var site = m_Sites[i];
                if (site.Diameter > 0f)
                    prevailing += site.Direction;
                if ((i & 63) == 63)
                    yield return 0;
            }
            prevailing = Rotate(math.normalizesafe(prevailing, new float2(0f, 1f)), angle);

            var projection = new float[count];
            var starts = new int[count];
            for (int i = 0; i < count; i++)
            {
                starts[i] = i;
                projection[i] = m_Sites[i].Diameter > 0f ? math.dot(m_Sites[i].Position.xz, prevailing) : 0f;
                if ((i & 63) == 63)
                    yield return 0;
            }
            Array.Sort(projection, starts);

            for (int receiver = 0; receiver < count; receiver++)
            {
                if ((receiver & 15) == 15)
                    yield return 0;
                if (m_Pairs[receiver] == null)
                    continue;
                var target = m_Sites[receiver];
                float2 direction = Rotate(target.Direction, angle);
                int edge = 0;
                foreach (var pair in m_Pairs[receiver])
                {
                    float diameter = m_Sites[pair.Source].Diameter;
                    float deficit = PairDeficit(pair.Offset, pair.HeightOffset, diameter, target.Diameter, direction, G45);
                    if (deficit > 0f)
                    {
                        geometry.Incoming[receiver] ??= new List<Wake>();
                        geometry.Incoming[receiver].Add(new Wake(pair.Source, deficit));
                    }
                    if ((++edge & 63) == 0)
                        yield return 0;
                }
            }
            var visited = new byte[count];
            int next = 0;
            for (int i = 0; i < starts.Length; i++)
            {
                OrderWakes(geometry, starts[i], visited, ref next);
                if ((i & 63) == 63)
                    yield return 0;
            }
        }

        internal Site this[int index] => m_Sites[index];

        internal IEnumerable<int> Nearby(Site site) =>
            Nearby(site.Position.xz, math.max(m_MaxReach, Reach(site.Diameter, G45)));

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

        internal float PairDeficit(Site source, Site target, float angle) =>
            PairDeficit(source, target, Rotate(target.Direction, angle));

        internal float PairDeficit(Site source, Site target, float2 direction)
        {
            float2 offset = target.Position.xz - source.Position.xz;
            float reach = Reach(source.Diameter, G45);
            if (source.Diameter <= 0f || target.Diameter <= 0f || math.lengthsq(offset) > reach * reach)
                return 0f;
            return PairDeficit(offset, target.Hub - source.Hub, source.Diameter, target.Diameter, direction, G45);
        }

        private static float PairDeficit(float2 offset, float height, float diameter, float targetDiameter, float2 direction, bool g45)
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
                (1f - math.smoothstep((g45 ? 9f : 11f) * diameter, Reach(diameter, g45), math.length(offset)));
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

        internal static float Reach(float diameter, bool g45) => (g45 ? 10f : 12f) * diameter;

        internal static bool UsesG45(Settings settings) => settings.WindBalance != WindBalanceMode.Classic;

        internal static float WakeActivity(float stormFactor, float ambient, float rated, bool g45) =>
            !g45 || stormFactor <= 0f || ambient <= rated ? stormFactor :
                stormFactor * (1f - 0.7f * math.smoothstep(rated, 1.8f * rated, ambient));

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
