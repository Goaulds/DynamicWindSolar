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
using Game.Simulation;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace DynamicWindSolar.Systems
{
    internal partial class WindMapSystem : GameSystemBase
    {
        internal const int Radius = 18;
        private const int GridWidth = Radius * 2 + 1;
        private const int MaxStreaks = GridWidth * GridWidth;
        private const int PathPoints = 8;
        private const float PathCells = 3f;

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
        private Entity m_Placement, m_Original;
        private readonly HashSet<Entity> m_Deleting = new HashSet<Entity>();

        internal readonly ValueBinding<bool> PlacementVisible = new ValueBinding<bool>("dynamicWindSolar", "windMapPlacementVisible", false);
        internal readonly ValueBinding<bool> Failed = new ValueBinding<bool>("dynamicWindSolar", "windMapFailed", false);
        internal readonly ValueBinding<int> Height = new ValueBinding<int>("dynamicWindSolar", "windMapHeight", 75);
        internal readonly ValueBinding<int> RotorHeight = new ValueBinding<int>("dynamicWindSolar", "windMapRotorHeight", 0);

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
            m_Placement = m_Original = Entity.Null;
            m_Deleting.Clear();
            var cleanup = new Cleanup();
            cleanup.Run("close info view", CloseInfoview);
            cleanup.Run("restore game wind", RestoreGameWind);
            m_WindView = null;
            m_WindMode = default;
            m_ToolContext = default;
            m_PlayerWind = m_HidWind = false;
            cleanup.Run("release Now data", ResetNow);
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
            RefreshTool();
        }

        internal void ClosePlacement()
        {
            m_SuppressedTurbine = m_HeldTurbine;
            RefreshRequest();
        }

        internal void SelectHeight(int height)
        {
            if (height == 32 || height == 75 || height == 145)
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
                var prefab = m_Auto ? TurbinePrefab(m_ToolContext.Prefab) : null;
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
            bool placementChanged = placement != PlacementVisible.value;
            if (placementChanged)
            {
                RotorHeight.Update(0);
                PlacementVisible.Update(placement);
            }
            bool requested = ownView || placement;
            if (requested == m_Requested)
                return;
            m_Requested = requested;
#if TESTCONTROL
            if (requested)
                m_NowOpened = Stopwatch.GetTimestamp();
#endif
            if (!requested)
            {
                RestoreGameWind();
                PauseNow();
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
            var prefab = PlacementVisible.value ? m_HeldTurbine : null;
            m_Deleting.Clear();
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
                m_Deleting.UnionWith(m_Tooltip.Deleting);
            return !m_Moving || m_Original != Entity.Null;
        }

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
                LogFirstNowDraw(Stopwatch.GetTimestamp());
#endif
                var game = GameManager.instance;
                if (game.isGameLoading || !game.gameMode.IsGame() || m_Turbines.SaveInProgress)
                    return;

                if (m_ToolContext != ReadToolContext())
                    RefreshTool();
                UpdateGameWind();
                var camera = m_Camera.gamePlayController;
                if (!m_Requested || m_Rendering.hideOverlay || camera == null ||
                    m_Camera.activeCameraController != (IGameCameraController)camera || !m_Turbines.WindReady)
                    return;

                var focus = (float3)camera.pivot;
                if (!math.all(math.isfinite(focus)) || !math.isfinite(camera.zoom))
                    return;

                if (!ReadPlacement())
                    return;
                // Power-of-two spacing keeps every coarser grid aligned with the finer grids.
                float spacing = math.clamp(math.pow(2f, math.ceil(math.log2(math.max(16f, camera.zoom / 12f)))), 16f, 512f);
                var cell = (int2)math.round(focus.xz / (4f * spacing)) * 4;
                UpdateNow(cell, spacing, Mod.Options);
            }
            catch (Exception e)
            {
                Disable(e);
            }
        }

        private static Streak WindStreak(float speed, float spacing, int2 offset)
        {
            float strength = math.saturate(speed / 75f);
            float length = math.lerp(0.4f, 1.6f, strength) / PathCells;
            return new Streak
            {
                Color = SpeedColor(speed),
                Length = length,
                Rate = (0.05f + 1.3f * strength * math.sqrt(strength)) / PathCells / (1f + length),
                Opacity = 0.9f * math.saturate((Radius - math.length((float2)offset)) / 4f + 0.35f),
                Width = spacing * math.lerp(0.017f, 0.029f, strength)
            };
        }

        private static Color SpeedColor(float speed)
        {
            // The same stops as the legend gradient: 10, 25, 40 and 55 km/h.
            var calm = new Color(0.08f, 0.35f, 1f);
            var light = new Color(0.10f, 0.95f, 0.75f);
            var good = new Color(1f, 0.82f, 0.10f);
            var strong = new Color(1f, 0.10f, 0.08f);
            return speed < 25f ? Color.Lerp(calm, light, (speed - 10f) / 15f) :
                speed < 40f ? Color.Lerp(light, good, (speed - 25f) / 15f) : Color.Lerp(good, strong, (speed - 40f) / 15f);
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

        // Lengths and rates are fractions of the path.
        private struct Streak
        {
            public Color Color;
            public float Length, Rate, Opacity, Width;
            // Share of the opacity lost by the end of the path.
            public float Fade;
        }

        [BurstCompile]
        private struct DrawStreaksJob : IJob
        {
            private const int Segments = 9;

            [ReadOnly] public NativeArray<Streak> Streaks;
            [ReadOnly] public NativeArray<float3> Paths;
            [ReadOnly] public NativeArray<Shadow> Shadows;
            public NativeArray<float> Phases;
            public float4x4 ViewProjection;
            public float DeltaTime;
            public OverlayRenderSystem.Buffer Buffer;

            public void Execute()
            {
                foreach (var shadow in Shadows)
                {
                    if (Visible(shadow.From) || Visible(shadow.To))
                        Buffer.DrawLine(new Color(0.60f, 0.22f, 1f, shadow.Opacity),
                            new Line3.Segment(shadow.From, shadow.To), shadow.Width);
                }

                for (int i = 0; i < Streaks.Length; i++)
                {
                    var streak = Streaks[i];
                    if (streak.Width <= 0f)
                        continue;
                    float phase = math.frac(Phases[i] + streak.Rate * DeltaTime);
                    Phases[i] = phase;
                    // Two streaks share each path, half a cycle apart.
                    Draw(i, streak, phase);
                    Draw(i, streak, math.frac(phase + 0.5f));
                }
            }

            private void Draw(int path, Streak streak, float phase)
            {
                float head = phase * (1f + streak.Length);
                float tail = math.max(0f, head - streak.Length);
                head = math.min(1f, head);
                float opacity = streak.Opacity * math.smoothstep(0f, 0.25f, math.min(phase, 1f - phase)) *
                    (1f - streak.Fade * head);
                if (head - tail < 0.01f || opacity < 0.02f)
                    return;

                var from = PathPoint(path, tail);
                if (!Visible(from) && !Visible(PathPoint(path, head)))
                    return;
                for (int part = 1; part <= Segments; part++)
                {
                    // Thin and faint at the tail, wide and bright at the round head.
                    float along = part / (float)Segments;
                    var to = PathPoint(path, math.lerp(tail, head, along));
                    var color = Color.Lerp(streak.Color, Color.white, 0.15f * along * along * along);
                    color.a = opacity * math.smoothstep(0f, 1f, along);
                    Buffer.DrawLine(color, color, 0f, 0, new Line3.Segment(from, to),
                        streak.Width * math.lerp(0.35f, 1f, along), new float2(0f, part == Segments ? 1f : 0f));
                    from = to;
                }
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
