using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private const float RestartFrames = 0.01f * WindSystemExtension.FramesPerDay;
        private const float ReferenceHubHeight = 80f;
        private const float HeightExponent = 1f / 7f;

        internal struct StormState
        {
            public float Factor;
            public bool Stopped;
            public uint? RestartFrame;

            public static StormState Running => new StormState { Factor = 1f };
        }

        private struct StormLimit
        {
            public StormState State;
            public int InvalidReadings;
        }

        private enum StormRelease { None, InvalidReading, Inactive }

        private sealed class StormRestoration
        {
            public int Failures;
            public bool Reapply;
        }

        private struct RotorLimit
        {
            public float Factor;
            public int InvalidReadings;
        }

        private struct RotorSample
        {
            public double TotalWind;
            public int Count;
            public float RatedWind;
            public bool Invalid;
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
        private WindSystemExtension m_Weather;
        private SimulationSystem m_Simulation;
        private PrefabSystem m_Prefabs;
        private EntityQuery m_Turbines;
        private EntityQuery m_TurbinePrefabs;

        private Dictionary<Entity, StormLimit> m_StormLimits = new Dictionary<Entity, StormLimit>();
        private Dictionary<Entity, StormLimit> m_NextStormLimits = new Dictionary<Entity, StormLimit>();
        private Dictionary<Entity, RotorLimit> m_RotorLimits = new Dictionary<Entity, RotorLimit>();
        private Dictionary<Entity, RotorLimit> m_NextRotorLimits = new Dictionary<Entity, RotorLimit>();
        private readonly Dictionary<Entity, RotorSample> m_RotorSamples = new Dictionary<Entity, RotorSample>();
        private readonly Dictionary<Entity, float> m_MeshFactors = new Dictionary<Entity, float>();
        private readonly Dictionary<Entity, List<(int Index, float Original, float Written)>> m_OriginalRotorSpeeds =
            new Dictionary<Entity, List<(int Index, float Original, float Written)>>();
        private readonly List<Entity> m_RestoredMeshes = new List<Entity>();
        private readonly Dictionary<Entity, (float Original, float Written)> m_StormFactors =
            new Dictionary<Entity, (float Original, float Written)>();
        private readonly Dictionary<Entity, StormRestoration> m_StormLimitsToRestore = new Dictionary<Entity, StormRestoration>();
        private readonly List<Entity> m_RestoredStormLimits = new List<Entity>();
        private bool m_RotorCleanupPending;
        private bool m_ReportedStormSaveFailure;
        private bool m_ReportedStormRestoreFailure;
        private int m_AnnouncedStopped;
        private uint m_LastStormNoticeHour;
        private bool m_SettingsUpdatePending;
        private uint? m_ProcessedWindVersion;
        private uint? m_ReadWindVersion;
        private uint? m_DeferredWindVersion;
        private int m_WindDeferrals;
        private uint m_LastWindReadFrame;
        private UpdateTimings m_UpdateTimings;
        private UpdateTimings m_MapWaitTimings;
        private UpdateTimings m_EntityWaitTimings;
        private UpdateTimings m_TurbineLoopTimings;
        private UpdateTimings m_RotorWriteTimings;

        private readonly HashSet<Entity> m_CheckedHubPrefabs = new HashSet<Entity>();
        private readonly Dictionary<Entity, (float Original, float Written)> m_OriginalRatedWinds =
            new Dictionary<Entity, (float Original, float Written)>();

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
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
            m_TurbinePrefabs = GetEntityQuery(
                ComponentType.ReadOnly<WindPoweredData>(),
                ComponentType.ReadOnly<PrefabData>(),
                ComponentType.Exclude<ServiceUpgradeData>());
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => UpdateInterval;

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            ApplySettings(null);
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnDestroy()
        {
            ApplySettings(null);
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            RestoreStormLimitsAfterSave();
            if (m_RotorCleanupPending)
                RestoreRotorSpeeds();

            var settings = Mod.Options;
            if (settings == null)
                return;

            uint frame = m_Simulation.frameIndex;
            m_Weather.CheckTimeline(frame);
            long start = settings.DetailedLogging ? Stopwatch.GetTimestamp() : 0;
            UpdateTurbines(settings, frame, m_SettingsUpdatePending);
            m_Weather.ApplySolarClouds(settings);
            if (settings.DetailedLogging)
                m_UpdateTimings.Record("Turbine system update", frame, start);
        }

        internal void UpdateWhilePaused(Settings settings)
        {
            if (m_SettingsUpdatePending && m_Simulation.selectedSpeed == 0f)
                UpdateTurbines(settings, m_Simulation.frameIndex, immediate: true);
        }

        internal void ApplyLoadedStormProtection(Settings settings)
        {
            if (settings?.StormControl != true || FeatureFailures.Disabled(Feature.Storm) || math.isfinite(m_Weather.Strength))
                return;

            try
            {
                uint frame = m_Simulation.frameIndex;
                ApplyHubHeight(settings.HubHeight);
                var map = WindSystemExtension.ReadWindMap(m_Wind);
                bool storm = true, rotors = false;
                // The loaded map has no wind version of its own. Leave scheduling to the regular update.
                ReadTurbines(settings, frame, map, ref storm, ref rotors);
            }
            catch (Exception e)
            {
                DisableStorm(e);
            }
        }

        private void UpdateTurbines(Settings settings, uint frame, bool immediate)
        {
            if (!math.isfinite(m_Weather.Strength))
                return;
            uint version = m_Weather.WindVersion;
            // Schedule from the producer's frame, regardless of the order of the two systems.
            if (!immediate && (m_ProcessedWindVersion == version ||
                unchecked(frame - m_Weather.LastWindFrame) < UpdateInterval))
                return;

            bool storm = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            bool rotors = settings.RealisticRotorSpeed && !m_RotorCleanupPending && !FeatureFailures.Disabled(Feature.Rotor);
            if (!storm && !rotors)
            {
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
                bool timing = settings.DetailedLogging;
                long start = timing ? Stopwatch.GetTimestamp() : 0;
                var map = m_Wind.GetMap(readOnly: true, out var writer);
                if (m_WindDeferrals < MaxWindDeferrals && !writer.IsCompleted)
                {
                    m_WindDeferrals++;
                    return;
                }
                writer.Complete();
                m_SettingsUpdatePending = false;
                if (timing)
                    m_MapWaitTimings.Record("Turbine map wait", frame, start);
                if (m_ReadWindVersion != version)
                {
                    m_ReadWindVersion = version;
                    m_LastWindReadFrame = frame;
                }
                success = ReadTurbines(settings, frame, map, ref storm, ref rotors);
            }
            catch (Exception e)
            {
                m_SettingsUpdatePending = false;
                if (storm)
                    DisableStorm(e);
                if (rotors)
                    DisableRotors(e);
                return;
            }
            if (rotors)
            {
                try
                {
                    UpdateRotorSpeeds(frame, settings.DetailedLogging);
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
            bool timing = settings.DetailedLogging;
            long start = timing ? Stopwatch.GetTimestamp() : 0;
            bool success = true;
            m_Turbines.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            using var turbines = m_Turbines.ToEntityArray(Allocator.Temp);
            if (timing)
            {
                m_EntityWaitTimings.Record("Turbine entity dependency wait", frame, start);
                start = Stopwatch.GetTimestamp();
            }

            float cutOutMultiplier = CutOutMultiplier(settings);
            StormEvents shutdowns = default, restarts = default;
            int totalTurbines = 0, invalidReleases = 0, inactiveReleases = 0;
            foreach (var entity in turbines)
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                bool isTurbine = EntityManager.HasComponent<WindPoweredData>(prefab);
                if (!isTurbine && !m_StormLimits.ContainsKey(entity))
                    continue;

                if (isTurbine)
                    totalTurbines++;
                float rated = isTurbine ? EntityManager.GetComponentData<WindPoweredData>(prefab).m_MaximumWind : float.NaN;
                float wind = WindSystemExtension.MeasureWind(EntityManager.GetComponentData<Transform>(entity).m_Position, map);
                if (storm && !m_StormLimitsToRestore.ContainsKey(entity))
                {
                    try
                    {
                        bool hadLimit = m_StormLimits.TryGetValue(entity, out var limit);
                        var release = UpdateStormLimit(entity, wind, rated * cutOutMultiplier, frame, limit, hadLimit,
                            ref shutdowns, ref restarts);
                        if (release == StormRelease.InvalidReading)
                            invalidReleases++;
                        else if (release == StormRelease.Inactive)
                            inactiveReleases++;
                        if (hadLimit)
                            m_StormLimits.Remove(entity);
                    }
                    catch (Exception e)
                    {
                        storm = false;
                        success = false;
                        DisableStorm(e);
                    }
                }
                if (rotors && isTurbine)
                {
                    try
                    {
                        AddRotorSample(prefab, wind, rated);
                    }
                    catch (Exception e)
                    {
                        rotors = false;
                        success = false;
                        DisableRotors(e);
                    }
                }
            }

            if (timing)
                m_TurbineLoopTimings.Record("Turbine loop", frame, start);
            if (!storm)
                return success;
            try
            {
                // Anything left in the old set dropped out of the building query.
                int leftQuery = 0;
                foreach (var entry in m_StormLimits)
                {
                    if (m_StormLimitsToRestore.ContainsKey(entry.Key))
                        m_NextStormLimits.Add(entry.Key, entry.Value);
                    else
                    {
                        ReleaseStormFactor(entry.Key);
                        leftQuery++;
                    }
                }
                if (invalidReleases > 0 || inactiveReleases > 0 || leftQuery > 0)
                    Mod.Log.Info($"Storm limits released | Missing measurements={invalidReleases}, " +
                        $"inactive={inactiveReleases}, left turbine query={leftQuery}.");
                m_StormLimits.Clear();
                (m_StormLimits, m_NextStormLimits) = (m_NextStormLimits, m_StormLimits);
                ReportStormEvents(settings, frame, totalTurbines, shutdowns, restarts);
            }
            catch (Exception e)
            {
                success = false;
                DisableStorm(e);
            }
            return success;
        }

        private StormRelease UpdateStormLimit(Entity entity, float wind, float cutOut, uint frame, StormLimit limit, bool hadLimit,
            ref StormEvents shutdowns, ref StormEvents restarts)
        {
            var building = EntityManager.GetComponentData<Building>(entity);
            if (BuildingUtils.CheckOption(building, BuildingOption.Inactive))
            {
                if (!hadLimit)
                    return StormRelease.None;
                ReleaseStormFactor(entity);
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
                    SetStormFactor(entity, limit.State.Factor);
                }
                else
                {
                    ReleaseStormFactor(entity);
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
            {
                m_NextStormLimits.Add(entity, limit);
                SetStormFactor(entity, limit.State.Factor);
            }
            else if (hadLimit)
            {
                ReleaseStormFactor(entity);
            }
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

        // Callers handle missing readings before advancing the storm state.
        internal static StormState AdvanceStorm(StormState state, float wind, float cutOut, uint frame)
        {
            if (wind >= cutOut)
            {
                state.Stopped = true;
                state.RestartFrame = null;
                state.Factor = 0f;
                return state;
            }
            if (state.Stopped)
            {
                if (wind >= RestartWind(cutOut))
                    return state;

                state.Stopped = false;
                state.RestartFrame = frame;
            }

            state.Factor = StormThrottle(wind, cutOut);
            if (state.RestartFrame.HasValue)
            {
                float progress = (frame - state.RestartFrame.Value) / RestartFrames;
                state.Factor = math.min(state.Factor, math.saturate(progress));
                if (progress >= 1f)
                    state.RestartFrame = null;
            }
            return state;
        }

        private void SetStormFactor(Entity entity, float factor)
        {
            EntityManager.CompleteDependencyBeforeRW<Efficiency>();
            var buffer = EntityManager.GetBuffer<Efficiency>(entity);
            float current = ReadDisabledFactor(buffer);
            float original = OriginalStormFactor(entity, current);
            float target = original * factor;
            if (!math.isfinite(target) || current == target)
                return;

            BuildingUtils.SetEfficiencyFactor(buffer, EfficiencyFactor.Disabled, target);
            m_StormFactors[entity] = (original, target);
        }

        internal float OriginalStormFactor(Entity entity, float current) =>
            m_StormFactors.TryGetValue(entity, out var value) && current == value.Written ? value.Original : current;

        private static float ReadDisabledFactor(DynamicBuffer<Efficiency> buffer)
        {
            foreach (var factor in buffer)
            {
                if (factor.m_Factor == EfficiencyFactor.Disabled)
                    return factor.m_Efficiency;
            }
            return 1f;
        }

        internal static float CutOutMultiplier(Settings settings) => math.clamp(settings.CutOutWind, 150, 300) / 100f;

        internal static float RestartWind(float cutOut) => cutOut * 0.85f;

        internal static float ThrottleStart(float cutOut) => cutOut * 0.90f;

        internal static float StormThrottle(float wind, float cutOut) =>
            1f - math.smoothstep(ThrottleStart(cutOut), cutOut, wind);

        internal static float WindFraction(float wind, float ratedWind)
        {
            if (!math.isfinite(wind) || wind < 0f || !math.isfinite(ratedWind) || ratedWind <= 0f)
                return float.NaN;
            float ratio = math.saturate(wind / ratedWind);
            return ratio * ratio * ratio;
        }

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
                ? math.clamp(math.pow(height / ReferenceHubHeight, HeightExponent), 0.7f, 1.3f) : 1f;

        internal NativeArray<Entity> ReadTurbinePrefabs()
        {
            m_TurbinePrefabs.CompleteDependency();
            return m_TurbinePrefabs.ToEntityArray(Allocator.Temp);
        }

        internal StormState GetStormState(Entity entity) =>
            m_StormLimits.TryGetValue(entity, out var limit) &&
            (!m_StormLimitsToRestore.ContainsKey(entity) ||
                (m_StormFactors.TryGetValue(entity, out var owned) && owned.Written != owned.Original))
                ? limit.State : StormState.Running;

        internal bool HasStormLimits => m_StormLimits.Count > 0;

        private void RestoreStormFactor(Entity entity, bool forSave = false, float? savedLimit = null)
        {
            if (!m_StormFactors.TryGetValue(entity, out var value))
                return;

            if (EntityManager.HasBuffer<Efficiency>(entity))
            {
                EntityManager.CompleteDependencyBeforeRW<Efficiency>();
                var buffer = EntityManager.GetBuffer<Efficiency>(entity);
                if (ReadDisabledFactor(buffer) == value.Written)
                {
                    bool inactive = EntityManager.HasComponent<Building>(entity) &&
                        BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
                    float target = inactive ? 0f : value.Original * (savedLimit ?? 1f);
                    if (target != value.Written)
                        BuildingUtils.SetEfficiencyFactor(buffer, EfficiencyFactor.Disabled, target);
                    if (forSave || (savedLimit.HasValue && !inactive))
                    {
                        m_StormFactors[entity] = (value.Original, target);
                        return;
                    }
                }
            }
            m_StormFactors.Remove(entity);
        }

        private void ReportStormEvents(Settings settings, uint frame, int totalTurbines, StormEvents shutdowns, StormEvents restarts)
        {
            if (shutdowns.Count > 0)
                Mod.Log.Info($"Storm shutdown | Turbines={shutdowns.Count}, local wind={shutdowns.DescribeWind()}.");
            if (restarts.Count > 0)
                Mod.Log.Info($"Storm restart | Turbines={restarts.Count}, local wind={restarts.DescribeWind()}, " +
                    $"missing measurements={restarts.Count - restarts.MeasuredCount}.");

            if (shutdowns.Count == 0 && m_AnnouncedStopped == 0)
                return;

            int stopped = 0;
            foreach (var limit in m_StormLimits.Values)
            {
                if (limit.State.Stopped)
                    stopped++;
            }
            if (stopped == 0)
                m_AnnouncedStopped = 0;

            uint hour = (uint)((ulong)frame * 24 / (uint)WindSystemExtension.FramesPerDay);
            if (!settings.ShowNotifications || stopped <= m_AnnouncedStopped ||
                (m_AnnouncedStopped > 0 && hour == m_LastStormNoticeHour))
                return;

            m_AnnouncedStopped = stopped;
            m_LastStormNoticeHour = hour;
            string turbines = totalTurbines == 1 ? "turbine" : "turbines";
            Mod.Notify(NoticeKind.Storm, $"High winds have stopped {stopped} of {totalTurbines} {turbines}.");
        }

        private void AddRotorSample(Entity prefab, float wind, float rated)
        {
            m_RotorSamples.TryGetValue(prefab, out var sample);
            if (!math.isfinite(wind) || !math.isfinite(rated) || rated <= 0f)
                sample.Invalid = true;
            else
            {
                sample.TotalWind += wind;
                sample.Count++;
                sample.RatedWind = rated;
            }
            m_RotorSamples[prefab] = sample;
        }

        private void UpdateRotorSpeeds(uint frame, bool timing)
        {
            foreach (var entry in m_RotorSamples)
            {
                var prefab = entry.Key;
                var sample = entry.Value;
                if (!m_RotorLimits.TryGetValue(prefab, out var limit))
                    limit.Factor = 1f;

                if (sample.Invalid)
                {
                    if (++limit.InvalidReadings >= InvalidReadingLimit)
                        continue;
                }
                else
                {
                    float averageWind = (float)(sample.TotalWind / sample.Count);
                    limit.Factor = averageWind > sample.RatedWind ? sample.RatedWind / averageWind : 1f;
                    limit.InvalidReadings = 0;
                }

                if (limit.Factor < 1f)
                {
                    m_NextRotorLimits.Add(prefab, limit);
                    CollectMeshFactors(prefab, limit.Factor);
                }
            }

            m_RotorSamples.Clear();
            m_RotorLimits.Clear();
            (m_RotorLimits, m_NextRotorLimits) = (m_NextRotorLimits, m_RotorLimits);
            long start = timing ? Stopwatch.GetTimestamp() : 0;
            ApplyMeshFactors();
            if (timing)
                m_RotorWriteTimings.Record("Turbine rotor writes", frame, start);
            m_MeshFactors.Clear();
        }

        private void CollectMeshFactors(Entity prefab, float factor)
        {
            if (!EntityManager.HasBuffer<SubMesh>(prefab))
                return;

            EntityManager.CompleteDependencyBeforeRO<SubMesh>();
            foreach (var subMesh in EntityManager.GetBuffer<SubMesh>(prefab, true))
            {
                var mesh = subMesh.m_SubMesh;
                if (!EntityManager.HasBuffer<ProceduralBone>(mesh))
                    continue;

                // Shared mesh prefabs can only have one speed, so use the strictest cap.
                m_MeshFactors[mesh] = m_MeshFactors.TryGetValue(mesh, out float other) ? math.min(factor, other) : factor;
            }
        }

        private void ApplyMeshFactors()
        {
            if (m_MeshFactors.Count == 0 && m_OriginalRotorSpeeds.Count == 0)
                return;

            // Rendering jobs hold read access to these prefab buffers.
            EntityManager.CompleteDependencyBeforeRW<ProceduralBone>();

            foreach (var entry in m_MeshFactors)
            {
                var mesh = entry.Key;
                var bones = EntityManager.GetBuffer<ProceduralBone>(mesh);
                if (!m_OriginalRotorSpeeds.TryGetValue(mesh, out var originals))
                {
                    originals = new List<(int Index, float Original, float Written)>();
                    for (int i = 0; i < bones.Length; i++)
                    {
                        if (bones[i].m_Type == BoneType.WindTurbineRotation)
                            originals.Add((i, bones[i].m_Speed, bones[i].m_Speed));
                    }
                    m_OriginalRotorSpeeds.Add(mesh, originals);
                }

                WriteRotorSpeeds(bones, originals, entry.Value);
            }

            foreach (var entry in m_OriginalRotorSpeeds)
            {
                var mesh = entry.Key;
                if (m_MeshFactors.ContainsKey(mesh))
                    continue;
                if (EntityManager.HasBuffer<ProceduralBone>(mesh))
                    WriteRotorSpeeds(EntityManager.GetBuffer<ProceduralBone>(mesh), entry.Value, 1f, restore: true);
                m_RestoredMeshes.Add(mesh);
            }

            foreach (var mesh in m_RestoredMeshes)
                m_OriginalRotorSpeeds.Remove(mesh);
            m_RestoredMeshes.Clear();
        }

        private static void WriteRotorSpeeds(DynamicBuffer<ProceduralBone> bones,
            List<(int Index, float Original, float Written)> originals, float factor, bool restore = false)
        {
            for (int i = 0; i < originals.Count; i++)
            {
                var (index, original, written) = originals[i];
                if (index >= bones.Length)
                    continue;

                var bone = bones[index];
                if (bone.m_Type != BoneType.WindTurbineRotation || (restore && bone.m_Speed != written))
                    continue;
                if (bone.m_Speed != written)
                    original = bone.m_Speed;
                float speed = original * factor;
                if (bone.m_Speed == speed)
                    continue;
                bone.m_Speed = speed;
                bones[index] = bone;
                originals[i] = (index, original, speed);
            }
        }

        internal void ApplyHubHeight(bool enabled)
        {
            if (enabled && FeatureFailures.Disabled(Feature.HubHeight))
                return;
            try
            {
                UpdateHubHeight(enabled);
            }
            catch (Exception e)
            {
                bool first = FeatureFailures.Record(Feature.HubHeight, e);
                RestoreHubHeights();
                if (first)
                    FeatureFailures.Notify(Feature.HubHeight);
            }
        }

        private void UpdateHubHeight(bool enabled)
        {
            if (!enabled)
            {
                if (m_OriginalRatedWinds.Count > 0)
                    m_TurbinePrefabs.CompleteDependency();
                foreach (var entry in m_OriginalRatedWinds)
                {
                    RestoreHubHeight(entry.Key, entry.Value);
                }
                m_OriginalRatedWinds.Clear();
                m_CheckedHubPrefabs.Clear();
                return;
            }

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
                float multiplier = HubHeightMultiplier(height, enabled);

                // The game measures all turbines at the same height, so adjust the wind needed for rated power.
                float rated = original.m_MaximumWind / multiplier;
                if (!math.isfinite(rated) || data.m_MaximumWind == rated)
                    continue;

                float previous = data.m_MaximumWind;
                data.m_MaximumWind = rated;
                EntityManager.SetComponentData(entity, data);
                m_OriginalRatedWinds.Add(entity, (previous, rated));
            }
        }

        private void RestoreHubHeight(Entity entity, (float Original, float Written) value)
        {
            if (!EntityManager.HasComponent<WindPoweredData>(entity))
                return;
            var data = EntityManager.GetComponentData<WindPoweredData>(entity);
            if (data.m_MaximumWind == value.Written)
            {
                data.m_MaximumWind = value.Original;
                EntityManager.SetComponentData(entity, data);
            }
        }

        private void RestoreHubHeights()
        {
            var restored = new List<Entity>();
            foreach (var entry in m_OriginalRatedWinds)
            {
                try
                {
                    RestoreHubHeight(entry.Key, entry.Value);
                    restored.Add(entry.Key);
                }
                catch (Exception e)
                {
                    FeatureFailures.Record(Feature.HubHeight, e);
                }
            }
            foreach (var entity in restored)
                m_OriginalRatedWinds.Remove(entity);
            m_CheckedHubPrefabs.Clear();
        }

        internal void ApplySettings(Settings settings)
        {
            m_SettingsUpdatePending = settings != null;
            if (settings == null)
            {
                ResetWindTiming();
                m_ReportedStormSaveFailure = false;
                m_ReportedStormRestoreFailure = false;
            }
            if (settings?.DetailedLogging != true)
                m_UpdateTimings = m_MapWaitTimings = m_EntityWaitTimings = m_TurbineLoopTimings = m_RotorWriteTimings = default;
            if (settings?.StormControl != true)
            {
                int count = ReleaseStormLimits();
                if (count > 0)
                    Mod.Log.Info($"Storm limits released | Storm protection turned off, limits={count}.");
            }
            if (settings?.RealisticRotorSpeed != true)
            {
                ClearRotorLimits();
                RestoreRotorSpeeds();
            }
            if (settings?.HubHeight != true)
                ApplyHubHeight(false);
            else if (Game.SceneFlow.GameManager.instance.gameMode.IsGame())
                ApplyHubHeight(true);
        }

        private int ReleaseStormLimits()
        {
            m_AnnouncedStopped = 0;
            foreach (var entity in m_StormLimits.Keys)
                QueueStormRestoration(entity, reapply: false);
            foreach (var entity in m_NextStormLimits.Keys)
                QueueStormRestoration(entity, reapply: false);
            m_StormLimits.Clear();
            m_NextStormLimits.Clear();
            int pending = m_StormLimitsToRestore.Count;
            RestoreStormLimitsAfterSave();
            int released = pending - m_StormLimitsToRestore.Count;
            return released;
        }

        internal void ResetWindTiming()
        {
            m_ProcessedWindVersion = m_ReadWindVersion = m_DeferredWindVersion = null;
            m_WindDeferrals = 0;
            m_LastWindReadFrame = 0;
            m_UpdateTimings = m_MapWaitTimings = m_EntityWaitTimings = m_TurbineLoopTimings = m_RotorWriteTimings = default;
        }

        internal void ResetWeatherHistory()
        {
            ResetWindTiming();
            ReleaseStormLimits();
            ClearRotorLimits();
            RestoreRotorSpeeds();
        }

        private void DisableStorm(Exception exception)
        {
            bool first = FeatureFailures.Record(Feature.Storm, exception);
            int released = ReleaseStormLimits();
            if (released > 0)
                Mod.Log.Info($"Storm limits released | Storm protection failed, turbines={released}.");
            if (first)
                FeatureFailures.Notify(Feature.Storm);
        }

        private void ClearRotorLimits()
        {
            m_RotorSamples.Clear();
            m_MeshFactors.Clear();
            m_RotorLimits.Clear();
            m_NextRotorLimits.Clear();
            m_RestoredMeshes.Clear();
        }

        private void DisableRotors(Exception exception)
        {
            bool first = FeatureFailures.Record(Feature.Rotor, exception);
            ClearRotorLimits();
            RestoreRotorSpeeds();
            if (first)
                FeatureFailures.Notify(Feature.Rotor);
        }

        private void RestoreRotorSpeeds()
        {
            foreach (var entry in m_OriginalRotorSpeeds)
            {
                try
                {
                    if (EntityManager.HasBuffer<ProceduralBone>(entry.Key))
                    {
                        EntityManager.CompleteDependencyBeforeRW<ProceduralBone>();
                        WriteRotorSpeeds(EntityManager.GetBuffer<ProceduralBone>(entry.Key), entry.Value, 1f, restore: true);
                    }
                    m_RestoredMeshes.Add(entry.Key);
                }
                catch (Exception e)
                {
                    if (FeatureFailures.Record(Feature.Rotor, e))
                        FeatureFailures.Notify(Feature.Rotor);
                }
            }
            foreach (var mesh in m_RestoredMeshes)
                m_OriginalRotorSpeeds.Remove(mesh);
            m_RestoredMeshes.Clear();
            m_RotorCleanupPending = m_OriginalRotorSpeeds.Count > 0;
        }

        public void PreSerialize(Context context)
        {
            try
            {
                // Mark every limit for restoration before releasing any of them.
                foreach (var entity in m_StormLimits.Keys)
                    QueueStormRestoration(entity, reapply: true);
                foreach (var entry in m_StormLimitsToRestore)
                {
                    TryRestoreStormFactor(entry.Key, entry.Value, beforeSave: true);
                }

                if (m_RotorCleanupPending)
                    RestoreRotorSpeeds();
            }
            catch (Exception e)
            {
                Mod.Log.WarnSaveFailure(ref m_ReportedStormSaveFailure, "Could not finish turbine cleanup before saving", e);
            }
        }

        internal void RestoreStormLimitsAfterSave()
        {
            foreach (var entry in m_StormLimitsToRestore)
            {
                var entity = entry.Key;
                float? factor = entry.Value.Reapply && m_StormLimits.TryGetValue(entity, out var limit)
                    ? limit.State.Factor : null;
                if (TryRestoreStormFactor(entity, entry.Value, factor: factor))
                    m_RestoredStormLimits.Add(entity);
            }
            foreach (var entity in m_RestoredStormLimits)
                m_StormLimitsToRestore.Remove(entity);
            m_RestoredStormLimits.Clear();
        }

        private StormRestoration QueueStormRestoration(Entity entity, bool reapply)
        {
            if (!m_StormLimitsToRestore.TryGetValue(entity, out var pending))
            {
                pending = new StormRestoration();
                m_StormLimitsToRestore.Add(entity, pending);
            }
            pending.Reapply = reapply;
            return pending;
        }

        private void ReleaseStormFactor(Entity entity)
        {
            try
            {
                RestoreStormFactor(entity);
            }
            catch (Exception e)
            {
                RecordStormRestoreFailure(QueueStormRestoration(entity, reapply: false), e);
            }
        }

        private bool TryRestoreStormFactor(Entity entity, StormRestoration pending, bool beforeSave = false, float? factor = null)
        {
            try
            {
                RestoreStormFactor(entity, beforeSave && pending.Reapply, factor);
                return true;
            }
            catch (Exception e)
            {
                RecordStormRestoreFailure(pending, e, beforeSave);
                return false;
            }
        }

        private void RecordStormRestoreFailure(StormRestoration pending, Exception error, bool beforeSave = false)
        {
            Mod.Log.WarnSaveFailure(ref m_ReportedStormSaveFailure, "Could not restore a turbine storm factor", error);
            if (!m_ReportedStormRestoreFailure && (beforeSave || ++pending.Failures >= InvalidReadingLimit))
            {
                m_ReportedStormRestoreFailure = true;
                Mod.Notify(NoticeKind.Failure, (beforeSave ? "A turbine's storm limit could not be released before saving. "
                    : "A turbine's storm limit could not be restored after repeated attempts. ") +
                    "Create a bug report in Options > Dynamic Wind & Solar.");
            }
        }
    }
}
