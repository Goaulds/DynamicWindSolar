using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Prefabs;
using Game.Rendering;
using Game.SceneFlow;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
#if TESTCONTROL
using Game.Buildings;
using Game.UI.InGame;
#endif

namespace DynamicWindSolar.Systems
{
    internal partial class WindMapSystem : GameSystemBase, IPreSerialize
    {
        internal const int Radius = 18;
        private const int GridWidth = Radius * 2 + 1;
        private const int MaxStreaks = GridWidth * GridWidth;
        private const int PathPoints = 8;
        private const float PathCells = WindMapStreakMotion.PathCells;
        private const float WindStreakOpacity = 0.9f;
        private const float OutlineWidthScale = 0.12f;
        private static readonly WindMapPalette s_Palette = new(WindMapAnnualScale.Palette);

        // Both the tool and the panel raise the same argument-free infomode event in 1.7.
        private static readonly FieldInfo s_ToolUpdating =
            typeof(ToolSystem).GetField("m_IsUpdating", BindingFlags.Instance | BindingFlags.NonPublic);

        private OverlayRenderSystem m_Overlay;
        private CameraUpdateSystem m_Camera;
        private RenderingSystem m_Rendering;
        private ToolSystem m_Tools;
        private PrefabSystem m_Prefabs;
        private WaterSystem m_Water;
        private WindSystem m_Wind;
        private PlanetarySystem m_Planet;
        private ClimateSystem m_Climate;
        private TurbineSystem m_Turbines;
        private WindShadowTooltipSystem m_Tooltip;
        private TerrainSystem m_Terrain;
        private bool m_Loaded, m_Requested, m_Auto, m_Failed;
        private PrefabBase m_HeldTurbine, m_SuppressedTurbine;
        private bool m_Moving;
        private InfoviewPrefab m_WindView;
        private (InfomodePrefab Mode, int Priority) m_WindMode;
        private (ToolBaseSystem Tool, PrefabBase Prefab, ObjectToolSystem.Mode Mode) m_ToolContext;
        private bool m_ChangingInfomodes, m_PlayerWind, m_HidWind;
        private Entity m_Placement, m_Original, m_Preview;
        private readonly HashSet<Entity> m_Deleting = new HashSet<Entity>();

        internal readonly ValueBinding<bool> PlacementVisible = new ValueBinding<bool>("dynamicWindSolar", "windMapPlacementVisible", false);
        internal readonly ValueBinding<bool> Failed = new ValueBinding<bool>("dynamicWindSolar", "windMapFailed", false);
        internal readonly ValueBinding<int> Height = new ValueBinding<int>("dynamicWindSolar", "windMapHeight", 75);
        internal readonly ValueBinding<int> DisplayedHeight = new("dynamicWindSolar", "windMapDisplayedHeight", 0);
        internal readonly ValueBinding<int> RotorHeight = new ValueBinding<int>("dynamicWindSolar", "windMapRotorHeight", 0);
        internal readonly ValueBinding<string> Palette = new("dynamicWindSolar", "windMapPalette", WindMapAnnualScale.Palette);

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            m_Camera = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            m_Rendering = World.GetOrCreateSystemManaged<RenderingSystem>();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Water = World.GetOrCreateSystemManaged<WaterSystem>();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
            m_Planet = World.GetOrCreateSystemManaged<PlanetarySystem>();
            m_Climate = World.GetOrCreateSystemManaged<ClimateSystem>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_Tooltip = World.GetOrCreateSystemManaged<WindShadowTooltipSystem>();
            m_Tools.EventToolChanged += ToolChanged;
            m_Tools.EventPrefabChanged += PrefabChanged;
            m_Tools.EventInfoviewChanged += InfoviewChanged;
            m_Tools.EventInfomodesChanged += InfomodesChanged;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            Reset();
            if (m_Infoview == null && m_Infomode == null)
                m_RegistrationFailed = false;
            // The game builds its info view menu while the city loads, so ours must exist before that.
            if (mode.IsGame() && Mod.Options != null)
                RegisterInfoview();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Loaded = mode.IsGame();
            m_Failed = false;
            Failed.Update(false);
            ApplySettings(Mod.Options);
        }

        protected override void OnDestroy()
        {
            Stop();
            base.OnDestroy();
        }

        public void PreSerialize(Context context)
        {
            FinishNowJobs();
            m_PictureRevision++;
        }

        internal void Stop()
        {
            m_Tools.EventToolChanged -= ToolChanged;
            m_Tools.EventPrefabChanged -= PrefabChanged;
            m_Tools.EventInfoviewChanged -= InfoviewChanged;
            m_Tools.EventInfomodesChanged -= InfomodesChanged;
            Reset();
            var cleanup = new Cleanup();
            cleanup.Run("remove wind map", RemoveInfoview);
            cleanup.Report("Wind map shutdown");
        }

        private void Reset()
        {
            m_Loaded = m_Requested = false;
            m_HeldTurbine = m_SuppressedTurbine = null;
            m_Placement = m_Original = m_Preview = Entity.Null;
            m_Deleting.Clear();
            var cleanup = new Cleanup();
            cleanup.Run("close info view", CloseInfoview);
            cleanup.Run("restore game wind", RestoreGameWind);
            m_WindView = null;
            m_WindMode = default;
            m_ToolContext = default;
            m_PlayerWind = m_HidWind = false;
            cleanup.Run("release Now data", ResetNow);
            cleanup.Run("release Average data", ResetAverage);
            cleanup.Run("reset bindings", () =>
            {
                PlacementVisible.Update(false);
                RotorHeight.Update(0);
            });
            cleanup.Report("Wind map reset");
        }

        internal void ApplySettings(Settings settings)
        {
            m_Auto = settings?.ShowWindMapWhilePlacingTurbines == true;
            m_PictureRevision++;
            RefreshTool();
        }

        internal void ClosePlacement()
        {
            m_SuppressedTurbine = m_HeldTurbine;
            RefreshRequest();
        }

        internal void SelectHeight(int height)
        {
            if (Array.IndexOf(s_MapHeights, height) >= 0)
                Height.Update(height);
        }

        private void ToolChanged(ToolBaseSystem tool) => RefreshTool();
        private void PrefabChanged(PrefabBase prefab) => RefreshTool();
        private void InfoviewChanged(InfoviewPrefab view, InfoviewPrefab previous) => RefreshRequest();

        private (ToolBaseSystem Tool, PrefabBase Prefab, ObjectToolSystem.Mode Mode) ReadToolContext()
        {
            var active = m_Tools.activeTool;
            return active is ObjectToolSystem tool
                ? (active, WindShadowTooltipSystem.HeldPrefab(tool), tool.actualMode)
                : (active, null, default);
        }

        private static PrefabBase TurbinePrefab(PrefabBase prefab) =>
            prefab != null && prefab.TryGet<WindPowered>(out var wind) && wind.m_Production > 0 ? prefab : null;

        private void InfomodesChanged()
        {
            if (!m_Loaded || m_ChangingInfomodes || s_ToolUpdating?.GetValue(m_Tools) is true)
                return;
            TrackWindView();
            m_PlayerWind = m_WindMode.Mode != null && m_Tools.IsInfomodeActive(m_WindMode.Mode);
            if (m_PlayerWind)
                m_HidWind = false;
        }

        private void RefreshTool()
        {
            if (!m_Loaded || m_Failed)
                return;
            try
            {
                m_ToolContext = ReadToolContext();
                var prefab = TurbinePrefab(m_ToolContext.Prefab);
                bool moving = m_ToolContext.Mode == ObjectToolSystem.Mode.Move;
                if (prefab != m_HeldTurbine || moving != m_Moving)
                {
                    m_SuppressedTurbine = null;
                    m_HeldTurbine = prefab;
                    m_Moving = moving;
                }
                RefreshRequest();
            }
            catch (Exception e)
            {
                Disable(e);
            }
        }

        private void RefreshRequest()
        {
            var view = m_Tools.activeInfoview;
            bool available = m_Loaded && !m_Failed;
            bool ownView = available && view != null && view == m_Infoview;
            // The object tool can open its own info view while holding a turbine.
            bool placement = available && !ownView && m_Auto && m_HeldTurbine != null &&
                m_HeldTurbine != m_SuppressedTurbine && (view == null || view == m_Tools.activeTool?.infoview);
            bool requested = ownView || placement;
            if (requested)
                Average.Update(WindMapAnnualScale.AverageMode(m_UserAverage, placement));
            bool placementChanged = placement != PlacementVisible.value;
            if (placementChanged)
            {
                RotorHeight.Update(0);
                PlacementVisible.Update(placement);
            }
            if (requested == m_Requested)
                return;
            m_Requested = requested;
#if TESTCONTROL
            if (requested)
            {
                if (Average.value)
                    m_AverageStarted = Stopwatch.GetTimestamp();
                else
                    m_NowOpened = Stopwatch.GetTimestamp();
            }
#endif
            if (!requested)
            {
                RestoreGameWind();
                ResetNow();
                ReleaseAverageWork();
            }
        }

        private void TrackWindView()
        {
            var view = m_Tools.activeInfoview;
            if (view == m_WindView)
                return;

            m_HidWind = m_PlayerWind = false;
            m_WindView = view;
            m_WindMode = default;
            var modes = m_Tools.GetInfoviewInfomodes();
            if (modes == null)
                return;
            foreach (var mode in modes)
            {
                if (mode.m_Mode is HeatmapInfomodePrefab heatmap && heatmap.m_Type == HeatmapData.Wind)
                {
                    m_WindMode = (heatmap, mode.m_Priority);
                    break;
                }
            }
        }

        private void UpdateGameWind()
        {
            TrackWindView();
            if (!PlacementVisible.value)
            {
                RestoreGameWind();
                return;
            }
            var (wind, priority) = m_WindMode;
            if (!m_PlayerWind && wind != null && m_Tools.IsInfomodeActive(wind))
            {
                m_HidWind = true;
                SetGameWind(wind, false, priority);
            }
        }

        private void RestoreGameWind()
        {
            if (!m_HidWind)
                return;
            m_HidWind = false;
            var (wind, priority) = m_WindMode;
            if (wind != null && m_WindView == m_Tools.activeInfoview && !m_Tools.IsInfomodeActive(wind))
                SetGameWind(wind, true, priority);
        }

        private void SetGameWind(InfomodePrefab mode, bool active, int priority)
        {
            m_ChangingInfomodes = true;
            try
            {
                m_Tools.SetInfomodeActive(mode, active, priority);
            }
            finally
            {
                m_ChangingInfomodes = false;
            }
        }

        private bool ReadPlacement()
        {
            var prefab = PlacementVisible.value || Average.value ? m_HeldTurbine : null;
            m_Deleting.Clear();
            m_Preview = Entity.Null;
            if (prefab == null)
            {
                m_Placement = m_Original = Entity.Null;
                return true;
            }
            if (!m_Prefabs.TryGetEntity(prefab, out m_Placement))
                return false;

            var preview = m_Tooltip.ReadPlacementPreview(m_Moving);
            m_Original = preview.Prefab == m_Placement ? preview.Original : Entity.Null;
            if (preview.Prefab == m_Placement)
            {
                m_Preview = preview.Preview;
                m_Deleting.UnionWith(m_Tooltip.Deleting);
            }
            return !m_Moving || m_Original != Entity.Null;
        }

#if TESTCONTROL
        internal (bool Open, string Mode, int? Height, int? Selected) PerfState()
        {
            var selection = World.GetExistingSystemManaged<SelectedInfoUISystem>();
            int? selected = selection == null ? null : EntityManager.HasComponent<Building>(selection.selectedEntity) ? 1 : 0;
            bool usesRotor = m_HeldTurbine != null && (PlacementVisible.value || Average.value);
            int? height = usesRotor ? (RotorHeight.value > 0 ? RotorHeight.value : (int?)null) : Height.value;
            return (m_Requested, m_Requested ? (Average.value ? "Average" : "Now") : null,
                m_Requested ? height : null, selected);
        }
#endif

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.WindMap);
#endif
            if (!m_Loaded || m_Failed)
                return;

            try
            {
#if TESTCONTROL
                CollectNowDrawCounts();
                LogFirstNowDraw(Stopwatch.GetTimestamp());
#endif
                var game = GameManager.instance;
                if (game.isGameLoading || !game.gameMode.IsGame())
                    return;

                if (m_ToolContext != ReadToolContext())
                    RefreshTool();
                UpdateGameWind();
                var camera = m_Camera.gamePlayController;
                if (!m_Requested || m_Rendering.hideOverlay || camera == null ||
                    m_Camera.activeCameraController != (IGameCameraController)camera)
                    return;

                if (m_Turbines.SaveInProgress)
                    return;
                if (!m_Turbines.WindReady)
                {
                    SetFrontPicture(null);
                    return;
                }

                var focus = (float3)camera.pivot;
                if (!math.all(math.isfinite(focus)) || !math.isfinite(camera.zoom))
                    return;

                bool placementReady = ReadPlacement();
                SelectNowPicture((Average.value, m_Placement, m_Placement == Entity.Null ? Height.value : 0));
                if (!placementReady)
                {
                    SetFrontPicture(null);
                    return;
                }
                // Power-of-two spacing keeps every coarser grid aligned with the finer grids.
                float spacing = math.clamp(math.pow(2f, math.ceil(math.log2(math.max(16f, camera.zoom / 12f)))), 16f, 512f);
                var cell = (int2)math.round(focus.xz / (4f * spacing)) * 4;
                UpdatePictures((cell, spacing), Mod.Options);
            }
            catch (Exception e)
            {
                Disable(e);
            }
        }

        private static Streak WindStreak(float speed, float colorIndex, float widthScale, int2 offset)
        {
            float strength = math.saturate(speed / 75f);
            float length = WindMapStreakMotion.WindLength(strength);
            return new Streak
            {
                ColorIndex = colorIndex,
                Length = length,
                Rate = WindMapStreakMotion.WindRate(strength, length),
                Opacity = WindStreakOpacity * math.saturate((Radius - math.length((float2)offset)) / 4f + 0.35f),
                Width = widthScale * math.lerp(0.017f, 0.029f, strength)
            };
        }

        private static float3 Surface(float2 point, float lift, ref TerrainHeightData terrain,
            ref WaterSurfaceData<SurfaceWater> water)
        {
            var position = new float3(point.x, 0f, point.y);
            position.y = lift + (water.hasDepths ? WaterUtils.SampleHeight(ref water, ref terrain, position, out bool _) :
                TerrainUtils.SampleHeight(ref terrain, position));
            return position;
        }

        private void Disable(Exception error)
        {
            if (m_Failed)
                return;
            m_Failed = true;
            var cleanup = new Cleanup();
            cleanup.Run("close placement", RefreshRequest);
            cleanup.Run("restore game wind", RestoreGameWind);
            cleanup.Run("release Now data", ResetNow);
            cleanup.Run("release Average data", ResetAverage);
            cleanup.Run("report unavailable", () => Failed.Update(true));
            cleanup.Report("Wind map failure cleanup");
            Mod.Log.Error($"{Localization.WindMapName} failed. {error.GetType().FullName}\n" +
                new System.Diagnostics.StackTrace(error, false));
        }

        private struct Shadow
        {
            public float3 From, To;
            public float Width, Opacity;
        }

        private struct Streak
        {
            // Length and rate refer to the surrounding wind path, including for wakes.
            public float ColorIndex, Length, Rate, Opacity, Width;
            public float WakeDistance, WakeSeparation;
        }

        [BurstCompile]
        private struct DrawStreaksJob : IJob
        {
            private const int Segments = WindMapStreakMotion.Segments;

            [ReadOnly] public NativeArray<Streak> Streaks;
            [ReadOnly] public NativeArray<float3> Paths;
            [ReadOnly] public NativeArray<Shadow> Shadows;
            public NativeArray<float> Phases;
            public NativeArray<float3> ShadowStyles;
            public float4x4 ViewProjection;
            public float DeltaTime;
            public float WindPath, CameraSpacing;
            public float OutlineScale;
            public OverlayRenderSystem.Buffer Buffer;
            public WindMapPalette Palette;
            public WindMapShadowPalette ShadowPalette;
            public Shadow Cursor;
            public Color CursorColor;
#if TESTCONTROL
            public bool DrawShadows;
            public NativeArray<int2> Counts;
            private int m_Lines, m_ShadowLines;
#endif

            public void Execute()
            {
#if TESTCONTROL
                if (DrawShadows)
#endif
                foreach (var shadow in Shadows)
                {
                    float3 rgb = ShadowPalette.Patch;
                    var color = new Color(rgb.x, rgb.y, rgb.z, ShadowPalette.PatchOpacity(shadow.Opacity));
                    Buffer.DrawLine(color, color, 0f, 0, new Line3.Segment(shadow.From, shadow.To), shadow.Width, new float2(0f));
#if TESTCONTROL
                    m_ShadowLines++;
#endif
                }

                int streaks = Streaks.Length;
#if TESTCONTROL
                if (!DrawShadows)
                    streaks = math.min(streaks, MaxStreaks);
#endif
                for (int i = 0; i < streaks; i++)
                {
                    var streak = Streaks[i];
                    if (streak.Width <= 0f)
                        continue;
                    bool shadowStreak = i >= MaxStreaks;
                    float phase = Phases[i];
                    float rate = streak.Rate;
                    float3 style = default;
                    if (shadowStreak)
                    {
                        float length = streak.Length * WindPath;
                        var target = new float3(length, WindMapStreakMotion.WakeTravel(WindPath, streak.WakeDistance, length, CameraSpacing),
                            streak.Width);
                        int slot = i - MaxStreaks;
                        var previous = ShadowStyles[slot];
                        style = target;
                        if (previous.z > 0f)
                        {
                            style = math.lerp(previous, target, 1f - math.exp(-6f * DeltaTime));
                            style.y = math.max(style.y, streak.WakeDistance + style.x);
                            phase = WindMapStreakMotion.RecenterWake(phase, previous.x, previous.y, style.x, style.y);
                        }
                        ShadowStyles[slot] = style;
                        rate = WindMapStreakMotion.WakeRate(rate, WindPath + length, style.y);
                        streak.Opacity *= WindMapStreakMotion.WakeOpacity(CameraSpacing, streak.WakeSeparation);
                        streak.Width = style.z;
                    }
                    phase = math.frac(phase + rate * DeltaTime);
                    Phases[i] = phase;
                    if (streak.Opacity <= 0f)
                        continue;
                    float3 rgb = shadowStreak ? ShadowPalette.Streak : Palette.ColorAt(streak.ColorIndex);
                    float3 outline = shadowStreak ? ShadowPalette.Outline : Palette.Outline;
                    float outlineScale = shadowStreak ? OutlineScale * ShadowPalette.OutlineWidthMultiplier : OutlineScale;
                    for (int copy = 0; copy < WindMapShadows.StreaksPerPath; copy++)
                        Draw(i, streak, rgb, outline, outlineScale,
                            math.frac(phase + copy / (float)WindMapShadows.StreaksPerPath), style);
                }
                if (Cursor.Width > 0f && (Visible(Cursor.From) || Visible(Cursor.To)))
                {
                    DrawLine(CursorColor, Palette.Outline, OutlineScale,
                        new Line3.Segment(Cursor.From, Cursor.To), Cursor.Width, new float2(1f));
#if TESTCONTROL
                    m_Lines++;
#endif
                }
#if TESTCONTROL
                Counts[0] = math.max(Counts[0], new int2(m_Lines, m_ShadowLines));
#endif
            }

            private void Draw(int path, Streak streak, float3 rgb, float3 outline, float outlineScale, float phase, float3 style)
            {
                float tail, head, envelope;
                bool wake = streak.WakeDistance > 0f;
                if (wake)
                    envelope = WindMapStreakMotion.WakeSpan(phase, streak.WakeDistance, style.x, style.y, out tail, out head);
                else
                {
                    head = phase * (1f + streak.Length);
                    tail = math.max(0f, head - streak.Length);
                    head = math.min(1f, head);
                    envelope = math.smoothstep(0f, 0.25f, math.min(phase, 1f - phase));
                }
                float opacity = streak.Opacity * envelope;
                if (head - tail < WindMapStreakMotion.MinDrawSpan ||
                    opacity < (wake ? WindMapStreakMotion.MinWakeOpacity : 0.02f))
                    return;

                var from = PathPoint(path, tail);
                if (!Visible(from) && !Visible(PathPoint(path, head)))
                    return;
                // Boost the visible head after culling so the same streaks are submitted.
                opacity /= WindStreakOpacity;
                var color = new Color(rgb.x, rgb.y, rgb.z);
                float separatorShare = wake ? ShadowPalette.SeparatorShare : 0f;
                float3 separator = ShadowPalette.Separator;
                for (int part = 1; part <= Segments; part++)
                {
                    // Keep the interior ends flat at the joins and round only the head.
                    float along = part / (float)Segments;
                    var to = PathPoint(path, math.lerp(tail, head, along));
                    float segmentOpacity = WindMapStreakMotion.SegmentOpacity(part);
                    if (wake)
                        segmentOpacity = ShadowPalette.StreakTaper(segmentOpacity);
                    color.a = opacity * segmentOpacity;
                    float width = streak.Width * math.lerp(0.28f, 1f, along);
                    bool drawSeparator = separatorShare > 0f && part < Segments;
                    var fill = color;
                    if (drawSeparator)
                    {
                        float join = (part - separatorShare) / Segments;
                        var boundary = PathPoint(path, math.lerp(tail, head, join));
                        DrawLine(color, outline, outlineScale, new Line3.Segment(from, boundary), width, new float2(0f));
                        from = boundary;
                        fill = new Color(separator.x, separator.y, separator.z, color.a);
                    }
                    DrawLine(fill, outline, outlineScale,
                        new Line3.Segment(from, to), width, new float2(0f, part == Segments ? 1f : 0f));
                    from = to;
                }
#if TESTCONTROL
                if (path < MaxStreaks)
                    m_Lines += Segments;
                else
                    m_ShadowLines += Segments + (separatorShare > 0f ? Segments - 1 : 0);
#endif
            }

            private void DrawLine(Color fill, float3 rgb, float outlineScale, Line3.Segment line, float width, float2 ends)
            {
                Color outline = outlineScale > 0f ? new Color(rgb.x, rgb.y, rgb.z, fill.a) : fill;
                Buffer.DrawLine(outline, fill, width * outlineScale, 0, line, width, ends);
            }

            private bool Visible(float3 position)
            {
                var clip = math.mul(ViewProjection, new float4(position, 1f));
                return clip.w > 0f && math.all(math.abs(clip.xy) <= 1.15f * clip.w);
            }

            private float3 PathPoint(int streak, float along)
            {
                float scaled = along * (PathPoints - 1);
                int index = math.min((int)scaled, PathPoints - 2);
                int first = streak * PathPoints + index;
                return math.lerp(Paths[first], Paths[first + 1], scaled - index);
            }
        }
    }
}
