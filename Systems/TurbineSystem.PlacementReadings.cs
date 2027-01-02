using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        internal sealed class PlacementReadings
        {
            private readonly WindFarm m_Farm = new WindFarm();
            private readonly List<(WindSite Site, float Efficiency, float StormFactor)> m_Sites = new();
            private readonly List<int> m_Neighbours = new();
            private readonly HashSet<Entity> m_LastDeleting = new();
            private float[] m_Activity = Array.Empty<float>();
            private (Entity Prefab, Entity Original, float3 Position, uint Settings)? m_LastSite;
            private uint? m_LastOutlook;
            private double m_SettledAt, m_RefreshAt;
            private (float Now, float Usual, double NowMegawatts, double UsualMegawatts, double OtherMegawatts,
                float RotorWind, ForecastSystem.PlacementOutlook? Outlook)? m_LastReadings;

            internal void Clear()
            {
                m_Farm.Clear();
                m_Sites.Clear();
                m_Neighbours.Clear();
                m_LastDeleting.Clear();
                m_LastSite = null;
                m_LastReadings = null;
            }

            internal (float Now, float Usual, double NowMegawatts, double UsualMegawatts, double OtherMegawatts,
                float RotorWind, ForecastSystem.PlacementOutlook? Outlook)? Read(
                TurbineSystem turbines, ForecastSystem forecast, Settings settings, Entity preview, Entity original,
                Entity prefab, float3 position, HashSet<Entity> deleting)
            {
                uint? outlook = forecast.RequestTurbineOutlook();
                double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                var site = (prefab, original, position, forecast.PlacementSettingsVersion);
                if (!m_LastSite.HasValue || !m_LastSite.Value.Equals(site) || !m_LastDeleting.SetEquals(deleting))
                {
                    m_SettledAt = m_LastSite.HasValue ? now + 0.1 : now;
                    m_LastSite = site;
                    m_LastDeleting.Clear();
                    m_LastDeleting.UnionWith(deleting);
                    m_LastReadings = null;
                }
                if (now < m_SettledAt)
                    return null;
                if (!m_LastReadings.HasValue || m_LastOutlook != outlook || now >= m_RefreshAt)
                {
                    bool shadow = settings.WindShadow && turbines.LocalWindEnabled(settings);
                    m_LastReadings = Calculate(turbines, forecast, settings, preview, original, prefab, position, deleting, shadow);
                    m_LastOutlook = outlook;
                    m_RefreshAt = now + 1;
                }
                return m_LastReadings;
            }

            private (float Now, float Usual, double NowMegawatts, double UsualMegawatts, double OtherMegawatts,
                float RotorWind, ForecastSystem.PlacementOutlook? Outlook) Calculate(
                TurbineSystem turbines, ForecastSystem forecast, Settings settings, Entity entity, Entity original,
                Entity prefab, float3 position, HashSet<Entity> deleting, bool shadow)
            {
                var entities = turbines.EntityManager;
                entities.CompleteDependencyBeforeRO<InstalledUpgrade>();
                entities.CompleteDependencyBeforeRO<ObjectGeometryData>();
                bool moving = entities.Exists(original);
                if (shadow || moving)
                    entities.CompleteDependencyBeforeRO<Efficiency>();
                float efficiency = 1f;
                if (moving)
                {
                    entities.CompleteDependencyBeforeRO<Building>();
                    bool inactive = entities.HasComponent<Building>(original) &&
                        BuildingUtils.CheckOption(entities.GetComponentData<Building>(original), BuildingOption.Inactive);
                    efficiency = ForecastSystem.ReadEfficiency(entities, original, inactive, turbines);
                }
                var wind = entities.GetComponentData<WindPoweredData>(prefab);
                var rated = wind;
                if (moving &&
                    UpgradeUtils.TryGetCombinedComponent(entities, original, prefab, out WindPoweredData upgraded))
                    rated = upgraded;
                if (rated.m_Production <= 0 || !math.isfinite(rated.m_MaximumWind) || rated.m_MaximumWind <= 0f)
                    return (float.NaN, float.NaN, 0, 0, 0, float.NaN, null);

                var terrain = turbines.ReadWakeTerrain();
                position = AtTerrain(position, ref terrain);
                var map = WindSystemExtension.ReadWindMap(turbines.m_Wind);
                float2 vector = WindSystemExtension.MeasureWindVector(position, map);
                if (!math.all(math.isfinite(vector)))
                    return (float.NaN, float.NaN, 0, 0, 0, float.NaN, null);
                var weather = turbines.m_Weather;
                float angle = weather.DirectionChange;
                float ambient = math.length(vector);
                float height = turbines.ReadSiteHeight(original, prefab);
                float heightMultiplier = HubHeightMultiplier(height, settings.HubHeight);
                float cutOutMultiplier = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm)
                    ? CutOutMultiplier(settings) : 0f;
                var dimensions = shadow ? turbines.WakeDimensions(original, prefab) : (0f, 0f);
                var candidate = new WindFarm.Site(entity, position, dimensions, vector, angle);
                float currentStrength = weather.Strength;
                float baseWind = math.isfinite(currentStrength) && currentStrength > 0f ? ambient / currentStrength : float.NaN;
                float cutOut = wind.m_MaximumWind * cutOutMultiplier *
                    HubHeightMultiplier(ReadHubHeight(entities, prefab), settings.HubHeight) / heightMultiplier;
                uint frame = turbines.m_LocalWindFrame ?? weather.LastWindFrame;
                double ratedMegawatts = rated.m_Production / ForecastSystem.UnitsPerMegawatt;
                var outlook = forecast.GetPlacementOutlook(settings, candidate, baseWind, rated, heightMultiplier, cutOut,
                    original, deleting, efficiency);
                if (!shadow)
                {
                    var siteWind = turbines.WindOutputEnabled(settings)
                        ? turbines.WindAt(settings, position, ambient, 0f, frame, usual: false)
                        : new TurbineWind(ambient, 0f, 0f, 1f);
                    double output = ratedMegawatts * efficiency * siteWind.Fraction(rated.m_MaximumWind) *
                        CurrentActivity(siteWind.StormWind, cutOut, turbines.GetStormState(original), frame);
                    return (float.NaN, float.NaN, output, 0, 0,
                        TurbineInfoSection.DisplayedWindSpeed(siteWind, heightMultiplier), outlook);
                }

                var season = weather.ReadSeasonalClimate().Sample(weather.ClimateDate);
                var (prevailingStrength, prevailingAngle) = WeatherModel.PrevailingWind(settings, season, weather.Balance(settings));
                float usualRatio = prevailingStrength /
                    (math.isfinite(currentStrength) && currentStrength > 0f ? currentStrength : 1f);
                float strength = WindFarm.Strength(settings);

                // Refresh the real sites even while paused. The grid and existing pairs are reused as the cursor moves.
                bool g45 = WindFarm.UsesG45(settings);
                ReadFarm(turbines, map, original, deleting, angle, cutOutMultiplier > 0f, g45, ref terrain);
                m_Neighbours.Clear();
                m_Neighbours.AddRange(m_Farm.Nearby(candidate));
                float nowSquared = 0f, usualSquared = 0f;
                foreach (int i in m_Neighbours)
                {
                    var source = m_Farm[i];
                    var site = m_Sites[i];
                    float speed = math.length(site.Site.Wind) * usualRatio;
                    float usualActivity = site.Efficiency != 0f && speed > 0f && site.Site.Rated > 0f
                        ? WindFarm.WakeActivity(SteadyActivity(speed, site.Site.BaseRated * cutOutMultiplier),
                            speed, site.Site.Rated, g45) : 0f;
                    float now = m_Farm.PairDeficit(source, candidate, angle) * m_Activity[i];
                    float usual = m_Farm.PairDeficit(source, candidate, prevailingAngle) * usualActivity;
                    nowSquared += now * now;
                    usualSquared += usual * usual;
                }

                var nowWind = turbines.WindAt(settings, position, ambient,
                    WindFarm.CombineDeficits(nowSquared, strength), frame, usual: false);
                var usualWind = turbines.WindAt(settings, position, ambient * usualRatio,
                    WindFarm.CombineDeficits(usualSquared, strength), frame, usual: true);
                float activity = CurrentActivity(nowWind.StormWind, cutOut, turbines.GetStormState(original), frame);
                float unshaded = CurrentActivity(ambient, cutOut, turbines.GetUnshadedStorm(original), frame);
                double other = activity > 0f && efficiency != 0f
                    ? OtherOutput(turbines, settings, candidate,
                        WindFarm.WakeActivity(activity, ambient, rated.m_MaximumWind, g45), angle, strength, frame) : 0;
                float shaded = nowWind.Fraction(rated.m_MaximumWind) * activity;
                float usualShaded = usualWind.Fraction(rated.m_MaximumWind) * SteadyActivity(usualWind.StormWind, cutOut);
                return (TurbineWind.ShadowImpact(nowWind.UnshadedFraction(rated.m_MaximumWind) * unshaded, shaded),
                    TurbineWind.ShadowImpact(usualWind.UnshadedFraction(rated.m_MaximumWind) * SteadyActivity(usualWind.Ambient, cutOut),
                        usualShaded),
                    ratedMegawatts * efficiency * shaded, ratedMegawatts * efficiency * usualShaded,
                    other / ForecastSystem.UnitsPerMegawatt,
                    TurbineInfoSection.DisplayedWindSpeed(nowWind, heightMultiplier), outlook);
            }

            private void ReadFarm(TurbineSystem turbines, NativeArray<Wind> map, Entity original,
                HashSet<Entity> deleting, float angle, bool stormProtection, bool g45, ref TerrainHeightData terrain)
            {
                m_Sites.Clear();
                m_Farm.Begin(g45);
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
                    float ambient = math.length(site.Wind);
                    m_Activity[m_Sites.Count] = efficiency != 0f && ambient > 0f && site.Rated > 0f
                        ? WakeActivity(storm, ambient, site.Rated, g45) : 0f;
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
                    float added = m_Farm.PairDeficit(candidate, m_Farm[i], angle) * activity;
                    if (added <= 0f)
                        continue;
                    float squared = baseline.SquaredDeficits(i, m_Activity);
                    float before = WindFarm.CombineDeficits(squared, strength);
                    float after = WindFarm.CombineDeficits(squared + added * added, strength);
                    if (before == after)
                        continue;
                    float ambient = math.length(site.Wind);
                    var without = turbines.WindAt(settings, site.Position, ambient, before, frame, usual: false);
                    var with = new TurbineWind(ambient, after, without.Gust, without.Difference, without.Boost, without.G45);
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
