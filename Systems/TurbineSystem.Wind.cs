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
        internal struct WindSite
        {
            public Entity Entity;
            public Entity Prefab;
            public float3 Position;
            public float2 Wind;
            public float Rated;
            public float BaseRated;
            public int Production;
            public int SolarProduction;
            public bool Active;
        }

        private readonly WindFarm m_WindFarm = new WindFarm();
        private readonly List<WindSite> m_WindSites = new List<WindSite>();
        private readonly Dictionary<Entity, TurbineWind> m_LocalWind = new Dictionary<Entity, TurbineWind>();
        private readonly Dictionary<Entity, StormState> m_UnshadedStorm = new Dictionary<Entity, StormState>();
        private readonly List<Entity> m_Releases = new List<Entity>();
        private readonly HashSet<Entity> m_SeenSites = new HashSet<Entity>();
        private float[] m_WakeActivity = Array.Empty<float>();
        private uint? m_LocalWindFrame;
        private double2 m_GustDrift;
        private bool m_LocalWindFailed;

        internal bool LocalWindEnabled(Settings settings) => !m_LocalWindFailed && TurbineWind.Enabled(settings);

        internal bool PowerBoostEnabled(Settings settings) =>
            !m_LocalWindFailed && settings != null && WindBalance.UsesTrialF(settings, settings.WindBalance);

        internal bool WindOutputEnabled(Settings settings) => LocalWindEnabled(settings) || PowerBoostEnabled(settings);

        internal TurbineWind GetLocalWind(Entity entity, float ambient) =>
            m_LocalWind.TryGetValue(entity, out var wind) ? wind : new TurbineWind(ambient, 0f, 0f, 1f);

        private void ReleaseMissingSites()
        {
            foreach (var entity in m_OutputFactors.Keys)
                if (!m_SeenSites.Contains(entity) && !m_TrackedSolarPlants.Contains(entity))
                    m_Releases.Add(entity);
            foreach (var entity in m_Releases)
                ReleaseOutputFactor(entity);
            m_Releases.Clear();

            foreach (var entity in m_MixedOutput.Keys)
                if (!m_SeenSites.Contains(entity))
                    m_Releases.Add(entity);
            foreach (var entity in m_Releases)
                m_MixedOutput.Remove(entity);
            m_Releases.Clear();

            foreach (var entity in m_LocalWind.Keys)
                if (!m_SeenSites.Contains(entity))
                    m_Releases.Add(entity);
            foreach (var entity in m_Releases)
                m_LocalWind.Remove(entity);
            m_Releases.Clear();

            foreach (var entity in m_UnshadedStorm.Keys)
                if (!m_SeenSites.Contains(entity))
                    m_Releases.Add(entity);
            foreach (var entity in m_Releases)
                m_UnshadedStorm.Remove(entity);
            m_Releases.Clear();
        }

        private void ReleaseOutputFactors(bool keepStorm = false, Cleanup cleanup = null)
        {
            foreach (var entity in m_OutputFactors.Keys)
            {
                float? storm = keepStorm && m_StormLimits.TryGetValue(entity, out var limit) ? limit.State.Factor : null;
                if (storm.HasValue && m_MixedOutput.TryGetValue(entity, out var mixed) && mixed.Site.SolarProduction > 0)
                {
                    try
                    {
                        storm = MixedFactor(mixed.Site, mixed.Site.Wind, new TurbineWind(0f, 0f, 0f, 1f),
                            storm.Value, m_MixedSun, m_MixedSun);
                    }
                    catch (Exception e) when (cleanup != null)
                    {
                        cleanup.Record("separate turbine solar output", e);
                    }
                }
                QueueOutputRestoration(entity, reapply: storm.HasValue, storm);
            }
            m_MixedOutput.Clear();
            m_TrackedSolarPlants.Clear();
            RestoreOutputFactorsAfterSave(cleanup);
        }

        private void ClearLocalWind()
        {
            m_LocalWind.Clear();
            m_UnshadedStorm.Clear();
            m_WindFarm.Clear();
            m_WindSites.Clear();
            m_LocalWindFrame = null;
            m_GustDrift = default;
        }

        private void DisableLocalWind(Exception error)
        {
            if (m_LocalWindFailed)
                return;
            m_LocalWindFailed = true;
            m_LocalWind.Clear();
            m_UnshadedStorm.Clear();
            m_WindFarm.Clear();
            m_LocalWindFrame = null;
            m_GustDrift = default;
            m_SettingsUpdatePending = true;

            var cleanup = new Cleanup();
            cleanup.Run("local wind efficiency", () => ReleaseOutputFactors(cleanup: cleanup));
            cleanup.Record("local wind", error, failure =>
            {
                Mod.Log.Error($"Local turbine wind effects failed. {failure.GetType().FullName}\n" +
                    new System.Diagnostics.StackTrace(failure, false));
                Mod.Notify(NoticeKind.Failure, "Local turbine wind effects were turned off after an error. " +
                    "Create a bug report in Options > Dynamic Wind & Solar.");
            });
            cleanup.Report("Disabling local turbine wind effects");
        }

        private void ReadWindSites(NativeArray<Entity> turbines, NativeArray<Wind> map, bool local, bool output, bool noise)
        {
            m_WindSites.Clear();
            if (local || output || noise)
                EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            if (output)
            {
                EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
                EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            }
            if (local)
                EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            foreach (var entity in turbines)
            {
                if (TryReadWindSite(entity, map, local, out var site, output, noise))
                    m_WindSites.Add(site);
            }
        }

        private bool TryReadWindSite(Entity entity, NativeArray<Wind> map, bool local, out WindSite site, bool output = false, bool noise = false)
        {
            site = default;
            var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (!EntityManager.HasComponent<WindPoweredData>(prefab))
                return false;

            var position = EntityManager.GetComponentData<Transform>(entity).m_Position;
            var wind = EntityManager.GetComponentData<WindPoweredData>(prefab);
            var combined = wind;
            int solar = output && UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out SolarPoweredData solarData)
                ? math.max(0, solarData.m_Production) : 0;
            if ((local || solar > 0 || noise) && UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out WindPoweredData upgraded))
                combined = upgraded;
            site = new WindSite
            {
                Entity = entity,
                Prefab = prefab,
                Position = position,
                Wind = WindSystemExtension.MeasureWindVector(position, map),
                Rated = combined.m_MaximumWind,
                BaseRated = wind.m_MaximumWind,
                Production = combined.m_Production,
                SolarProduction = solar,
                Active = !BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive)
            };
            return true;
        }

        private WindFarm.Geometry PrepareWindFarm(Settings settings, uint frame, bool local, out float blend)
        {
            blend = 1f;
            if (!local)
                return null;

            uint elapsed = m_LocalWindFrame.HasValue ? frame - m_LocalWindFrame.Value : 0;
            blend = !m_LocalWindFrame.HasValue || m_Simulation.selectedSpeed == 0f ? 1f :
                1f - math.exp(-elapsed / (WindSystemExtension.FramesPerDay * (4f / 1440f)));
            m_LocalWindFrame = frame;
            if (settings.LocalGusts && elapsed != 0)
            {
                float2 direction = default;
                foreach (var site in m_WindSites)
                    if (math.all(math.isfinite(site.Wind)))
                        direction += site.Wind;
                // About 25 metres per in-game minute, directed by the wind over the turbines.
                m_GustDrift += (double2)math.normalizesafe(direction) * (elapsed * (25.0 * 1440 / WindSystemExtension.FramesPerDay));
            }

            if (!settings.WindShadow)
                return null;
            var terrain = ReadWakeTerrain();
            m_WindFarm.Begin(WindFarm.UsesG45(settings));
            foreach (var site in m_WindSites)
            {
                var dimensions = WakeDimensions(site.Entity, site.Prefab);
                var position = AtTerrain(site.Position, ref terrain);
                m_WindFarm.Add(new WindFarm.Site(site.Entity, position, dimensions, site.Wind, m_Weather.DirectionChange));
            }
            m_WindFarm.Update();
            if (m_WakeActivity.Length < m_WindSites.Count)
                Array.Resize(ref m_WakeActivity, m_WindSites.Count);
            return m_WindFarm.Live(m_Weather.DirectionChange);
        }

        private TurbineWind SampleLocalWind(Settings settings, WindSite site, uint frame, float deficit, float blend)
        {
            if (settings.WindShadow && m_LocalWind.TryGetValue(site.Entity, out var previous) &&
                previous.G45 == WindFarm.UsesG45(settings))
                deficit = math.lerp(previous.Deficit, deficit, blend);
            return WindAt(settings, site.Position, math.length(site.Wind), deficit, frame, usual: false);
        }

        internal StormState GetUnshadedStorm(Entity entity) =>
            m_UnshadedStorm.TryGetValue(entity, out var state) ? state : StormState.Running;

        private void UpdateUnshadedStorm(WindSite site, float ambient, float cutOut, uint frame, bool enabled)
        {
            if (enabled && site.Active && math.isfinite(ambient) && math.isfinite(cutOut) && cutOut > 0f)
            {
                var state = AdvanceStorm(GetUnshadedStorm(site.Entity), ambient, cutOut, frame);
                if (state.Factor < 1f)
                {
                    m_UnshadedStorm[site.Entity] = state;
                    return;
                }
            }
            m_UnshadedStorm.Remove(site.Entity);
        }

        private TurbineWind WindAt(Settings settings, float3 position, float ambient, float deficit, uint frame, bool usual)
        {
            float gust = !usual && settings.LocalGusts && math.all(math.isfinite(position))
                ? TurbineWind.LocalGust(position.xz, m_GustDrift, frame) : 0f;
            float difference = settings.SmallTurbineDifferences ? TurbineWind.SmallDifference(position) : 1f;
            return new TurbineWind(ambient, deficit, gust, difference, PowerBoostEnabled(settings), WindFarm.UsesG45(settings));
        }

        internal static float WakeActivity(StormState storm, float ambient, float rated, bool g45) =>
            WindFarm.WakeActivity(storm.Stopped ? 0f : storm.Factor, ambient, rated, g45);

        internal bool HasBuiltTurbines(int minimum)
        {
            m_Turbines.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            using var turbines = m_Turbines.ToEntityArray(Allocator.Temp);
            int count = 0;
            foreach (var entity in turbines)
            {
                if (EntityManager.HasComponent<Game.Objects.UnderConstruction>(entity))
                    continue;
                var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (EntityManager.HasComponent<WindPoweredData>(prefab) &&
                    EntityManager.GetComponentData<WindPoweredData>(prefab).m_Production > 0 && ++count >= minimum)
                    return true;
            }
            return false;
        }

        internal bool TryReadWindShadowLoss(out double loss, out double unshaded)
        {
            loss = unshaded = 0;
            if (!WindReady || !m_LocalWindFrame.HasValue)
                return false;

            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            foreach (var site in m_WindSites)
            {
                if (!site.Active || site.Production <= 0 || !EntityManager.Exists(site.Entity))
                    continue;
                float efficiency = ForecastSystem.ReadEfficiency(EntityManager, site.Entity, inactive: false, this);
                if (efficiency == 0f)
                    continue;
                var wind = GetLocalWind(site.Entity, math.length(site.Wind));
                float without = wind.UnshadedFraction(site.Rated) * GetUnshadedStorm(site.Entity).Factor;
                float with = wind.Fraction(site.Rated) * GetStormState(site.Entity).Factor;
                if (!math.isfinite(without) || !math.isfinite(with) || !math.isfinite(efficiency))
                    continue;
                double capacity = site.Production * (double)efficiency;
                unshaded += without * capacity;
                loss += (without - with) * capacity;
            }
            return true;
        }

#if TESTCONTROL
        internal void LogWindFieldTurbines(NativeArray<Wind> oldMap, NativeArray<Wind> newMap, uint frame, float angle)
        {
            var settings = Mod.Options;
            bool local = LocalWindEnabled(settings);
            bool shadow = local && settings.WindShadow;
            float shadowStrength = WindFarm.Strength(settings);
            float cutOutMultiplier = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm)
                ? CutOutMultiplier(settings) : 0f;
            var terrain = shadow ? ReadWakeTerrain() : default;
            CompleteWindMapSiteReads();
            using var entities = m_Turbines.ToEntityArray(Allocator.Temp);
            var sites = new List<WindSite>();
            var efficiencies = new List<float>();
            foreach (Entity entity in entities)
            {
                if (!TryReadWindSite(entity, oldMap, local: true, out var site) || site.Production <= 0)
                    continue;
                sites.Add(site);
                efficiencies.Add(ForecastSystem.ReadEfficiency(EntityManager, entity, !site.Active, this));
            }

            var old = Sample();
            for (int i = 0; i < sites.Count; i++)
            {
                WindSite site = sites[i];
                site.Wind = WindSystemExtension.MeasureWindVector(site.Position, newMap);
                sites[i] = site;
            }
            var updated = Sample();
            for (int i = 0; i < sites.Count; i++)
            {
                Entity entity = sites[i].Entity;
                Mod.Log.Info(FormattableString.Invariant(
                    $"Test control | wind turbine {entity.Index}:{entity.Version} | old/new wind={old[i].Speed:F2}/{updated[i].Speed:F2} km/h, estimated wind output={old[i].Megawatts:F3}/{updated[i].Megawatts:F3} MW"));
            }

            (float Speed, double Megawatts)[] Sample()
            {
                WindFarm.Geometry geometry = null;
                if (shadow)
                {
                    var farm = new WindFarm();
                    farm.Begin(WindFarm.UsesG45(settings));
                    foreach (var site in sites)
                        farm.Add(new WindFarm.Site(site.Entity, AtTerrain(site.Position, ref terrain),
                            WakeDimensions(site.Entity, site.Prefab), site.Wind, angle));
                    farm.Update();
                    geometry = farm.Live(angle);
                }
                var results = new (float, double)[sites.Count];
                var activity = new float[sites.Count];
                for (int step = 0; step < sites.Count; step++)
                {
                    int i = geometry == null ? step : geometry.Order[step];
                    var site = sites[i];
                    float ambient = math.length(site.Wind);
                    var wind = local ? WindAt(settings, site.Position, ambient,
                        geometry?.Deficit(i, activity, shadowStrength) ?? 0f, frame, usual: false) :
                        new TurbineWind(ambient, 0f, 0f, 1f);
                    float cutOut = site.BaseRated * cutOutMultiplier;
                    float factor = cutOut > 0f && math.isfinite(wind.StormWind) ? StormThrottle(wind.StormWind, cutOut) : 1f;
                    float efficiency = efficiencies[i];
                    activity[i] = efficiency > 0f && ambient > 0f && site.Rated > 0f
                        ? WindFarm.WakeActivity(factor, ambient, site.Rated, wind.G45) : 0f;
                    double output = efficiency == 0f ? 0 :
                        site.Production * (double)wind.Fraction(site.Rated) * efficiency * factor / ForecastSystem.UnitsPerMegawatt;
                    results[i] = (WindSystemExtension.ToKilometresPerHour(wind.StormWind * (1f + wind.Gust)), output);
                }
                return results;
            }
        }

        private (bool Differences, bool Gusts, bool Shadow, int Strength, bool Noise)? m_LoggedWindSettings;
        private double? m_WindSummaryAt;

        private struct WindRange
        {
            private float m_Min;
            private float m_Max;
            private double m_Sum;
            private int m_Count;

            internal void Add(float value)
            {
                m_Min = m_Count == 0 ? value : math.min(m_Min, value);
                m_Max = m_Count == 0 ? value : math.max(m_Max, value);
                m_Sum += value;
                m_Count++;
            }

            public override string ToString() => m_Count == 0 ? "n/a" :
                FormattableString.Invariant($"{m_Min:F2}/{m_Sum / m_Count:F2}/{m_Max:F2}");
        }

        internal void ScheduleWindSummary(Settings settings, bool loaded = false)
        {
            var options = (settings.SmallTurbineDifferences, settings.LocalGusts, settings.WindShadow,
                settings.WindShadowStrength, settings.WindDependentNoise);
            if (loaded || m_LoggedWindSettings != options)
            {
                m_LoggedWindSettings = options;
                m_WindSummaryAt = UnityEngine.Time.realtimeSinceStartupAsDouble + 10;
            }
        }

        internal void PollWindSummary()
        {
            if (!m_WindSummaryAt.HasValue || UnityEngine.Time.realtimeSinceStartupAsDouble < m_WindSummaryAt.Value)
                return;
            m_WindSummaryAt = null;
            try
            {
                var map = WindSystemExtension.ReadWindMap(m_Wind);
                m_Turbines.CompleteDependency();
                EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
                EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
                using var turbines = m_Turbines.ToEntityArray(Allocator.Temp);
                EntityManager.CompleteDependencyBeforeRO<PollutionEmitModifier>();
                WindRange differences = default, gusts = default, losses = default, noise = default;
                double withEffects = 0, withoutEffects = 0;
                int count = 0, missingNoiseModifier = 0;
                float2 direction = default;
                foreach (var entity in turbines)
                {
                    var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    if (!EntityManager.HasComponent<WindPoweredData>(prefab))
                        continue;
                    count++;
                    if (!EntityManager.HasComponent<PollutionEmitModifier>(entity))
                        missingNoiseModifier++;
                    else
                    {
                        float factor = ReadNoiseFactor(entity);
                        if (math.isfinite(factor))
                            noise.Add(factor);
                    }
                    var position = EntityManager.GetComponentData<Transform>(entity).m_Position;
                    float2 vector = WindSystemExtension.MeasureWindVector(position, map);
                    var wind = GetLocalWind(entity, math.length(vector));
                    UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out WindPoweredData rated);
                    bool inactive = BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
                    float remaining = ForecastSystem.ReadEfficiency(EntityManager, entity, inactive, this) * GetStormState(entity).Factor;
                    differences.Add(100f * (wind.Difference - 1f));
                    gusts.Add(100f * wind.Gust);
                    losses.Add(remaining == 0f ? 0f : 100f * wind.ShadowLoss(rated.m_MaximumWind));
                    if (math.all(math.isfinite(vector)))
                        direction += vector;
                    if (remaining == 0f)
                        continue;
                    withEffects += rated.m_Production * (double)wind.Fraction(rated.m_MaximumWind) * remaining;
                    withoutEffects += rated.m_Production *
                        (double)TurbineWind.FractionAt(wind.Ambient, rated.m_MaximumWind, 0f, 1f, wind.Boost) * remaining;
                }
                float heading = math.lengthsq(direction) > 0f
                    ? (math.degrees(math.atan2(direction.x, direction.y)) + 360f) % 360f : float.NaN;
                const double units = ForecastSystem.UnitsPerMegawatt;
                Mod.Log.Info(FormattableString.Invariant(
                    $"Turbine wind summary | turbines={count}, min/mean/max difference={differences}%, gust={gusts}%, shadow loss={losses}%, noise factor={noise}, missing noise modifier={missingNoiseModifier}, heading={heading:F1}°, wind output with/without effects={withEffects / units:F2}/{withoutEffects / units:F2} MW (same storm factors)."));
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Could not read the turbine wind summary: {e.GetType().Name}");
            }
        }
#endif
    }
}
