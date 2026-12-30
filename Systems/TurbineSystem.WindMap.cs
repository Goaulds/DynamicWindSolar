using System;
using System.Collections.Generic;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private EntityQuery m_WindMapReadDependencies;

        internal NativeList<Entity> CaptureWindMapSites(out JobHandle handle) =>
            m_Turbines.ToEntityListAsync(Allocator.Persistent, out handle);

        internal void CompleteWindMapSiteReads()
        {
            m_Turbines.CompleteDependency();
            m_WindMapReadDependencies.CompleteDependency();
        }

        internal (float RatedWind, (float Height, float Diameter) Rotor) ReadMapRotor(Entity prefab, Entity original, int height)
        {
            if (prefab == Entity.Null)
                return (0f, (height, EstimateRotorDiameter(height)));
            var entities = EntityManager;
            var rated = entities.Exists(original) &&
                UpgradeUtils.TryGetCombinedComponent(entities, original, prefab, out WindPoweredData combined)
                ? combined : entities.GetComponentData<WindPoweredData>(prefab);
            return (rated.m_MaximumWind, WakeDimensions(original, prefab));
        }

        internal sealed class WindMapSampler
        {
            private readonly WindFarm m_Farm = new WindFarm();
            private readonly List<float> m_Activity = new List<float>();
            private readonly Dictionary<int2, (WindSite Site, float Height)> m_GridSites = new();
            private NativeArray<Wind> m_Map;
            private float m_ShadowStrength;
            private float m_Rated, m_Height;
            private bool m_HubHeight, m_UseBuiltWind;
#if TESTCONTROL
            private readonly List<(WindSite Site, float Height)> m_CheckSites = new(3);
#endif

            internal void Clear()
            {
                m_Map = default;
                m_Farm.Clear();
                m_Activity.Clear();
                m_GridSites.Clear();
#if TESTCONTROL
                m_CheckSites.Clear();
#endif
            }

            internal void Begin(NativeArray<Wind> map, bool hubHeight, float shadowStrength, float rated, float height, bool useBuiltWind)
            {
                Clear();
                m_Map = map;
                m_HubHeight = hubHeight;
                m_ShadowStrength = shadowStrength;
                m_Rated = rated;
                m_Height = height;
                m_UseBuiltWind = useBuiltWind;
            }

            internal void Add(TurbineSystem turbines, Entity entity, float spacing, int2 center, Entity placement,
                bool storm, ref TerrainHeightData terrain)
            {
                var entities = turbines.EntityManager;
                if (!entities.Exists(entity) || !turbines.m_Turbines.MatchesIgnoreFilter(entity) ||
                    entities.HasComponent<UnderConstruction>(entity) ||
                    !turbines.TryReadWindSite(entity, m_Map, local: m_ShadowStrength > 0f, out var site) ||
                    site.Production <= 0 || !math.all(math.isfinite(site.Position)))
                    return;

                var cell = (int2)math.round(site.Position.xz / spacing);
                if (m_UseBuiltWind && math.cmax(math.abs(cell - center)) <= WindMapSystem.Radius)
                {
                    float height = ReadHubHeight(entities, site.Prefab);
#if TESTCONTROL
                    if (m_CheckSites.Count < 3)
                        m_CheckSites.Add((site, height));
#endif
                    bool matchingHeight = placement != Entity.Null ? site.Prefab == placement : math.abs(height - m_Height) <= 5f;
                    var point = (float2)cell * spacing;
                    if (matchingHeight && (!m_GridSites.TryGetValue(cell, out var other) ||
                        math.distancesq(site.Position.xz, point) < math.distancesq(other.Site.Position.xz, point)))
                        m_GridSites[cell] = (site, height);
                }

                if (m_ShadowStrength <= 0f || site.Rated <= 0f || math.lengthsq(site.Wind) <= 0f ||
                    ForecastSystem.ReadEfficiency(entities, entity, !site.Active, turbines) == 0f)
                    return;
                float activity = storm ? WakeActivity(turbines.GetStormState(entity)) : 1f;
                if (activity <= 0f)
                    return;
                var position = AtTerrain(site.Position, ref terrain);
                var dimensions = turbines.WakeDimensions(entity, site.Prefab);
                m_Farm.AddMapSource(new WindFarm.Site(entity, position, dimensions, site.Wind, 0f));
                m_Activity.Add(activity);
            }

            internal (float2 Direction, float Speed) Result { get; private set; }

            internal IEnumerable<int> Sample(TurbineSystem turbines, int2 cell, float3 position,
                (float Height, float Diameter) dimensions)
            {
                if (m_GridSites.TryGetValue(cell, out var built))
                {
                    Result = ReadBuilt(turbines, built.Site, built.Height);
                    yield break;
                }

                float2 wind = WindSystemExtension.MeasureWindVector(position, m_Map);
                float2 direction = math.normalizesafe(wind);
                float squared = 0f;
                if (m_Activity.Count > 0 && math.lengthsq(direction) > 0f)
                {
                    int checkedSources = 0;
                    var target = new WindFarm.Site(Entity.Null, position, dimensions, direction, 0f);
                    foreach (int i in m_Farm.Nearby(target))
                    {
                        float deficit = WindFarm.PairDeficit(m_Farm[i], target, direction) * m_Activity[i];
                        squared += deficit * deficit;
                        if (++checkedSources % 32 == 0)
                            yield return 0;
                    }
                }
                var local = new TurbineWind(math.length(wind),
                    WindFarm.CombineDeficits(squared, m_ShadowStrength), 0f, 1f);
                Result = (direction, Speed(local.StormWind, m_Height));
            }

            internal float2 Direction(float3 position) =>
                math.normalizesafe(WindSystemExtension.MeasureWindVector(position, m_Map));

            internal int ShadowSources => m_ShadowStrength > 0f ? m_Activity.Count : 0;

            // Straight behind the turbine, for a rotor at the height of the map.
            internal (float2 Direction, float Diameter) ShadowSource(int index) =>
                (math.normalizesafe(m_Farm[index].Direction), m_Farm[index].Diameter);

            internal float2 ShadowOrigin(int index) => m_Farm[index].Position.xz;

            internal float ShadowDeficit(int index, float3 position, (float Height, float Diameter) dimensions, float2 direction)
            {
                var target = new WindFarm.Site(Entity.Null, position, dimensions, direction, 0f);
                float deficit = WindFarm.PairDeficit(m_Farm[index], target, direction) * m_Activity[index];
                return WindFarm.CombineDeficits(deficit * deficit, m_ShadowStrength);
            }

            // Lost output of the held turbine, as in the placement tooltip. Lost wind when no turbine is held.
            internal float ShadowLoss(float3 position, float deficit) => m_Rated > 0f
                ? new TurbineWind(math.length(WindSystemExtension.MeasureWindVector(position, m_Map)), deficit, 0f, 1f).ShadowLoss(m_Rated)
                : deficit;

            private (float2 Direction, float Speed) ReadBuilt(TurbineSystem turbines, WindSite site, float height)
            {
                // The selected-info panel reads this same snapshot, including its smoothed wake.
                var local = turbines.GetLocalWind(site.Entity, math.length(site.Wind));
                return (math.normalizesafe(site.Wind), Speed(local.StormWind, height));
            }

            private float Speed(float wind, float height) =>
                WindSystemExtension.ToKilometresPerHour(wind * HubHeightMultiplier(height, m_HubHeight));

#if TESTCONTROL
            internal string CheckPanel(TurbineSystem turbines)
            {
                if (!m_UseBuiltWind)
                    return "placement excludes existing wake readings";
                var readings = new List<string>(m_CheckSites.Count);
                foreach (var (site, height) in m_CheckSites)
                {
                    var local = turbines.GetLocalWind(site.Entity, WindSystemExtension.MeasureWind(site.Position, m_Map));
                    float panel = TurbineInfoSection.DisplayedWindSpeed(local, HubHeightMultiplier(height, m_HubHeight));
                    float withoutGust = Speed(local.StormWind, height);
                    float sample = ReadBuilt(turbines, site, height).Speed;
                    readings.Add(FormattableString.Invariant(
                        $"{site.Entity.Index} map={sample:F2} panel={panel:F2} residual without gust={sample - withoutGust:F3}"));
                }
                return readings.Count == 0 ? "no built turbines" : string.Join(", ", readings);
            }
#endif
        }
    }
}
