using System.Collections.Generic;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal sealed class WindMapShadows
    {
        internal const int ProfileParts = 30;
        internal const int MaxPatches = 4000;
        internal const int StreaksPerPath = 2;
        internal const int MaxVioletStreaks = 120;
        internal const int MaxVioletPaths = MaxVioletStreaks / StreaksPerPath;
        internal const int SingleWakePaths = 9;
        // One shared cap applies after combining all wakes in a cell.
        internal const float MaxOpacity = 0.30f;
        internal const float MaxOpacityStep = 0.03f;
        internal const float MinOpacity = MaxOpacityStep / 2f;
        private const byte MaxLevelStep = 2;
        private const int StreakCells = 6;
        private const float NormalStripWidth = 17.5f;

        internal sealed class Source
        {
            internal readonly float2 Origin, Direction;
            internal readonly float Diameter, Reach, StreakReach;
            internal readonly float[] Profile;

            internal Source(float2 origin, float2 direction, float diameter, float reach, float streakReach,
                float[] profile)
            {
                Origin = origin;
                Direction = direction;
                Diameter = diameter;
                Reach = reach;
                StreakReach = streakReach;
                Profile = profile;
            }

            internal bool Matches(Source other)
            {
                if (!Origin.Equals(other.Origin) || !Direction.Equals(other.Direction) || Diameter != other.Diameter ||
                    Reach != other.Reach || StreakReach != other.StreakReach)
                    return false;
                for (int i = 0; i < ProfileParts; i++)
                    if (Profile[i] != other.Profile[i])
                        return false;
                return true;
            }

            internal float Opacity(float2 point)
            {
                float2 offset = point - Origin;
                float downwind = math.dot(offset, Direction);
                if (downwind <= 0f || downwind >= Reach)
                    return 0f;
                float across = math.abs(offset.y * Direction.x - offset.x * Direction.y);
                float edge = 2f * across / WindFarm.WakeWidth(Diameter, downwind);
                if (edge >= 1f)
                    return 0f;
                float location = downwind * (ProfileParts / Reach) - 0.5f;
                int index = math.clamp((int)location, 0, ProfileParts - 2);
                float strength = math.lerp(Profile[index], Profile[index + 1], math.saturate(location - index));
                strength *= math.saturate(2f * (location + 0.5f)) *
                    (1f - math.smoothstep(0.9f * Reach, Reach, downwind));
                float outer = 0.16f * strength * (1f - math.smoothstep(0.65f, 1f, edge));
                float inner = 0.20f * strength * (1f - math.smoothstep(0.36f, 0.67f, edge));
                return outer + (1f - outer) * inner;
            }
        }

        internal readonly struct Patch
        {
            internal readonly float2 From, To;
            internal readonly float Width, Opacity;

            internal Patch(float2 from, float2 to, float width, float opacity)
            {
                From = from;
                To = to;
                Width = width;
                Opacity = opacity;
            }
        }

        internal readonly struct Path
        {
            private readonly float2 m_Origin, m_Direction;
            private readonly float m_Start, m_End, m_Offset, m_Diameter;

            internal readonly float Separation;

            internal Path(float2 origin, float2 direction, float start, float end, float offset, float diameter,
                float separation = 0f)
            {
                m_Origin = origin;
                m_Direction = direction;
                m_Start = start;
                m_End = end;
                m_Offset = offset;
                m_Diameter = diameter;
                Separation = separation;
            }

            internal Path WithSeparation(float separation) =>
                new Path(m_Origin, m_Direction, m_Start, m_End, m_Offset, m_Diameter, separation);

            internal float2 Point(float along)
            {
                float distance = math.lerp(m_Start, m_End, along);
                return m_Origin + m_Direction * distance + Across(m_Direction) *
                    (m_Offset * WindFarm.WakeWidth(m_Diameter, distance));
            }
        }

        internal readonly List<Patch> Patches = new();
        internal readonly List<Path> Paths = new();
        private readonly List<Source> m_Sources;
        private readonly bool m_G45;
        private readonly float m_StripWidth;

        internal WindMapShadows(List<Source> sources, bool g45, float spacing)
        {
            m_Sources = sources;
            m_G45 = g45;
            m_StripWidth = StripWidth(spacing);
        }

        internal bool Matches(List<Source> sources, bool g45, float spacing)
        {
            if (m_G45 != g45 || m_StripWidth != StripWidth(spacing) || m_Sources.Count != sources.Count)
                return false;
            for (int i = 0; i < sources.Count; i++)
                if (!m_Sources[i].Matches(sources[i]))
                    return false;
            return true;
        }

        internal IEnumerable<int> Build(bool includePaths = true)
        {
            if (m_Sources.Count == 0)
                yield break;

            // All patches share one grid. Each source is evaluated in its own local wind direction.
            float2 origin = m_Sources[0].Origin;
            float2 heading = default;
            float diameter = float.PositiveInfinity;
            foreach (var source in m_Sources)
            {
                heading += source.Direction;
                diameter = math.min(diameter, source.Diameter);
                yield return 0;
            }
            heading = math.normalizesafe(heading, m_Sources[0].Direction);
            float2 across = Across(heading);
            float2 low = new float2(float.PositiveInfinity), high = new float2(float.NegativeInfinity);
            var bounds = new (float2 Low, float2 High)[m_Sources.Count];
            for (int i = 0; i < m_Sources.Count; i++)
            {
                var source = m_Sources[i];
                float2 start = source.Origin - origin;
                float2 end = start + source.Direction * source.Reach;
                float2 lateral = Across(source.Direction);
                float2 near = lateral * (0.5f * source.Diameter);
                float2 far = lateral * (0.5f * WindFarm.WakeWidth(source.Diameter, source.Reach));
                float2 p0 = Project(start - near, heading, across);
                float2 p1 = Project(start + near, heading, across);
                float2 p2 = Project(end - far, heading, across);
                float2 p3 = Project(end + far, heading, across);
                bounds[i] = (math.min(math.min(p0, p1), math.min(p2, p3)), math.max(math.max(p0, p1), math.max(p2, p3)));
                low = math.min(low, bounds[i].Low);
                high = math.max(high, bounds[i].High);
                yield return 0;
            }

            float2 extent = high - low;
            // Preserve strip width as far as the footprint allows. Use the remaining budget downwind.
            int columns = math.clamp((int)math.ceil(extent.x / m_StripWidth), 1, MaxPatches);
            int rows = math.clamp((int)math.ceil(extent.y / 16f), 1, MaxPatches);
            if (columns * rows > MaxPatches)
            {
                columns = math.max(1, math.min(columns, MaxPatches / math.min(32, rows)));
                rows = math.min(rows, MaxPatches / columns);
            }
            var size = new int2(columns, rows);
            float2 cell = extent / (float2)size;

            var opacity = new float[size.x * size.y];
            for (int i = 0; i < m_Sources.Count; i++)
            {
                var source = m_Sources[i];
                var first = math.max(new int2(0), (int2)math.floor((bounds[i].Low - low) / cell));
                var last = math.min(size - 1, (int2)math.floor((bounds[i].High - low) / cell));
                for (int x = first.x; x <= last.x; x++)
                {
                    for (int y = first.y; y <= last.y; y++)
                    {
                        if ((y - first.y) % 128 == 0)
                            yield return 0;
                        int index = x * size.y + y;
                        if (opacity[index] >= MaxOpacity)
                            continue;
                        float2 start = low + new float2(x * cell.x, y * cell.y);
                        float2 center = (start + math.min(start + cell, high)) * 0.5f;
                        float alpha = source.Opacity(origin + across * center.x + heading * center.y);
                        opacity[index] = math.min(MaxOpacity, opacity[index] + (1f - opacity[index]) * alpha);
                    }
                }
            }

            // Limit the slope to two alpha levels in either direction, including the boundary at zero.
            // These passes only lower opacity, so they preserve the occupied footprint of the raster.
            var levels = new byte[opacity.Length];
            for (int i = 0; i < levels.Length; i++)
            {
                if (i % 128 == 0)
                    yield return 0;
                levels[i] = (byte)math.round(opacity[i] / MinOpacity);
            }
            for (int x = 0; x < size.x; x++)
            {
                LimitSlope(levels, x * size.y, size.y, 1);
                yield return 0;
            }
            for (int y = 0; y < size.y; y++)
            {
                LimitSlope(levels, y, size.x, size.y);
                yield return 0;
            }

            var shadowed = includePaths ? new List<int>() : null;
            int maxMergedCells = math.max(1, (int)(160f / cell.y));
            for (int x = 0; x < size.x; x++)
            {
                float left = low.x + x * cell.x;
                float width = math.min(cell.x, high.x - left);
                float2 row = origin + across * (left + 0.5f * width);
                int y = 0;
                while (y < size.y)
                {
                    int index = x * size.y + y;
                    byte level = levels[index];
                    int end = y + 1;
                    while (end < size.y && end - y < maxMergedCells && levels[x * size.y + end] == level)
                        end++;
                    if (level > 0)
                    {
                        Patches.Add(new Patch(row + heading * (low.y + y * cell.y),
                            row + heading * math.min(high.y, low.y + end * cell.y), width,
                            math.min(MaxOpacity, level * MinOpacity)));
                        if (shadowed != null)
                            for (int k = y; k < end; k++)
                                shadowed.Add(x * size.y + k);
                    }
                    y = end;
                    if (index % 128 == 0)
                        yield return 0;
                }
                yield return 0;
            }

            if (shadowed == null)
                yield break;

            if (m_Sources.Count == 1)
            {
                var source = m_Sources[0];
                for (int lane = 0; lane < SingleWakePaths; lane++)
                {
                    float offset = 0.45f * (2f * lane / (SingleWakePaths - 1) - 1f);
                    Paths.Add(new Path(source.Origin, source.Direction, 0.02f * source.StreakReach,
                        (m_G45 ? 1f : 0.95f) * source.StreakReach, offset, source.Diameter));
                }
            }
            else
            {
                int paths = math.min(math.min(MaxVioletPaths, m_Sources.Count * SingleWakePaths), shadowed.Count);
                for (int i = 0; i < paths; i++)
                {
                    int index = shadowed[(int)((i + 0.5f) * shadowed.Count / paths)];
                    int x = index / size.y, y = index % size.y;
                    int first = y, last = y;
                    while (first > 0 && y - first < StreakCells && levels[x * size.y + first - 1] > 0)
                        first--;
                    while (last + 1 < size.y && last - y < StreakCells && levels[x * size.y + last + 1] > 0)
                        last++;
                    float left = low.x + x * cell.x;
                    float stagger = 0.22f + 0.56f * math.frac(i * 0.618034f);
                    float2 row = origin + across * (left + stagger * math.min(cell.x, high.x - left));
                    Paths.Add(new Path(row, heading, low.y + first * cell.y, math.min(high.y, low.y + (last + 1) * cell.y),
                        0f, diameter));
                    yield return 0;
                }
            }

            // Farthest-first ordering gives each path a fixed distance from the already selected paths.
            // As zoom decreases, closely spaced paths fade before the ones covering the rest of the wake.
            var distances = new float[Paths.Count];
            for (int i = 0; i < distances.Length; i++)
                distances[i] = float.PositiveInfinity;
            int next = Paths.Count / 2;
            for (int i = 0; i < Paths.Count; i++)
            {
                var path = Paths[next];
                var middle = path.Point(0.5f);
                Paths[next] = Paths[i];
                Paths[i] = path.WithSeparation(math.sqrt(distances[next]));
                distances[next] = distances[i];
                next = i + 1;
                for (int j = i + 1; j < Paths.Count; j++)
                {
                    distances[j] = math.min(distances[j], math.lengthsq(Paths[j].Point(0.5f) - middle));
                    if (distances[j] > distances[next])
                        next = j;
                }
                yield return 0;
            }
        }

        private static void LimitSlope(byte[] levels, int start, int count, int stride)
        {
            for (int direction = 0; direction < 2; direction++)
            {
                int index = direction == 0 ? start : start + (count - 1) * stride;
                int step = direction == 0 ? stride : -stride;
                byte previous = 0;
                for (int i = 0; i < count; i++, index += step)
                    previous = levels[index] = (byte)math.min(levels[index], previous + MaxLevelStep);
            }
        }

        private static float2 Across(float2 heading) => new float2(-heading.y, heading.x);

        private static float2 Project(float2 offset, float2 heading, float2 across) =>
            new float2(math.dot(offset, across), math.dot(offset, heading));

        private static float StripWidth(float spacing) => math.max(NormalStripWidth, spacing * 0.25f);
    }
}
