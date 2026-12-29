using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.Serialization.Entities;
using Game;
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
        private TurbineSystem m_Turbines;
        private ForecastSystem m_Forecast;
        private ToolSystem m_Tools;
        private EntityQuery m_Previews;
        private bool m_Failed;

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
            m_Failed = false;
            m_Placement.Clear();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnUpdate()
        {
            if (!(m_Tools.activeTool is ObjectToolSystem tool))
                return;
            var mode = tool.actualMode;
            if (mode != ObjectToolSystem.Mode.Create && mode != ObjectToolSystem.Mode.Move)
                return;

            var settings = Mod.Options;
            if (settings?.ShowWindShadowWhenPlacing != true || m_Failed ||
                !GameManager.instance.gameMode.IsGame() || GameManager.instance.isGameLoading)
            {
                m_Placement.Clear();
                return;
            }
            if (m_Turbines.SaveInProgress || !m_Turbines.WindReady)
                return;

            try
            {
                var prefab = tool.GetPrefab();
                if (prefab == null || !prefab.TryGet<WindPowered>(out var wind) || wind.m_Production <= 0)
                    return;

                ShowPlacement(settings, mode == ObjectToolSystem.Mode.Move);
            }
            catch (Exception e)
            {
                m_Failed = true;
                m_Placement.Clear();
                Mod.Log.Error($"Wind shadow placement tooltip failed. {e.GetType().FullName}\n" +
                    new System.Diagnostics.StackTrace(e, false));
            }
        }

        private void ShowPlacement(Settings settings, bool moving)
        {
            if (m_Previews.IsEmptyIgnoreFilter)
                return;

            m_Previews.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            Entity preview = Entity.Null, prefab = Entity.Null, original = Entity.Null;
            m_Deleting.Clear();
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
                if (!EntityManager.HasComponent<WindPoweredData>(candidate))
                    continue;
                if (preview != Entity.Null)
                    return;
                preview = entity;
                prefab = candidate;
                original = temp.m_Original;
            }
            if (preview == Entity.Null)
                return;

            float3 position = EntityManager.GetComponentData<Transform>(preview).m_Position;
            bool shadow = settings.WindShadow && m_Turbines.LocalWindEnabled(settings);
            var (now, usual, nowMegawatts, usualMegawatts, other, outlook) = m_Placement.Estimate(m_Turbines, m_Forecast, settings,
                preview, original, prefab, position, m_Deleting, shadow);
            if (shadow && math.isfinite(nowMegawatts) && (math.isfinite(now) || nowMegawatts > 0))
            {
                m_Now.value = !math.isfinite(now) ? LocalizedString.Id(Localization.ShadowNowGain, ("GAIN", Number(nowMegawatts, "+0.0"))) :
                    math.abs(now) < 0.005f ? LocalizedString.Id(Localization.ShadowNowNone) :
                    LocalizedString.Id(Localization.ShadowNow, ("SHADOW", ShadowPercent(now)),
                        ("OUTPUT", Number(nowMegawatts, "0.0")));
                m_Now.color = math.isfinite(now) ? LossColor(now) : TooltipColor.Success;
                AddMouseTooltip(m_Now);
            }
            if (outlook is ForecastSystem.PlacementOutlook next)
                AddOutlook(next, shadow);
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
