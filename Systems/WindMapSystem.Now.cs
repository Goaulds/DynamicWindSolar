using System;
using System.Collections.Generic;
using System.Diagnostics;
using Game.Buildings;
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
        private readonly List<Entity> m_NowSiteOrder = new List<Entity>();
        private readonly Plane[] m_NowFrustum = new Plane[6];
        private NativeArray<Wind> m_NowWind;
        private NativeList<Entity> m_NowEntities;
        private NativeList<TurbineSystem.WindMapSite> m_NowSites;
        private NativeList<TurbineSystem.RotorUpgrade> m_NowUpgrades;
        private NativeList<Efficiency> m_NowFactors;
        private NativeList<ushort> m_NowHeights, m_NowDownscaledHeights;
        private NativeArray<float> m_NowPhases;
        private NativeArray<float3> m_NowShadowStyles;
        private JobHandle m_NowCaptureJob, m_NowSiteJob, m_NowTerrainJob, m_NowDrawJob, m_NowSurfaceJob;
        private WindMapCapture m_NowPending;
        private (int3 Resolution, float3 Scale, float3 Offset, bool Backdrop, bool Downscaled)? m_NowTerrainInfo;
        private TerrainHeightData m_NowTerrain, m_NowTerrainSnapshot;
        private WaterSurfaceData<SurfaceWater> m_NowWater;
        private NowFrame m_NowFront, m_NowBack;
        private WindMapShadows m_NowShadowLayout, m_NowShadowPaths;
        private IEnumerator<int> m_NowWork;
        private WindMapPictureStamp<PictureInputs, Matrix4x4> m_NowCapture;
        private (bool Average, Entity Prefab, int Height) m_NowSelection;
        private bool m_NowCapturing, m_NowProjecting, m_NowPreview;
#if TESTCONTROL
        private NativeArray<int2> m_NowDrawCounts;
        private bool m_NowDrawCountsPending;
        private TestControl.WindMapTiming m_NowTiming;
        private long? m_NowOpened;
        private long? m_AverageStarted;
        private JobHandle m_NowFirstDraw;
        private string m_NowFirstResult;
#endif

        private void CancelNow()
        {
            m_NowWork?.Dispose();
            m_NowWork = null;
            if (m_NowEntities.IsCreated)
                m_NowSiteJob = m_NowEntities.Dispose(m_NowSiteJob);
            m_NowPending = WindMapCapture.None;
            m_NowCapturing = m_NowProjecting = false;
            m_NowCapture = default;
            m_Prewarming = false;
#if TESTCONTROL
            m_NowTiming = default;
#endif
        }

        private void FinishNowJobs()
        {
            CancelNow();
            CompleteNowCopy();
            m_NowSiteJob.Complete();
            m_NowSiteJob = default;
            CompleteTerrainSnapshot();
            CompleteNowSurface(m_NowSurfaceJob);
            m_NowSurfaceJob = default;
            CompleteNowDraw(m_NowDrawJob);
            m_NowDrawJob = default;
#if TESTCONTROL
            CollectNowDrawCounts();
#endif
        }

        private void ResetNow()
        {
            SetFrontPicture(null);
            FinishNowJobs();
            m_NowDeleting.Clear();
            m_NowDeleting.TrimExcess();
            m_NowSiteOrder.Clear();
            m_NowSiteOrder.TrimExcess();
#if TESTCONTROL
            m_NowOpened = null;
            m_AverageStarted = null;
            m_NowFirstResult = null;
            m_NowFirstDraw = default;
            if (m_NowDrawCounts.IsCreated)
                m_NowDrawCounts.Dispose();
#endif
            if (m_NowWind.IsCreated)
                m_NowWind.Dispose();
            if (m_NowSites.IsCreated)
                m_NowSites.Dispose();
            if (m_NowUpgrades.IsCreated)
                m_NowUpgrades.Dispose();
            if (m_NowFactors.IsCreated)
                m_NowFactors.Dispose();
            if (m_NowHeights.IsCreated)
                m_NowHeights.Dispose();
            if (m_NowDownscaledHeights.IsCreated)
                m_NowDownscaledHeights.Dispose();
            m_NowTerrain = m_NowTerrainSnapshot = default;
            m_NowWater = default;
            if (m_NowPhases.IsCreated)
                m_NowPhases.Dispose();
            if (m_NowShadowStyles.IsCreated)
                m_NowShadowStyles.Dispose();
            m_Pictures.Clear();
            m_PartialPicture?.Dispose();
            m_PartialPicture = null;
            m_NowBack?.Dispose();
            m_Sampler.Clear();
            m_NowShadowLayout = m_NowShadowPaths = null;
            m_NowFront = m_NowBack = null;
            m_NowSelection = default;
            m_RefreshLive = true;
        }

        private void SelectNowPicture((bool Average, Entity Prefab, int Height) selection)
        {
            if (m_NowSelection == selection)
                return;
            m_NowSelection = selection;
            CancelNow();
            m_RefreshLive = true;
#if TESTCONTROL
            long started = Stopwatch.GetTimestamp();
            m_AverageStarted = selection.Average ? started : (long?)null;
            m_NowOpened = selection.Average ? (long?)null : started;
            m_NowFirstResult = null;
            m_NowFirstDraw = default;
#endif
        }

#if TESTCONTROL
        private void ReportPictureWork(bool average, bool built, long start)
        {
            if ((PictureWork || m_NowTiming.Waiting || built) && !average)
            {
                m_NowTiming.Record(start);
                if (!built)
                    m_NowTiming.LogIfStalled(start);
            }
            bool submitted = built && m_NowFront != null && m_NowFront.Stamp.CapturedAt == m_NowCapture.CapturedAt;
            if (submitted && average && m_AverageStarted.HasValue && (m_NowFront.Preview || m_NowFront.Refined))
            {
                double elapsed = (Stopwatch.GetTimestamp() - m_AverageStarted.Value) * 1000d / Stopwatch.Frequency;
                string stage = m_NowFront.Preview ? "centre" : "refined";
                Mod.Log.Info(FormattableString.Invariant(
                    $"Wind map Average | {stage} submitted in {elapsed:F1} ms, shadow patches={m_NowFront.Shadows.Length}, spacing={m_NowFront.Stamp.View.Spacing:F0} m."));
                if (!m_NowFront.Preview)
                    m_AverageStarted = null;
            }
            if (submitted && !average)
            {
                string result = FormattableString.Invariant(
                    $"{m_NowTiming.Summary}, streaks={m_NowFront.Streaks.Length}, shadow patches={m_NowFront.Shadows.Length}, spacing={m_NowCapture.View.Spacing:F0} m | Now vs panel: {m_Sampler.CheckPanel(m_Turbines)}.");
                if (m_NowOpened.HasValue && m_NowFirstResult == null && TestControl.MapDraw != 0)
                {
                    m_NowFirstDraw = m_NowDrawJob;
                    m_NowFirstResult = result;
                }
                else
                    Mod.Log.Info($"Wind map Now | {result}");
                m_NowTiming = default;
            }
        }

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

        private void CollectNowDrawCounts()
        {
            if (!m_NowDrawCountsPending || !m_NowDrawJob.IsCompleted)
                return;
            CompleteNowDraw(m_NowDrawJob);
            int2 counts = m_NowDrawCounts[0];
            PerfLog.MapDrawn(counts.x, counts.y);
            m_NowDrawCounts[0] = default;
            m_NowDrawCountsPending = false;
        }
#endif

        private void DrawNow(float4x4 projection)
        {
            float outlineScale = OutlineWidthScale;
#if TESTCONTROL
            if (TestControl.MapDraw == 0)
                return;
            if (!TestControl.MapOutline)
                outlineScale = 0f;
            if (!m_NowDrawCounts.IsCreated)
                m_NowDrawCounts = new NativeArray<int2>(1, Allocator.Persistent);
#endif
            var buffer = m_Overlay.GetBuffer(out var dependency);
            Shadow cursor = default;
            Color cursorColor = default;
            if (m_AnnualCursor is { } reading)
            {
                var direction = math.normalizesafe(reading.Direction, new float2(0f, 1f));
                float radius = math.clamp(m_NowFront.Stamp.View.Spacing * 0.35f, 5f, 20f);
                var middle = reading.Position + new float3(0f, 1.5f, 0f);
                var offset = new float3(direction.x, 0f, direction.y) * radius;
                cursor.From = middle - offset;
                cursor.To = middle + offset;
                cursor.Width = math.clamp(radius * 0.14f, 0.7f, 2f);
                float3 rgb = s_Palette.ColorAt((int)WindMapAnnualScale.Rating(reading.Percent));
                cursorColor = new Color(rgb.x, rgb.y, rgb.z);
            }
            WindMapShadowPalette shadowPalette = default;
            if (m_NowFront.Shadows.Length > 0 || m_NowFront.Streaks.Length > MaxStreaks)
            {
                var (sine, intensity) = ForecastSystem.ReadSolarLight(m_Planet);
                shadowPalette = WindMapShadowPalette.ForLighting(s_Palette, sine, intensity, m_Climate.cloudiness.value);
            }
            if (!m_NowShadowStyles.IsCreated)
                m_NowShadowStyles = new NativeArray<float3>(WindMapShadows.MaxVioletPaths, Allocator.Persistent);
            m_NowDrawJob = m_NowFront.Draw = new DrawStreaksJob
            {
                Streaks = m_NowFront.Streaks.AsArray(), Paths = m_NowFront.Paths.AsArray(),
                Phases = m_NowPhases, Shadows = m_NowFront.Shadows.AsArray(), ViewProjection = projection,
                ShadowStyles = m_NowShadowStyles, WindPath = PathCells * m_NowFront.Stamp.View.Spacing,
                CameraSpacing = m_Camera.gamePlayController.zoom / 12f,
                DeltaTime = math.min(UnityEngine.Time.unscaledDeltaTime, 0.1f), Buffer = buffer,
                Cursor = cursor, CursorColor = cursorColor, Palette = s_Palette, ShadowPalette = shadowPalette, OutlineScale = outlineScale,
#if TESTCONTROL
                DrawShadows = TestControl.MapDraw == 1, Counts = m_NowDrawCounts
#endif
            }.Schedule(JobHandle.CombineDependencies(dependency, m_NowDrawJob));
            m_Overlay.AddBufferWriter(m_NowDrawJob);
#if TESTCONTROL
            m_NowDrawCountsPending = true;
#endif
        }

        private bool CaptureNow(bool average, bool shadow)
        {
            // Cancelled jobs keep their buffers until they finish.
            if (!NowGate(m_NowCaptureJob.IsCompleted, NowWait.WindCopy) |
                !NowGate(m_NowSiteJob.IsCompleted, NowWait.Sites) |
                !NowGate(m_NowTerrainJob.IsCompleted, NowWait.TerrainCopy) |
                !NowGate(m_NowSurfaceJob.IsCompleted, NowWait.Projection))
                return false;
            CompleteNowCopy();
            m_NowSiteJob.Complete();
            m_NowSiteJob = default;
            CompleteTerrainSnapshot();
            CompleteNowSurface(m_NowSurfaceJob);
            m_NowSurfaceJob = default;
            if (!average)
            {
                var map = m_Wind.GetMap(readOnly: true, out var writer);
                if (!NowGate(map.IsCreated && map.Length > 0, NowWait.WindData))
                    return false;
                if (m_NowWind.IsCreated && m_NowWind.Length != map.Length)
                    m_NowWind.Dispose();
                if (!m_NowWind.IsCreated)
                    m_NowWind = new NativeArray<Wind>(map.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_NowCaptureJob = new CopyNowWindJob { Map = map, Snapshot = m_NowWind }.Schedule(writer);
                m_Wind.AddReader(m_NowCaptureJob);

                if (!m_NowSites.IsCreated)
                    m_NowSites = new NativeList<TurbineSystem.WindMapSite>(Allocator.Persistent);
                if (!m_NowUpgrades.IsCreated)
                    m_NowUpgrades = new NativeList<TurbineSystem.RotorUpgrade>(Allocator.Persistent);
                if (!m_NowFactors.IsCreated)
                    m_NowFactors = new NativeList<Efficiency>(Allocator.Persistent);
                m_NowSiteJob = m_Turbines.CaptureNowSites(m_Placement, m_Original, shadow, m_NowSites, m_NowUpgrades, m_NowFactors);
                m_NowPending = WindMapCapture.Now;
                CaptureNowTerrain();
            }
            else if (shadow)
                m_NowEntities = m_Turbines.CaptureWindMapSites(out m_NowSiteJob);
            JobHandle.ScheduleBatchedJobs();
            m_NowCapturing = true;
            return true;
        }

        private bool AdvanceNow(long deadline)
        {
            if (!NowGate(Stopwatch.GetTimestamp() < deadline, NowWait.Budget))
                return false;
            bool average = m_NowCapture.Inputs.Selection.Average;
            if (m_NowProjecting)
            {
                if (!NowGate(m_NowSurfaceJob.IsCompleted, NowWait.Projection))
                    return false;
                CompleteNowSurface(m_NowSurfaceJob);
                m_NowSurfaceJob = default;
                m_NowProjecting = false;
                return PublishNowFrame();
            }
            if (m_NowCapturing)
            {
                if (average ? !AverageCaptureReady() : !AdvanceNowCapture())
                    return false;
                m_NowBack ??= new NowFrame();
                m_NowWork = BuildNowFrame(average);
                m_NowCapturing = false;
            }

            if (average)
            {
                m_NowTerrain = m_Terrain.GetHeightData();
                if (!m_NowTerrain.isCreated)
                    return false;
                m_NowWater = m_Water.GetSurfaceData(out var waterWriter);
                CompleteNowSurface(waterWriter);
                if (m_NowEntities.IsCreated)
                    m_Turbines.CompleteWindMapSiteReads();
            }

            // Average shares its deadline with the annual grid. Now retains its first-draw budget.
            if (deadline == long.MaxValue)
                deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (m_NowFront != null ? 17 : 19) / 10000;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                if (m_NowWork.MoveNext())
                    continue;

                m_NowWork.Dispose();
                m_NowWork = null;
                if (average)
                    return PublishNowFrame();

                ProjectNowFrame();
                return false;
            }
            return false;
        }

        private bool AverageCaptureReady()
        {
            if (!m_NowSiteJob.IsCompleted || (m_NowBack != null && !m_NowBack.Draw.IsCompleted))
                return false;
            m_NowSiteJob.Complete();
            m_NowSiteJob = default;
            if (m_NowBack != null)
                CompleteNowDraw(m_NowBack.Draw);
            return true;
        }

        private bool AdvanceNowCapture()
        {
            if (AcceptNowInput(WindMapCapture.Wind, m_NowCaptureJob.IsCompleted, NowWait.WindCopy))
                CompleteNowCopy();
            if (AcceptNowInput(WindMapCapture.Sites, m_NowSiteJob.IsCompleted, NowWait.Sites))
            {
                m_NowSiteJob.Complete();
                m_NowSiteJob = default;
            }
            if (AcceptNowInput(WindMapCapture.BackFrame, m_NowBack == null || m_NowBack.Draw.IsCompleted, NowWait.BackDraw) &&
                m_NowBack != null)
                CompleteNowDraw(m_NowBack.Draw);
            if ((m_NowPending & WindMapCapture.Terrain) != 0 && CaptureNowTerrain() &&
                AcceptNowInput(WindMapCapture.Terrain, m_NowTerrainJob.IsCompleted, NowWait.TerrainCopy))
            {
                CompleteTerrainSnapshot();
                m_NowTerrain = m_NowTerrainSnapshot;
            }
            return m_NowPending == WindMapCapture.None;
        }

        private bool AcceptNowInput(WindMapCapture input, bool ready, NowWait gate) =>
            (m_NowPending & input) != 0 && m_NowPending.Accept(input, NowGate(ready, gate));

        internal enum NowWait
        {
            WindData, WindCopy, Sites, TerrainData, TerrainCopy, BackDraw, Projection, Budget
        }

        private bool NowGate(bool ready, NowWait gate)
        {
#if TESTCONTROL
            if (!ready && !m_Prewarming && !Average.value)
                m_NowTiming.Wait(gate);
#endif
            return ready;
        }

        private bool CaptureNowTerrain()
        {
            if (m_NowTerrainInfo.HasValue)
                return true;
            var terrain = m_Terrain.GetHeightData(waitForPending: false);
            // A terrain edit can leave the live data pending. Use the last finished copy for this build.
            if (!terrain.isCreated)
                return NowGate(m_NowTerrainSnapshot.isCreated, NowWait.TerrainData);
            if (!m_NowHeights.IsCreated)
                m_NowHeights = new NativeList<ushort>(Allocator.Persistent);
            if (!m_NowDownscaledHeights.IsCreated)
                m_NowDownscaledHeights = new NativeList<ushort>(Allocator.Persistent);
            m_NowTerrainJob = new CopyNowTerrainJob
            {
                Terrain = terrain, Heights = m_NowHeights, Downscaled = m_NowDownscaledHeights
            }.Schedule();
            m_NowTerrainInfo = (terrain.resolution, terrain.scale, terrain.offset, terrain.hasBackdrop, terrain.downscaledHeights.IsCreated);
            m_Terrain.AddCPUHeightReader(m_NowTerrainJob);
            m_Terrain.AddCPUDownsampleHeightReader(m_NowTerrainJob);
            JobHandle.ScheduleBatchedJobs();
            return true;
        }

        private void CompleteTerrainSnapshot()
        {
            if (!m_NowTerrainInfo.HasValue)
                return;
            m_NowTerrainJob.Complete();
            m_NowTerrainJob = default;
            var (resolution, scale, offset, backdrop, downscaled) = m_NowTerrainInfo.Value;
            m_NowTerrainSnapshot = new TerrainHeightData(m_NowHeights.AsArray(),
                downscaled ? m_NowDownscaledHeights.AsArray() : default, resolution, scale, offset, backdrop);
            m_NowTerrainInfo = null;
        }

        private bool PublishNowFrame()
        {
            var inputs = m_NowCapture.Inputs;
            bool average = inputs.Selection.Average;
            if (!average && !WindMapPictureStamp<PictureInputs, Matrix4x4>.IsFresh(m_NowCapture.CapturedAt,
                UnityEngine.Time.realtimeSinceStartupAsDouble))
                return false;

            if (!m_NowPhases.IsCreated)
            {
                m_NowPhases = new NativeArray<float>(MaxStreaks + WindMapShadows.MaxVioletPaths, Allocator.Persistent);
                var random = new Unity.Mathematics.Random(1u);
                for (int i = 0; i < m_NowPhases.Length; i++)
                    m_NowPhases[i] = random.NextFloat();
            }
            var picture = m_NowBack;
            picture.Stamp = m_NowCapture;
            picture.Deleting.Clear();
            picture.Deleting.UnionWith(m_NowDeleting);
            int heightIndex = Array.IndexOf(s_MapHeights, inputs.Selection.Height);
            if (heightIndex >= 0 && !picture.Preview)
                m_NowBack = m_Pictures.Replace(average, heightIndex, picture);
            else
                (m_PartialPicture, m_NowBack) = (picture, m_PartialPicture);
            m_Prewarming = false;
            return true;
        }

        private void ProjectNowFrame()
        {
            // Queue behind this water writer and register the reader before allowing another simulation step.
            var water = m_Water.GetSurfaceData(out var writer);
            m_NowSurfaceJob = new ProjectNowFrameJob
            {
                Terrain = m_NowTerrain, Water = water,
                Streaks = m_NowBack.Streaks.AsArray(), Paths = m_NowBack.Paths.AsArray(),
                Shadows = m_NowBack.Shadows.AsArray()
            }.Schedule(writer);
            m_NowProjecting = true;
            m_Water.AddSurfaceReader(m_NowSurfaceJob);
            JobHandle.ScheduleBatchedJobs();
        }

        private void CompleteNowCopy()
        {
#if TESTCONTROL
            using var timing = new PerfLog.Measure(PerfLog.Detail.WindMapCopyWait);
#endif
            m_NowCaptureJob.Complete();
            m_NowCaptureJob = default;
        }

        private static void CompleteNowDraw(JobHandle job)
        {
#if TESTCONTROL
            using var timing = new PerfLog.Measure(PerfLog.Detail.WindMapDrawWait);
#endif
            job.Complete();
        }

        private static void CompleteNowSurface(JobHandle job)
        {
#if TESTCONTROL
            using var timing = new PerfLog.Measure(PerfLog.Detail.WindMapWaterWait);
#endif
            job.Complete();
        }

        private float3 NowPathPoint(float2 point, float lift, bool average) => average
            ? Surface(point, lift, ref m_NowTerrain, ref m_NowWater) : new float3(point.x, lift, point.y);

        private IEnumerator<int> BuildNowFrame(bool average)
        {
            var frame = m_NowBack;
            var (cell, spacing) = m_NowCapture.View;
            var inputs = m_NowCapture.Inputs;
            var (prefab, original, height, _) = inputs.Selection;
            var (hubHeight, shadow, storm, boost, g45) = inputs.Settings;
            frame.AnnualVersion = average ? m_AnnualMapVersion : 0;
            frame.Refined = average && !m_NowPreview && m_AnnualEstimate.Refined;
            frame.Preview = m_NowPreview;
            var settings = average ? Mod.Options : null;
            float annualAngle = average ? m_Turbines.SitePlacement.PrevailingWeather.Angle : 0f;
            var (ratedWind, dimensions) = average ? (inputs.Rating.Rated, inputs.Rating.Rotor) :
                prefab == Entity.Null ? (0f, (height, TurbineSystem.EstimateRotorDiameter(height))) :
                (m_NowSites[0].Site.Rated, m_Turbines.WakeDimensions(prefab, NowUpgrades(m_NowSites[0])));
            float speedHeight = prefab == Entity.Null ? height : TurbineSystem.ReadHubHeight(EntityManager, prefab);
            // Stored building readings may still contain wakes from the entities being removed.
            bool useBuiltWind = !average && original == Entity.Null && m_NowDeleting.Count == 0;
            m_Sampler.Begin(average ? default : m_NowWind, hubHeight, shadow, ratedWind, speedHeight, useBuiltWind, boost,
                g45, settings, average ? m_Turbines.SitePlacement.PrevailingWeather : default);
            if (!average)
            {
                for (int i = prefab == Entity.Null ? 0 : 1; i < m_NowSites.Length; i++)
                {
                    var site = m_NowSites[i];
                    if (!m_NowDeleting.Contains(site.Site.Entity))
                        m_Sampler.AddNow(m_Turbines, site, spacing, cell, prefab, storm, NowUpgrades(site),
                            m_NowFactors.AsArray().GetSubArray(site.Factors.x, site.Factors.y), ref m_NowTerrain);
                    yield return 0;
                }
            }
            if (m_NowEntities.IsCreated)
            {
                // Highlighting may move an entity to another chunk. Keep shadow sampling order stable.
                m_NowSiteOrder.Clear();
                foreach (var entity in m_NowEntities)
                {
                    if (entity != original && !m_NowDeleting.Contains(entity))
                        m_NowSiteOrder.Add(entity);
                    yield return 0;
                }
                m_NowSiteOrder.Sort((first, second) => first.Index.CompareTo(second.Index));
                foreach (var entity in m_NowSiteOrder)
                {
                    m_Sampler.AddAverage(m_Turbines, entity, storm, ref m_NowTerrain);
                    yield return 0;
                }
                m_NowEntities.Dispose();
            }

            float lift = math.max(0.7f, spacing * 0.0125f);
            float widthScale = spacing * math.lerp(1f, 1.55f, math.saturate((spacing - 16f) / 112f));
            frame.Streaks.Length = MaxStreaks;
            frame.Paths.Length = MaxStreaks * PathPoints;
            frame.Shadows.Clear();
            if (frame.Preview)
                for (int i = 0; i < MaxStreaks; i++)
                    frame.Streaks[i] = default;
            int count = frame.Preview ? AnnualPreviewCells : MaxStreaks;
            for (int i = 0; i < count; i++)
            {
                var offset = s_AnnualOrder[i];
                var index = cell + offset;
                int slot = WindStreakSlot(index);
                frame.Streaks[slot] = default;
                float percent = 0f;
                if (TryMapPoint(index, spacing, out float2 point) &&
                    (!average || m_AnnualCells.TryGet((index, spacing), out percent)))
                {
                    var position = TurbineSystem.AtTerrain(new float3(point.x, 0f, point.y), ref m_NowTerrain);
                    float2 direction;
                    float speed;
                    if (average)
                    {
                        direction = m_Turbines.PrevailingMapDirection(position, settings, annualAngle);
                        speed = AnnualStreakSpeed(percent);
                    }
                    else
                    {
                        foreach (int step in m_Sampler.Sample(index, position, dimensions))
                            yield return step;
                        (direction, speed) = m_Sampler.Result;
                    }
                    if (math.isfinite(speed) && math.lengthsq(direction) > 0f)
                    {
                        float step = PathCells * spacing / (PathPoints - 1);
                        point -= direction * (PathCells * 0.5f * spacing);
                        for (int p = 0; p < PathPoints; p++)
                        {
                            frame.Paths[slot * PathPoints + p] = NowPathPoint(point, lift, average);
                            float2 local = average ? direction : m_Sampler.Direction(new float3(point.x, 0f, point.y));
                            point += (math.lengthsq(local) > 0f ? local : direction) * step;
                        }
                        float colorIndex = average ? (int)WindMapAnnualScale.Rating(percent) : WindMapPalette.SpeedIndex(speed);
                        frame.Streaks[slot] = WindStreak(speed, colorIndex, widthScale, offset);
                    }
                }
                yield return 0;
            }

            if (!frame.Preview)
                foreach (int step in BuildNowShadows(frame, dimensions, spacing, lift, g45, average))
                    yield return step;

            frame.RotorHeight = prefab == Entity.Null || height != 0 ? 0 : (int)math.round(speedHeight);
        }

        private NativeArray<TurbineSystem.RotorUpgrade> NowUpgrades(TurbineSystem.WindMapSite site) =>
            m_NowUpgrades.AsArray().GetSubArray(site.Upgrades.x, site.Upgrades.y);

        private static int WindStreakSlot(int2 index)
        {
            // Keep the same phase slot for a world cell as the camera moves.
            var wrapped = ((index % GridWidth) + GridWidth) % GridWidth;
            return wrapped.y * GridWidth + wrapped.x;
        }

        private IEnumerable<int> BuildNowShadows(NowFrame frame, (float Height, float Diameter) dimensions,
            float spacing, float lift, bool g45, bool average)
        {
            var sources = new List<WindMapShadows.Source>();
            var heights = m_Terrain.worldHeightMinMax;
            for (int source = 0; source < m_Sampler.ShadowSources; source++)
            {
                yield return 0;
                var (direction, diameter) = m_Sampler.ShadowSource(source);
                if (math.lengthsq(direction) == 0f || diameter <= 0f)
                    continue;
                float2 origin = m_Sampler.ShadowOrigin(source);
                float reach = WindFarm.Reach(diameter, g45);
                float2 end = origin + direction * reach;
                // Turbines outside the view can still cast a wake into it.
                float pad = WindFarm.WakeWidth(diameter, reach) + 4f * spacing;
                float2 low = math.min(origin, end) - pad;
                float2 high = math.max(origin, end) + pad;
                var bounds = new Bounds();
                bounds.SetMinMax(new Vector3(low.x, heights.x - pad, low.y), new Vector3(high.x, heights.y + pad, high.y));
                if (!GeometryUtility.TestPlanesAABB(m_NowFrustum, bounds))
                    continue;

                var profile = new float[WindMapShadows.ProfileParts];
                float step = reach / profile.Length;
                float visibleReach = 0f, previousDeficit = 0f;
                for (int part = 0; part < profile.Length; part++)
                {
                    float middle = (part + 0.5f) * step;
                    float2 point = origin + direction * middle;
                    var position = TurbineSystem.AtTerrain(new float3(point.x, 0f, point.y), ref m_NowTerrain);
                    float deficit = m_Sampler.ShadowDeficit(source, position, dimensions, direction);
                    float loss = g45 ? math.smoothstep(0.025f, 0.15f, deficit) :
                        math.max(0.12f, math.saturate(m_Sampler.ShadowLoss(m_Turbines, position, deficit) / 0.3f)) *
                            math.saturate(deficit / 0.05f);
                    if (g45 && previousDeficit > 0.025f && deficit <= 0.025f)
                        visibleReach = middle - step * (0.025f - deficit) / (previousDeficit - deficit);
                    previousDeficit = deficit;
                    if (g45 ? deficit > 0.025f : loss > 0.02f)
                    {
                        visibleReach = middle;
                        profile[part] = loss * math.smoothstep(0f, diameter, middle);
                    }
                    yield return 0;
                }
                if (visibleReach > 0f)
                    sources.Add(new WindMapShadows.Source(origin, direction, diameter, reach,
                        g45 ? visibleReach : reach, profile));
            }

            // Keep the animated paths and phase slots in place as the patch raster coarsens.
            const float pathSpacing = 16f;
            if (m_NowShadowPaths == null || !m_NowShadowPaths.Matches(sources, g45, pathSpacing))
            {
                var layout = new WindMapShadows(sources, g45, pathSpacing);
                foreach (int step in layout.Build())
                    yield return step;
                m_NowShadowPaths = layout;
            }
            if (m_NowShadowPaths.Matches(sources, g45, spacing))
                m_NowShadowLayout = m_NowShadowPaths;
            else if (m_NowShadowLayout == null || !m_NowShadowLayout.Matches(sources, g45, spacing))
            {
                var layout = new WindMapShadows(sources, g45, spacing);
                foreach (int step in layout.Build(includePaths: false))
                    yield return step;
                m_NowShadowLayout = layout;
            }
            foreach (var patch in m_NowShadowLayout.Patches)
            {
                frame.Shadows.Add(new Shadow
                {
                    From = NowPathPoint(patch.From, lift, average),
                    To = NowPathPoint(patch.To, lift, average),
                    Width = patch.Width,
                    Opacity = patch.Opacity
                });
                yield return 0;
            }
            var center = m_NowCapture.View.Cell;
            var paths = m_NowShadowPaths.Paths;
            frame.Streaks.Length = MaxStreaks + paths.Count;
            frame.Paths.Length = frame.Streaks.Length * PathPoints;
            for (int p = 0; p < paths.Count; p++)
            {
                int slot = MaxStreaks + p;
                frame.Streaks[slot] = default;
                var path = paths[p];
                var index = math.clamp((int2)math.round(path.Point(0.5f) / spacing), center - Radius, center + Radius);
                var streak = frame.Streaks[WindStreakSlot(index)];
                float distance = math.distance(path.Point(0f), path.Point(1f));
                if (streak.Width <= 0f || distance <= 0f)
                    continue;

                streak.Opacity = WindStreakOpacity;
                streak.WakeDistance = distance;
                streak.WakeSeparation = path.Separation;
                for (int i = 0; i < PathPoints; i++)
                    frame.Paths[slot * PathPoints + i] = NowPathPoint(path.Point(i / (PathPoints - 1f)), 1.5f * lift, average);
                frame.Streaks[slot] = streak;
                yield return 0;
            }
        }
        private sealed class NowFrame : IDisposable
        {
            internal NativeList<Streak> Streaks;
            internal NativeList<float3> Paths;
            internal NativeList<Shadow> Shadows;
            internal readonly HashSet<Entity> Deleting = new();
            internal JobHandle Draw;
            internal WindMapPictureStamp<PictureInputs, Matrix4x4> Stamp;
            internal uint AnnualVersion;
            internal int RotorHeight;
            internal bool Preview, Refined;

            internal NowFrame()
            {
                try
                {
                    Streaks = new NativeList<Streak>(MaxStreaks, Allocator.Persistent);
                    Paths = new NativeList<float3>(MaxStreaks * PathPoints, Allocator.Persistent);
                    Shadows = new NativeList<Shadow>(WindMapShadows.MaxPatches, Allocator.Persistent);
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
        private struct ProjectNowFrameJob : IJob
        {
            [ReadOnly] public TerrainHeightData Terrain;
            [ReadOnly] public WaterSurfaceData<SurfaceWater> Water;
            [ReadOnly] public NativeArray<Streak> Streaks;
            public NativeArray<float3> Paths;
            public NativeArray<Shadow> Shadows;

            public void Execute()
            {
                for (int i = 0; i < Streaks.Length; i++)
                {
                    if (Streaks[i].Width <= 0f)
                        continue;
                    int end = (i + 1) * PathPoints;
                    for (int point = i * PathPoints; point < end; point++)
                        Paths[point] = Project(Paths[point]);
                }
                for (int i = 0; i < Shadows.Length; i++)
                {
                    var shadow = Shadows[i];
                    shadow.From = Project(shadow.From);
                    shadow.To = Project(shadow.To);
                    Shadows[i] = shadow;
                }
            }

            private float3 Project(float3 point) => Surface(point.xz, point.y, ref Terrain, ref Water);
        }

        [BurstCompile]
        private struct CopyNowWindJob : IJob
        {
            [ReadOnly] public NativeArray<Wind> Map;
            [WriteOnly] public NativeArray<Wind> Snapshot;

            public void Execute() => Snapshot.CopyFrom(Map);
        }

        [BurstCompile]
        private struct CopyNowTerrainJob : IJob
        {
            [ReadOnly] public TerrainHeightData Terrain;
            public NativeList<ushort> Heights, Downscaled;

            public void Execute()
            {
                Heights.ResizeUninitialized(Terrain.heights.Length);
                Heights.AsArray().CopyFrom(Terrain.heights);
                if (Terrain.downscaledHeights.IsCreated)
                {
                    Downscaled.ResizeUninitialized(Terrain.downscaledHeights.Length);
                    Downscaled.AsArray().CopyFrom(Terrain.downscaledHeights);
                }
            }
        }
    }
}
