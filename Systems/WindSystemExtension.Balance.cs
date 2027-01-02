using System;
using System.Collections.Generic;
using System.IO;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class WindSystemExtension
    {
        private readonly struct WaterSeed
        {
            public readonly int Cell;
            public readonly float Level;

            public WaterSeed(int cell, float level)
            {
                Cell = cell;
                Level = level;
            }
        }

        internal const int SurveyGridWidth = 64;
        private EntityQuery m_MapWaterSources;
        private bool m_MeasureWindPending;
        private double m_NextWindSurvey;
        private string m_WindBaselinePath;
        private bool m_SiteTerrainChanged;
        private NativeArray<Wind> m_SiteWind, m_SteadySiteWind;
        private (float Height, bool Hilltop, bool Valley)[] m_SiteTerrain;
        private float m_FlatSiteWind, m_FlatSteadyWind;
        internal uint SiteTerrainVersion { get; private set; }

        internal void RefreshSiteTerrain()
        {
            if (!m_SiteTerrainChanged)
                return;
            m_SiteTerrainChanged = false;
            var terrain = m_WindTerrain.GetHeightData();
            var area = m_WindTerrain.playableArea;
            var corner = m_WindTerrain.playableOffset;
            if (UsableSurveyTerrain(terrain, area, corner))
                SurveyWind(ref terrain, area, corner, default);
        }

        internal (float2 Wind, float FlatWind, bool Hilltop, bool Valley) ReadSiteWind(float3 position, bool compress)
        {
            var field = compress ? m_SiteWind : m_SteadySiteWind;
            if (!field.IsCreated)
                return (m_WindSimulation.constantWind, float.NaN, false, false);
            int cell = ReferenceCell(position, m_Wind.TextureSize.x);
            var terrain = cell >= 0 ? m_SiteTerrain[cell] : default;
            return (MeasureWindVector(position, field), compress ? m_FlatSiteWind : m_FlatSteadyWind, terrain.Hilltop, terrain.Valley);
        }

        // Yearly estimates read the game's own steady wind, before the weather changes its strength and direction.
        // The terrain-only reference stays until the first live map is there, and it can be far off behind a city.
        private void UpdateSiteWind(bool compress, float cosine, float sine)
        {
            ref var reference = ref (compress ? ref m_SiteWind : ref m_SteadySiteWind);
            if (!reference.IsCreated || !m_LandscapeReady || !(Strength > 0f) || reference.Length != m_WindMapCells.Length)
                return;
            m_WindMapJob.Complete();
            using var live = new NativeArray<Wind>(reference.Length, Allocator.Temp);
            float difference = 0f, total = 0f;
            for (int i = 0; i < live.Length; i++)
            {
                float2 wind = RotateWind(m_WindMapCells[i].Written.m_Wind, cosine, -sine) / Strength;
                if (!math.all(math.isfinite(wind)))
                    return;
                var copy = live;
                copy[i] = new Wind { m_Wind = wind };
                difference += math.distance(wind, reference[i].m_Wind);
                total += math.length(reference[i].m_Wind);
            }
            // Small changes of the live map must not restart the yearly estimates.
            if (difference <= 0.02f * total)
                return;
            float flat = SaveSiteWind(ref reference, live, m_WindLandscape, m_WindField[0].Direction, saveTerrain: false);
            if (compress)
                m_FlatSiteWind = flat;
            else
                m_FlatSteadyWind = flat;
            SiteTerrainVersion++;
#if TESTCONTROL
            Mod.Log.Info(System.FormattableString.Invariant($"Test control | site wind updated from the live map, difference={difference / total:P1}"));
#endif
        }

        private float SaveSiteWind(ref NativeArray<Wind> destination, NativeArray<Wind> field,
            NativeArray<LandscapeCell> landscape, float2 direction, bool saveTerrain)
        {
            if (!destination.IsCreated)
                destination = new NativeArray<Wind>(field.Length, Allocator.Persistent);
            destination.CopyFrom(field);
            m_SiteTerrain ??= new (float, bool, bool)[field.Length];
            float heading = math.frac(math.atan2(-direction.y, -direction.x) / (2f * math.PI)) * 8f;
            float2 flat = default;
            for (int i = 0; i < field.Length; i++)
            {
                var cell = landscape[i];
                float lee = cell.Lee(heading);
                if (saveTerrain)
                    m_SiteTerrain[i] = (cell.Height, cell.Crest >= 0.5f, cell.Land > 0f && lee >= 0.5f);
                if (cell.Depth <= TypicalWind.DryDepth)
                    flat += new float2(Cube(math.length(field[i].m_Wind)), 1f) * cell.Flat;
            }
            return flat.y > 0f ? CubeRoot(flat.x / flat.y) : float.NaN;
        }

        private void ResetSiteWind()
        {
            if (m_SiteWind.IsCreated)
                m_SiteWind.Dispose();
            if (m_SteadySiteWind.IsCreated)
                m_SteadySiteWind.Dispose();
            m_SiteTerrain = null;
            m_SiteTerrainChanged = false;
            SiteTerrainVersion++;
        }
        internal float TypicalWindKmH { get; private set; } = float.NaN;
        internal WindBalance Balance(Settings settings) => new WindBalance(settings.WindBalance, TypicalWindKmH, settings.WindStrength);

        private void LoadWindBaseline()
        {
            try
            {
                // The game writes this playthrough ID into save metadata, including autosaves and Save As.
                Guid playthrough = Game.PSI.Telemetry.GetCurrentSession();
                if (playthrough == Guid.Empty)
                    return;
                m_WindBaselinePath = Path.Combine(UnityEngine.Application.persistentDataPath, "ModsData",
                    nameof(DynamicWindSolar), "WindBaselines", playthrough.ToString("N") + ".txt");
                if (File.Exists(m_WindBaselinePath))
                    TypicalWindKmH = WindBaseline.Read(m_WindBaselinePath);
            }
            catch (Exception error)
            {
                Mod.Log.Warn($"Could not read the city's wind baseline. {error}");
            }
        }

        internal void TryMeasureTypicalWind(bool retryAfterLoad = false)
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (!m_MeasureWindPending || now < m_NextWindSurvey)
                return;

            if (!retryAfterLoad)
                m_NextWindSurvey = now + 5;
            bool updateBalance = !math.isfinite(TypicalWindKmH);
#if TESTCONTROL
            var timer = System.Diagnostics.Stopwatch.StartNew();
#endif
            try
            {
                var terrain = m_WindTerrain.GetHeightData(waitForPending: true);
                float2 area = m_WindTerrain.playableArea;
                float2 corner = m_WindTerrain.playableOffset;
                if (!UsableSurveyTerrain(terrain, area, corner))
                    return;

                var surface = updateBalance ? ReadSurveyWater() : default;
                if (updateBalance && !surface.isCreated && retryAfterLoad)
                    return;

                bool needsSiteWind = !m_SiteWind.IsCreated || !m_SteadySiteWind.IsCreated;
                float measured = surface.isCreated || needsSiteWind
                    ? SurveyWind(ref terrain, area, corner, surface, updateSiteWind: needsSiteWind) : float.NaN;
                m_MeasureWindPending = !m_SiteWind.IsCreated || !m_SteadySiteWind.IsCreated ||
                    (updateBalance && !math.isfinite(measured));
                if (updateBalance && math.isfinite(measured))
                {
                    TypicalWindKmH = measured;
                    m_LastWeather = null;
                    TypicalWindKmH = WindBaseline.Store(m_WindBaselinePath, measured);
                }
            }
            catch (Exception error)
            {
                Mod.Log.Warn($"Could not finish the city's wind baseline survey. {error}");
            }
#if TESTCONTROL
            finally
            {
                Mod.Log.Info(FormattableString.Invariant(
                    $"Test control | load wind survey {timer.Elapsed.TotalMilliseconds:F1} ms | cached={!updateBalance}, typical={TypicalWindKmH:F2} km/h, retry={m_MeasureWindPending}"));
            }
#endif
        }

        private WaterSurfaceData<SurfaceWater> ReadSurveyWater()
        {
            var surface = m_WindWater.GetSurfaceData(out var writer);
            if (!m_WindWater.Loaded || !surface.hasDepths || !surface.isCreated ||
                math.any(surface.resolution.xz <= 2) ||
                surface.depths.Length != surface.resolution.x * surface.resolution.z)
                return default;
            writer.Complete();
            return surface;
        }

        private float SurveyWind(ref TerrainHeightData terrain, float2 area, float2 corner,
            WaterSurfaceData<SurfaceWater> surface, bool updateSiteWind = true)
        {
#if TESTCONTROL
            using var timing = new PerfLog.Measure(PerfLog.Detail.SurveyWind);
#endif
            const int maxWidth = 256;
            float2 wind = m_WindSimulation.constantWind;
            float seaLevel = m_WindWater.SeaLevel;
            int2 size = m_Wind.TextureSize;
            if (size.x != size.y || size.x <= 0 || size.x > maxWidth ||
                m_MapWaterSources.CalculateEntityCount() > maxWidth * maxWidth ||
                !math.all(math.isfinite(wind)) || !math.isfinite(seaLevel))
                return float.NaN;

            int length = size.x * size.y;
            using var samples = new NativeArray<float2>(length, Allocator.Temp);
            new SampleLandscapeJob { Terrain = terrain, Samples = samples }.Execute();
            for (int i = 0; i < length; i++)
                if (!math.isfinite(samples[i].x))
                    return float.NaN;

            var water = ReferenceWater(samples, size, seaLevel, ref surface, out bool unconfirmedFlow);
            ApplyReferenceDepths(samples, water);

            using var landscape = new NativeArray<LandscapeCell>(length, Allocator.Temp);
            using var changed = new NativeReference<bool>(Allocator.Temp);
            new BuildLandscapeJob { Samples = samples, Result = landscape, Changed = changed, Size = size, First = true }.Execute();

            // The map's saved boundary wind drives a steady 80 m reference. The live solver grid
            // contains evolving wind and water state, including floods. Use terrain shelter in
            // the prevailing direction and the same terrain shaping used for turbine sites.
            using var field = new NativeArray<Wind>(length, Allocator.Temp);
            using var cells = new NativeArray<WindMapCell>(length, Allocator.Temp);
            using var prevailing = new NativeArray<WindField>(1, Allocator.Temp);
            SeedReferenceWind(field, landscape, wind);
            var shape = new ScaleWindJob
            {
                Map = field, Cells = cells, Field = prevailing, Landscape = landscape, LandscapeWidth = size.x,
                UseLandscape = true, Compress = true, ConstantWind = wind, Strength = 1f, Cosine = 1f,
#if TESTCONTROL
                PrevailingWeight = WindSystemExtension.PrevailingWeight
#endif
            };
            shape.Execute();

            float typicalSpeed = float.NaN;
            if (surface.isCreated)
            {
                var typical = new TypicalWind();
                bool observedWater = false;
                for (int i = 0; i < SurveyGridWidth * SurveyGridWidth; i++)
                {
                    float3 position = SurveyPosition(i, corner, area, ref terrain);
                    int cell = ReferenceCell(position, size.x);
                    if ((uint)cell >= (uint)water.Length)
                        continue;
                    float measuredDepth = SurveyWaterDepth(ref surface, position);
                    if (!math.isfinite(measuredDepth) || !math.isfinite(position.y))
                        continue;
                    observedWater |= measuredDepth > TypicalWind.DryDepth;
                    float depth = math.max(measuredDepth, water[cell] - position.y);
                    float speed = MeasureWind(position, field) * TurbineSystem.WindHeightMultiplier(80f);
                    typical.Add(ToKilometresPerHour(speed), depth);
                }
                if (!unconfirmedFlow || observedWater)
                    typicalSpeed = typical.Speed;
            }

            if (updateSiteWind)
            {
                m_FlatSiteWind = SaveSiteWind(ref m_SiteWind, field, landscape, prevailing[0].Direction, saveTerrain: true);
                SeedReferenceWind(field, landscape, wind);
                shape.Compress = false;
                shape.Execute();
                m_FlatSteadyWind = SaveSiteWind(ref m_SteadySiteWind, field, landscape, prevailing[0].Direction, saveTerrain: false);
                SiteTerrainVersion++;
            }
            return typicalSpeed;
        }

        private static float SurveyWaterDepth(ref WaterSurfaceData<SurfaceWater> surface, float3 position)
        {
            float2 sample = ((position + surface.offset) * surface.scale).xz;
            if (!math.all(math.isfinite(sample)) || math.any(sample < 0f) ||
                math.any(sample >= surface.resolution.xz - 1) || !(surface.scale.y > 0f))
                return float.NaN;
            int2 cell = (int2)math.floor(sample);
            int width = surface.resolution.x;
            int i = cell.x + cell.y * width;
            var depths = surface.depths;
            var nearby = new float4(depths[i].m_Depth, depths[i + 1].m_Depth,
                depths[i + width].m_Depth, depths[i + width + 1].m_Depth);
            // A point next to a wet or invalid sample cannot establish dry land.
            return math.all(math.isfinite(nearby)) ? math.max(0f, math.cmax(nearby)) / surface.scale.y : float.NaN;
        }

        private static void ApplyReferenceDepths(NativeArray<float2> samples, float[] levels)
        {
            for (int i = 0; i < samples.Length; i++)
                samples[i] = new float2(samples[i].x, math.max(0f, levels[i] - samples[i].x));
        }

        private static void SeedReferenceWind(NativeArray<Wind> field, NativeArray<LandscapeCell> landscape, float2 wind)
        {
            float heading = math.frac(math.atan2(-wind.y, -wind.x) / (2f * math.PI)) * 8f;
            for (int i = 0; i < field.Length; i++)
                field[i] = new Wind { m_Wind = (1f - 0.6f * landscape[i].Lee(heading)) * wind };
        }

        private static int ReferenceCell(float3 position, int width)
        {
            int2 cell = WindSystem.GetCell(position, CellMapSystem<Wind>.kMapSize, width);
            return math.any(cell < 0) || math.any(cell >= width) ? -1 : cell.x + width * cell.y;
        }

        // Keep the configured basin model for site shelter. The baseline also checks the game's loaded water depths.
        private float[] ReferenceWater(NativeArray<float2> samples, int2 size, float seaLevel,
            ref WaterSurfaceData<SurfaceWater> surface, out bool unconfirmedFlow)
        {
            var levels = new float[samples.Length];
            var seeds = new List<WaterSeed>();
            for (int i = 0; i < samples.Length; i++)
            {
                levels[i] = float.NegativeInfinity;
                var cell = new int2(i % size.x, i / size.x);
                if ((math.any(cell == 0) || math.any(cell == size - 1)) && samples[i].x < seaLevel)
                    seeds.Add(new WaterSeed(i, seaLevel));
            }

            using var sources = m_MapWaterSources.ToComponentDataArray<WaterSourceData>(Allocator.Temp);
            using var transforms = m_MapWaterSources.ToComponentDataArray<Transform>(Allocator.Temp);
            float edge = 0.5f * CellMapSystem<Wind>.kMapSize;
            bool hasFlow = false, observedFlowWater = false;
            for (int i = 0; i < sources.Length; i++)
            {
                var source = sources[i];
                var position = transforms[i].m_Position;
                if (!math.isfinite(source.m_Height) || !math.isfinite(source.m_Radius) ||
                    !math.all(math.isfinite(position)) || math.cmax(math.abs(position.xz)) > edge + source.m_Radius)
                    continue;

                if (source.m_ConstantDepth <= 0)
                {
                    if (surface.isCreated && source.m_Height > 0f)
                    {
                        hasFlow = true;
                        observedFlowWater |= SurveyWaterDepth(ref surface, position) > TypicalWind.DryDepth;
                    }
                    continue;
                }

                position.xz = math.clamp(position.xz, -edge + 0.01f, edge - 0.01f);
                int cell = ReferenceCell(position, size.x);
                if ((uint)cell < (uint)samples.Length && samples[cell].x < source.m_Height)
                    seeds.Add(new WaterSeed(cell, source.m_Height));
            }
            // An empty snapshot for a map with active flow sources may be from unsettled water.
            unconfirmedFlow = hasFlow && !observedFlowWater;
            seeds.Sort((first, second) => second.Level.CompareTo(first.Level));
            var pending = new Queue<int>();
            foreach (var seed in seeds)
            {
                Flood(seed.Cell, seed.Level);
                while (pending.Count > 0)
                {
                    int cell = pending.Dequeue();
                    if (cell % size.x > 0)
                        Flood(cell - 1, seed.Level);
                    if (cell % size.x < size.x - 1)
                        Flood(cell + 1, seed.Level);
                    if (cell >= size.x)
                        Flood(cell - size.x, seed.Level);
                    if (cell < samples.Length - size.x)
                        Flood(cell + size.x, seed.Level);
                }
            }
            return levels;

            void Flood(int cell, float level)
            {
                if (float.IsNegativeInfinity(levels[cell]) && samples[cell].x < level)
                {
                    levels[cell] = level;
                    pending.Enqueue(cell);
                }
            }
        }

        private static bool UsableSurveyTerrain(TerrainHeightData terrain, float2 size, float2 corner) =>
            terrain.isCreated && terrain.resolution.x > 2 && math.all(math.isfinite(size)) &&
            math.all(math.isfinite(corner)) && math.all(size > 0f);

        private static float3 SurveyPosition(int index, float2 corner, float2 area, ref TerrainHeightData terrain)
        {
            float2 xz = corner + area * ((new float2(index % SurveyGridWidth, index / SurveyGridWidth) + 0.5f) / SurveyGridWidth);
            var position = new float3(xz.x, 0f, xz.y);
            position.y = TerrainUtils.SampleHeight(ref terrain, position);
            return position;
        }
    }
}
