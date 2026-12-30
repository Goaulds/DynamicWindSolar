using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        internal sealed class PlacementWind
        {
            private readonly WindFarm m_Farm = new WindFarm();
            private readonly List<(WindSite Site, float Efficiency, float StormFactor)> m_Sites =
                new List<(WindSite, float, float)>();
            private readonly List<int> m_Neighbours = new List<int>();
            private readonly List<(ArchetypeChunk Chunk, uint Order, uint Position, uint Prefab, uint Building, uint Efficiency, uint Upgrades)>
                m_FarmChunks = new List<(ArchetypeChunk, uint, uint, uint, uint, uint, uint)>();
            private readonly HashSet<ArchetypeChunk> m_ChangedEfficiency = new HashSet<ArchetypeChunk>();
            private List<(Entity Entity, ArchetypeChunk Chunk, Entity Prefab, float3 Position, float Rated, float BaseRated, int Production,
                bool Active, float Efficiency, StormState Storm, (float, float) Dimensions)> m_FarmInputs = new();
            private List<(Entity Entity, ArchetypeChunk Chunk, Entity Prefab, float3 Position, float Rated, float BaseRated, int Production,
                bool Active, float Efficiency, StormState Storm, (float, float) Dimensions)> m_NextFarmInputs = new();
            private readonly HashSet<Entity> m_LastDeleting = new HashSet<Entity>();
            private float[] m_Activity = Array.Empty<float>();
            private uint m_FarmRevision;
            private uint m_LastFarmWindRevision;
            private (float3 Position, Entity Prefab, Entity Original, uint Farm, uint Weather, uint Storm, uint Settings, uint? Outlook, bool Shadow)?
                m_LastEstimateInputs;
            private (float Now, bool InWake, float Usual, double NowMegawatts, double UsualMegawatts, double OtherMegawatts,
                ForecastSystem.PlacementOutlook? Outlook) m_LastEstimate;

            internal void Clear()
            {
                m_Farm.Clear();
                m_Sites.Clear();
                m_Neighbours.Clear();
                m_FarmChunks.Clear();
                m_ChangedEfficiency.Clear();
                if (m_FarmInputs.Count > 0)
                    m_FarmRevision++;
                m_FarmInputs.Clear();
                m_NextFarmInputs.Clear();
                m_LastEstimateInputs = null;
                m_LastDeleting.Clear();
            }

            internal (float Now, bool InWake, float Usual, double NowMegawatts, double UsualMegawatts, double OtherMegawatts,
                ForecastSystem.PlacementOutlook? Outlook) Estimate(
                TurbineSystem turbines, ForecastSystem forecast, Settings settings,
                Entity entity, Entity original, Entity prefab, float3 position, HashSet<Entity> deleting, bool shadow)
            {
                CheckFarmRevision(turbines);
                uint? outlook = forecast.RequestPlacementOutlook(m_FarmRevision);
                var inputs = (position, prefab, original, m_FarmRevision, turbines.m_Weather.WindVersion,
                    turbines.m_PlacementWindRevision, forecast.PlacementSettingsVersion, outlook, shadow);
                if (m_LastEstimateInputs.HasValue && m_LastEstimateInputs.Value.Equals(inputs) && m_LastDeleting.SetEquals(deleting))
                    return m_LastEstimate;

                m_LastEstimate = Calculate(turbines, forecast, settings, entity, original, prefab, position, deleting, shadow);
                m_LastEstimateInputs = inputs;
                m_LastDeleting.Clear();
                m_LastDeleting.UnionWith(deleting);
                return m_LastEstimate;
            }

            private void CheckFarmRevision(TurbineSystem turbines)
            {
                // Change versions let an idle preview skip reading individual buildings.
                var entities = turbines.EntityManager;
                turbines.m_Turbines.CompleteDependency();
                entities.CompleteDependencyBeforeRO<InstalledUpgrade>();
                var transforms = turbines.GetComponentTypeHandle<Transform>(true);
                var prefabs = turbines.GetComponentTypeHandle<PrefabRef>(true);
                var buildings = turbines.GetComponentTypeHandle<Building>(true);
                var efficiencies = turbines.GetBufferTypeHandle<Efficiency>(true);
                var upgrades = turbines.GetBufferTypeHandle<InstalledUpgrade>(true);
                using var chunks = turbines.m_Turbines.ToArchetypeChunkArray(Allocator.Temp);
                bool changed = chunks.Length != m_FarmChunks.Count;
                bool windUpdated = m_LastFarmWindRevision != turbines.m_PlacementWindRevision;
                m_LastFarmWindRevision = turbines.m_PlacementWindRevision;
                m_ChangedEfficiency.Clear();
                for (int i = 0; i < chunks.Length; i++)
                {
                    var chunk = chunks[i];
                    var versions = (Chunk: chunk, Order: chunk.GetOrderVersion(), Position: chunk.GetChangeVersion(ref transforms),
                        Prefab: chunk.GetChangeVersion(ref prefabs), Building: chunk.GetChangeVersion(ref buildings),
                        Efficiency: chunk.GetChangeVersion(ref efficiencies),
                        Upgrades: chunk.Has(ref upgrades) ? chunk.GetChangeVersion(ref upgrades) : 0);
                    if (i == m_FarmChunks.Count)
                        m_FarmChunks.Add(versions);
                    else if (!m_FarmChunks[i].Equals(versions))
                    {
                        var last = m_FarmChunks[i];
                        changed |= !last.Chunk.Equals(chunk) || versions.Order != last.Order ||
                            versions.Position != last.Position || versions.Prefab != last.Prefab ||
                            versions.Building != last.Building || versions.Upgrades != last.Upgrades;
                        if (versions.Efficiency != last.Efficiency)
                            m_ChangedEfficiency.Add(chunk);
                        m_FarmChunks[i] = versions;
                    }
                }
                if (!changed)
                {
                    if (windUpdated || m_ChangedEfficiency.Count > 0)
                        CheckFarmOperatingState(turbines, windUpdated);
                    return;
                }
                m_FarmChunks.RemoveRange(chunks.Length, m_FarmChunks.Count - chunks.Length);

                // A writer can touch a chunk without changing its wake inputs.
                entities.CompleteDependencyBeforeRO<WindPoweredData>();
                m_NextFarmInputs.Clear();
                using var real = turbines.m_Turbines.ToEntityArray(Allocator.Temp);
                foreach (var entity in real)
                {
                    if (!turbines.TryReadWindSite(entity, default, local: true, out var site))
                        continue;
                    float efficiency = ForecastSystem.ReadEfficiency(entities, entity, !site.Active, turbines);
                    var dimensions = turbines.WakeDimensions(entity, site.Prefab);
                    m_NextFarmInputs.Add((entity, entities.GetChunk(entity), site.Prefab, site.Position, site.Rated, site.BaseRated, site.Production,
                        site.Active, efficiency, turbines.GetStormState(entity), dimensions));
                }
                bool different = m_NextFarmInputs.Count != m_FarmInputs.Count;
                for (int i = 0; !different && i < m_FarmInputs.Count; i++)
                    different = !m_NextFarmInputs[i].Equals(m_FarmInputs[i]);
                if (different)
                    m_FarmRevision++;
                (m_FarmInputs, m_NextFarmInputs) = (m_NextFarmInputs, m_FarmInputs);
            }

            private void CheckFarmOperatingState(TurbineSystem turbines, bool windUpdated)
            {
                var entities = turbines.EntityManager;
                bool changed = false;
                for (int i = 0; i < m_FarmInputs.Count; i++)
                {
                    var site = m_FarmInputs[i];
                    float efficiency = m_ChangedEfficiency.Contains(site.Chunk)
                        ? ForecastSystem.ReadEfficiency(entities, site.Entity, !site.Active, turbines) : site.Efficiency;
                    var storm = windUpdated ? turbines.GetStormState(site.Entity) : site.Storm;
                    if (efficiency.Equals(site.Efficiency) && storm.Factor == site.Storm.Factor &&
                        storm.Stopped == site.Storm.Stopped && storm.RestartFrame == site.Storm.RestartFrame)
                        continue;
                    site.Efficiency = efficiency;
                    site.Storm = storm;
                    m_FarmInputs[i] = site;
                    changed = true;
                }
                if (changed)
                    m_FarmRevision++;
            }

            private (float Now, bool InWake, float Usual, double NowMegawatts, double UsualMegawatts, double OtherMegawatts,
                ForecastSystem.PlacementOutlook? Outlook) Calculate(
                TurbineSystem turbines, ForecastSystem forecast, Settings settings, Entity entity, Entity original,
                Entity prefab, float3 position, HashSet<Entity> deleting, bool shadow)
            {
                var entities = turbines.EntityManager;
                entities.CompleteDependencyBeforeRO<InstalledUpgrade>();
                entities.CompleteDependencyBeforeRO<ObjectGeometryData>();
                if (shadow)
                    entities.CompleteDependencyBeforeRO<Efficiency>();
                var wind = entities.GetComponentData<WindPoweredData>(prefab);
                var rated = wind;
                if (entities.Exists(original) &&
                    UpgradeUtils.TryGetCombinedComponent(entities, original, prefab, out WindPoweredData upgraded))
                    rated = upgraded;
                if (rated.m_Production <= 0 || !math.isfinite(rated.m_MaximumWind) || rated.m_MaximumWind <= 0f)
                    return (float.NaN, false, float.NaN, 0, 0, 0, null);

                var terrain = turbines.ReadWakeTerrain();
                position = AtTerrain(position, ref terrain);
                var map = WindSystemExtension.ReadWindMap(turbines.m_Wind);
                float2 vector = WindSystemExtension.MeasureWindVector(position, map);
                if (!math.all(math.isfinite(vector)))
                    return (float.NaN, false, float.NaN, 0, 0, 0, null);
                var weather = turbines.m_Weather;
                float angle = weather.DirectionChange;
                float ambient = math.length(vector);
                float height = ReadHubHeight(entities, prefab);
                float heightMultiplier = HubHeightMultiplier(height, settings.HubHeight);
                float cutOutMultiplier = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm)
                    ? CutOutMultiplier(settings) : 0f;
                var dimensions = shadow ? turbines.WakeDimensions(original, prefab) : (0f, 0f);
                var candidate = new WindFarm.Site(entity, position, dimensions, vector, angle);
                float currentStrength = weather.Strength;
                float baseWind = math.isfinite(currentStrength) && currentStrength > 0f ? ambient / currentStrength : float.NaN;
                var outlook = forecast.GetPlacementOutlook(settings, candidate, baseWind, rated, heightMultiplier,
                    wind.m_MaximumWind * cutOutMultiplier, original, deleting);
                if (!shadow)
                    return (float.NaN, false, float.NaN, 0, 0, 0, outlook);

                var season = weather.ReadSeasonalClimate().Sample(weather.ClimateDate);
                var (prevailingStrength, prevailingAngle) = WeatherModel.PrevailingWind(settings, season);
                float usualRatio = WeatherModel.ClampNonFrontStrength(prevailingStrength) /
                    (math.isfinite(currentStrength) && currentStrength > 0f ? currentStrength : 1f);
                float strength = WindFarm.Strength(settings);
                uint frame = turbines.m_LocalWindFrame ?? weather.LastWindFrame;

                // Refresh the real sites even while paused. The grid and existing pairs are reused as the cursor moves.
                ReadFarm(turbines, map, original, deleting, angle, cutOutMultiplier > 0f, ref terrain);
                m_Neighbours.Clear();
                m_Neighbours.AddRange(m_Farm.Nearby(candidate));
                float nowSquared = 0f, usualSquared = 0f;
                foreach (int i in m_Neighbours)
                {
                    var source = m_Farm[i];
                    var site = m_Sites[i];
                    float speed = math.length(site.Site.Wind) * usualRatio;
                    float usualActivity = site.Efficiency != 0f && speed > 0f && site.Site.Rated > 0f
                        ? SteadyActivity(speed, site.Site.BaseRated * cutOutMultiplier) : 0f;
                    float now = WindFarm.PairDeficit(source, candidate, angle) * m_Activity[i];
                    float usual = WindFarm.PairDeficit(source, candidate, prevailingAngle) * usualActivity;
                    nowSquared += now * now;
                    usualSquared += usual * usual;
                }

                var nowWind = turbines.WindAt(settings, position, ambient,
                    WindFarm.CombineDeficits(nowSquared, strength), frame, usual: false);
                var usualWind = turbines.WindAt(settings, position, ambient * usualRatio,
                    WindFarm.CombineDeficits(usualSquared, strength), frame, usual: true);
                float cutOut = wind.m_MaximumWind * cutOutMultiplier;
                float activity = CurrentActivity(nowWind.StormWind, cutOut, turbines.GetStormState(original), frame);
                float unshaded = CurrentActivity(ambient, cutOut, turbines.GetUnshadedStorm(original), frame);
                double other = activity > 0f
                    ? OtherOutput(turbines, settings, candidate, activity, angle, strength, frame) : 0;
                float shaded = nowWind.Fraction(rated.m_MaximumWind) * activity;
                float usualShaded = usualWind.Fraction(rated.m_MaximumWind) * SteadyActivity(usualWind.StormWind, cutOut);
                double ratedMegawatts = rated.m_Production / ForecastSystem.UnitsPerMegawatt;
                return (TurbineWind.ShadowImpact(nowWind.UnshadedFraction(rated.m_MaximumWind) * unshaded, shaded),
                    nowSquared > 0f,
                    TurbineWind.ShadowImpact(usualWind.UnshadedFraction(rated.m_MaximumWind) * SteadyActivity(usualWind.Ambient, cutOut),
                        usualShaded),
                    ratedMegawatts * shaded, ratedMegawatts * usualShaded,
                    other / ForecastSystem.UnitsPerMegawatt, outlook);
            }

            private void ReadFarm(TurbineSystem turbines, NativeArray<Wind> map, Entity original,
                HashSet<Entity> deleting, float angle, bool stormProtection, ref TerrainHeightData terrain)
            {
                m_Sites.Clear();
                m_Farm.Begin();
                turbines.m_Turbines.CompleteDependency();
                using var real = turbines.m_Turbines.ToEntityArray(Allocator.Temp);
                if (m_Activity.Length < real.Length)
                    Array.Resize(ref m_Activity, real.Length);
                var entities = turbines.EntityManager;
                foreach (var entity in real)
                {
                    if (entity == original || deleting.Contains(entity) ||
                        !turbines.TryReadWindSite(entity, map, local: true, out var site))
                        continue;
                    float efficiency = ForecastSystem.ReadEfficiency(entities, entity, !site.Active, turbines);
                    var storm = stormProtection ? turbines.GetStormState(entity) : StormState.Running;
                    m_Activity[m_Sites.Count] = efficiency != 0f && math.lengthsq(site.Wind) > 0f && site.Rated > 0f
                        ? WakeActivity(storm) : 0f;
                    m_Sites.Add((site, efficiency, storm.Factor));
                    var position = AtTerrain(site.Position, ref terrain);
                    m_Farm.Add(new WindFarm.Site(entity, position, turbines.WakeDimensions(entity, site.Prefab), site.Wind, angle));
                }
                m_Farm.Update();
            }

            private double OtherOutput(TurbineSystem turbines, Settings settings, WindFarm.Site candidate,
                float activity, float angle, float strength, uint frame)
            {
                // Existing turbines keep their current storm limits in both scenarios.
                var baseline = m_Farm.Live(angle);
                double delta = 0;
                foreach (int i in m_Neighbours)
                {
                    var (site, efficiency, storm) = m_Sites[i];
                    if (efficiency == 0f || storm == 0f)
                        continue;
                    float added = WindFarm.PairDeficit(candidate, m_Farm[i], angle) * activity;
                    if (added <= 0f)
                        continue;
                    float squared = baseline.SquaredDeficits(i, m_Activity);
                    float before = WindFarm.CombineDeficits(squared, strength);
                    float after = WindFarm.CombineDeficits(squared + added * added, strength);
                    if (before == after)
                        continue;
                    float ambient = math.length(site.Wind);
                    var without = turbines.WindAt(settings, site.Position, ambient, before, frame, usual: false);
                    var with = new TurbineWind(ambient, after, without.Gust, without.Difference);
                    double output = site.Production * (double)(with.Fraction(site.Rated) - without.Fraction(site.Rated));
                    delta += output * efficiency * storm;
                }
                return delta;
            }

            private static float SteadyActivity(float speed, float cutOut) =>
                math.isfinite(cutOut) && cutOut > 0f ? StormThrottle(speed, cutOut) : 1f;

            private static float CurrentActivity(float speed, float cutOut, StormState previous, uint frame) =>
                speed <= 0f ? 0f : math.isfinite(cutOut) && cutOut > 0f
                    ? AdvanceStorm(previous, speed, cutOut, frame).Factor : 1f;
        }
    }
}
