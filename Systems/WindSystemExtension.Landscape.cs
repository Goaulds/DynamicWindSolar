using Game.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class WindSystemExtension
    {
        private struct LandscapeCell
        {
            public float Height, Depth, Relief, Offshore, Crest, Hilltop;
            public float4 UpwindFirst, UpwindSecond;

            public float Land => 1f - math.smoothstep(0f, 0.1f, Depth);
            public float Flat => Land * (1f - math.smoothstep(0.10f, 0.60f, Relief));

            private float UpwindHeight(int octant) => octant < 4 ? UpwindFirst[octant] : UpwindSecond[octant - 4];

            public float Lee(float heading)
            {
                int octant = (int)heading & 7;
                float height = math.lerp(UpwindHeight(octant), UpwindHeight((octant + 1) & 7), math.frac(heading));
                return math.smoothstep(8f, 52f, height);
            }
        }

        [BurstCompile]
        private struct SampleLandscapeJob : IJob
        {
            [ReadOnly] public TerrainHeightData Terrain;
            [WriteOnly] public NativeArray<float2> Samples;

            public void Execute()
            {
                for (int i = 0; i < Samples.Length; i++)
                    Samples[i] = new float2(TerrainUtils.SampleHeight(ref Terrain, WindSystem.GetCellCenter(i)), 0f);
            }
        }

        [BurstCompile]
        private struct SampleLandscapeWaterJob : IJob
        {
            [ReadOnly] public WaterSurfaceData<SurfaceWater> Water;
            public NativeArray<float2> Samples;

            public void Execute()
            {
                for (int i = 0; i < Samples.Length; i++)
                {
                    float2 sample = Samples[i];
                    sample.y = math.max(0f, WaterUtils.SampleDepth(ref Water, WindSystem.GetCellCenter(i)));
                    Samples[i] = sample;
                }
            }
        }

        [BurstCompile]
        private struct BuildLandscapeJob : IJob
        {
            [ReadOnly] public NativeArray<float2> Samples;
            [ReadOnly] public NativeArray<LandscapeCell> Previous;
            public NativeArray<LandscapeCell> Result;
            public NativeReference<bool> Changed;
            public int2 Size;
            public bool First;

            public void Execute()
            {
                bool changed = First;
                for (int i = 0; !changed && i < Samples.Length; i++)
                {
                    float depth = Samples[i].y, oldDepth = Previous[i].Depth;
                    changed = math.abs(Samples[i].x - Previous[i].Height) >= 5f ||
                        math.abs(depth - oldDepth) >= 1f ||
                        (depth > 0.1f) != (oldDepth > 0.1f) ||
                        (depth > 1f) != (oldDepth > 1f) || (depth > 2f) != (oldDepth > 2f) ||
                        (depth >= 4f) != (oldDepth >= 4f) ||
                        math.abs(math.min(depth, 0.1f) - math.min(oldDepth, 0.1f)) >= 0.025f;
                }
                Changed.Value = changed;
                if (!changed)
                    return;

                var ranges = new NativeArray<float>(Samples.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                var sea = new NativeArray<byte>(Samples.Length, Allocator.Temp);
                using var queue = new NativeList<int>(Samples.Length, Allocator.Temp);
                for (int i = 0; i < Samples.Length; i++)
                {
                    var point = new int2(i % Size.x, i / Size.x);
                    float height = SurfaceHeight(i);
                    float low = height, high = height, sum = 0f;
                    bool wideWater = Samples[i].y > 2f;
                    for (int z = -2; z <= 2; z++)
                    for (int x = -2; x <= 2; x++)
                    {
                        if (x * x + z * z > 5)
                            continue;
                        int neighbor = GridCell(point + new int2(x, z), Size);
                        float surface = SurfaceHeight(neighbor);
                        low = math.min(low, surface);
                        high = math.max(high, surface);
                        sum += surface;
                        if (math.abs(x) <= 1 && math.abs(z) <= 1)
                            wideWater &= Samples[neighbor].y > 1f;
                    }

                    ranges[i] = high - low;
                    var cell = new LandscapeCell { Height = Samples[i].x, Depth = Samples[i].y };
                    float peak = cell.Land * math.smoothstep(8f, 16f, height - sum / 21f);
                    float nearTop = 1f - math.smoothstep(12f, 28f, high - height);
                    cell.Crest = peak * nearTop;
                    // A hilltop is close to the highest point nearby, in metres on low hills or as a share on high mountains.
                    cell.Hilltop = peak * math.max(nearTop,
                        math.smoothstep(0.6f, 0.85f, (height - low) / math.max(high - low, 1f)));
                    for (int octant = 0; octant < 4; octant++)
                    {
                        int2 step = OctantStep(octant);
                        cell.UpwindFirst[octant] = UpwindHeight(point, step) - height;
                        cell.UpwindSecond[octant] = UpwindHeight(point, -step) - height;
                    }
                    Result[i] = cell;
                    if (wideWater)
                    {
                        bool edge = math.any(point == 0) || math.any(point == Size - 1);
                        sea[i] = edge ? (byte)2 : (byte)1;
                        if (edge)
                            queue.AddNoResize(i);
                    }
                }

                // First find the wide water connected to the map edge.
                for (int i = 0; i < queue.Length; i++)
                {
                    int cell = queue[i];
                    var point = new int2(cell % Size.x, cell / Size.x);
                    for (int axis = 0; axis < 4; axis++)
                    {
                        int neighbor = GridCell(point + CardinalStep(axis), Size);
                        if (sea[neighbor] == 1)
                        {
                            sea[neighbor] = 2;
                            queue.AddNoResize(neighbor);
                        }
                    }
                }

                // Feather through connected water only, so a nearby pond across a dry bank stays sheltered.
                for (int i = 0; i < queue.Length; i++)
                {
                    int cell = queue[i];
                    var point = new int2(cell % Size.x, cell / Size.x);
                    byte level = sea[cell];
                    if (level == 5)
                        continue;
                    for (int axis = 0; axis < 4; axis++)
                    {
                        int neighbor = GridCell(point + CardinalStep(axis), Size);
                        if (sea[neighbor] < 2 && Samples[neighbor].y > 0.1f &&
                            math.abs(SurfaceHeight(cell) - SurfaceHeight(neighbor)) < 2f)
                        {
                            sea[neighbor] = (byte)(level + 1);
                            queue.AddNoResize(neighbor);
                        }
                    }
                }

                for (int i = 0; i < Samples.Length; i++)
                {
                    var point = new int2(i % Size.x, i / Size.x);
                    float range = 0f, connected = 0f;
                    for (int z = -3; z <= 3; z++)
                    for (int x = -3; x <= 3; x++)
                    {
                        int neighbor = GridCell(point + new int2(x, z), Size);
                        int dx = math.abs(x), dz = math.abs(z);
                        if (dx <= 1 && dz <= 1)
                            range += (2 - dx) * (2 - dz) * ranges[neighbor];
                        if (sea[neighbor] == 2)
                            connected += (4 - dx) * (4 - dz);
                    }

                    var cell = Result[i];
                    cell.Relief = math.smoothstep(24f, 125f, range / 16f);
                    if (sea[i] >= 2)
                        cell.Offshore = math.smoothstep(0.02f, 0.85f, connected / 256f) *
                            math.smoothstep(0.1f, 4f, cell.Depth);
                    Result[i] = cell;
                }
                sea.Dispose();
                ranges.Dispose();
            }

            private static int2 OctantStep(int octant) => octant switch
            {
                0 => new int2(1, 0),
                1 => new int2(1, 1),
                2 => new int2(0, 1),
                _ => new int2(-1, 1)
            };

            private static int2 CardinalStep(int axis) =>
                OctantStep(2 * (axis & 1)) * (axis < 2 ? 1 : -1);

            private float SurfaceHeight(int index) => math.csum(Samples[index]);

            private float UpwindHeight(int2 point, int2 step)
            {
                float near = SurfaceHeight(GridCell(point + step, Size));
                float far = SurfaceHeight(GridCell(point + 2 * step, Size));
                return math.max(near, math.lerp(near, far, step.x != 0 && step.y != 0 ? 0.5f : 0.8f));
            }
        }

        private static int GridCell(int2 point, int2 size)
        {
            point = math.clamp(point, 0, size - 1);
            return point.x + point.y * size.x;
        }

        private partial struct ScaleWindJob
        {
            private const int RegionSize = 8;

            private float2 PrepareLandscapeSpeeds(WindField field)
            {
                int2 size = (new int2(LandscapeWidth, Map.Length / LandscapeWidth) + RegionSize - 1) / RegionSize;
                var sums = new NativeArray<float2>(size.x * size.y, Allocator.Temp);
                var references = new NativeArray<float>(sums.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                float2 flatSum = default;
                double target = 0;
                for (int i = 0; i < Map.Length; i++)
                {
                    var cell = Cells[i];
                    float original = math.length(cell.Written.m_Wind);
                    if (math.isfinite(original))
                        target += Landscape[i].Land * (double)Cube(original);
                    float speed = CubeRoot(ShapedCube(cell.Written.m_Wind, field));
                    if (Landscape[i].Land == 0f && math.isfinite(original))
                        speed = math.max(speed, original);
                    var flat = new float2(speed, 1f) * Landscape[i].Flat;
                    int region = i % LandscapeWidth / RegionSize + (i / LandscapeWidth / RegionSize) * size.x;
                    sums[region] += flat;
                    flatSum += flat;
                    cell.Written = new Wind { m_Wind = new float2(speed, 0f) };
                    Cells[i] = cell;
                }

                float typical = flatSum.y > 0f ? flatSum.x / flatSum.y : CubeRoot(field.MeanCube);
                // Neighboring flat samples follow the large-scale pattern. A map-wide prior fills sparse regions.
                for (int i = 0; i < sums.Length; i++)
                {
                    var point = new int2(i % size.x, i / size.x);
                    var sum = new float2(typical, 1f) * 24f;
                    for (int z = -1; z <= 1; z++)
                    for (int x = -1; x <= 1; x++)
                        sum += 0.25f * (2 - math.abs(x)) * (2 - math.abs(z)) * sums[GridCell(point + new int2(x, z), size)];
                    references[i] = math.clamp(sum.x / sum.y, 0.78f * typical, 1.22f * typical);
                }

                float heading = math.frac(math.atan2(-field.Direction.y, -field.Direction.x) / (2f * math.PI)) * 8f;
                double cubeSum = 0, flexibleSum = 0;
                for (int i = 0; i < Map.Length; i++)
                {
                    var cell = Cells[i];
                    var terrain = Landscape[i];
                    var point = (new float2(i % LandscapeWidth, i / LandscapeWidth) + 0.5f) / RegionSize - 0.5f;
                    var origin = (int2)math.floor(point);
                    float2 blend = point - origin;
                    float near = math.lerp(references[GridCell(origin, size)], references[GridCell(origin + new int2(1, 0), size)], blend.x);
                    float far = math.lerp(references[GridCell(origin + new int2(0, 1), size)], references[GridCell(origin + 1, size)], blend.x);
                    float reference = math.lerp(near, far, blend.y);

                    // Use the unrotated prevailing direction so weather turns leave the site gains stable.
                    float windward = 1f - terrain.Lee(heading);
                    float land = terrain.Land;
                    float speed = math.lerp(cell.Written.m_Wind.x, reference, 0.70f * terrain.Flat * windward);
                    speed = math.lerp(speed, math.max(speed, 0.78f * reference), (terrain.Land - terrain.Flat) * windward);
                    // Higher mountains can shelter a hilltop, but it must still beat ordinary flat land.
                    float crest = WindyHilltops ? terrain.Hilltop : terrain.Crest;
                    float hilltopSpeed = WindyHilltops ? math.max(1.22f * reference, 1.15f * typical) : 1.22f * reference;
                    speed = math.lerp(speed, math.max(speed, hilltopSpeed), crest);
                    speed = math.lerp(speed, math.max(speed, 1.10f * reference), terrain.Offshore * windward);

                    // Keep the land's cubic budget, mostly on flat land, with low winds and ridges protected.
                    // The stronger sea wind comes on top, so turbines on land do not pay for it.
                    float flexible = land * (1f - 0.87f * math.max(terrain.Relief, crest)) *
                        math.smoothstep(0.55f * reference, 0.95f * reference, speed);
                    float cube = Cube(speed);
                    cubeSum += land * cube;
                    flexibleSum += land * cube * flexible;
                    cell.Written = new Wind { m_Wind = new float2(cube, flexible) };
                    Cells[i] = cell;
                }

                double shift = flexibleSum > 0 ? math.max(-0.75, (target - cubeSum) / flexibleSum) : 0;
                double balanced = cubeSum + shift * flexibleSum;
                references.Dispose();
                sums.Dispose();
                return new float2((float)shift, balanced > 0 ? (float)(target / balanced) : 1f);
            }
        }

        private TerrainSystem m_WindTerrain;
        private WaterSystem m_WindWater;
        private NativeArray<LandscapeCell> m_WindLandscape, m_NextWindLandscape;
        private NativeArray<float2> m_WindLandscapeSamples;
        private NativeReference<bool> m_LandscapeChanged;
        private JobHandle m_LandscapeJob;
        private bool m_LandscapeReady, m_LandscapePending, m_LandscapeHadWater;
        private uint m_LastLandscapeCheck;
        private double m_NextPausedLandscapeCheck;

        private bool UpdateWindLandscape(int length, bool whilePaused = false)
        {
            if (!m_WindLandscape.IsCreated)
            {
                m_WindLandscape = new NativeArray<LandscapeCell>(length, Allocator.Persistent);
                m_NextWindLandscape = new NativeArray<LandscapeCell>(length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_WindLandscapeSamples = new NativeArray<float2>(length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_LandscapeChanged = new NativeReference<bool>(Allocator.Persistent);
            }

            bool changed = false;
            if (m_LandscapePending)
            {
                if (!m_LandscapeJob.IsCompleted)
                    return false;
                m_LandscapeJob.Complete();
                m_LandscapePending = false;
                changed = m_LandscapeChanged.Value;
                if (changed)
                {
                    (m_WindLandscape, m_NextWindLandscape) = (m_NextWindLandscape, m_WindLandscape);
                    m_LandscapeReady = true;
                    if (m_SiteTerrain != null && !m_SiteTerrainChanged)
                    {
                        for (int i = 0; i < length && !m_SiteTerrainChanged; i++)
                            m_SiteTerrainChanged = math.abs(m_WindLandscape[i].Height - m_SiteTerrain[i].Height) >= 5f;
                    }
                }
            }

            uint frame = m_Simulation.frameIndex;
            if (whilePaused)
            {
                double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                if (now < m_NextPausedLandscapeCheck)
                    return changed;
                m_NextPausedLandscapeCheck = now + 2;
            }
            else if (m_LandscapeReady && frame >= m_LastLandscapeCheck && frame - m_LastLandscapeCheck < 16 * UpdateInterval)
                return changed;
            var terrain = m_WindTerrain.GetHeightData(waitForPending: false);
            var water = m_WindWater.GetSurfaceData(out var waterWriter);
            bool hasWater = water.hasDepths;
            if (!terrain.isCreated || (!hasWater && m_LandscapeHadWater))
                return changed;

            try
            {
                m_LandscapeJob = new SampleLandscapeJob { Terrain = terrain, Samples = m_WindLandscapeSamples }.Schedule();
                m_WindTerrain.AddCPUHeightReader(m_LandscapeJob);
                m_WindTerrain.AddCPUDownsampleHeightReader(m_LandscapeJob);
                if (hasWater)
                {
                    m_LandscapeJob = new SampleLandscapeWaterJob { Water = water, Samples = m_WindLandscapeSamples }
                        .Schedule(JobHandle.CombineDependencies(m_LandscapeJob, waterWriter));
                    m_WindWater.AddSurfaceReader(m_LandscapeJob);
                }
                // A wind update can use the current cache while the next one is being prepared.
                m_LandscapeJob = new BuildLandscapeJob
                {
                    Samples = m_WindLandscapeSamples, Previous = m_WindLandscape, Result = m_NextWindLandscape,
                    Changed = m_LandscapeChanged, Size = m_Wind.TextureSize, First = !m_LandscapeReady || hasWater != m_LandscapeHadWater
                }.Schedule(JobHandle.CombineDependencies(m_LandscapeJob, m_WindMapJob));
            }
            catch
            {
                m_LandscapeJob.Complete();
                throw;
            }
            m_LandscapePending = true;
            m_LandscapeHadWater = hasWater;
            m_LastLandscapeCheck = frame;
            m_NextPausedLandscapeCheck = UnityEngine.Time.realtimeSinceStartupAsDouble + 2;
            JobHandle.ScheduleBatchedJobs();
            return changed;
        }

        private void DisposeWindLandscape()
        {
            m_LandscapeJob.Complete();
            if (m_WindLandscape.IsCreated)
            {
                m_WindLandscape.Dispose();
                m_NextWindLandscape.Dispose();
                m_WindLandscapeSamples.Dispose();
                m_LandscapeChanged.Dispose();
            }
            m_LandscapeReady = m_LandscapePending = m_LandscapeHadWater = false;
            m_NextPausedLandscapeCheck = 0;
        }
    }
}
