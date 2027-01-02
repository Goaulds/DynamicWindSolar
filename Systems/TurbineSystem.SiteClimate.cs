using System;
using System.Collections.Generic;
using System.Diagnostics;
using Game.Buildings;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private readonly PlacementWind m_PlacementWind = new PlacementWind();
        internal PlacementWind SitePlacement => m_PlacementWind;

        internal (float Site, float Prefab) SiteSpeedMultipliers(Entity entity, Entity prefab, bool heightEnabled) =>
            (HubHeightMultiplier(ReadSiteHeight(entity, prefab), heightEnabled),
                HubHeightMultiplier(ReadHubHeight(EntityManager, prefab), heightEnabled));

        private float AnnualSourceHeightScale(Entity entity, Entity prefab, bool heightEnabled, bool g45)
        {
            // Live and forecast wake activity use the prefab-adjusted thresholds directly.
            if (g45 || !heightEnabled)
                return 1f;
            var heights = SiteSpeedMultipliers(entity, prefab, heightEnabled);
            return heights.Prefab / heights.Site;
        }

        internal sealed partial class PlacementWind
        {
            private readonly bool m_UseInstalledFarm;

            internal PlacementWind(bool useInstalledFarm = false) => m_UseInstalledFarm = useInstalledFarm;

            private const int SiteCacheLimit = 1024;
            private const double ClimateBatchSeconds = 0.0017;
            private readonly WindFarm m_ClimateFarm = new WindFarm();
            private readonly List<(float Wind, float CutOut, float Rated)> m_ClimateSources = new();
            private readonly Dictionary<(float3 Position, Entity Original, float Rated, float CutOut,
                float Height, float Hub, float Diameter, bool Boost), WindSiteClimate> m_ClimateSites = new();
            private readonly Dictionary<(float3 Position, Entity Original, float Rated, float CutOut,
                float Height, float Hub, float Diameter, bool Boost), WindSiteClimate> m_PreviewSites = new();
            private readonly HashSet<Entity> m_ClimateDeleting = new();
            private ClimateActivity m_ClimateActivity, m_PreviewActivity;
            private Entity m_PreviewOriginal;
            private IEnumerator<int> m_ClimateFarmBuild;
            private readonly SiteClimateWork m_PreviewWork = new();
            private readonly SiteClimateWork m_ForecastWork = new();
            private readonly SiteClimateWork m_BuiltPanelWork = new();
            private AnnualWind m_AnnualWind;
            private (WindBalanceMode Mode, float Typical, int Strength, int Variation, int Range, int Offset,
                bool Dynamic, bool Seasonal, bool Fronts, bool Gusts, bool Boost, Entity Climate,
                (float Latitude, float Longitude) Location) m_ClimateWeather;
            private (uint Farm, uint Terrain, float Shadow, float CutOut, bool Height, bool Differences)? m_ClimateVersion;
            private float3? m_PreviewPosition;
            private double m_PreviewSettledAt;
            private int m_ClimatePreparedFrame = -1;
            private int m_PreviewAdvancedFrame = -1;
            internal uint ClimateRevision { get; private set; }
            internal bool ClimateFarmRefreshing => m_ClimateVersion?.Shadow > 0f && m_FarmRead != null;
            internal bool YearReady => m_AnnualWind?.Ready == true &&
                (m_ClimateVersion.Value.Shadow <= 0f || (m_FarmInputs.Ready && m_ClimateFarmBuild == null));
            internal (float Strength, float Angle) PrevailingWeather => (m_AnnualWind.MeanStrength, m_AnnualWind.PrevailingAngle);

            internal sealed class SiteClimateWork
            {
                internal (float3 Position, Entity Original, float Rated, float CutOut,
                    float Height, float Hub, float Diameter, bool Boost) Key;
                internal IEnumerator<int> Batches;
                internal WindSiteClimate Result;

                internal void Clear()
                {
                    Batches?.Dispose();
                    Batches = null;
                }
            }

            internal void ClearSiteClimate()
            {
                m_ClimateFarm.Clear();
                m_ClimateFarmBuild?.Dispose();
                m_ClimateFarmBuild = null;
                m_ClimateSources.Clear();
                m_ClimateSites.Clear();
                m_PreviewSites.Clear();
                m_ClimateDeleting.Clear();
                m_ClimateActivity = m_PreviewActivity = null;
                m_PreviewWork.Clear();
                m_ForecastWork.Clear();
                m_BuiltPanelWork.Clear();
                m_ClimatePreparedFrame = -1;
                m_PreviewAdvancedFrame = -1;
                ClimateRevision++;
                m_AnnualWind = null;
                ClearMapCurves();
                m_ClimateVersion = null;
                m_PreviewPosition = null;
                m_PreviewSettledAt = 0;
            }

            internal WindSiteClimate? ReadSiteClimate(TurbineSystem turbines, Settings settings, Entity prefab, Entity original,
                float3 position, WindPoweredData rated, HashSet<Entity> deleting, out bool pending, long deadline = long.MaxValue)
            {
                pending = false;
                if (settings == null || !ValidSite(position, rated))
                    return null;
                if (!turbines.WindReady)
                {
                    pending = true;
                    return null;
                }

                if (deadline == long.MaxValue)
                    deadline = ClimateDeadline();
                PrepareSiteClimate(turbines, settings, deadline);
                int remaining = int.MaxValue;
                var heights = turbines.SiteSpeedMultipliers(original, prefab, settings.HubHeight);
                return ReadPreparedSiteClimate(turbines, settings, prefab, original, position, rated,
                    heights, ref remaining, out pending, deleting, preview: true, work: m_PreviewWork, deadline: deadline);
            }

            private static bool ValidSite(float3 position, WindPoweredData rated) =>
                rated.m_MaximumWind > 0f && math.isfinite(rated.m_MaximumWind) && math.all(math.isfinite(position));

            internal static long ClimateDeadline(double seconds = ClimateBatchSeconds) =>
                Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * seconds);

            internal void PrepareSiteClimate(TurbineSystem turbines, Settings settings, long deadline)
            {
                int frame = UnityEngine.Time.frameCount;
                if (m_ClimatePreparedFrame == frame && m_ClimateWeather.Mode == settings.WindBalance)
                    return;
                m_ClimatePreparedFrame = frame;
                var weather = turbines.m_Weather;
                weather.RefreshSiteTerrain();
                float cutOutMultiplier = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm)
                    ? CutOutMultiplier(settings) : 0f;
                bool local = turbines.LocalWindEnabled(settings);
                bool gusts = local && settings.LocalGusts;
                bool differences = local && settings.SmallTurbineDifferences;
                var balance = weather.Balance(settings);
                bool trial = balance.UsesTrialF(settings);
                bool boost = turbines.PowerBoostEnabled(settings);
                float shadow = local && settings.WindShadow ? WindFarm.Strength(settings) : 0f;
                bool height = settings.HubHeight && !FeatureFailures.Disabled(Feature.HubHeight);

                var entities = turbines.EntityManager;
                entities.CompleteDependencyBeforeRO<InstalledUpgrade>();
                entities.CompleteDependencyBeforeRO<PrefabRef>();
                entities.CompleteDependencyBeforeRO<Transform>();
                entities.CompleteDependencyBeforeRO<WindPoweredData>();
                if (shadow > 0f)
                {
                    entities.CompleteDependencyBeforeRO<ObjectGeometryData>();
                    CheckFarmRevision(turbines, WindFarm.UsesG45(settings), deadline);
                }
                var version = (shadow > 0f ? FarmRevision : 0u, weather.SiteTerrainVersion,
                    shadow, cutOutMultiplier, height, differences);
                var weatherInputs = (settings.WindBalance, weather.TypicalWindKmH, settings.WindStrength, settings.WindVariation,
                    settings.WindDirectionRange, settings.PrevailingDirectionOffset, settings.DynamicWind, settings.SeasonalWind,
                    settings.WeatherFronts, gusts, boost, weather.ClimateEntity, weather.MapLocation());
                bool weatherChanged = m_AnnualWind == null || !m_ClimateWeather.Equals(weatherInputs);
                if (weatherChanged || m_ClimateVersion != version)
                {
                    m_ClimateSites.Clear();
                    m_PreviewSites.Clear();
                    m_ClimateFarm.Clear();
                    m_ClimateFarmBuild?.Dispose();
                    m_ClimateFarmBuild = null;
                    m_ClimateSources.Clear();
                    m_ClimateActivity = m_PreviewActivity = null;
                    m_PreviewWork.Clear();
                    m_ForecastWork.Clear();
                    m_BuiltPanelWork.Clear();
                    ClimateRevision++;
                    m_ClimateVersion = version;
                    m_PreviewSettledAt = 0;
                    if (weatherChanged)
                    {
                        ClearMapCurves();
                        m_ClimateWeather = weatherInputs;
                        float2 direction = math.normalizesafe(weather.ReadSiteWind(float3.zero, settings.DynamicWind).Wind);
                        // Sample the map's climate by date so a temporary weather override cannot change the year.
                        Func<float, float> sampleClouds = trial ? weather.FutureWeather(settings, null).NaturalCloudAt : null;
                        m_AnnualWind = new AnnualWind(settings, weather.ReadSeasonalClimate(), balance,
                            gusts, direction, sampleClouds, defer: true, boost: boost);
                    }
                    if (shadow > 0f)
                        m_ClimateFarmBuild = BuildClimateFarm(turbines, cutOutMultiplier, height, settings.DynamicWind);
                }
                AdvancePreparedSiteClimate(deadline);
            }

            internal void AdvancePreparedSiteClimate(long deadline)
            {
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    if (m_AnnualWind.Advance())
                        continue;
                    if (m_ClimateFarmBuild == null || !m_FarmInputs.Ready)
                        break;
                    if (m_ClimateFarmBuild.MoveNext())
                        continue;
                    m_ClimateFarmBuild.Dispose();
                    m_ClimateFarmBuild = null;
                }
            }

            internal WindSiteClimate? ReadPreparedSiteClimate(TurbineSystem turbines, Settings settings, Entity prefab,
                Entity original, float3 position, WindPoweredData rated, (float Site, float Prefab) heights,
                ref int remaining, out bool pending,
                HashSet<Entity> deleting = null, bool preview = false, bool allowBoost = true,
                SiteClimateWork work = null, long deadline = long.MaxValue)
            {
                pending = false;
                if (!ValidSite(position, rated))
                    return null;
                if (!YearReady)
                {
                    pending = true;
                    return null;
                }

                var version = m_ClimateVersion.Value;
                float shadow = version.Shadow;
                float heightMultiplier = heights.Site;
                float heightRatio = heights.Prefab / heightMultiplier;
                float cutOut = SiteCutOut(turbines, prefab, heightRatio);
                var dimensions = shadow > 0f ? turbines.WakeDimensions(original, prefab) : (0f, 0f);

                if (preview)
                    SelectClimateExclusions(original, deleting);

                var terrain = shadow > 0f ? turbines.ReadWakeTerrain() : default;
                if (shadow > 0f)
                    position = AtTerrain(position, ref terrain);
                float modelRated = rated.m_MaximumWind * heightRatio;
                if (!(modelRated > 0f) || !math.isfinite(modelRated))
                    return null;
                var keyInputs = (position, original, modelRated, cutOut, heightMultiplier, dimensions.Item1, dimensions.Item2, allowBoost);
                var siteCache = preview ? m_PreviewSites : m_ClimateSites;
                if (siteCache.TryGetValue(keyInputs, out var cached))
                    return cached;

                if (work == null || remaining <= 0 || Stopwatch.GetTimestamp() >= deadline)
                {
                    pending = true;
                    return null;
                }

                if (preview)
                {
                    double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                    if (m_PreviewPosition.HasValue && !m_PreviewPosition.Value.Equals(position))
                    {
                        m_PreviewSettledAt = now + 0.1;
                        m_PreviewWork.Clear();
                    }
                    m_PreviewPosition = position;
                    int frame = UnityEngine.Time.frameCount;
                    if (now < m_PreviewSettledAt || m_PreviewAdvancedFrame == frame || Stopwatch.GetTimestamp() >= deadline)
                    {
                        pending = true;
                        return null;
                    }
                    m_PreviewAdvancedFrame = frame;
                }

                if (work.Batches != null && !work.Key.Equals(keyInputs))
                    work.Clear();
                if (work.Batches != null)
                    return FinishBatches(work, deadline, siteCache, preview, ref remaining, out pending);

                var (wind, flat, hilltop, valley) = turbines.m_Weather.ReadSiteWind(position, settings.DynamicWind);
                float baseWind = math.length(wind);
                if (!math.isfinite(baseWind))
                    return null;
                if (hilltop ? baseWind <= flat : !valley || baseWind >= flat)
                    flat = float.NaN;

                var target = new WindFarm.Site(original, position, dimensions, wind, 0f);
                Func<int, float> deficit = null;
                if (shadow > 0f)
                {
                    var neighbours = new List<int>();
                    FindClimateNeighbours(target, original, deleting, neighbours);
                    if (neighbours.Count > 0)
                    {
                        var farmActivity = ReadClimateActivity(neighbours, shadow, original, deleting, preview,
                            deadline, out pending);
                        if (pending)
                        {
                            remaining = 0;
                            return null;
                        }
                        var angleWakes = new Dictionary<float, List<WindFarm.Wake>>();
                        deficit = sample =>
                        {
                            float angle = m_AnnualWind.WakeAngles[sample];
                            if (!angleWakes.TryGetValue(angle, out var wakes))
                            {
                                angleWakes.Add(angle, wakes = new List<WindFarm.Wake>());
                                float2 direction = WindFarm.Rotate(target.Direction, angle);
                                foreach (int source in neighbours)
                                {
                                    float loss = m_ClimateFarm.PairDeficit(m_ClimateFarm[source], target, direction);
                                    if (loss > 0f)
                                        wakes.Add(new WindFarm.Wake(source, loss));
                                }
                            }
                            float squared = 0f;
                            foreach (var wake in wakes)
                            {
                                float activity = farmActivity?.At(wake.Source, sample) ?? SteadySourceActivity(wake.Source, sample);
                                squared += math.square(wake.Deficit * activity);
                            }
                            return WindFarm.CombineDeficits(squared, shadow);
                        };
                    }
                }

                Func<int, float> gust = m_AnnualWind.Drift == null ? null :
                    sample => TurbineWind.LocalGust(position.xz, m_AnnualWind.Drift[sample], (uint)sample * AnnualWind.StepFrames);
                float difference = version.Differences ? TurbineWind.SmallDifference(position) : 1f;
                work.Key = keyInputs;
                work.Batches = m_AnnualWind.MeasureBatches(baseWind, modelRated, cutOut,
                    WindSystemExtension.ToKilometresPerHour(heightMultiplier), difference, flat, deficit, gust,
                    allowBoost, value => work.Result = value,
                    m_UseInstalledFarm ? AnnualWind.Measurement.Reference : AnnualWind.Measurement.Site);
                return FinishBatches(work, deadline, siteCache, preview, ref remaining, out pending);
            }

            internal float SiteCutOut(TurbineSystem turbines, Entity prefab, float heightRatio)
            {
                float multiplier = m_ClimateVersion.Value.CutOut;
                var entities = turbines.EntityManager;
                return multiplier > 0f && entities.HasComponent<WindPoweredData>(prefab)
                    ? multiplier * entities.GetComponentData<WindPoweredData>(prefab).m_MaximumWind * heightRatio : 0f;
            }

            private void FindClimateNeighbours(WindFarm.Site target, Entity original, HashSet<Entity> deleting, List<int> results)
            {
                foreach (int i in m_ClimateFarm.Nearby(target))
                {
                    var source = m_ClimateFarm[i];
                    if (source.Entity != original && deleting?.Contains(source.Entity) != true &&
                        math.distancesq(target.Position.xz, source.Position.xz) <
                            math.square(WindFarm.Reach(source.Diameter, m_ClimateFarm.G45)))
                        results.Add(i);
                }
            }

            private static WindSiteClimate? FinishBatches(SiteClimateWork work, long deadline,
                Dictionary<(float3 Position, Entity Original, float Rated, float CutOut, float Height,
                    float Hub, float Diameter, bool Boost), WindSiteClimate> cache, bool preview,
                ref int remaining, out bool pending)
            {
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    if (work.Batches.MoveNext())
                        continue;
                    work.Clear();
                    pending = false;
                    if (!math.isfinite(work.Result.Output))
                        return null;
                    if (preview && cache.Count >= SiteCacheLimit)
                        cache.Clear();
                    cache[work.Key] = work.Result;
                    if (remaining != int.MaxValue)
                        remaining--;
                    return work.Result;
                }
                pending = true;
                return null;
            }

            internal void DropForecastWork() => m_ForecastWork.Clear();
            internal void DropBuiltPanelWork() => m_BuiltPanelWork.Clear();

            internal WindSiteClimate? ReadBuiltSiteClimate(TurbineSystem turbines, Settings settings, Entity prefab,
                Entity entity, float3 position, WindPoweredData rated, (float Site, float Prefab) heights,
                out bool pending, bool boost, long deadline, bool selected = false)
            {
                int remaining = 1;
                // The forecast cursor owns this job until its site inputs or the climate revision change.
                if (!selected && m_ForecastWork.Batches != null && m_ForecastWork.Key.Original == entity)
                    return FinishBatches(m_ForecastWork, deadline, m_ClimateSites, false, ref remaining, out pending);
                return ReadPreparedSiteClimate(turbines, settings, prefab, entity, position, rated, heights,
                    ref remaining, out pending, allowBoost: boost, work: selected ? m_BuiltPanelWork : m_ForecastWork,
                    deadline: deadline);
            }

            private IEnumerator<int> BuildClimateFarm(TurbineSystem turbines, float cutOutMultiplier, bool heightEnabled, bool compress)
            {
                m_ClimateFarm.Begin(m_ClimateWeather.Mode != WindBalanceMode.Classic);
                bool stormPossible = false;
                foreach (var site in m_FarmInputs.Inputs)
                {
                    yield return 0;
                    if (!site.Active || site.Production <= 0 || !math.all(math.isfinite(site.Position)))
                        continue;
                    float2 wind = turbines.m_Weather.ReadSiteWind(site.Position, compress).Wind;
                    float speed = math.length(wind);
                    if (!(speed > 0f) || !math.isfinite(speed))
                        continue;
                    float scale = heightEnabled ? site.HeightScale : 1f;
                    m_ClimateSources.Add((speed, cutOutMultiplier * site.BaseRated * scale, site.Rated * scale));
                    stormPossible |= SourceCanThrottle(m_ClimateSources.Count - 1);
                    var terrain = turbines.ReadWakeTerrain();
                    var source = new WindFarm.Site(site.Entity, AtTerrain(site.Position, ref terrain), site.Dimensions, wind, 0f);
                    m_ClimateFarm.AddMapSource(source);
                }
                if (stormPossible)
                {
                    using var pairs = m_ClimateFarm.BuildIndexedPairs();
                    while (pairs.MoveNext())
                        yield return 0;
                }
            }

            private void SelectClimateExclusions(Entity original, HashSet<Entity> deleting)
            {
                if (m_PreviewOriginal == original && (deleting == null ? m_ClimateDeleting.Count == 0 : m_ClimateDeleting.SetEquals(deleting)))
                    return;
                m_PreviewOriginal = original;
                m_PreviewActivity = null;
                m_PreviewSites.Clear();
                m_PreviewWork.Clear();
                m_ClimateDeleting.Clear();
                if (deleting != null)
                    m_ClimateDeleting.UnionWith(deleting);
            }

            private float SteadySourceActivity(int sourceIndex, int sample)
            {
                var source = m_ClimateSources[sourceIndex];
                return WindFarm.WakeActivity(1f, source.Wind * m_AnnualWind.Weather[sample].Strength, source.Rated, m_ClimateFarm.G45);
            }

            private bool SourceCanThrottle(int i)
            {
                var source = m_ClimateSources[i];
                return source.CutOut > 0f && source.Wind * m_AnnualWind.MaxStrength >= ThrottleStart(source.CutOut);
            }

            private ClimateActivity ReadClimateActivity(List<int> neighbours, float shadow, Entity original, HashSet<Entity> deleting,
                bool placement, long deadline, out bool pending)
            {
                pending = false;
                bool stormPossible = false;
                foreach (int source in neighbours)
                    if (SourceCanThrottle(source))
                    {
                        stormPossible = true;
                        break;
                    }
                if (!stormPossible)
                    return null;
                bool exclude = placement && (original != Entity.Null || deleting?.Count > 0);
                ref var activity = ref (exclude ? ref m_PreviewActivity : ref m_ClimateActivity);
                activity ??= new ClimateActivity(this, exclude ? original : default, exclude ? deleting : null);
                pending = !activity.Advance(shadow, deadline);
                return pending ? null : activity;
            }

            private sealed class ClimateActivity
            {
                private readonly PlacementWind m_Sites;
                private readonly float[] m_Activity;
                private readonly AnnualWind.Storm[] m_Storms;
                private readonly bool[] m_Included;
                private readonly bool[] m_Simulated;
                private readonly Entity m_Original;
                private readonly HashSet<Entity> m_Deleting;
                private int m_Sample, m_Source, m_Step;
                private float m_ThrottleStrength = float.PositiveInfinity;
                private bool m_RecoveryPending, m_RecoveryThisSample;
                private WindFarm.Geometry m_Geometry;
                private IEnumerator<int> m_GeometryBuild;
                private readonly float[][] m_History;

                internal ClimateActivity(PlacementWind sites, Entity original, HashSet<Entity> deleting)
                {
                    m_Sites = sites;
                    m_Original = original;
                    m_Deleting = deleting == null ? null : new HashSet<Entity>(deleting);
                    int count = sites.m_ClimateSources.Count;
                    m_Activity = new float[count];
                    m_Storms = new AnnualWind.Storm[count];
                    m_Included = new bool[count];
                    m_History = new float[count][];
                    m_Simulated = new bool[sites.m_AnnualWind.Weather.Length];
                }

                internal bool TracksStorm(int sourceIndex) => m_History[sourceIndex] != null;

                internal float At(int sourceIndex, int sample)
                {
                    if (m_Simulated[sample] && m_History[sourceIndex] is float[] history)
                        return history[sample];
                    return m_Sites.SteadySourceActivity(sourceIndex, sample);
                }

                internal bool Advance(float shadow, long deadline)
                {
                    // Finish each sample in downwind order before resuming the batch.
                    var weather = m_Sites.m_AnnualWind.Weather;
                    while (m_Source < m_History.Length && Stopwatch.GetTimestamp() < deadline)
                    {
                        int i = m_Source++;
                        Entity entity = m_Sites.m_ClimateFarm[i].Entity;
                        if (entity == m_Original || m_Deleting?.Contains(entity) == true)
                            continue;
                        m_Included[i] = true;
                        var source = m_Sites.m_ClimateSources[i];
                        if (m_Sites.SourceCanThrottle(i))
                        {
                            m_ThrottleStrength = math.min(m_ThrottleStrength, ThrottleStart(source.CutOut) / source.Wind);
                            m_Storms[i] = new AnnualWind.Storm(source.CutOut);
                            m_History[i] = new float[weather.Length];
                        }
                    }
                    if (m_Source < m_History.Length)
                        return false;
                    if (float.IsPositiveInfinity(m_ThrottleStrength))
                        return true;
                    while (m_Sample < weather.Length && Stopwatch.GetTimestamp() < deadline)
                    {
                        if (m_Geometry == null)
                        {
                            // Outside the throttle and restart periods all sources have steady activity.
                            if (!m_RecoveryPending && weather[m_Sample].Strength < 0.99999f * m_ThrottleStrength)
                            {
                                m_Sample++;
                                continue;
                            }
                            float angle = m_Sites.m_AnnualWind.WakeAngles[m_Sample];
                            var farm = m_Sites.m_ClimateFarm;
                            if (farm.TryForecastGeometry(angle, out m_Geometry))
                            {
                                m_GeometryBuild?.Dispose();
                                m_GeometryBuild = null;
                            }
                            else
                            {
                                m_GeometryBuild ??= farm.PrepareForecast(angle);
                                if (!AdvanceBatches(ref m_GeometryBuild, deadline))
                                    return false;
                                m_Geometry = farm.Forecast(angle);
                            }
                        }
                        if (!ReadSample(shadow, weather[m_Sample], deadline))
                            return false;
                        m_Simulated[m_Sample] = true;
                        m_RecoveryPending = m_RecoveryThisSample;
                        m_RecoveryThisSample = false;
                        m_Step = 0;
                        m_Geometry = null;
                        m_Sample++;
                    }
                    return m_Sample == weather.Length;
                }

                private bool ReadSample(float shadow, WeatherModel.Sample weather, long deadline)
                {
                    bool g45 = m_Sites.m_ClimateFarm.G45;
                    while (m_Step < m_History.Length)
                    {
                        if ((m_Step & 63) == 0 && Stopwatch.GetTimestamp() >= deadline)
                            return false;
                        int i = m_Geometry.Order[m_Step++];
                        if (!m_Included[i])
                            continue;
                        var source = m_Sites.m_ClimateSources[i];
                        float ambient = source.Wind * weather.Strength;
                        var history = m_History[i];
                        float storm = history == null ? 1f :
                            m_Storms[i].Advance(ambient * (1f - m_Geometry.Deficit(i, m_Activity, shadow)), m_Sample);
                        m_Activity[i] = WindFarm.WakeActivity(storm, ambient, source.Rated, g45);
                        if (history != null)
                        {
                            m_RecoveryThisSample |= m_Storms[i].Stopped || m_Storms[i].Restarting;
                            history[m_Sample] = g45 ? m_Activity[i] : (byte)math.round(m_Activity[i] * 255f) / 255f;
                        }
                    }
                    return true;
                }
            }
        }
    }
}
