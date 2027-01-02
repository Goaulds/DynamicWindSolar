using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem : GameSystemBase, IPreSerialize
    {
        internal const int UpdateInterval = 128;
        private const int MaxWindDeferrals = 2;
        private const int InvalidReadingLimit = 3;
        private const float ReferenceHubHeight = 80f;
        private const float HeightExponent = 1f / 7f;

        private struct StormLimit
        {
            public StormState State;
            public int InvalidReadings;
        }

        private enum StormRelease { None, InvalidReading, Inactive }

        private sealed class OutputRestoration
        {
            public int Failures;
            public bool Reapply;
            public bool ReleasedForSave;
            public float? Multiplier;
        }

        private struct RotorLimit
        {
            public float? TargetSpeed;
            public float BoneFactor;
            public int InvalidReadings;
            public bool WindOnly;
        }

        private struct RotorBoneOverride
        {
            public int Index;
            public BoneType OriginalType;
            public BoneType WrittenType;
            public float OriginalSpeed;
            public float WrittenSpeed;
        }

        private struct RotorSample
        {
            public double TotalWindRaw;
            public double TotalEfficiencyRaw;
            public double TotalTarget;
            public double MaxWindRaw;
            public double MaxEfficiencyRaw;
            public float MaxTarget;
            public int Count;
            public bool Invalid;
            public bool RequiresEfficiency;
            public bool StormBraking;

            public void Include(RotorSample sample)
            {
                TotalWindRaw += sample.TotalWindRaw;
                TotalEfficiencyRaw += sample.TotalEfficiencyRaw;
                TotalTarget += sample.TotalTarget;
                MaxWindRaw = math.max(MaxWindRaw, sample.MaxWindRaw);
                MaxEfficiencyRaw = math.max(MaxEfficiencyRaw, sample.MaxEfficiencyRaw);
                MaxTarget = math.max(MaxTarget, sample.MaxTarget);
                Count += sample.Count;
                Invalid |= sample.Invalid;
                RequiresEfficiency |= sample.RequiresEfficiency;
                StormBraking |= sample.StormBraking;
            }
        }

        private struct StormEvents
        {
            public int Count;
            public int MeasuredCount;
            public float MinWind;
            public float MaxWind;

            public void Add(float wind)
            {
                Count++;
                if (!math.isfinite(wind))
                    return;

                MinWind = MeasuredCount == 0 ? wind : math.min(MinWind, wind);
                MaxWind = MeasuredCount == 0 ? wind : math.max(MaxWind, wind);
                MeasuredCount++;
            }

            public string DescribeWind()
            {
                if (MeasuredCount == 0)
                    return "unknown";

                float min = WindSystemExtension.ToKilometresPerHour(MinWind);
                float max = WindSystemExtension.ToKilometresPerHour(MaxWind);
                return MinWind == MaxWind ? $"{min:F0} km/h" : $"{min:F0}–{max:F0} km/h";
            }
        }

        private WindSystem m_Wind;
        private TerrainSystem m_Terrain;
        private WindSystemExtension m_Weather;
        private SimulationSystem m_Simulation;
        private PrefabSystem m_Prefabs;
        private EntityQuery m_Turbines;
        private EntityQuery m_UnreadableTurbines;
        private EntityQuery m_TurbinePrefabs;

        private Dictionary<Entity, StormLimit> m_StormLimits = new Dictionary<Entity, StormLimit>();
        private Dictionary<Entity, StormLimit> m_NextStormLimits = new Dictionary<Entity, StormLimit>();
        private Dictionary<Entity, RotorLimit> m_RotorLimits = new Dictionary<Entity, RotorLimit>();
        private Dictionary<Entity, RotorLimit> m_NextRotorLimits = new Dictionary<Entity, RotorLimit>();
        private readonly Dictionary<Entity, RotorSample> m_MeshSamples = new Dictionary<Entity, RotorSample>();
        private readonly HashSet<Entity> m_SampledMeshes = new HashSet<Entity>();
        private readonly Dictionary<Entity, List<RotorBoneOverride>> m_RotorBoneOverrides =
            new Dictionary<Entity, List<RotorBoneOverride>>();
        private readonly List<Entity> m_RestoredMeshes = new List<Entity>();
        // A missing Disabled entry has an effective value of 1 and must be restored by removing our entry.
        private readonly Dictionary<Entity, (float? Original, float? Written, float Multiplier, bool BatteryFloor)> m_OutputFactors =
            new Dictionary<Entity, (float?, float?, float, bool)>();
        private readonly Dictionary<Entity, OutputRestoration> m_OutputFactorsToRestore = new Dictionary<Entity, OutputRestoration>();
        private readonly List<Entity> m_RestoredOutputFactors = new List<Entity>();
        private bool m_RotorCleanupPending;
        private bool m_ReportedTurbineSaveFailure;
        private bool m_ReportedTurbineRestoreFailure;
        private bool m_SettingsUpdatePending;
        private uint? m_ProcessedWindVersion;
        private uint? m_ReadWindVersion;
        private uint? m_DeferredWindVersion;
        private int m_WindDeferrals;
        private uint m_LastWindReadFrame;

        private readonly HashSet<Entity> m_CheckedHubPrefabs = new HashSet<Entity>();
        private readonly Dictionary<Entity, (float Original, float Written)> m_OriginalRatedWinds =
            new Dictionary<Entity, (float Original, float Written)>();

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Turbines = GetEntityQuery(
                ComponentType.ReadOnly<ElectricityProducer>(),
                ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Transform>(),
                // Read-only keeps calm weather from waiting for other systems. Writes synchronize when they happen.
                ComponentType.ReadOnly<Efficiency>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
            var rotorUsers = new[] { ComponentType.ReadOnly<ElectricityProducer>(), ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<PrefabRef>() };
            m_UnreadableTurbines = GetEntityQuery(
                new EntityQueryDesc
                {
                    All = rotorUsers,
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                        ComponentType.ReadOnly<Efficiency>() }
                },
                new EntityQueryDesc
                {
                    All = rotorUsers,
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                        ComponentType.ReadOnly<Transform>() }
                });
            m_WindMapReadDependencies = GetEntityQuery(
                ComponentType.ReadOnly<InstalledUpgrade>(), ComponentType.ReadOnly<WindPoweredData>(),
                ComponentType.ReadOnly<ObjectGeometryData>(), ComponentType.ReadOnly<SubMesh>(),
                ComponentType.ReadOnly<ProceduralBone>(), ComponentType.ReadOnly<MeshData>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>());
            m_NowSiteDependencies = GetEntityQuery(
                ComponentType.ReadOnly<InstalledUpgrade>(), ComponentType.ReadOnly<WindPoweredData>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Efficiency>(),
                ComponentType.ReadOnly<Game.Objects.UnderConstruction>());
            m_TurbinePrefabs = GetEntityQuery(
                ComponentType.ReadOnly<WindPoweredData>(),
                ComponentType.ReadOnly<PrefabData>(),
                ComponentType.Exclude<ServiceUpgradeData>());
            CreateSolarBuildingQuery();
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => UpdateInterval;

        internal bool SaveInProgress => m_Weather.SaveInProgress;

        internal bool WindReady => !m_SettingsUpdatePending && m_Weather.WindReady;

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            ApplySettings(null);
            m_NoiseFailed = m_NoiseModifiers.Count > 0;
            m_PlacementWind.Clear();
            m_PlacementWind.ClearSiteClimate();
            m_RotorGeometry.Clear();
            m_RotorFallbackLogged.Clear();
            m_SolarUpgradePrefabs.Clear();
            m_SolarUpgradeSnapshots.Clear();
            m_InitialSnowWarningQueued = false;
#if TESTCONTROL
            m_LoggedStormBatteries.Clear();
            m_StormBatteryLog.Clear();
            m_TrackingLoggedHours.Clear();
            m_TrackingLogs.Clear();
#endif
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_SettingsUpdatePending = mode.IsGame();
        }

        protected override void OnDestroy()
        {
            ApplySettings(null);
            m_PlacementWind.Clear();
            m_PlacementWind.ClearSiteClimate();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Turbines);
#endif
            if (SaveInProgress)
                return;

            RestoreRotorFactors();
            RestoreOutputFactorsAfterSave();
            RestoreTrackingFactors();
            if (m_RotorCleanupPending)
                RestoreRotorSpeeds();

            var settings = Mod.Options;
            if (!NoiseEnabled(settings))
                RestoreNoiseModifiers();
            if (settings == null)
                return;

            uint frame = m_Simulation.frameIndex;
            m_Weather.CheckTimeline(frame);
            if (!WindReady)
                m_SettingsUpdatePending |= m_Weather.RefreshWindMap(settings);
            UpdateTurbines(settings, frame, m_SettingsUpdatePending);
        }

        internal bool RefreshWindForUI(Settings settings)
        {
            bool paused = m_Simulation.selectedSpeed == 0f;
            if (SaveInProgress || (!paused && !m_SettingsUpdatePending))
                return false;

            m_SettingsUpdatePending |= m_Weather.RefreshWindMap(settings, whilePaused: paused);
            if (!m_SettingsUpdatePending)
                return false;

            UpdateTurbines(settings, m_Simulation.frameIndex, immediate: true);
            if (m_SettingsUpdatePending)
                return false;

            if (paused)
            {
                m_Weather.RefreshSolarPenalty(settings);
                RefreshMixedOutput(forProduction: false);
            }
            return true;
        }

        private void UpdateTurbines(Settings settings, uint frame, bool immediate)
        {
            if (!m_Weather.WindReady)
                return;
            uint version = m_Weather.WindVersion;
            // Schedule from the producer's frame, regardless of the order of the two systems.
            if (!immediate && (m_ProcessedWindVersion == version ||
                unchecked(frame - m_Weather.LastWindFrame) < UpdateInterval))
                return;

            if (immediate && settings.HubHeight)
                ApplyHubHeight(true);

            bool storm = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            bool rotors = settings.RealisticRotorSpeed && !m_RotorCleanupPending && !FeatureFailures.Disabled(Feature.Rotor);
            if (!storm && !rotors && !WindOutputEnabled(settings) && !NoiseEnabled(settings) &&
                !settings.SunTracking && !settings.SnowOnSolarPanels)
            {
                ReleaseOutputFactors();
                m_SettingsUpdatePending = false;
                return;
            }

            if (m_DeferredWindVersion != version)
            {
                m_DeferredWindVersion = version;
                m_WindDeferrals = 0;
            }
            bool success;
            try
            {
                var map = m_Wind.GetMap(readOnly: true, out var writer);
                if (m_WindDeferrals < MaxWindDeferrals && !writer.IsCompleted)
                {
                    m_WindDeferrals++;
                    return;
                }
                writer.Complete();
                m_SettingsUpdatePending = false;
                if (m_ReadWindVersion != version)
                {
                    m_ReadWindVersion = version;
                    m_LastWindReadFrame = frame;
                }
#if TESTCONTROL
                TestDiary.MarkSystem(TestDiary.DiarySystem.TurbinesRead);
#endif
                success = ReadTurbines(settings, frame, map, ref storm, ref rotors);
            }
            catch (Exception e)
            {
                m_SettingsUpdatePending = false;
                DisableWindFeatures(settings, e, storm, rotors);
                return;
            }
            if (rotors)
            {
                try
                {
#if TESTCONTROL
                    TestDiary.MarkSystem(TestDiary.DiarySystem.RotorsWrite);
#endif
                    UpdateRotorSpeeds();
                }
                catch (Exception e)
                {
                    DisableRotors(e);
                    success = false;
                }
            }
            if (success)
                m_ProcessedWindVersion = version;
        }

        internal long WindReadFrame(long windFrame)
        {
            long lastWindFrame = m_Weather.LastWindFrame;
            uint version = m_Weather.WindVersion;
            if (windFrame == lastWindFrame && m_ReadWindVersion == version)
                return m_LastWindReadFrame;
            int deferrals = windFrame == lastWindFrame && m_DeferredWindVersion == version ? m_WindDeferrals : 0;
            return windFrame + (deferrals + 1) * UpdateInterval;
        }

        internal long WindFrameAtRead(long frame)
        {
            const int interval = WindSystemExtension.UpdateInterval;
            long last = m_Weather.LastWindFrame;
            long elapsed = frame - last;
            long windFrame = last + (long)Math.Floor(elapsed / (double)interval) * interval;
            return WindReadFrame(windFrame) <= frame ? windFrame : windFrame - interval;
        }

        private bool ReadTurbines(Settings settings, uint frame, NativeArray<Wind> map, ref bool storm, ref bool rotors)
        {
            m_Turbines.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            using var turbines = m_Turbines.ToEntityArray(Allocator.Temp);
            if (rotors)
            {
                EntityManager.CompleteDependencyBeforeRO<SubMesh>();
                EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            }

            bool local = LocalWindEnabled(settings);
            bool boost = PowerBoostEnabled(settings);
            WindFarm.Geometry geometry = null;
            float blend = 1f;
            try
            {
                // Boosting also needs the combined wind and solar ratings of upgraded turbines.
                ReadWindSites(turbines, map, local || boost, storm || local || boost || settings.SunTracking || settings.SnowOnSolarPanels,
                    NoiseEnabled(settings));
                geometry = PrepareWindFarm(settings, frame, local, out blend);
            }
            catch (Exception e) when (local || boost)
            {
                DisableLocalWind(e);
                local = boost = false;
                ReadWindSites(turbines, map, local: false, output: storm || settings.SunTracking || settings.SnowOnSolarPanels, noise: NoiseEnabled(settings));
            }

            m_SeenSites.Clear();
            float cutOutMultiplier = CutOutMultiplier(settings);
            float strength = WindFarm.Strength(settings);
            StormEvents shutdowns = default, restarts = default;
            int invalidReleases = 0, inactiveReleases = 0;
            bool success = true;
            bool rotorEfficienciesReady = false;
            for (int step = 0; step < m_WindSites.Count; step++)
            {
                int index = geometry == null ? step : geometry.Order[step];
                var site = m_WindSites[index];
                var entity = site.Entity;
                m_SeenSites.Add(entity);
                float deficit = local ? geometry?.Deficit(index, m_WakeActivity, strength) ?? 0f : 0f;
                var wind = local ? SampleLocalWind(settings, site, frame, deficit, blend)
                    : new TurbineWind(math.length(site.Wind), 0f, 0f, 1f, boost);
                if (m_MixedOutputFailed && site.SolarProduction > 0)
                    wind = wind.WithoutBoost();
                if (local || boost)
                    m_LocalWind[entity] = wind;
                var state = StormState.Running;
                if (storm && !m_OutputFactorsToRestore.ContainsKey(entity))
                {
                    try
                    {
                        bool hadLimit = m_StormLimits.TryGetValue(entity, out var limit);
                        var release = UpdateStormLimit(entity, site.Active, wind.StormWind, site.BaseRated * cutOutMultiplier,
                            frame, limit, hadLimit, ref shutdowns, ref restarts);
                        if (release == StormRelease.InvalidReading)
                            invalidReleases++;
                        else if (release == StormRelease.Inactive)
                            inactiveReleases++;
                        if (hadLimit)
                            m_StormLimits.Remove(entity);
                        if (m_NextStormLimits.TryGetValue(entity, out limit))
                            state = limit.State;
                    }
                    catch (Exception e)
                    {
                        storm = false;
                        success = false;
                        DisableStorm(e);
                    }
                }
                else if (storm)
                    state = GetStormState(entity);
                UpdateUnshadedStorm(site, wind.Ambient, site.BaseRated * cutOutMultiplier, frame, storm && local && geometry != null);

                if (NoiseEnabled(settings))
                    UpdateTurbineNoise(site, wind.StormWind, state);

                try
                {
                    if (local && geometry != null)
                    {
                        float efficiency = ForecastSystem.ReadEfficiency(EntityManager, entity, !site.Active, this);
                        m_WakeActivity[index] = efficiency != 0f && wind.Ambient > 0f && site.Rated > 0f
                            ? WakeActivity(state, wind.Ambient, site.Rated, wind.G45) : 0f;
                    }
                    if (!m_OutputFactorsToRestore.ContainsKey(entity))
                    {
                        if (site.Active && !m_MixedOutputFailed &&
                            (state.Factor < 1f || !wind.Neutral || wind.Lifted(site.Rated) || PanelSnowEnabled(settings, turbine: true) ||
                                TurbineTrackingEnabled(settings)))
                        {
                            TrackMixedOutput(site, wind);
                            if (site.SolarProduction <= 0)
                                ApplyOrdinaryOutput(site, wind, state);
                        }
                        else
                        {
                            m_MixedOutput.Remove(entity);
                            ApplyOrdinaryOutput(site, wind, state);
                        }
                    }
#if TESTCONTROL
                    if (state.Stopped)
                        TrackStormBattery(entity);
#endif
                }
                catch (Exception e) when (local || boost)
                {
                    DisableLocalWind(e);
                    local = boost = false;
                    success = false;
                }
                if (rotors)
                {
                    try
                    {
                        float efficiency = 0f;
                        if (site.Active && !state.Stopped && state.Factor > 0f)
                        {
                            if (!rotorEfficienciesReady)
                            {
                                EntityManager.CompleteDependencyBeforeRO<Efficiency>();
                                rotorEfficienciesReady = true;
                            }
                            efficiency = ReadVisualEfficiency(entity, EntityManager.GetBuffer<Efficiency>(entity, true), boost);
                        }
                        AddRotorSample(site, wind, state, cutOutMultiplier, efficiency);
                    }
                    catch (Exception e)
                    {
                        rotors = false;
                        success = false;
                        DisableRotors(e);
                    }
                }
            }

            ReleaseMissingSites();
            RestoreNoiseModifiers(missingOnly: NoiseEnabled(settings));
            if (!storm)
                return success;
            try
            {
                int leftQuery = 0;
                foreach (var entry in m_StormLimits)
                {
                    if (m_OutputFactorsToRestore.ContainsKey(entry.Key) && m_SeenSites.Contains(entry.Key))
                        m_NextStormLimits.Add(entry.Key, entry.Value);
                    else
                        leftQuery++;
                }
                if (invalidReleases > 0 || inactiveReleases > 0 || leftQuery > 0)
                    Mod.Log.Info($"Storm limits released | Missing measurements={invalidReleases}, " +
                        $"inactive={inactiveReleases}, left turbine query={leftQuery}.");
                m_StormLimits.Clear();
                (m_StormLimits, m_NextStormLimits) = (m_NextStormLimits, m_StormLimits);
                ReportStormEvents(shutdowns, restarts);
            }
            catch (Exception e)
            {
                success = false;
                DisableStorm(e);
            }
            return success;
        }

        private StormRelease UpdateStormLimit(Entity entity, bool active, float wind, float cutOut, uint frame, StormLimit limit, bool hadLimit,
            ref StormEvents shutdowns, ref StormEvents restarts)
        {
            if (!active)
            {
                if (!hadLimit)
                    return StormRelease.None;
                RecordStormTransition("Storm limit released for inactive turbine", entity, wind, cutOut, 0f);
                return StormRelease.Inactive;
            }

            if (!math.isfinite(wind) || !math.isfinite(cutOut) || cutOut <= 0f)
            {
                if (!hadLimit)
                    return StormRelease.None;

                if (++limit.InvalidReadings < InvalidReadingLimit)
                {
                    m_NextStormLimits.Add(entity, limit);
                }
                else
                {
                    if (limit.State.Stopped)
                    {
                        restarts.Add(float.NaN);
                        RecordStormTransition("Storm restart after missing measurements", entity, wind, cutOut, 1f);
                    }
                    else
                        RecordStormTransition("Storm limit released after missing measurements", entity, wind, cutOut, 1f);
                    return StormRelease.InvalidReading;
                }
                return StormRelease.None;
            }

            limit.InvalidReadings = 0;
            var previous = limit.State;
            limit.State = AdvanceStorm(limit.State, wind, cutOut, frame);
            if (limit.State.Factor < 1f)
                m_NextStormLimits.Add(entity, limit);
            if (!previous.Stopped && limit.State.Stopped)
            {
                shutdowns.Add(wind);
                RecordStormTransition("Storm shutdown", entity, wind, cutOut, limit.State.Factor);
            }
            else if (previous.Stopped && !limit.State.Stopped)
            {
                restarts.Add(wind);
                RecordStormTransition("Storm restart", entity, wind, cutOut, limit.State.Factor);
            }
            else if (!hadLimit && limit.State.Factor < 1f)
                RecordStormTransition("Storm throttle started", entity, wind, cutOut, limit.State.Factor);
            else if (previous.RestartFrame.HasValue && !limit.State.RestartFrame.HasValue)
                RecordStormTransition("Storm restart ramp finished", entity, wind, cutOut, limit.State.Factor);
            else if (hadLimit && limit.State.Factor >= 1f)
                RecordStormTransition("Storm throttle ended", entity, wind, cutOut, limit.State.Factor);
            return StormRelease.None;
        }

        private static void RecordStormTransition(string transition, Entity entity, float wind, float cutOut, float factor) =>
            Mod.Log.StormTransition(FormattableString.Invariant(
                $"{transition} | turbine={entity.Index}:{entity.Version}, wind={wind:R}, cut-out={cutOut:R}, factor={factor:R}."));

        private void ApplyOrdinaryOutput(WindSite site, TurbineWind wind, StormState storm)
        {
            float factor = storm.Factor * OrdinaryWindFactor(site, wind);
            if (!site.Active || factor == 1f)
                ReleaseOutputFactor(site.Entity);
            else
                SetOutputFactor(site.Entity, factor, storm.Factor < 1f);
        }

        private static float OrdinaryWindFactor(WindSite site, TurbineWind wind)
        {
            if (site.SolarProduction > 0)
                wind = wind.WithoutBoost();
            return wind.OutputFactor(site.Rated);
        }

        private bool SetOutputFactor(Entity entity, float factor, bool protectBattery)
        {
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
            float? current = ReadDisabledFactor(buffer, out int index);
            float? original = current;
            bool ownsFactor = m_OutputFactors.TryGetValue(entity, out var owned) && current == owned.Written;
            if (ownsFactor)
                original = owned.Original;
            else
                m_OutputFactors.Remove(entity);

            float target = ResolveOutputFactor(entity, buffer, original ?? 1f, factor, protectBattery, out bool batteryFloor);
            if (!math.isfinite(target))
                return false;

            bool changed = ProductionFactorChanged(entity, buffer, current ?? 1f, target);
            if (changed)
                current = WriteDisabledFactor(entity, index, target);
            if (changed || ownsFactor || batteryFloor)
                m_OutputFactors[entity] = (original, current, factor, batteryFloor);
            return batteryFloor;
        }

        internal float OriginalOutputFactor(Entity entity, float current) =>
            m_OutputFactors.TryGetValue(entity, out var value) && current == value.Written ? value.Original ?? 1f : current;

        private static float? ReadDisabledFactor(DynamicBuffer<Efficiency> buffer, out int index)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                var factor = buffer[i];
                if (factor.m_Factor == EfficiencyFactor.Disabled)
                {
                    index = i;
                    return factor.m_Efficiency;
                }
            }
            index = -1;
            return null;
        }

        private float? WriteDisabledFactor(Entity entity, int index, float? target)
        {
            EntityManager.CompleteDependencyBeforeRW<Efficiency>();
            var buffer = EntityManager.GetBuffer<Efficiency>(entity);
            if (!target.HasValue)
                buffer.RemoveAt(index);
            else if (index >= 0)
            {
                var entry = buffer[index];
                entry.m_Efficiency = target.Value;
                buffer[index] = entry;
            }
            else
            {
                BuildingUtils.SetEfficiencyFactor(buffer, EfficiencyFactor.Disabled, target.Value);
                return ReadDisabledFactor(buffer, out _);
            }
            return target;
        }

        private bool ProductionFactorChanged(Entity entity, DynamicBuffer<Efficiency> buffer, float current, float target)
        {
            if (current == target)
                return false;
            if (m_LocalWind.TryGetValue(entity, out var wind) && wind.Boost)
                return SolarProductionEfficiency(buffer, current) != SolarProductionEfficiency(buffer, target);
            if (RoundedEfficiency(current, 1f) != RoundedEfficiency(target, 1f))
                return true;

            // Battery support can cross a whole-percent boundary in the product with other factors.
            float other = OtherEfficiency(buffer);
            return RoundedEfficiency(current, other) != RoundedEfficiency(target, other);
        }

        private static float OtherEfficiency(DynamicBuffer<Efficiency> buffer, bool fullStaff = false)
        {
            float other = 1f;
            foreach (var factor in buffer)
            {
                if (factor.m_Factor == EfficiencyFactor.Disabled ||
                    (fullStaff && factor.m_Factor == EfficiencyFactor.NotEnoughEmployees))
                    continue;
                if (!math.isfinite(factor.m_Efficiency) || factor.m_Efficiency <= 0f)
                    return 0f;
                other *= factor.m_Efficiency;
            }
            return math.isfinite(other) ? other : 0f;
        }

        private static float RoundedEfficiency(float disabled, float other) => math.round(disabled * other * 100f);

        internal static float CutOutMultiplier(Settings settings) => math.clamp(settings.CutOutWind, 150, 300) / 100f;

        // Live protection is keyed to the base prefab, even when an installed rotor changes full-power speed.
        internal static float CutOutWind(WindPoweredData prefab, Settings settings) =>
            prefab.m_MaximumWind * CutOutMultiplier(settings);

        internal static float ReadHubHeight(EntityManager entities, Entity prefab)
        {
            float height = entities.HasComponent<ObjectGeometryData>(prefab)
                ? entities.GetComponentData<ObjectGeometryData>(prefab).m_Bounds.max.y : 0f;
            return math.isfinite(height) && height > 0f ? height : float.NaN;
        }

        internal static float HubHeightMultiplier(float height, bool enabled) =>
            enabled && math.isfinite(height) && !FeatureFailures.Disabled(Feature.HubHeight)
                ? WindHeightMultiplier(height) : 1f;

        internal static float WindHeightMultiplier(float height) =>
            math.clamp(math.pow(height / ReferenceHubHeight, HeightExponent), 0.7f, 1.3f);

        internal NativeArray<Entity> ReadTurbinePrefabs()
        {
            m_TurbinePrefabs.CompleteDependency();
            return m_TurbinePrefabs.ToEntityArray(Allocator.Temp);
        }

        internal StormState GetStormState(Entity entity) =>
            m_StormLimits.TryGetValue(entity, out var limit) ? limit.State : StormState.Running;

        internal bool HasStormLimits => m_StormLimits.Count > 0;

        private void RestoreOutputFactor(Entity entity, float? savedLimit = null)
        {
            if (!m_OutputFactors.TryGetValue(entity, out var value))
                return;

            if (EntityManager.HasBuffer<Efficiency>(entity))
            {
                EntityManager.CompleteDependencyBeforeRO<Efficiency>();
                var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
                float? current = ReadDisabledFactor(buffer, out int index);
                if (current == value.Written)
                {
                    EntityManager.CompleteDependencyBeforeRO<Building>();
                    bool inactive = EntityManager.HasComponent<Building>(entity) &&
                        BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
                    bool batteryFloor = false;
                    float? target = inactive ? 0f : value.Original;
                    if (savedLimit.HasValue && !inactive)
                    {
                        float limit = ResolveOutputFactor(entity, buffer, value.Original ?? 1f, savedLimit.Value,
                            GetStormState(entity).Factor < 1f || ReadPanelSnow(entity, m_MixedOutput.ContainsKey(entity)) > 0f,
                            out batteryFloor);
                        target = ProductionFactorChanged(entity, buffer, current ?? 1f, limit) ? limit : current;
                    }
                    if (target != current)
                        current = WriteDisabledFactor(entity, index, target);
                    if (savedLimit.HasValue && !inactive)
                    {
                        m_OutputFactors[entity] = (value.Original, current, savedLimit ?? value.Multiplier, batteryFloor);
                        return;
                    }
                }
            }
            m_OutputFactors.Remove(entity);
        }

        private void ReportStormEvents(StormEvents shutdowns, StormEvents restarts)
        {
            if (shutdowns.Count > 0)
                Mod.Log.Info($"Storm shutdown | Turbines={shutdowns.Count}, local wind={shutdowns.DescribeWind()}.");
            if (restarts.Count > 0)
                Mod.Log.Info($"Storm restart | Turbines={restarts.Count}, local wind={restarts.DescribeWind()}, " +
                    $"missing measurements={restarts.Count - restarts.MeasuredCount}.");

            if (shutdowns.Count > 0 || restarts.Count > 0)
                World.GetExistingSystemManaged<ForecastSystem>()?.RefreshForecastOnWeatherChange();
        }

        private float ReadVisualEfficiency(Entity entity, DynamicBuffer<Efficiency> buffer, bool boost)
        {
            float product = 1f;
            foreach (var factor in buffer)
            {
                if (factor.m_Factor == EfficiencyFactor.Fire)
                    continue;
                float value = boost && factor.m_Factor == EfficiencyFactor.Disabled
                    ? OriginalOutputFactor(entity, factor.m_Efficiency) : factor.m_Efficiency;
                if (value <= 0f)
                    return 0f;
                product *= value;
            }
            return RoundVisualEfficiency(product);
        }

        private void AddRotorSample(WindSite site, TurbineWind wind, StormState state, float cutOutMultiplier, float efficiency)
        {
            float stormWind = wind.StormWind / site.BaseRated;
            double windRaw = (double)wind.Ambient / site.BaseRated;
            double efficiencyRaw = windRaw * efficiency;
            bool readable = math.isfinite(site.BaseRated) && site.BaseRated > 0f && math.isfinite(stormWind) &&
                math.isfinite(efficiencyRaw) && math.isfinite(state.Factor);
            var sample = new RotorSample
            {
                Invalid = !readable,
                RequiresEfficiency = !CanUseWindOnlyRotor(site.Active, efficiency, state, readable)
            };
            if (readable && efficiencyRaw > 0)
            {
                float target = RotorTargetSpeed(stormWind, cutOutMultiplier, state);
                sample.TotalWindRaw = sample.MaxWindRaw = windRaw;
                sample.TotalEfficiencyRaw = sample.MaxEfficiencyRaw = efficiencyRaw;
                sample.TotalTarget = sample.MaxTarget = target;
                sample.Count = 1;
                sample.StormBraking = IsRotorStormBraking(stormWind, state);
            }
            CollectMeshSamples(site.Entity, site.Prefab, sample);
        }

        private void UpdateRotorSpeeds()
        {
            m_UnreadableTurbines.CompleteDependency();
            using var unreadable = m_UnreadableTurbines.ToEntityArray(Allocator.Temp);
            foreach (var entity in unreadable)
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (EntityManager.HasComponent<WindPoweredData>(prefab))
                    CollectMeshSamples(entity, prefab, new RotorSample { Invalid = true, RequiresEfficiency = true });
            }

            foreach (var entry in m_MeshSamples)
            {
                var mesh = entry.Key;
                var sample = entry.Value;
                bool previous = m_RotorLimits.TryGetValue(mesh, out var limit);
                bool windOnly = !sample.RequiresEfficiency;

                if (sample.Count > 0)
                {
                    float target = (float)(sample.TotalTarget / sample.Count);
                    float smoothed = limit.TargetSpeed is float prior ? SmoothRotorSpeed(prior, target) : target;
                    limit.TargetSpeed = smoothed;
                    limit.BoneFactor = RotorBoneFactor((double)smoothed * sample.Count,
                        windOnly ? sample.TotalWindRaw : sample.TotalEfficiencyRaw, sample.MaxTarget,
                        windOnly ? sample.MaxWindRaw : sample.MaxEfficiencyRaw, sample.StormBraking);
                    limit.InvalidReadings = 0;
                }
                else
                {
                    limit.InvalidReadings = sample.Invalid ? math.min(limit.InvalidReadings + 1, InvalidReadingLimit) : 0;
                    // A factor from the other mode cannot be reused without a current raw speed.
                    if (!previous || !sample.Invalid || limit.WindOnly != windOnly || limit.InvalidReadings >= InvalidReadingLimit)
                        limit.BoneFactor = 1f;
                }

                limit.WindOnly = windOnly;
                m_NextRotorLimits.Add(mesh, limit);
            }

            ApplyMeshFactors();
            m_MeshSamples.Clear();
            m_RotorLimits.Clear();
            (m_RotorLimits, m_NextRotorLimits) = (m_NextRotorLimits, m_RotorLimits);
        }

        private void CollectMeshSamples(Entity turbine, Entity prefab, RotorSample sample)
        {
            m_SampledMeshes.Clear();
            CollectRotorMeshes(prefab);
            if (EntityManager.HasBuffer<InstalledUpgrade>(turbine))
            {
                foreach (var upgrade in EntityManager.GetBuffer<InstalledUpgrade>(turbine, true))
                    if (EntityManager.HasComponent<PrefabRef>(upgrade.m_Upgrade))
                        CollectRotorMeshes(EntityManager.GetComponentData<PrefabRef>(upgrade.m_Upgrade).m_Prefab);
            }

            foreach (var mesh in m_SampledMeshes)
            {
                m_MeshSamples.TryGetValue(mesh, out var total);
                total.Include(sample);
                m_MeshSamples[mesh] = total;
            }
        }

        private void CollectRotorMeshes(Entity prefab)
        {
            if (!EntityManager.HasBuffer<SubMesh>(prefab))
                return;

            foreach (var subMesh in EntityManager.GetBuffer<SubMesh>(prefab, true))
            {
                var mesh = subMesh.m_SubMesh;
                if (EntityManager.HasBuffer<ProceduralBone>(mesh))
                    m_SampledMeshes.Add(mesh);
            }
        }

        private void ApplyMeshFactors()
        {
            if (m_RotorBoneOverrides.Count == 0)
            {
                bool needsOverride = false;
                foreach (var limit in m_NextRotorLimits.Values)
                    needsOverride |= limit.WindOnly || limit.BoneFactor != 1f;
                if (!needsOverride)
                    return;
            }

            // Rendering jobs hold read access to these prefab buffers.
            EntityManager.CompleteDependencyBeforeRW<ProceduralBone>();
            foreach (var entry in m_NextRotorLimits)
            {
                var limit = entry.Value;
                if (!limit.WindOnly && limit.BoneFactor == 1f)
                    continue;

                var mesh = entry.Key;
                var bones = EntityManager.GetBuffer<ProceduralBone>(mesh);
                if (!m_RotorBoneOverrides.TryGetValue(mesh, out var originals))
                {
                    originals = new List<RotorBoneOverride>();
                    for (int i = 0; i < bones.Length; i++)
                    {
                        var bone = bones[i];
                        if (bone.m_Type != BoneType.WindTurbineRotation)
                            continue;
                        originals.Add(new RotorBoneOverride
                        {
                            Index = i,
                            OriginalType = bone.m_Type,
                            WrittenType = bone.m_Type,
                            OriginalSpeed = bone.m_Speed,
                            WrittenSpeed = bone.m_Speed
                        });
                    }
                    m_RotorBoneOverrides.Add(mesh, originals);
                }

                var type = limit.WindOnly ? BoneType.WindSpeedRotation : BoneType.WindTurbineRotation;
                WriteRotorBones(bones, originals, type, limit.BoneFactor);
            }

            foreach (var entry in m_RotorBoneOverrides)
            {
                var mesh = entry.Key;
                if (m_NextRotorLimits.TryGetValue(mesh, out var limit) && (limit.WindOnly || limit.BoneFactor != 1f))
                    continue;
                if (EntityManager.HasBuffer<ProceduralBone>(mesh))
                    WriteRotorBones(EntityManager.GetBuffer<ProceduralBone>(mesh), entry.Value);
                m_RestoredMeshes.Add(mesh);
            }

            foreach (var mesh in m_RestoredMeshes)
                m_RotorBoneOverrides.Remove(mesh);
            m_RestoredMeshes.Clear();
        }

        private bool IsSwitchedRotorBone(Entity mesh, int index, BoneType type)
        {
            if (type != BoneType.WindSpeedRotation || !m_RotorBoneOverrides.TryGetValue(mesh, out var originals))
                return false;

            foreach (var original in originals)
                if (original.Index == index && original.WrittenType == type)
                    return true;
            return false;
        }

        private static void WriteRotorBones(DynamicBuffer<ProceduralBone> bones, List<RotorBoneOverride> originals,
            BoneType? type = null, float factor = 1f)
        {
            for (int i = 0; i < originals.Count; i++)
            {
                var original = originals[i];
                if (original.Index >= bones.Length)
                    continue;

                var bone = bones[original.Index];
                var next = bone;
                if (type.HasValue)
                {
                    if (bone.m_Type != original.WrittenType)
                        continue;
                    if (!bone.m_Speed.Equals(original.WrittenSpeed))
                        original.OriginalSpeed = bone.m_Speed;
                    next.m_Type = type.Value;
                    next.m_Speed = original.OriginalSpeed * factor;
                }
                else
                {
                    if (bone.m_Type == original.WrittenType)
                        next.m_Type = original.OriginalType;
                    if (bone.m_Speed.Equals(original.WrittenSpeed))
                        next.m_Speed = original.OriginalSpeed;
                }

                if (next.m_Type != bone.m_Type || !next.m_Speed.Equals(bone.m_Speed))
                    bones[original.Index] = next;
                if (type.HasValue)
                {
                    original.WrittenType = next.m_Type;
                    original.WrittenSpeed = next.m_Speed;
                    originals[i] = original;
                }
            }
        }

        internal void ApplyHubHeight(bool enabled)
        {
            if (!enabled)
            {
                RestoreHubHeights();
                return;
            }
            if (FeatureFailures.Disabled(Feature.HubHeight))
                return;
            try
            {
                UpdateHubHeight();
            }
            catch (Exception e)
            {
                var cleanup = new Cleanup();
                cleanup.Record("hub height", e, error =>
                {
                    if (FeatureFailures.Record(Feature.HubHeight, error))
                        FeatureFailures.Notify(Feature.HubHeight);
                });
                cleanup.Run("hub height restoration", () => RestoreHubHeights(cleanup: cleanup));
                cleanup.Report("Disabling hub height");
            }
        }

        private void UpdateHubHeight()
        {
            EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            using var prefabs = ReadTurbinePrefabs();
            foreach (var entity in prefabs)
            {
                if (m_CheckedHubPrefabs.Contains(entity) ||
                    !m_Prefabs.TryGetPrefab<PrefabBase>(entity, out var prefab))
                    continue;

                m_CheckedHubPrefabs.Add(entity);
                if (!prefab.TryGet<WindPowered>(out var original))
                    continue;

                var data = EntityManager.GetComponentData<WindPoweredData>(entity);
                if (data.m_Production <= 0 || !math.isfinite(original.m_MaximumWind) || original.m_MaximumWind <= 0f)
                    continue;

                float height = ReadHubHeight(EntityManager, entity);
                float multiplier = HubHeightMultiplier(height, enabled: true);

                // The game measures all turbines at the same height, so adjust the wind needed for rated power.
                float rated = original.m_MaximumWind / multiplier;
                if (!math.isfinite(rated) || data.m_MaximumWind == rated)
                    continue;

                float previous = data.m_MaximumWind;
                data.m_MaximumWind = rated;
                EntityManager.SetComponentData(entity, data);
                m_OriginalRatedWinds.Add(entity, (previous, rated));
                m_PlacementWind.InvalidateFarmRatings();
            }
        }

        private bool RestoreHubHeight(Entity entity, (float Original, float Written) value)
        {
            if (!EntityManager.HasComponent<WindPoweredData>(entity))
                return false;
            var data = EntityManager.GetComponentData<WindPoweredData>(entity);
            if (data.m_MaximumWind != value.Written)
                return false;
            data.m_MaximumWind = value.Original;
            EntityManager.SetComponentData(entity, data);
            m_PlacementWind.InvalidateFarmRatings();
            return true;
        }

        private void RestoreHubHeights(bool forSave = false, Cleanup cleanup = null)
        {
            var restored = new List<Entity>();
            foreach (var entry in m_OriginalRatedWinds)
            {
                try
                {
                    m_TurbinePrefabs.CompleteDependency();
                    if (RestoreHubHeight(entry.Key, entry.Value) && forSave)
                        m_CheckedHubPrefabs.Remove(entry.Key);
                    restored.Add(entry.Key);
                }
                catch (Exception e)
                {
                    if (cleanup != null)
                        cleanup.Record("hub height restoration", e, error => FeatureFailures.Record(Feature.HubHeight, error));
                    else
                        FeatureFailures.Record(Feature.HubHeight, e);
                }
            }
            foreach (var entity in restored)
                m_OriginalRatedWinds.Remove(entity);
            if (!forSave)
                m_CheckedHubPrefabs.Clear();
        }

        internal void ApplySettings(Settings settings)
        {
            InvalidateTrackerGains(settings);
            var cleanup = new Cleanup();
            cleanup.Run("storm rotor efficiency", () => RestoreRotorFactors(cleanup));
            cleanup.Run("solar tracking efficiency", RestoreTrackingFactors);
            m_SettingsUpdatePending = settings != null;
            if (settings?.SnowOnSolarPanels != true)
                ResetPanelSnow();
            if (!NoiseEnabled(settings))
                cleanup.Run("noise", () => RestoreNoiseModifiers(cleanup: cleanup));
            if (settings == null)
            {
                foreach (var pending in m_OutputFactorsToRestore.Values)
                    pending.Reapply = false;
                ResetWindTiming();
                cleanup.Run("local wind", ClearLocalWind);
                m_LocalWindFailed = m_MixedOutputFailed = m_StormRotorFailed = false;
                m_PlantTrackingFailed = m_SnowFailed = false;
                m_ReportedTurbineSaveFailure = false;
                m_ReportedTurbineRestoreFailure = false;
            }
            if (settings?.StormControl != true && (settings == null || m_StormLimits.Count > 0))
            {
                cleanup.Run("storm limits", () =>
                {
                    int count = ReleaseStormLimits(cleanup);
                    if (count > 0)
                        Mod.Log.Info($"Storm limits released | Storm protection turned off, limits={count}.");
                });
            }
            if (!WindOutputEnabled(settings) && m_LocalWind.Count > 0)
            {
                cleanup.Run("local wind", ClearLocalWind);
                cleanup.Run("local wind efficiency", () => ReleaseOutputFactors(
                    keepStorm: settings?.StormControl == true, cleanup: cleanup));
            }
            if (settings?.RealisticRotorSpeed != true)
            {
                cleanup.Run("rotor speeds", () => RestoreRotorSpeeds(cleanup));
                cleanup.Run("rotor limits", ClearRotorLimits);
            }
            if (settings?.HubHeight != true)
                cleanup.Run("hub heights", () => RestoreHubHeights(cleanup: cleanup));
            else
                cleanup.Run("hub heights", () =>
                {
                    if (Game.SceneFlow.GameManager.instance.gameMode.IsGame())
                        ApplyHubHeight(true);
                });
            if (settings != null && !SaveInProgress && (!settings.SunTracking || !settings.SnowOnSolarPanels))
                cleanup.Run("solar efficiency", () => RefreshMixedOutput(forProduction: false));
            cleanup.Report("Turbine settings");
        }

        private int ReleaseStormLimits(Cleanup cleanup = null)
        {
            int count = m_StormLimits.Count;
            m_StormLimits.Clear();
            m_NextStormLimits.Clear();
            m_UnshadedStorm.Clear();
            ReleaseOutputFactors(cleanup: cleanup);
            return count;
        }

        internal void ResetWindTiming()
        {
            m_ProcessedWindVersion = m_ReadWindVersion = m_DeferredWindVersion = null;
            m_WindDeferrals = 0;
            m_LastWindReadFrame = 0;
        }

        internal void ResetWeatherHistory()
        {
            m_SettingsUpdatePending = true;
            m_TrackerGains.Clear();
            ResetPanelSnow();
            ResetWindTiming();
            ClearLocalWind();
            ReleaseStormLimits();
            RestoreRotorSpeeds();
            ClearRotorLimits();
        }

        private void DisableWindFeatures(Settings settings, Exception error, bool storm, bool rotors)
        {
            var cleanup = new Cleanup();
            if (WindOutputEnabled(settings))
                cleanup.Run("local wind", () => DisableLocalWind(error));
            if (storm)
                cleanup.Run("storm protection", () => DisableStorm(error));
            if (rotors)
                cleanup.Run("rotor speed", () => DisableRotors(error));
            if (NoiseEnabled(settings))
                cleanup.Record("turbine noise", error, DisableNoise);
            cleanup.Report("Disabling turbine features");
        }

        private void DisableStorm(Exception exception)
        {
            var cleanup = new Cleanup();
            cleanup.Record("storm protection", exception, error =>
            {
                if (FeatureFailures.Record(Feature.Storm, error))
                    FeatureFailures.Notify(Feature.Storm);
            });
            cleanup.Run("storm limits", () =>
            {
                int released = ReleaseStormLimits(cleanup);
                if (released > 0)
                    Mod.Log.Info($"Storm limits released | Storm protection failed, turbines={released}.");
            });
            cleanup.Report("Disabling storm protection");
        }

        private void ClearRotorLimits()
        {
            m_MeshSamples.Clear();
            m_SampledMeshes.Clear();
            m_RotorLimits.Clear();
            m_NextRotorLimits.Clear();
            m_RestoredMeshes.Clear();
        }

        private void DisableRotors(Exception exception)
        {
            var cleanup = new Cleanup();
            cleanup.Record("rotor speed", exception, ReportRotorFailure);
            cleanup.Run("rotor speeds", () => RestoreRotorSpeeds(cleanup));
            cleanup.Run("rotor limits", ClearRotorLimits);
            cleanup.Report("Disabling realistic rotor speed");
        }

        private static void ReportRotorFailure(Exception error)
        {
            if (FeatureFailures.Record(Feature.Rotor, error))
                FeatureFailures.Notify(Feature.Rotor);
        }

        private void RestoreRotorSpeeds(Cleanup cleanup = null)
        {
            m_RestoredMeshes.Clear();
            foreach (var entry in m_RotorBoneOverrides)
            {
                try
                {
                    if (EntityManager.HasBuffer<ProceduralBone>(entry.Key))
                    {
                        EntityManager.CompleteDependencyBeforeRW<ProceduralBone>();
                        WriteRotorBones(EntityManager.GetBuffer<ProceduralBone>(entry.Key), entry.Value);
                    }
                    m_RestoredMeshes.Add(entry.Key);
                }
                catch (Exception e)
                {
                    if (cleanup != null)
                        cleanup.Record("rotor speed restoration", e, ReportRotorFailure);
                    else
                        ReportRotorFailure(e);
                }
            }
            foreach (var mesh in m_RestoredMeshes)
                m_RotorBoneOverrides.Remove(mesh);
            m_RestoredMeshes.Clear();
            m_RotorCleanupPending = m_RotorBoneOverrides.Count > 0;
        }

        public void PreSerialize(Context context)
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Turbines);
#endif
            m_SettingsUpdatePending = Mod.Options != null;
            var cleanup = new Cleanup();
            // Report retry failures for these restorations only if the override is still present.
            var firstPass = new Cleanup();
            var noiseRetries = new List<Entity>();
            var outputRetries = new List<Entity>();
            cleanup.Run("noise", () => RestoreNoiseModifiers(forSave: true, cleanup: cleanup, retry: noiseRetries));
            firstPass.Run("storm rotor efficiency", () => RestoreRotorFactors(firstPass));
            cleanup.Run("output efficiency", () => ReleaseOutputFactorsBeforeSave(outputRetries));
            firstPass.Run("rotor speeds", () => RestoreRotorSpeeds(firstPass));
            cleanup.Run("hub heights", () => RestoreHubHeights(forSave: true, cleanup: cleanup));
            foreach (var entity in noiseRetries)
            {
                cleanup.Run("noise restoration retry", () => RestoreNoiseModifier(entity, m_NoiseModifiers[entity]),
                    error =>
                    {
                        Mod.Log.Error($"Could not restore turbine noise before saving after retry. Turbine={entity.Index}/{entity.Version}. {error}");
                        DisableNoise(error);
                    });
            }
            if (m_RotorFactorsToRestore.Count > 0)
                cleanup.Run("storm rotor efficiency retry", () => RestoreRotorFactors(cleanup));
            if (m_RotorBoneOverrides.Count > 0)
                cleanup.Run("rotor speed retry", () => RestoreRotorSpeeds(cleanup));
            foreach (var entity in outputRetries)
                TryRestoreOutputFactor(entity, m_OutputFactorsToRestore[entity], beforeSave: true, cleanup: cleanup);
            if (m_OutputFactors.Count > 0 || m_RotorFactorsToRestore.Count > 0 || m_RotorBoneOverrides.Count > 0 ||
                m_TrackingFactorsToRestore.Count > 0)
            {
                cleanup.Record("efficiency restoration retry",
                    new InvalidOperationException($"Remaining output factors={m_OutputFactors.Count}, " +
                        $"storm rotor factors={m_RotorFactorsToRestore.Count}, rotor speed overrides={m_RotorBoneOverrides.Count}, " +
                        $"tracking restorations={m_TrackingFactorsToRestore.Count}."),
                    error => Mod.Log.Error($"Could not release all turbine efficiency overrides before serialization. {error.Message}"));
            }
            cleanup.Report("Turbine save cleanup");
        }

        private void ReleaseOutputFactorsBeforeSave(List<Entity> retries)
        {
            // Mark every owned factor for restoration before releasing any of them.
            foreach (var entity in m_OutputFactors.Keys)
                if (!m_OutputFactorsToRestore.ContainsKey(entity))
                {
                    // Solar membership may have changed while paused. Rebuild solar factors after the save.
                    bool mixed = m_MixedOutput.TryGetValue(entity, out var output) && output.Site.SolarProduction > 0;
                    bool reapply = !mixed && !m_TrackedSolarPlants.Contains(entity);
                    QueueOutputRestoration(entity, reapply);
                }
            foreach (var entity in m_TrackingFactorsToRestore.Keys)
                QueueOutputRestoration(entity, reapply: false);
            foreach (var entry in m_OutputFactorsToRestore)
                if (!TryRestoreOutputFactor(entry.Key, entry.Value, beforeSave: true))
                    retries.Add(entry.Key);
        }

        internal void RestoreOutputFactorsAfterSave(Cleanup cleanup = null)
        {
            foreach (var entry in m_OutputFactorsToRestore)
            {
                var entity = entry.Key;
                float? factor = entry.Value.Reapply ? entry.Value.Multiplier : null;
                if (entry.Value.Reapply && !factor.HasValue && m_OutputFactors.TryGetValue(entity, out var value))
                    factor = value.Multiplier;
                if (TryRestoreOutputFactor(entity, entry.Value, factor: factor, cleanup: cleanup))
                    m_RestoredOutputFactors.Add(entity);
            }
            foreach (var entity in m_RestoredOutputFactors)
                m_OutputFactorsToRestore.Remove(entity);
            m_RestoredOutputFactors.Clear();
        }

        private OutputRestoration QueueOutputRestoration(Entity entity, bool reapply, float? multiplier = null)
        {
            if (!m_OutputFactorsToRestore.TryGetValue(entity, out var pending))
            {
                pending = new OutputRestoration();
                m_OutputFactorsToRestore.Add(entity, pending);
            }
            pending.Reapply = reapply;
            pending.ReleasedForSave = false;
            pending.Multiplier = multiplier;
            return pending;
        }

        private void ReleaseOutputFactor(Entity entity)
        {
            try
            {
                RestoreOutputFactor(entity);
            }
            catch (Exception e)
            {
                RecordOutputRestoreFailure(QueueOutputRestoration(entity, reapply: false), e);
            }
        }

        private bool TryRestoreOutputFactor(Entity entity, OutputRestoration pending, bool beforeSave = false,
            float? factor = null, Cleanup cleanup = null)
        {
            // The temporary rotor write shares this factor. Keep ownership until that write is released.
            if (m_RotorFactorsToRestore.ContainsKey(entity))
                return false;
            try
            {
                if (beforeSave)
                {
                    if (pending.Reapply && !pending.Multiplier.HasValue && m_OutputFactors.TryGetValue(entity, out var owned))
                        pending.Multiplier = owned.Multiplier;
                    RestoreOutputFactor(entity);
                    pending.ReleasedForSave = true;
                    m_TrackingFactorsToRestore.Remove(entity);
                }
                else if (pending.ReleasedForSave)
                {
                    if (factor.HasValue && factor != 1f && CanWriteMixedOutput(entity))
                        SetOutputFactor(entity, factor.Value, GetStormState(entity).Factor < 1f);
                }
                else
                    RestoreOutputFactor(entity, factor);
                return true;
            }
            catch (Exception e)
            {
                if (cleanup != null)
                    cleanup.Record("output efficiency restoration", e, error => RecordOutputRestoreFailure(pending, error, beforeSave));
                else if (!beforeSave)
                    RecordOutputRestoreFailure(pending, e);
                return false;
            }
        }

        private void RecordOutputRestoreFailure(OutputRestoration pending, Exception error, bool beforeSave = false)
        {
            Mod.Log.WarnSaveFailure(ref m_ReportedTurbineSaveFailure, "Could not restore a turbine efficiency factor", error);
            if (!m_ReportedTurbineRestoreFailure && (beforeSave || ++pending.Failures >= InvalidReadingLimit))
            {
                m_ReportedTurbineRestoreFailure = true;
                Mod.Notify(NoticeKind.Failure, (beforeSave ? "A turbine's efficiency factor could not be released before saving. "
                    : "A turbine's efficiency factor could not be restored after repeated attempts. ") +
                    "Create a bug report in Options > Dynamic Wind & Solar.");
            }
        }
    }
}
