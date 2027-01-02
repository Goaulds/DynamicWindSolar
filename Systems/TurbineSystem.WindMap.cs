using System;
using System.Collections.Generic;
using Game.Buildings;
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
        internal uint MapTerrainRevision => m_Weather.SiteTerrainVersion;

        internal NativeList<Entity> CaptureWindMapSites(out JobHandle handle) =>
            m_Turbines.ToEntityListAsync(Allocator.Persistent, out handle);

        internal void CompleteWindMapSiteReads()
        {
            m_Turbines.CompleteDependency();
            m_WindMapReadDependencies.CompleteDependency();
        }

        internal WindPoweredData ReadMapRating(Entity prefab, Entity original)
        {
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            return EntityManager.Exists(original) &&
                UpgradeUtils.TryGetCombinedComponent(EntityManager, original, prefab, out WindPoweredData combined)
                ? combined : EntityManager.GetComponentData<WindPoweredData>(prefab);
        }

        internal Entity ReadMapPrefab(int height)
        {
            using var prefabs = ReadTurbinePrefabs();
            EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            var best = Entity.Null;
            float distance = float.PositiveInfinity;
            foreach (var prefab in prefabs)
            {
                if (EntityManager.GetComponentData<WindPoweredData>(prefab).m_Production <= 0)
                    continue;
                float difference = math.abs(ReadHubHeight(EntityManager, prefab) - height);
                if (difference < distance)
                {
                    best = prefab;
                    distance = difference;
                }
            }
            return best;
        }

        internal float2 PrevailingMapDirection(float3 position, Settings settings, float angle)
        {
            float2 direction = math.normalizesafe(m_Weather.ReadSiteWind(position, settings.DynamicWind).Wind);
            if (math.lengthsq(direction) == 0f)
                direction = math.normalizesafe(m_Weather.ReadSiteWind(float3.zero, settings.DynamicWind).Wind, new float2(0f, 1f));
            return WindFarm.Rotate(direction, angle);
        }

        internal sealed class WindMapSampler
        {
            private readonly WindFarm m_Farm = new WindFarm();
            private readonly List<float> m_Activity = new List<float>();
            private readonly Dictionary<int2, (WindSite Site, float Height, TurbineWind Wind)> m_GridSites = new();
            private NativeArray<Wind> m_Map;
            private float m_ShadowStrength;
            private float m_Rated, m_Height;
            private bool m_HubHeight, m_UseBuiltWind, m_Boost;
            private Settings m_AverageSettings;
            private float m_AnnualStrength, m_AnnualAngle;
#if TESTCONTROL
            private readonly List<(WindSite Site, float Height, TurbineWind Wind)> m_CheckSites = new(3);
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

            internal void Begin(NativeArray<Wind> map, bool hubHeight, float shadowStrength, float rated, float height,
                bool useBuiltWind, bool boost, bool g45, Settings averageSettings, (float Strength, float Angle) prevailing)
            {
                Clear();
                m_Farm.Begin(g45);
                m_Map = map;
                m_HubHeight = hubHeight;
                m_ShadowStrength = shadowStrength;
                m_Rated = rated;
                m_Height = height;
                m_UseBuiltWind = useBuiltWind;
                m_Boost = boost;
                m_AverageSettings = averageSettings;
                (m_AnnualStrength, m_AnnualAngle) = prevailing;
            }

            internal void AddAverage(TurbineSystem turbines, Entity entity, bool storm, ref TerrainHeightData terrain)
            {
                var entities = turbines.EntityManager;
                if (!entities.Exists(entity) || !turbines.m_Turbines.MatchesIgnoreFilter(entity) ||
                    (m_Farm.G45 && entities.HasComponent<UnderConstruction>(entity)) ||
                    !turbines.TryReadWindSite(entity, default, local: true, out var site) ||
                    site.Production <= 0 || !math.all(math.isfinite(site.Position)) || site.Rated <= 0f || !site.Active)
                    return;

                float2 prevailing = turbines.m_Weather.ReadSiteWind(site.Position, m_AverageSettings.DynamicWind).Wind;
                site.Wind = WindFarm.Rotate(prevailing, m_AnnualAngle) * m_AnnualStrength;
                float scale = turbines.AnnualSourceHeightScale(entity, site.Prefab, m_HubHeight, m_Farm.G45);
                float ambient = math.length(site.Wind);
                if (!(ambient > 0f) || !math.isfinite(ambient))
                    return;
                float cutOut = site.BaseRated * scale * CutOutMultiplier(m_AverageSettings);
                float factor = storm && cutOut > 0f ? StormThrottle(ambient, cutOut) : 1f;
                float activity = WindFarm.WakeActivity(factor, ambient, site.Rated * scale, m_Farm.G45);
                if (activity <= 0f)
                    return;
                var position = AtTerrain(site.Position, ref terrain);
                var dimensions = turbines.WakeDimensions(entity, site.Prefab);
                m_Farm.AddMapSource(new WindFarm.Site(entity, position, dimensions, site.Wind, 0f));
                m_Activity.Add(activity);
            }

            internal void AddNow(TurbineSystem turbines, WindMapSite capture, float spacing, int2 center, Entity placement,
                bool storm, NativeArray<RotorUpgrade> upgrades, NativeArray<Efficiency> factors,
                ref TerrainHeightData terrain
#if TESTCONTROL
                , ScreenSiteWeather screens = null
#endif
                )
            {
                var site = capture.Site;
                site.Wind = WindSystemExtension.MeasureWindVector(site.Position, m_Map);
                var cell = (int2)math.round(site.Position.xz / spacing);
                if (m_UseBuiltWind && math.cmax(math.abs(cell - center)) <= WindMapSystem.Radius)
                {
                    float height = ReadHubHeight(turbines.EntityManager, site.Prefab);
                    var local = turbines.GetLocalWind(site.Entity, math.length(site.Wind));
#if TESTCONTROL
                    if (m_CheckSites.Count < 3)
                        m_CheckSites.Add((site, height, local));
#endif
                    bool matchingHeight = placement != Entity.Null ? site.Prefab == placement : math.abs(height - m_Height) <= 5f;
                    var point = (float2)cell * spacing;
                    if (matchingHeight && (!m_GridSites.TryGetValue(cell, out var other) ||
                        math.distancesq(site.Position.xz, point) < math.distancesq(other.Site.Position.xz, point)))
                        m_GridSites[cell] = (site, height, local);
                }

                float ambient = math.length(site.Wind);
                if (m_ShadowStrength <= 0f || !site.Active || site.Rated <= 0f || ambient <= 0f ||
                    ForecastSystem.ReadEfficiency(factors, site.Entity, turbines) == 0f)
                    return;
                float activity = WakeActivity(storm ?
#if TESTCONTROL
                    screens?.Storm(site.Entity) ??
#endif
                    turbines.GetStormState(site.Entity) : StormState.Running,
                    ambient, site.Rated, m_Farm.G45);
                if (activity <= 0f)
                    return;
                var position = AtTerrain(site.Position, ref terrain);
                var dimensions = turbines.WakeDimensions(site.Prefab, upgrades);
                m_Farm.AddMapSource(new WindFarm.Site(site.Entity, position, dimensions, site.Wind, 0f));
                m_Activity.Add(activity);
            }

            internal (float2 Direction, float Speed) Result { get; private set; }

            internal IEnumerable<int> Sample(int2 cell, float3 position,
                (float Height, float Diameter) dimensions)
            {
                if (m_GridSites.TryGetValue(cell, out var built))
                {
                    Result = (math.normalizesafe(built.Site.Wind), Speed(built.Wind.StormWind, built.Height));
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
                        float deficit = m_Farm.PairDeficit(m_Farm[i], target, direction) * m_Activity[i];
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
                float deficit = m_Farm.PairDeficit(m_Farm[index], target, direction) * m_Activity[index];
                return WindFarm.CombineDeficits(deficit * deficit, m_ShadowStrength);
            }

            // Lost output of the held turbine, as in the placement tooltip. Lost wind when no turbine is held.
            internal float ShadowLoss(TurbineSystem turbines, float3 position, float deficit)
            {
                if (m_Rated <= 0f)
                    return deficit;
                float ambient = m_AverageSettings == null
                    ? math.length(WindSystemExtension.MeasureWindVector(position, m_Map))
                    : math.length(turbines.m_Weather.ReadSiteWind(position, m_AverageSettings.DynamicWind).Wind) * m_AnnualStrength;
                return new TurbineWind(ambient, deficit, 0f, 1f, m_Boost, m_Farm.G45).ShadowLoss(m_Rated);
            }

            private float Speed(float wind, float height) =>
                WindSystemExtension.ToKilometresPerHour(wind * HubHeightMultiplier(height, m_HubHeight));

#if TESTCONTROL
            internal string CheckPanel(TurbineSystem turbines)
            {
                if (!m_UseBuiltWind)
                    return "placement excludes existing wake readings";
                var readings = new List<string>(m_CheckSites.Count);
                foreach (var (site, height, captured) in m_CheckSites)
                {
                    var local = turbines.GetLocalWind(site.Entity, WindSystemExtension.MeasureWind(site.Position, m_Map));
                    float panel = TurbineInfoSection.DisplayedWindSpeed(local, HubHeightMultiplier(height, m_HubHeight));
                    float withoutGust = Speed(local.StormWind, height);
                    float sample = Speed(captured.StormWind, height);
                    readings.Add(FormattableString.Invariant(
                        $"{site.Entity.Index} map={sample:F2} panel={panel:F2} residual without gust={sample - withoutGust:F3}"));
                }
                return readings.Count == 0 ? "no built turbines" : string.Join(", ", readings);
            }
#endif
        }
    }
}
