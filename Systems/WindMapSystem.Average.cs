using System;
using System.Collections.Generic;
using System.Diagnostics;
using Colossal.UI.Binding;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    internal partial class WindMapSystem
    {
        private WindMapAnnualCache<PictureInputs, (int2 Index, float Spacing), float> m_AnnualCells;
        private TurbineSystem.PlacementWind.MapEstimate m_AnnualEstimate;
        private readonly HashSet<Entity> m_AnnualDeleting = new();
        private readonly Dictionary<int, Entity> m_HeightPrefabs = new();
        private static readonly int[] s_MapHeights = { 32, 75, 145 };
        private const int AnnualPreviewCells = 49;
        private static readonly int2[] s_AnnualOrder = AnnualCellOrder();
        private (int2 Cell, float Spacing) m_AnnualSweepView;
        private int m_AnnualSweep;
        private uint m_AnnualMapVersion;
        private bool? m_UserAverage;
        private (float3 Position, float2 Direction, int Percent)? m_AnnualCursor;

        internal readonly ValueBinding<bool> Average = new("dynamicWindSolar", "windMapAverage", false);
        internal readonly ValueBinding<string> AverageStops = new("dynamicWindSolar", "windMapAverageStops",
            WindMapAnnualScale.Stops);

        internal void SelectMapMode(int mode)
        {
            if (mode == 0 || mode == 1)
            {
                m_UserAverage = mode == 1;
                Average.Update(m_UserAverage.Value);
            }
        }

        private void ResetAverage()
        {
            m_UserAverage = null;
            Average.Update(false);
            m_HeightPrefabs.Clear();
            ReleaseAverageWork();
        }

        private void ReleaseAverageWork()
        {
            m_AnnualCells = null;
            m_AnnualEstimate?.Clear();
            m_AnnualEstimate = null;
            m_Turbines.SitePlacement.ClearMapCurves();
            m_AnnualDeleting.Clear();
            m_AnnualDeleting.TrimExcess();
            m_AnnualSweep = 0;
#if TESTCONTROL
            PerfLog.MapRestarted();
#endif
            m_AnnualCursor = null;
        }

        private bool UpdateAverage(PictureInputs inputs, WindPoweredData rated, (int2 Cell, float Spacing) view,
            Settings settings, long deadline, bool prewarm)
        {
            var (cell, spacing) = view;
            var (prefab, original, _, _) = inputs.Selection;
            var sites = m_Turbines.SitePlacement;
            m_AnnualCells ??= new();
            m_AnnualEstimate ??= new();
            bool exclusionsChanged = !m_AnnualDeleting.SetEquals(m_Deleting);
            if (exclusionsChanged)
            {
                m_AnnualDeleting.Clear();
                m_AnnualDeleting.UnionWith(m_Deleting);
                m_AnnualCells.Clear();
            }
            bool newInputs = m_AnnualCells.Select(inputs) || exclusionsChanged;
            if (newInputs)
            {
                m_AnnualMapVersion++;
                m_AnnualEstimate.SelectInputs(sites.ClimateRevision, original, exclusionsChanged);
            }
            if (newInputs || !m_AnnualSweepView.Equals(view))
            {
                m_AnnualSweepView = view;
                m_AnnualSweep = 0;
#if TESTCONTROL
                PerfLog.MapRestarted();
#endif
            }

            if (!m_AnnualEstimate.Prepare(sites, m_Turbines, prefab, original, rated,
                (inputs.Rating.SiteScale, inputs.Rating.PrefabScale), m_Deleting, deadline))
                return false;
            bool coarseDrawn = m_AnnualSweep == s_AnnualOrder.Length && m_NowFront != null && !m_NowFront.Preview &&
                m_NowFront.AnnualVersion == m_AnnualMapVersion && m_NowFront.Stamp.View.Equals(view);
            if (!m_AnnualEstimate.Refined && (prewarm || coarseDrawn))
            {
                if (!m_AnnualEstimate.Refine(deadline))
                    return false;
                // Keep drawing the coarse picture while its grid is recalculated with the refined curve.
                m_AnnualEstimate.UseRefinedCurve();
                m_AnnualCells.ClearCells();
                m_AnnualMapVersion++;
                m_AnnualSweep = 0;
            }

            int limit = prewarm || m_NowFront != null ? s_AnnualOrder.Length : AnnualPreviewCells;
            if (m_AnnualSweep >= limit)
                return true;
            if (Stopwatch.GetTimestamp() >= deadline)
                return false;
            var terrain = m_Terrain.GetHeightData();
            if (!terrain.isCreated)
                return false;
            while (m_AnnualSweep < limit && Stopwatch.GetTimestamp() < deadline)
            {
                var index = cell + s_AnnualOrder[m_AnnualSweep];
                var key = (index, spacing);
                if (!m_AnnualCells.TryGet(key, out _) && TryMapPoint(index, spacing, out float2 point))
                {
                    var position = TurbineSystem.AtTerrain(new float3(point.x, 0f, point.y), ref terrain);
                    if (!m_AnnualEstimate.TryOutput(sites, m_Turbines, settings, original,
                        position, m_Deleting, deadline, out float percent))
                        break;
                    if (math.isfinite(percent))
                        m_AnnualCells.Store(key, percent);
                }
                m_AnnualSweep++;
            }
#if TESTCONTROL
            PerfLog.MapCells(m_AnnualSweep, s_AnnualOrder.Length);
#endif
            return m_AnnualSweep >= limit;
        }

        private Entity HeightPrefab(int height)
        {
            if (!m_HeightPrefabs.TryGetValue(height, out var prefab))
            {
                prefab = m_Turbines.ReadMapPrefab(height);
                if (prefab != Entity.Null)
                    m_HeightPrefabs.Add(height, prefab);
            }
            return prefab;
        }

        private void UpdateAnnualCursor(TurbineSystem.PlacementWind sites, Settings settings, Entity prefab,
            WindPoweredData rated, long deadline)
        {
            if (m_Placement == Entity.Null || !EntityManager.HasComponent<Transform>(m_Preview))
                return;
            var position = EntityManager.GetComponentData<Transform>(m_Preview).m_Position;
            long cursorDeadline = Math.Min(deadline, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3 / 10000);
            var reading = sites.ReadSiteClimate(m_Turbines, settings, prefab, m_Original,
                position, rated, m_Deleting, out _, deadline: cursorDeadline);
            if (reading.HasValue)
                m_AnnualCursor = (position, m_Turbines.PrevailingMapDirection(position, settings, sites.PrevailingWeather.Angle),
                    reading.Value.OutputPercent);
        }

        private static int2[] AnnualCellOrder()
        {
            var offsets = new int2[MaxStreaks];
            var distances = new int[MaxStreaks];
            int i = 0;
            for (int z = -Radius; z <= Radius; z++)
            for (int x = -Radius; x <= Radius; x++)
            {
                offsets[i] = new int2(x, z);
                distances[i++] = x * x + z * z;
            }
            Array.Sort(distances, offsets);
            return offsets;
        }

        private static bool TryMapPoint(int2 index, float spacing, out float2 point)
        {
            float limit = CellMapSystem<Wind>.kMapSize * 0.5f - spacing * 0.5f;
            float2 jitter = Unity.Mathematics.Random.CreateFromIndex(math.hash(index)).NextFloat2(-0.35f, 0.35f);
            point = ((float2)index + jitter) * spacing;
            return math.cmax(math.abs(point)) <= limit;
        }


        private static float AnnualStreakSpeed(float percent) => math.lerp(15f, 60f, math.saturate(percent / 100f));
    }
}
