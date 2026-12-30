using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Tools;
using Game.UI.Localization;
using Game.UI.Tooltip;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class WindShadowTooltipSystem : TooltipSystemBase
    {
        private readonly TurbineSystem.PlacementWind m_Placement = new TurbineSystem.PlacementWind();
        private readonly HashSet<Entity> m_Deleting = new HashSet<Entity>();
        private readonly StringTooltip m_Now = new StringTooltip { path = "DynamicWindSolar.WindShadowNow" };
        private readonly StringTooltip m_Average = new StringTooltip { path = "DynamicWindSolar.OutlookAverage" };
        private readonly StringTooltip m_Max = new StringTooltip { path = "DynamicWindSolar.OutlookMax" };
        private readonly StringTooltip m_Usual = new StringTooltip { path = "DynamicWindSolar.WindShadowUsual" };
        private readonly StringTooltip m_Other = new StringTooltip { path = "DynamicWindSolar.WindShadowOther" };
        private readonly StringTooltip m_SolarAverage = new StringTooltip { path = "DynamicWindSolar.SolarOutlookAverage", color = TooltipColor.Info };
        private readonly StringTooltip m_SolarMax = new StringTooltip { path = "DynamicWindSolar.SolarOutlookMax", color = TooltipColor.Info };
        private TurbineSystem m_Turbines;
        private ForecastSystem m_Forecast;
        private ToolSystem m_Tools;
        private EntityQuery m_Previews;
        private bool m_Failed;
        private bool m_SolarFailed;
        private int m_PreviewFrame = -1;
        private bool m_PreviewMoving;
        private (Entity Preview, Entity Prefab, Entity Original) m_CachedPreview;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Forecast = World.GetOrCreateSystemManaged<ForecastSystem>();
            m_Previews = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>());
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_Failed = m_SolarFailed = false;
            m_PreviewFrame = -1;
            m_Placement.Clear();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.WindTip);
#endif
            if (!(m_Tools.activeTool is ObjectToolSystem tool))
                return;
            var mode = tool.actualMode;
            if (mode != ObjectToolSystem.Mode.Create && mode != ObjectToolSystem.Mode.Move && mode != ObjectToolSystem.Mode.Upgrade)
                return;

            var settings = Mod.Options;
            if (settings?.ShowWindShadowWhenPlacing != true ||
                !GameManager.instance.gameMode.IsGame() || GameManager.instance.isGameLoading)
            {
                m_Placement.Clear();
                return;
            }
            if (m_Turbines.SaveInProgress)
                return;

            try
            {
                var prefab = HeldPrefab(tool);
                if (prefab == null)
                    return;

                if (prefab.TryGet<WindPowered>(out var wind))
                {
                    if (mode != ObjectToolSystem.Mode.Upgrade && !m_Failed && m_Turbines.WindReady && wind.m_Production > 0)
                        ShowPlacement(settings, mode == ObjectToolSystem.Mode.Move);
                    else if (!m_SolarFailed && mode == ObjectToolSystem.Mode.Move)
                        ShowSolarPlacement(settings, prefab, mode);
                }
                else if (!m_SolarFailed)
                    ShowSolarPlacement(settings, prefab, mode);
            }
            catch (Exception e)
            {
                m_Failed = true;
                m_Placement.Clear();
                Mod.Log.Error($"Wind shadow placement tooltip failed. {e.GetType().FullName}\n" +
                    new System.Diagnostics.StackTrace(e, false));
            }
        }

        private void ShowSolarPlacement(Settings settings, PrefabBase prefab, ObjectToolSystem.Mode mode)
        {
            try
            {
                if (prefab.name == SolarTrackerPrefabSystem.Tracker)
                {
                    ShowTrackerPlacement(settings, prefab);
                    return;
                }
                if (mode == ObjectToolSystem.Mode.Move)
                {
                    ShowMovingSolar(settings);
                    return;
                }
                if (!prefab.TryGet<SolarPowered>(out var solar))
                    return;

                int tracked = prefab.name == SolarTrackerPrefabSystem.PlantTracker && m_Turbines.PlantTrackingEnabled(settings)
                    ? solar.m_Production : 0;
                bool turbine = prefab.name == SolarTrackerPrefabSystem.SolarAssist;
                ReadSolarPreview(prefab, out var owner, out float height);
                if (turbine && EntityManager.HasComponent<PrefabRef>(owner))
                {
                    EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
                    EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
                    EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
                    var upgrades = m_Turbines.ReadSolarUpgrades(owner, EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab);
                    upgrades.AssistRating += solar.m_Production;
                    tracked = m_Turbines.TrackedAssistRating(settings, upgrades);
                }
                AddSolarOutlook(settings, solar.m_Production, ReadOriginalEfficiency(owner), tracked, turbine,
                    m_Turbines.ReadPanelSnow(owner, turbine), height);
            }
            catch (Exception e)
            {
                m_SolarFailed = true;
                Mod.Log.Error($"Solar placement tooltip failed. {e.GetType().FullName}\n" +
                    new System.Diagnostics.StackTrace(e, false));
            }
        }

        private void ShowMovingSolar(Settings settings)
        {
            m_Previews.CompleteDependency();
            using var previews = m_Previews.ToEntityArray(Allocator.Temp);
            foreach (Entity preview in previews)
            {
                var temp = EntityManager.GetComponentData<Temp>(preview);
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(preview).m_Prefab;
                if (temp.m_Original == Entity.Null ||
                    (temp.m_Flags & (TempFlags.Cancel | TempFlags.Delete | TempFlags.Upgrade | TempFlags.Hidden | TempFlags.SubDetail)) != 0 ||
                    (!EntityManager.HasComponent<SolarPoweredData>(prefab) && !EntityManager.HasComponent<WindPoweredData>(prefab)) ||
                    EntityManager.HasComponent<ServiceUpgradeData>(prefab))
                    continue;
                ShowInstalledSolar(settings, temp.m_Original, prefab, EntityManager.HasComponent<WindPoweredData>(prefab),
                    EntityManager.GetComponentData<Transform>(preview).m_Position.y);
                return;
            }
        }

        private void ShowTrackerPlacement(Settings settings, PrefabBase tracker)
        {
            ReadSolarPreview(tracker, out var owner, out float height);
            if (!EntityManager.HasComponent<PrefabRef>(owner))
                return;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab;
            if (EntityManager.HasComponent<WindPoweredData>(prefab))
                ShowInstalledSolar(settings, owner, prefab, true, height, addingTracker: true);
        }

        private void ReadSolarPreview(PrefabBase asset, out Entity owner, out float height)
        {
            owner = Entity.Null;
            height = float.NaN;
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            if (!prefabs.TryGetEntity(asset, out var previewPrefab))
                return;
            EntityManager.CompleteDependencyBeforeRO<Owner>();
            foreach (var (temp, transform, prefab, preview) in SystemAPI.Query<RefRO<Temp>, RefRO<Transform>, RefRO<PrefabRef>>()
                .WithNone<Deleted>().WithEntityAccess())
            {
                if (prefab.ValueRO.m_Prefab != previewPrefab ||
                    (temp.ValueRO.m_Flags & (TempFlags.Cancel | TempFlags.Delete)) != 0)
                    continue;

                height = transform.ValueRO.m_Position.y;
                if (EntityManager.HasComponent<Owner>(preview))
                {
                    owner = EntityManager.GetComponentData<Owner>(preview).m_Owner;
                    if (EntityManager.HasComponent<Temp>(owner))
                        owner = EntityManager.GetComponentData<Temp>(owner).m_Original;
                    if (owner != Entity.Null)
                        height = m_Turbines.ReadPanelHeight(owner);
                }
                return;
            }
        }

        private void ShowInstalledSolar(Settings settings, Entity entity, Entity prefab, bool turbine, float height, bool addingTracker = false)
        {
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            var upgrades = m_Turbines.ReadSolarUpgrades(entity, prefab);
            int rated = math.max(0, upgrades.Combined.m_Production);
            if (addingTracker && upgrades.AssistRating == 0)
            {
                m_SolarAverage.value = LocalizedString.Id(Localization.SolarTrackerNeedsAssist);
                AddMouseTooltip(m_SolarAverage);
                return;
            }
            if (rated == 0)
                return;
            float efficiency = ReadOriginalEfficiency(entity);
            float snow = m_Turbines.ReadPanelSnow(entity, turbine);
            int tracked = turbine ? m_Turbines.TrackedAssistRating(settings, upgrades) :
                m_Turbines.PlantTrackingEnabled(settings) ? upgrades.PlantRating : 0;
            if (addingTracker)
            {
                upgrades.TrackerEnabled = true;
                int afterTracked = m_Turbines.TrackedAssistRating(settings, upgrades);
                if (m_Forecast.GetSolarOutlook(settings, rated, efficiency, tracked, turbine, snow, height) is { } before &&
                    m_Forecast.GetSolarOutlook(settings, rated, efficiency, afterTracked, turbine, snow, height) is { } after)
                {
                    m_SolarAverage.value = LocalizedString.Id(Localization.SolarTrackerOutlook,
                        ("BEFORE", Number(before.Average, "0.00")), ("AFTER", Number(after.Average, "0.00")));
                    AddMouseTooltip(m_SolarAverage);
                }
                return;
            }
            AddSolarOutlook(settings, rated, efficiency, tracked, turbine, snow, height);
        }

        private float ReadOriginalEfficiency(Entity owner)
        {
            if (owner == Entity.Null)
                return 1f;
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            bool inactive = EntityManager.HasComponent<Building>(owner) &&
                BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(owner), BuildingOption.Inactive);
            return ForecastSystem.ReadEfficiency(EntityManager, owner, inactive, m_Turbines);
        }

        private void AddSolarOutlook(Settings settings, int rated, float efficiency, int tracked, bool turbine, float snow, float height)
        {
            if (m_Forecast.GetSolarOutlook(settings, rated, efficiency, tracked, turbine, snow, height) is not { } outlook)
                return;
            m_SolarAverage.value = LocalizedString.Id(Localization.SolarOutlookAverage,
                ("OUTPUT", Number(outlook.Average, "0.0")));
            m_SolarMax.value = LocalizedString.Id(Localization.SolarOutlookMax,
                ("OUTPUT", Number(outlook.Max, "0.0")));
            AddMouseTooltip(m_SolarAverage);
            AddMouseTooltip(m_SolarMax);
        }

        internal static PrefabBase HeldPrefab(ObjectToolSystem tool) =>
            tool.actualMode == ObjectToolSystem.Mode.Move ? tool.prefab : tool.GetPrefab();

        internal IEnumerable<Entity> Deleting => m_Deleting;

        internal (Entity Preview, Entity Prefab, Entity Original) ReadPlacementPreview(bool moving)
        {
            int frame = UnityEngine.Time.frameCount;
            if (m_PreviewFrame != frame || m_PreviewMoving != moving)
            {
                m_CachedPreview = FindPlacementPreview(moving);
                m_PreviewFrame = frame;
                m_PreviewMoving = moving;
            }
            return m_CachedPreview;
        }

        private (Entity Preview, Entity Prefab, Entity Original) FindPlacementPreview(bool moving)
        {
            m_Deleting.Clear();
            if (m_Previews.IsEmptyIgnoreFilter)
                return default;

            m_Previews.CompleteDependency();
            Entity preview = Entity.Null, prefab = Entity.Null, original = Entity.Null;
            using var previews = m_Previews.ToEntityArray(Allocator.Temp);
            foreach (var entity in previews)
            {
                var temp = EntityManager.GetComponentData<Temp>(entity);
                if ((temp.m_Flags & TempFlags.Cancel) != 0)
                    continue;
                if ((temp.m_Flags & TempFlags.Delete) != 0 && temp.m_Original != Entity.Null)
                    m_Deleting.Add(temp.m_Original);
                if ((temp.m_Flags & (TempFlags.Delete | TempFlags.Upgrade | TempFlags.Hidden | TempFlags.SubDetail)) != 0)
                    continue;
                bool move = moving && temp.m_Original != Entity.Null;
                bool create = temp.m_Original == Entity.Null && (temp.m_Flags & TempFlags.Create) != 0;
                if (!move && !create)
                    continue;
                var candidate = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (!EntityManager.HasComponent<WindPoweredData>(candidate) || EntityManager.HasComponent<ServiceUpgradeData>(candidate))
                    continue;
                if (preview != Entity.Null)
                    return default;
                preview = entity;
                prefab = candidate;
                original = temp.m_Original;
            }
            if (EntityManager.HasBuffer<InstalledUpgrade>(original))
            {
                EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
                foreach (var upgrade in EntityManager.GetBuffer<InstalledUpgrade>(original, true))
                    m_Deleting.Add(upgrade.m_Upgrade);
            }
            return (preview, prefab, original);
        }

        private void ShowPlacement(Settings settings, bool moving)
        {
            var (preview, prefab, original) = ReadPlacementPreview(moving);
            if (!EntityManager.HasComponent<Transform>(preview))
                return;

            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            float3 position = EntityManager.GetComponentData<Transform>(preview).m_Position;
            bool shadow = settings.WindShadow && m_Turbines.LocalWindEnabled(settings);
            var (now, inWake, usual, nowMegawatts, usualMegawatts, other, outlook) = m_Placement.Estimate(m_Turbines, m_Forecast, settings,
                preview, original, prefab, position, m_Deleting, shadow);
            if (shadow && math.isfinite(nowMegawatts) && (math.isfinite(now) || nowMegawatts > 0))
            {
                m_Now.value = !inWake ? LocalizedString.Id(Localization.ShadowNowNone) :
                    !math.isfinite(now) ? LocalizedString.Id(Localization.ShadowNowGain, ("GAIN", Number(nowMegawatts, "+0.0"))) :
                    now == 0f ? LocalizedString.Id(Localization.ShadowNowNoLoss) :
                    LocalizedString.Id(Localization.ShadowNow, ("SHADOW", ShadowPercent(now)),
                        ("OUTPUT", Number(nowMegawatts, "0.0")));
                m_Now.color = inWake && math.isfinite(now) ? LossColor(now) : TooltipColor.Success;
                AddMouseTooltip(m_Now);
            }
            if (outlook is ForecastSystem.PlacementOutlook next)
                AddOutlook(next, shadow);
            if (original != Entity.Null)
                ShowInstalledSolar(settings, original, prefab, true, position.y);
            if (shadow && (math.isfinite(usual) || math.isfinite(usualMegawatts) && usualMegawatts > 0))
            {
                m_Usual.value = !math.isfinite(usual) ? LocalizedString.Id(Localization.ShadowUsualGain, ("GAIN", Number(usualMegawatts, "+0.0"))) :
                    math.abs(usual) < 0.005f ? LocalizedString.Id(Localization.ShadowUsualNone) :
                    LocalizedString.Id(Localization.ShadowUsual, ("SHADOW", ShadowPercent(usual)));
                m_Usual.color = math.isfinite(usual) ? LossColor(usual) : TooltipColor.Success;
                AddMouseTooltip(m_Usual);
            }
            if (math.isfinite(other) && math.abs(other) >= 0.05)
            {
                m_Other.value = LocalizedString.Id(Localization.ShadowOther, ("VALUE", Number(other, "+0.0;-0.0")));
                AddMouseTooltip(m_Other);
            }
        }

        private void AddOutlook(ForecastSystem.PlacementOutlook outlook, bool shadow)
        {
            var averageOutput = ("OUTPUT", Number(outlook.AverageOutput, "0.0"));
            var averageWind = ("WIND", Number(outlook.AverageWind, "0"));
            if (shadow && math.isfinite(outlook.AverageShadow))
                m_Average.value = LocalizedString.Id(Localization.OutlookAverageShadow, averageOutput, averageWind,
                    ("SHADOW", ShadowPercent(outlook.AverageShadow)));
            else if (shadow)
                m_Average.value = LocalizedString.Id(Localization.OutlookAverageShadowGain, averageOutput, averageWind,
                    ("GAIN", Number(outlook.AverageOutput, "+0.0")));
            else
                m_Average.value = LocalizedString.Id(Localization.OutlookAverage, averageOutput, averageWind);
            m_Average.color = shadow && math.isfinite(outlook.AverageShadow)
                ? LossColor(outlook.AverageShadow, TooltipColor.Info) : TooltipColor.Info;
            AddMouseTooltip(m_Average);

            m_Max.value = LocalizedString.Id(outlook.StormStop ? Localization.OutlookMaxStorm : Localization.OutlookMax,
                ("OUTPUT", Number(outlook.MaxOutput, "0.0")), ("WIND", Number(outlook.MaxWind, "0")));
            m_Max.color = outlook.StormStop ? TooltipColor.Warning : TooltipColor.Info;
            AddMouseTooltip(m_Max);
        }

        private static LocalizedString ShadowPercent(float fraction) => Number(-fraction * 100f, "+0;-0;0");

        private static LocalizedString Number(double value, string format) =>
            LocalizedString.Value(value.ToString(format, CultureInfo.InvariantCulture));

        private static TooltipColor LossColor(float fraction, TooltipColor low = TooltipColor.Success) => fraction < 0.05f ? low :
            fraction <= 0.15f ? TooltipColor.Warning : TooltipColor.Error;
    }
}
