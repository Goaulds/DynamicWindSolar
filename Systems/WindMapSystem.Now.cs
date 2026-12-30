using System;
using System.Collections.Generic;
using System.Diagnostics;
using Game.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace DynamicWindSolar.Systems
{
    internal partial class WindMapSystem
    {
        private const double NowRefreshSeconds = 1d;

        private readonly TurbineSystem.WindMapSampler m_Sampler = new TurbineSystem.WindMapSampler();
        private readonly HashSet<Entity> m_NowDeleting = new HashSet<Entity>();
        private readonly Plane[] m_NowFrustum = new Plane[6];
        private NativeArray<Wind> m_NowWind;
        private NativeList<Entity> m_NowEntities;
        private NativeList<float> m_NowPhases;
        private NativeArray<float> m_NowPhaseView;
        private JobHandle m_NowCaptureJob, m_NowDrawJob;
        private TerrainHeightData m_NowTerrain;
        private WaterSurfaceData<SurfaceWater> m_NowWater;
        private NowFrame m_NowFront, m_NowBack;
        private IEnumerator<int> m_NowWork;
        private (Entity Prefab, Entity Original, int Height, bool HubHeight, float Shadow, bool Storm)? m_NowInputs;
        private (int2 Cell, float Spacing) m_NowView;
        private bool m_NowVisible, m_NowCapturing;
        private double m_NextNow;
#if TESTCONTROL
        private TestControl.WindMapTiming m_NowTiming;
        private long? m_NowOpened;
        private JobHandle m_NowFirstDraw;
        private string m_NowFirstResult;
#endif

        private void PauseNow()
        {
            m_NowVisible = false;
            m_NowInputs = null;
            m_NowDeleting.Clear();
            CancelNow();
#if TESTCONTROL
            m_NowOpened = null;
            m_NowFirstResult = null;
            m_NowFirstDraw = default;
#endif
        }

        private void CancelNow()
        {
            m_NowWork?.Dispose();
            m_NowWork = null;
            if (m_NowEntities.IsCreated)
                m_NowCaptureJob = m_NowEntities.Dispose(m_NowCaptureJob);
            m_NowCapturing = false;
            m_NextNow = 0;
#if TESTCONTROL
            m_NowTiming = default;
#endif
        }

        private void ResetNow()
        {
            PauseNow();
            m_NowCaptureJob.Complete();
            m_NowDrawJob.Complete();
            if (m_NowWind.IsCreated)
                m_NowWind.Dispose();
            if (m_NowPhases.IsCreated)
                m_NowPhases.Dispose();
            m_NowFront?.Dispose();
            m_NowBack?.Dispose();
            m_NowPhaseView = default;
            m_Sampler.Clear();
            m_NowFront = m_NowBack = null;
        }

        private void UpdateNow(int2 cell, float spacing, Settings settings)
        {
            var view = m_Camera.activeCamera;
            if (view == null)
                return;
            float shadow = settings.WindShadow && m_Turbines.LocalWindEnabled(settings) ? WindFarm.Strength(settings) : 0f;
            bool storm = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            var inputs = (m_Placement, m_Original, m_Placement == Entity.Null ? Height.value : 0, settings.HubHeight, shadow, storm);
            if (!m_NowInputs.HasValue || m_NowInputs.Value != inputs || !m_NowDeleting.SetEquals(m_Deleting))
            {
                CancelNow();
                m_NowVisible = false;
                m_NowInputs = inputs;
                m_NowDeleting.Clear();
                m_NowDeleting.UnionWith(m_Deleting);
                if (RotorHeight.value != 0)
                    RotorHeight.Update(0);
            }

#if TESTCONTROL
            long start = Stopwatch.GetTimestamp();
#endif
            double time = UnityEngine.Time.realtimeSinceStartupAsDouble;
            bool refreshing = m_NowCapturing || m_NowWork != null;
            bool built = refreshing && AdvanceNow();
            if (!refreshing && time >= m_NextNow && CaptureNow())
            {
                // Camera and wind changes are picked up by the next capture, even while the current frame is building.
                m_NowView = (cell, spacing);
                GeometryUtility.CalculateFrustumPlanes(view.nonJitteredProjectionMatrix * view.worldToCameraMatrix, m_NowFrustum);
                m_NextNow = time + NowRefreshSeconds;
                refreshing = true;
            }

            if (m_NowVisible)
                DrawNow(view.projectionMatrix * view.worldToCameraMatrix);
#if TESTCONTROL
            if (refreshing)
                m_NowTiming.Record(start);
            if (built)
            {
                string result = FormattableString.Invariant(
                    $"{m_NowTiming.Summary}, streaks={m_NowFront.Streaks.Length}, cone parts={m_NowFront.Shadows.Length}, spacing={m_NowView.Spacing:F0} m | Now vs panel: {m_Sampler.CheckPanel(m_Turbines)}.");
                if (m_NowOpened.HasValue && m_NowFirstResult == null)
                {
                    m_NowFirstDraw = m_NowDrawJob;
                    m_NowFirstResult = result;
                }
                else
                    Mod.Log.Info($"Wind map Now | {result}");
                m_NowTiming = default;
            }
#endif
        }

#if TESTCONTROL
        private void LogFirstNowDraw(long observedAt)
        {
            if (m_NowFirstResult == null || !m_NowFirstDraw.IsCompleted)
                return;
            double elapsed = (observedAt - m_NowOpened.Value) * 1000d / Stopwatch.Frequency;
            Mod.Log.Info(FormattableString.Invariant($"Wind map Now | first draw completed by {elapsed:F1} ms after opening | {m_NowFirstResult}"));
            m_NowOpened = null;
            m_NowFirstResult = null;
            m_NowFirstDraw = default;
        }
#endif

        private void DrawNow(float4x4 projection)
        {
            var buffer = m_Overlay.GetBuffer(out var dependency);
            m_NowDrawJob = m_NowFront.Draw = new DrawStreaksJob
            {
                Streaks = m_NowFront.Streaks.AsArray(), Paths = m_NowFront.Paths.AsArray(),
                Phases = m_NowPhaseView, Shadows = m_NowFront.Shadows.AsArray(), ViewProjection = projection,
                DeltaTime = math.min(UnityEngine.Time.unscaledDeltaTime, 0.1f), Buffer = buffer
            }.Schedule(JobHandle.CombineDependencies(dependency, m_NowDrawJob));
            m_Overlay.AddBufferWriter(m_NowDrawJob);
        }

        private bool CaptureNow()
        {
            if (!m_NowCaptureJob.IsCompleted)
                return false;
            m_NowCaptureJob.Complete();
            var map = m_Wind.GetMap(readOnly: true, out var writer);
            if (!map.IsCreated || map.Length == 0)
                return false;
            if (m_NowWind.IsCreated && m_NowWind.Length != map.Length)
                m_NowWind.Dispose();
            if (!m_NowWind.IsCreated)
                m_NowWind = new NativeArray<Wind>(map.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

            var copy = new CopyNowWindJob { Map = map, Snapshot = m_NowWind }.Schedule(writer);
            m_NowCaptureJob = copy;
            m_Wind.AddReader(copy);
            m_NowEntities = m_Turbines.CaptureWindMapSites(out var sites);
            m_NowCaptureJob = JobHandle.CombineDependencies(copy, sites);
            JobHandle.ScheduleBatchedJobs();
            m_NowCapturing = true;
            return true;
        }

        private bool AdvanceNow()
        {
            if (m_NowCapturing)
            {
                m_NowBack?.Draw.Complete();
                m_NowCaptureJob.Complete();
                m_NowBack ??= new NowFrame();
                m_NowWork = BuildNowFrame();
                m_NowCapturing = false;
            }

            // Read the surfaces on this thread. Polling the latest writer next frame can miss every completion.
            m_NowTerrain = m_Terrain.GetHeightData();
            if (!m_NowTerrain.isCreated)
                return false;
            m_NowWater = m_Water.GetSurfaceData(out var waterWriter);
            waterWriter.Complete();
            if (m_NowEntities.IsCreated)
                m_Turbines.CompleteWindMapSiteReads();

            // Budget geometry work separately from dependency waits, with extra time for the first frame.
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (m_NowVisible ? 17 : 30) / 10000;
            do
            {
                if (m_NowWork.MoveNext())
                    continue;

                m_NowWork.Dispose();
                m_NowWork = null;
                (m_NowFront, m_NowBack) = (m_NowBack, m_NowFront);
                m_NowVisible = true;
                return true;
            } while (System.Diagnostics.Stopwatch.GetTimestamp() < deadline);
            return false;
        }

        private IEnumerator<int> BuildNowFrame()
        {
            var frame = m_NowBack;
            var (cell, spacing) = m_NowView;
            var (prefab, original, height, hubHeight, shadow, storm) = m_NowInputs.Value;
            var (ratedWind, dimensions) = m_Turbines.ReadMapRotor(prefab, original, height);
            float speedHeight = prefab == Entity.Null ? height : TurbineSystem.ReadHubHeight(EntityManager, prefab);
            // Stored building readings may still contain wakes from the entities being removed.
            bool useBuiltWind = original == Entity.Null && m_NowDeleting.Count == 0;
            m_Sampler.Begin(m_NowWind, hubHeight, shadow, ratedWind, speedHeight, useBuiltWind);
            foreach (var entity in m_NowEntities)
            {
                if (entity != original && !m_NowDeleting.Contains(entity))
                    m_Sampler.Add(m_Turbines, entity, spacing, cell, prefab, storm, ref m_NowTerrain);
                yield return 0;
            }
            m_NowEntities.Dispose();

            float limit = CellMapSystem<Wind>.kMapSize * 0.5f - spacing * 0.5f;
            float lift = math.max(0.7f, spacing * 0.0125f);
            frame.Streaks.Length = MaxStreaks;
            frame.Paths.Length = MaxStreaks * PathPoints;
            frame.Shadows.Clear();
            for (int z = -Radius; z <= Radius; z++)
            for (int x = -Radius; x <= Radius; x++)
            {
                var offset = new int2(x, z);
                var index = cell + offset;
                // Keep the same phase slot for a world cell as the camera moves.
                var wrapped = ((index % GridWidth) + GridWidth) % GridWidth;
                int slot = wrapped.y * GridWidth + wrapped.x;
                frame.Streaks[slot] = default;
                float2 jitter = Unity.Mathematics.Random.CreateFromIndex(math.hash(index)).NextFloat2(-0.35f, 0.35f);
                float2 point = ((float2)index + jitter) * spacing;
                if (math.cmax(math.abs(point)) <= limit)
                {
                    var position = TurbineSystem.AtTerrain(new float3(point.x, 0f, point.y), ref m_NowTerrain);
                    foreach (int step in m_Sampler.Sample(m_Turbines, index, position, dimensions))
                        yield return step;
                    var (direction, speed) = m_Sampler.Result;
                    if (math.isfinite(speed) && math.lengthsq(direction) > 0f)
                    {
                        float step = PathCells * spacing / (PathPoints - 1);
                        point -= direction * (PathCells * 0.5f * spacing);
                        for (int i = 0; i < PathPoints; i++)
                        {
                            frame.Paths[slot * PathPoints + i] = Surface(point, lift, ref m_NowTerrain, ref m_NowWater);
                            float2 local = m_Sampler.Direction(new float3(point.x, 0f, point.y));
                            point += (math.lengthsq(local) > 0f ? local : direction) * step;
                        }
                        frame.Streaks[slot] = WindStreak(speed, spacing, offset);
                    }
                }
                yield return 0;
            }

            foreach (int step in BuildNowCones(frame, dimensions, spacing, lift))
                yield return step;

            if (m_NowPhaseView.Length < frame.Streaks.Length)
            {
                // Complete the current phase writer before resizing the shared array.
                m_NowDrawJob.Complete();
                if (!m_NowPhases.IsCreated)
                    m_NowPhases = new NativeList<float>(frame.Streaks.Length, Allocator.Persistent);
                var random = new Unity.Mathematics.Random(1u + (uint)m_NowPhases.Length);
                while (m_NowPhases.Length < frame.Streaks.Length)
                    m_NowPhases.Add(random.NextFloat());
                m_NowPhaseView = m_NowPhases.AsArray();
            }
            int rotorHeight = prefab == Entity.Null ? 0 : (int)math.round(dimensions.Height);
            if (RotorHeight.value != rotorHeight)
                RotorHeight.Update(rotorHeight);
        }

        // A soft cone behind each turbine, with slow violet streaks inside it.
        private IEnumerable<int> BuildNowCones(NowFrame frame, (float Height, float Diameter) dimensions, float spacing, float lift)
        {
            const int parts = 30;
            const int lanes = 9;
            var heights = m_Terrain.worldHeightMinMax;
            for (int source = 0; source < m_Sampler.ShadowSources; source++)
            {
                yield return 0;
                var (direction, diameter) = m_Sampler.ShadowSource(source);
                if (math.lengthsq(direction) == 0f || diameter <= 0f)
                    continue;
                var origin = m_Sampler.ShadowOrigin(source);
                float reach = WindFarm.Reach(diameter);
                float2 end = origin + direction * reach;
                // Test the whole wake, including sources just beyond the screen that cast into it.
                float pad = WindFarm.WakeWidth(diameter, reach) + 4f * spacing;
                float2 low = math.min(origin, end) - pad;
                float2 high = math.max(origin, end) + pad;
                var bounds = new Bounds();
                bounds.SetMinMax(new Vector3(low.x, heights.x - pad, low.y), new Vector3(high.x, heights.y + pad, high.y));
                if (!GeometryUtility.TestPlanesAABB(m_NowFrustum, bounds))
                    continue;

                float step = reach / parts;
                float strongest = 0f;
                var from = Surface(origin, lift, ref m_NowTerrain, ref m_NowWater);
                for (int part = 1; part <= parts; part++)
                {
                    float middle = (part - 0.5f) * step;
                    float2 point = origin + direction * middle;
                    var to = Surface(origin + direction * (part * step), lift, ref m_NowTerrain, ref m_NowWater);
                    var position = TurbineSystem.AtTerrain(new float3(point.x, 0f, point.y), ref m_NowTerrain);
                    float deficit = m_Sampler.ShadowDeficit(source, position, dimensions, direction);
                    // A faint cone stays where strong wind hides the loss: it returns when the wind drops.
                    float loss = math.max(0.12f, math.saturate(m_Sampler.ShadowLoss(position, deficit) / 0.3f)) *
                        math.saturate(deficit / 0.05f);
                    strongest = math.max(strongest, loss);
                    float width = WindFarm.WakeWidth(diameter, middle);
                    if (loss > 0.02f)
                    {
                        // Two layers give the cone soft sides.
                        float opacity = loss * math.smoothstep(0f, diameter, middle);
                        frame.Shadows.Add(new Shadow { From = from, To = to, Width = width, Opacity = 0.16f * opacity });
                        frame.Shadows.Add(new Shadow { From = from, To = to, Width = 0.6f * width, Opacity = 0.2f * opacity });
                    }
                    from = to;
                    yield return 0;
                }
                if (strongest <= 0.02f)
                    continue;

                var across = new float2(-direction.y, direction.x);
                for (int lane = 0; lane < lanes; lane++)
                {
                    float offset = 0.45f * (2f * lane / (lanes - 1) - 1f);
                    for (int i = 0; i < PathPoints; i++)
                    {
                        float distance = math.lerp(0.02f, 0.95f, i / (PathPoints - 1f)) * reach;
                        frame.Paths.Add(Surface(origin + direction * distance + across * (offset * WindFarm.WakeWidth(diameter, distance)),
                            1.5f * lift, ref m_NowTerrain, ref m_NowWater));
                    }
                    frame.Streaks.Add(new Streak
                    {
                        Color = new Color(0.66f, 0.28f, 1f),
                        Length = 0.22f,
                        Rate = 0.35f * spacing / reach,
                        Opacity = math.lerp(0.25f, 0.95f, strongest),
                        Width = math.min(spacing * 0.024f, diameter * 0.05f),
                        Fade = 0.85f
                    });
                    yield return 0;
                }
            }
        }

        private sealed class NowFrame : IDisposable
        {
            internal NativeList<Streak> Streaks;
            internal NativeList<float3> Paths;
            internal NativeList<Shadow> Shadows;
            internal JobHandle Draw;

            internal NowFrame()
            {
                try
                {
                    Streaks = new NativeList<Streak>(MaxStreaks, Allocator.Persistent);
                    Paths = new NativeList<float3>(MaxStreaks * PathPoints, Allocator.Persistent);
                    Shadows = new NativeList<Shadow>(Allocator.Persistent);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                if (Streaks.IsCreated)
                    Streaks.Dispose();
                if (Paths.IsCreated)
                    Paths.Dispose();
                if (Shadows.IsCreated)
                    Shadows.Dispose();
            }
        }

        [BurstCompile]
        private struct CopyNowWindJob : IJob
        {
            [ReadOnly] public NativeArray<Wind> Map;
            [WriteOnly] public NativeArray<Wind> Snapshot;

            public void Execute() => Snapshot.CopyFrom(Map);
        }
    }
}
