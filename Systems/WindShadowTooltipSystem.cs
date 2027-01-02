using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Settings;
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
        private TurbineSystem.PlacementWind m_Placement => m_Turbines.SitePlacement;
        private readonly TurbineSystem.PlacementReadings m_PlacementReadings = new();
        private readonly HashSet<Entity> m_Deleting = new HashSet<Entity>();
        private readonly StringTooltip m_SiteRating = new StringTooltip { path = "DynamicWindSolar.SiteRating" };
        private readonly StringTooltip m_YearlyAverage = new StringTooltip { path = "DynamicWindSolar.YearlyAverage", color = TooltipColor.Info };
        private readonly StringTooltip m_WindNow = new StringTooltip { path = "DynamicWindSolar.PlacementWindNow", color = TooltipColor.Info };
        private readonly StringTooltip m_Shadow = new StringTooltip { path = "DynamicWindSolar.PlacementShadow", color = TooltipColor.Info };
        private readonly StringTooltip m_WindOutputOutlook = new StringTooltip { path = "DynamicWindSolar.PlacementOutput", color = TooltipColor.Info };
        private readonly StringTooltip m_WindSpeedOutlook = new StringTooltip { path = "DynamicWindSolar.PlacementWind", color = TooltipColor.Info };
        private readonly StringTooltip m_ShadowOutlook = new StringTooltip { path = "DynamicWindSolar.PlacementShadowOutlook", color = TooltipColor.Info };
        private readonly StringTooltip m_StormOutlook = new StringTooltip { path = "DynamicWindSolar.PlacementStormOutlook", color = TooltipColor.Warning };
        private readonly StringTooltip m_OtherTurbines = new StringTooltip { path = "DynamicWindSolar.PlacementOtherTurbines", color = TooltipColor.Info };
        private readonly StringTooltip m_SiteStormHours = new StringTooltip { path = "DynamicWindSolar.SiteStormHours", color = TooltipColor.Warning };
        private readonly StringTooltip m_SolarAverage = new StringTooltip { path = "DynamicWindSolar.SolarOutlookAverage", color = TooltipColor.Info };
        private readonly StringTooltip m_SolarHours = new StringTooltip { path = "DynamicWindSolar.SolarBestHours", color = TooltipColor.Info };
        private readonly StringTooltip m_SolarHint = new StringTooltip { path = "DynamicWindSolar.SolarPlacementHint", color = TooltipColor.Info };
        private TurbineSystem m_Turbines;
        private ForecastSystem m_Forecast;
        private ToolSystem m_Tools;
        private EntityQuery m_Previews;
        private bool m_Failed;
        private bool m_SolarFailed;
        private double m_ShadowShowAfter;
        private double m_ShadowOutlookShowAfter;
        private int m_PreviewFrame = -1;
        private bool m_PreviewMoving;
        private (Entity Preview, Entity Prefab, Entity Original) m_CachedPreview;
        private (Entity Prefab, Entity Original, float3 Position, WindBalanceMode Mode) m_LastSite;
        private WindSiteClimate? m_LastSiteClimate;
        private int m_LastSiteRatedWind;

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
            m_ShadowShowAfter = m_ShadowOutlookShowAfter = 0;
            m_PreviewFrame = -1;
            m_LastSiteClimate = null;
            m_Placement.Clear();
            m_PlacementReadings.Clear();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.WindTip);
            m_ScreenTips.Clear();
            try
            {
                UpdatePlacement();
            }
            finally
            {
                try
                {
                    if (m_ScreenTips.Count == 0)
                        m_Forecast.RecordScreenTip("placement", null);
                    else if (m_Forecast.ScreenTipDue)
                        m_Forecast.RecordScreenTip("placement", string.Join("\n", m_ScreenTips.ConvertAll(ScreenTooltipText)));
                }
                catch (Exception e)
                {
                    if (!m_ScreenTipFailed)
                        Mod.Log.Warn($"Screen diary placement sample failed: {e.Message}");
                    m_ScreenTipFailed = true;
                }
            }
        }

        private readonly List<LocalizedString> m_ScreenTips = new(12);
        private bool m_ScreenTipFailed;

        private void AddMouseTooltip(StringTooltip tooltip)
        {
            base.AddMouseTooltip(tooltip);
            m_ScreenTips.Add(tooltip.value);
        }

        private static string ScreenTooltipText(LocalizedString value)
        {
            string text = string.IsNullOrEmpty(value.id) ? value.value : ForecastSystem.ScreenText(value.id, value.value ?? value.id);
            if (value.args != null)
                foreach (var arg in value.args)
                    text = text.Replace("{" + arg.Key + "}", arg.Value is LocalizedString nested ? ScreenTooltipText(nested) : arg.Value.ToString());
            return text;
        }

        private void UpdatePlacement()
        {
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
                    if (mode != ObjectToolSystem.Mode.Upgrade && !m_Failed && wind.m_Production > 0)
                        ShowPlacement(settings, mode == ObjectToolSystem.Mode.Move);
                    if (!m_SolarFailed && mode == ObjectToolSystem.Mode.Move &&
                        (m_Failed || wind.m_Production <= 0 || !m_Turbines.WindReady))
                        ShowSolarPlacement(settings, prefab, mode);
                }
                else if (!m_SolarFailed)
                    ShowSolarPlacement(settings, prefab, mode);
            }
            catch (Exception e)
            {
                m_Failed = true;
                Mod.Log.Error($"Wind site placement tooltip failed. {e.GetType().FullName}\n" +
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
                        ("BEFORE", Number(before.Average, 1)), ("AFTER", Number(after.Average, 1)));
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
            var outlook = m_Forecast.GetSolarOutlook(settings, rated, efficiency, tracked, turbine, snow, height);
            m_SolarAverage.value = LocalizedString.Id(Localization.SolarOutlook,
                ("AVERAGE", Number(outlook?.Average ?? double.NaN, 1)), ("MAX", Number(outlook?.Max ?? double.NaN, 1)));
            m_SolarHours.value = LocalizedString.Id(Localization.SolarBestHours, ("HOURS", BestHours(outlook)));
            m_SolarHint.value = LocalizedString.Id(Localization.SolarPlacementHint);
            AddMouseTooltip(m_SolarAverage);
            AddMouseTooltip(m_SolarHours);
            AddMouseTooltip(m_SolarHint);
        }

        private static LocalizedString BestHours(ForecastSystem.SolarOutlook? outlook)
        {
            if (!outlook.HasValue)
                return Number(double.NaN, 0);
            var solar = outlook.Value;
            if (solar.Max == 0)
                return LocalizedString.Id(Localization.PanelKey("None"));
            int start = solar.BestStart, end = solar.BestEnd;
            var first = DayAndHour(start);
            return start == end ? first : LocalizedString.Id(Localization.SolarBestRange,
                ("START", first), ("END", start / 24 == end / 24 ? Hour(end) : DayAndHour(end)));
        }

        private static LocalizedString DayAndHour(int hour) => LocalizedString.Id(Localization.SolarBestSingle,
            ("DAY", LocalizedString.Id(Localization.PanelKey(hour < 24 ? "Today" : "Tomorrow"))), ("TIME", Hour(hour)));

        private static LocalizedString Hour(int hour) =>
            LocalizedString.Value(ForecastWindEvents.Clock(hour * 60L, GameClock.UsesTwelveHours));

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
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            var position = EntityManager.GetComponentData<Transform>(preview).m_Position;
            var rated = EntityManager.GetComponentData<WindPoweredData>(prefab);
            if (EntityManager.Exists(original) &&
                UpgradeUtils.TryGetCombinedComponent(EntityManager, original, prefab, out WindPoweredData upgraded))
                rated = upgraded;

            var siteKey = (prefab, original, position, settings.WindBalance);
            if (!m_LastSite.Equals(siteKey))
            {
                m_LastSite = siteKey;
                m_LastSiteClimate = null;
            }
            var estimate = m_Placement.ReadSiteClimate(m_Turbines, settings, prefab, original, position, rated, m_Deleting, out bool pending);
            if (!pending)
            {
                m_LastSiteClimate = estimate;
                m_LastSiteRatedWind = rated.m_Production;
            }
            var site = m_LastSiteClimate;
            AddSiteRating(site, m_LastSiteRatedWind / ForecastSystem.UnitsPerMegawatt, pending);
            if (!m_Turbines.WindReady)
                return;
            bool shadow = settings.WindShadow && m_Turbines.LocalWindEnabled(settings);
            if (m_PlacementReadings.Read(m_Turbines, m_Forecast, settings, preview, original, prefab, position, m_Deleting)
                is { } previewReadings)
            {
                var (windFactor, windUnit) = SharedSettings.instance?.userInterface?.unitSystem == InterfaceSettings.UnitSystem.Freedom
                    ? (0.621371, "mph") : (1.0, "km/h");
                if (math.isfinite(previewReadings.RotorWind))
                {
                    bool nowZero = RoundsToZeroShadow(previewReadings.Now);
                    m_WindNow.value = LocalizedString.Id(shadow && !nowZero ? Localization.PreviewWindWithShadow : Localization.PreviewWind,
                        ("WIND", Number(previewReadings.RotorWind * windFactor, 1, " " + windUnit)),
                        ("OUTPUT", Number(previewReadings.NowMegawatts, 1, " MW")));
                    AddMouseTooltip(m_WindNow);
                    if (shadow)
                    {
                        var (usual, usualMegawatts) = m_Turbines.PowerBoostEnabled(settings) && site is WindSiteClimate yearly
                            ? (yearly.ShadowLoss, rated.m_Production / ForecastSystem.UnitsPerMegawatt * yearly.Output)
                            : (previewReadings.Usual, previewReadings.UsualMegawatts);
                        bool hasShadow = (math.isfinite(previewReadings.Now) && !nowZero) ||
                            (math.isfinite(usual) && !RoundsToZeroShadow(usual));
                        if (ShowShadowRow(!hasShadow, ref m_ShadowShowAfter))
                        {
                            m_Shadow.value = LocalizedString.Id(Localization.PreviewShadow,
                                ("NOW", Shadow(previewReadings.Now, previewReadings.NowMegawatts)),
                                ("USUAL", Shadow(usual, usualMegawatts)));
                            AddMouseTooltip(m_Shadow);
                        }
                    }
                }
                if (previewReadings.Outlook is ForecastSystem.PlacementOutlook outlook)
                    AddWindOutlook(outlook, shadow, windFactor, windUnit);
                if (math.isfinite(previewReadings.OtherMegawatts) && math.abs(previewReadings.OtherMegawatts) >= 0.05)
                {
                    m_OtherTurbines.value = LocalizedString.Id(Localization.PreviewOtherTurbines,
                        ("VALUE", Number(previewReadings.OtherMegawatts, 1, " MW", signed: true)));
                    AddMouseTooltip(m_OtherTurbines);
                }
            }
            if (site is WindSiteClimate climate && climate.CutOut > 0 && climate.StoppedHours > 0)
            {
                m_SiteStormHours.value = LocalizedString.Id(Localization.PreviewSiteStorm, ("HOURS", Number(climate.StoppedHours, 1)));
                AddMouseTooltip(m_SiteStormHours);
            }
            if (moving && original != Entity.Null && !m_SolarFailed)
                ShowInstalledSolar(settings, original, prefab, true, position.y);
        }

        private void AddSiteRating(WindSiteClimate? estimate, double rated, bool pending)
        {
            if (estimate is not WindSiteClimate site)
            {
                m_SiteRating.value = LocalizedString.Id(pending ? Localization.PreviewSitePending : Localization.PreviewSiteUnavailable);
                m_SiteRating.color = TooltipColor.Info;
                AddMouseTooltip(m_SiteRating);
                m_YearlyAverage.value = LocalizedString.Id(pending ? Localization.PreviewYearlyPending : Localization.PreviewYearlyUnavailable);
                AddMouseTooltip(m_YearlyAverage);
                return;
            }

            var band = site.RatingBand;
            m_SiteRating.value = LocalizedString.Id(Localization.PreviewSite,
                ("RATING", LocalizedString.Id(Localization.PanelKey(band.Rating.ToString()))));
            m_SiteRating.color = band.Tone switch
            {
                SiteRatingTone.Error => TooltipColor.Error,
                SiteRatingTone.Warning => TooltipColor.Warning,
                SiteRatingTone.Success => TooltipColor.Success,
                _ => TooltipColor.Info
            };
            AddMouseTooltip(m_SiteRating);
            m_YearlyAverage.value = LocalizedString.Id(Localization.PreviewYearlyAverage,
                ("OUTPUT", Number(rated * site.Output, 1, " MW")), ("SHARE", Number(site.OutputPercent, 0, "%")));
            AddMouseTooltip(m_YearlyAverage);
        }

        private void AddWindOutlook(ForecastSystem.PlacementOutlook outlook, bool shadow, double windFactor, string windUnit)
        {
            m_WindOutputOutlook.value = LocalizedString.Id(Localization.PreviewWindOutputOutlook,
                ("AVERAGE", Number(outlook.AverageOutput, 1)), ("MAX", Number(outlook.MaxOutput, 1)));
            m_WindSpeedOutlook.value = LocalizedString.Id(Localization.PreviewWindSpeedOutlook,
                ("AVERAGE", Number(outlook.AverageWind * windFactor, 1)), ("MAX", Number(outlook.MaxWind * windFactor, 1)),
                ("UNIT", LocalizedString.Value(windUnit)));
            AddMouseTooltip(m_WindOutputOutlook);
            AddMouseTooltip(m_WindSpeedOutlook);
            if (shadow && ShowShadowRow(RoundsToZeroShadow(outlook.AverageShadow), ref m_ShadowOutlookShowAfter))
            {
                m_ShadowOutlook.value = LocalizedString.Id(Localization.PreviewShadowOutlook,
                    ("SHADOW", Shadow(outlook.AverageShadow, outlook.AverageOutput)));
                AddMouseTooltip(m_ShadowOutlook);
            }
            if (outlook.StormStop)
            {
                m_StormOutlook.value = LocalizedString.Id(Localization.PreviewStormOutlook);
                AddMouseTooltip(m_StormOutlook);
            }
        }

        private static bool RoundsToZeroShadow(double fraction) => math.abs(fraction * 100) < 0.5;

        private static bool ShowShadowRow(bool roundsToZero, ref double showAfter)
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            // Hide zero immediately and suppress brief reappearances near the rounding boundary.
            if (roundsToZero)
                showAfter = now + 0.1;
            return !roundsToZero && now >= showAfter;
        }

        private static LocalizedString Shadow(double fraction, double output) => math.isfinite(fraction)
            ? Number(-fraction * 100, 0, "%", signed: true)
            : Number(output > 0 ? output : double.NaN, 1, " MW", signed: true);

        private static LocalizedString Number(double value, int digits, string unit = "", bool signed = false)
        {
            if (!math.isfinite(value))
                return LocalizedString.Value("-");
            string sign = value < 0 ? "-" : value > 0 && signed ? "+" : "";
            double magnitude = math.abs(value);
            double smallest = digits == 0 ? 1 : 0.1;
            string format = digits == 0 ? "0" : "0.0";
            string display = magnitude > 0 && magnitude < smallest / 2
                ? "<" + smallest.ToString(format, CultureInfo.InvariantCulture)
                : magnitude.ToString(format, CultureInfo.InvariantCulture);
            return LocalizedString.Value(sign + display + unit);
        }
    }
}
