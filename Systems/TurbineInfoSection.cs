using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Buildings;
using Game.Prefabs;
using Game.Simulation;
using Game.UI.InGame;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineInfoSection : TurbinePanelSection
    {
        private const double RefreshSeconds = 1.0;
        private const int CurveRows = 8;

        private readonly List<float> m_CurveSpeeds = new List<float>(CurveRows);
        private WindSystem m_Wind;
        private SimulationSystem m_Simulation;
        private WindSystemExtension m_Weather;
        private TurbineSystem m_Turbines;
        private ForecastSystem m_Forecast;
        private double m_NextRefresh;
        private int m_RequestFrame;
        private int m_ReadFrame;
        private int m_SiteReadFrame;
        private bool m_RefreshRequested;
        private string m_Status;
        private string m_Reason;
        private float m_WindNow;
        private float m_WindFraction;
        private float m_DisplayedWind;
        private double m_WindEfficiency;
        private float m_ShadowLoss;
        private double m_ShadowGain;
        private float m_NoiseFactor;
        private TurbineWind m_LocalWind;
        private float m_FullPowerWind;
        private float m_CutOut;
        private float m_HubHeight;
        private float m_HeightMultiplier;
        private int m_RatedWind;
        private int m_RatedSolar;
        private WindSiteClimate? m_SiteClimate;
        private int m_SiteRatedWind;
        private bool m_SiteClimatePending;
        private WindBalanceMode? m_SiteMode;
        private (Entity Entity, Entity Prefab, float3 Position, WindPoweredData Rating) m_SiteRequest;
        private SolarPanelData? m_Solar;
        private string m_TrackerStatus;
        private double m_WindOutput;
        private double m_TrackerGain;
        private double m_FloorLeak;
        private float m_RunningCost;
        private bool m_StormProtection;
        private int? m_RestartMinute;
        private Entity m_LastLogged;
        private Entity m_LastSelected;
        private Entity m_LastPrefab;
        private Entity m_LastWritten;

        protected override string group => nameof(TurbineInfoSection);
        protected override TurbineInfoSection Readings => this;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Forecast = World.GetOrCreateSystemManaged<ForecastSystem>();
            ClearReadings();
#if TESTCONTROL
            if (this is TurbineScreenProbe)
            {
                m_ScreenSolarForecast = World.CreateSystemManaged<ForecastTurbineScreenProbe>();
                m_ScreenSolarForecast.Enabled = false;
                return;
            }
#endif
            World.GetOrCreateSystemManaged<SelectedInfoUISystem>().AddMiddleSection(this);
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_LastSelected = m_LastPrefab = Entity.Null;
            ClearReadings();
            base.OnGamePreload(purpose, mode);
        }

        internal void Select(Entity entity, Entity prefab)
        {
            if (m_LastSelected == entity && m_LastPrefab == prefab)
                return;
            m_LastSelected = entity;
            m_LastPrefab = prefab;
            m_Turbines.SitePlacement.DropBuiltPanelWork();
            ClearReadings();
        }

        internal bool ShouldRefresh(Entity entity, Entity prefab, bool canDisplay)
        {
            Select(entity, prefab);
            if (!canDisplay || m_Turbines.SaveInProgress)
                return false;

            // Both sections need the same request, even if the first has already refreshed the readings.
            int frame = UnityEngine.Time.frameCount;
            if (m_RequestFrame == frame)
                return m_RefreshRequested || m_ReadFrame == frame;
            m_RequestFrame = frame;
            var mode = Mod.Options?.WindBalance;
            bool modeChanged = m_SiteMode != mode;
            if (modeChanged)
            {
                m_SiteMode = mode;
                m_SiteClimate = null;
                m_SiteClimatePending = mode.HasValue;
                m_NextRefresh = 0;
            }
            if (!m_Turbines.WindReady)
                return m_RefreshRequested = modeChanged;

            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            m_RefreshRequested = m_ReadFrame == frame || now >= m_NextRefresh;
            if (now >= m_NextRefresh)
                m_NextRefresh = now + RefreshSeconds;
            else if (!m_RefreshRequested && m_SiteClimatePending)
            {
                // Continue on UI frames while the simulation is paused as well.
                ReadSiteRating(Mod.Options);
                m_SiteReadFrame = frame;
                m_RefreshRequested = !m_SiteClimatePending;
            }
            return m_RefreshRequested;
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.TurbineInfo);
#endif
            base.OnUpdate();
        }

        internal void ClearReadings()
        {
            m_NextRefresh = 0;
            m_RequestFrame = m_ReadFrame = m_SiteReadFrame = -1;
            m_RefreshRequested = false;
            m_Status = Localization.PanelKey("UnknownStatus");
            m_Reason = null;
            m_WindNow = m_WindFraction = m_DisplayedWind = m_FullPowerWind = m_CutOut = m_HubHeight = float.NaN;
            m_HeightMultiplier = 1f;
            m_RatedWind = m_RatedSolar = 0;
            m_SiteClimate = null;
            m_SiteClimatePending = false;
            m_SiteMode = null;
            m_SiteRequest = default;
            m_Solar = null;
            m_TrackerStatus = string.Empty;
            m_WindOutput = m_WindEfficiency = double.NaN;
            m_TrackerGain = double.NaN;
            m_FloorLeak = 0;
            m_RunningCost = float.NaN;
            m_StormProtection = false;
            m_ShadowLoss = m_NoiseFactor = float.NaN;
            m_ShadowGain = double.NaN;
            m_LocalWind = new TurbineWind(float.NaN, 0f, 0f, 1f);
            m_RestartMinute = null;
            m_CurveSpeeds.Clear();
        }

        internal void RefreshReadings(Entity entity, Entity prefab)
        {
#if TESTCONTROL
            using var timing = new PerfLog.Measure(PerfLog.Detail.RefreshReadings);
#endif
            Select(entity, prefab);
            if (m_Turbines.SaveInProgress || !m_Turbines.WindReady)
                return;
            int frame = UnityEngine.Time.frameCount;
            if (m_ReadFrame == frame)
                return;
            m_ReadFrame = frame;
#if TESTCONTROL
            TestDiary.MarkSystem(TestDiary.DiarySystem.TurbineInfo);
#endif
            ReadTurbine(entity, prefab, m_SiteReadFrame != frame);
        }

        private void ReadTurbine(Entity entity, Entity prefab, bool readSite)
        {
#if TESTCONTROL
            m_ScreenReadFrame = m_Simulation.frameIndex;
#endif
            m_NextRefresh = UnityEngine.Time.realtimeSinceStartupAsDouble + RefreshSeconds;
            var settings = Mod.Options;

            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            EntityManager.CompleteDependencyBeforeRO<ElectricityProducer>();
            EntityManager.CompleteDependencyBeforeRO<Transform>();

            TryGetComponentWithUpgrades(entity, prefab, out WindPoweredData windData);
            TryGetComponentWithUpgrades(entity, prefab, out SolarPoweredData solarData);
            m_RatedWind = math.max(0, windData.m_Production);
            m_RatedSolar = math.max(0, solarData.m_Production);
            m_FullPowerWind = windData.m_MaximumWind > 0f ? windData.m_MaximumWind : float.NaN;
            m_HubHeight = TurbineSystem.ReadHubHeight(EntityManager, prefab);
            m_HeightMultiplier = TurbineSystem.HubHeightMultiplier(m_HubHeight, settings?.HubHeight == true);
            float3 position = EntityManager.HasComponent<Transform>(entity)
                ? EntityManager.GetComponentData<Transform>(entity).m_Position : new float3(float.NaN);
            m_SiteRequest = (entity, prefab, position, windData);
            if (readSite)
                ReadSiteRating(settings);
#if TESTCONTROL
            float ambient = WindSystemExtension.MeasureWind(position, this is TurbineScreenProbe
                ? m_ScreenWind : WindSystemExtension.ReadWindMap(m_Wind));
#else
            float ambient = WindSystemExtension.MeasureWind(position, WindSystemExtension.ReadWindMap(m_Wind));
#endif
            m_LocalWind = m_Turbines.GetLocalWind(entity, ambient);
            m_WindNow = m_LocalWind.StormWind;
            m_DisplayedWind = math.isfinite(m_WindNow) ? DisplayedWindSpeed(m_LocalWind, m_HeightMultiplier) : float.NaN;
            m_WindFraction = TurbineSystem.WindFraction(m_WindNow * (1f + m_LocalWind.Gust), m_FullPowerWind);

            m_StormProtection = settings?.StormControl == true && !FeatureFailures.Disabled(Feature.Storm);
            var storm = m_StormProtection ? m_Turbines.GetStormState(entity) : TurbineSystem.StormState.Running;
            m_CutOut = float.NaN;
            if (m_StormProtection)
            {
                float cutOut = TurbineSystem.CutOutWind(EntityManager.GetComponentData<WindPoweredData>(prefab), settings);
                if (math.isfinite(cutOut) && cutOut > 0f)
                    m_CutOut = cutOut;
            }

            bool inactive = BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
            string disconnection = inactive ? null : m_Turbines.ReadDisconnectionStatus(entity);
            float efficiency = ForecastSystem.ReadEfficiency(EntityManager, entity, inactive, m_Turbines);
            m_NoiseFactor = float.NaN;
            if (m_Turbines.NoiseEnabled(settings) && EntityManager.HasComponent<PollutionEmitModifier>(entity))
            {
                EntityManager.CompleteDependencyBeforeRO<PollutionEmitModifier>();
                m_NoiseFactor = efficiency == 0f ? 0f : m_Turbines.ReadNoiseFactor(entity);
            }
            m_ShadowLoss = float.NaN;
            m_ShadowGain = double.NaN;
            float windFraction = m_LocalWind.Fraction(m_FullPowerWind);
            float freeWindFraction = float.NaN;
            float shadowOutputLoss = float.NaN;
            if (settings?.WindShadow == true && m_Turbines.LocalWindEnabled(settings))
            {
                if (inactive || efficiency == 0f)
                    m_ShadowLoss = 0f;
                else
                {
                    freeWindFraction = m_LocalWind.UnshadedFraction(m_FullPowerWind);
                    float unshaded = freeWindFraction * m_Turbines.GetUnshadedStorm(entity).Factor;
                    float shaded = windFraction * storm.Factor;
                    m_ShadowLoss = TurbineWind.ShadowImpact(unshaded, shaded);
                    shadowOutputLoss = unshaded - shaded;
                    if (unshaded == 0f && shaded > 0f)
                        m_ShadowGain = shaded * (double)m_RatedWind * efficiency / ForecastSystem.UnitsPerMegawatt;
                }
            }
            m_WindOutput = double.NaN;
            double solarOutput = double.NaN;
            m_FloorLeak = 0;
            if (inactive || efficiency == 0f || disconnection != null)
                m_WindOutput = solarOutput = 0;
            else if (EntityManager.HasComponent<ElectricityProducer>(entity))
            {
                var producer = EntityManager.GetComponentData<ElectricityProducer>(entity);
                float sun = m_RatedSolar > 0 ? m_Weather.CurrentSolarFraction() : 0f;
                (m_WindOutput, solarOutput, m_FloorLeak, _) = m_Turbines.ReadCurrentOutput(entity, producer,
                    m_RatedWind, m_RatedSolar, windFraction, efficiency, storm,
                    m_Weather.CurrentClearSun(), sun, disconnected: false, estimatePausedWind: true);
            }
            var upgrades = m_Turbines.ReadSolarUpgrades(entity, prefab);
            m_TrackerStatus = upgrades.Status(settings, m_Turbines.TurbineTrackingEnabled(settings), true, inactive);
            int tracked = m_Turbines.TrackedAssistRating(settings, upgrades);
            m_TrackerGain = tracked <= 0 ? double.NaN
                : inactive ? 0 : m_Turbines.ReadTrackerGain(entity, m_RatedSolar, tracked);
            m_Solar = m_RatedSolar > 0
#if TESTCONTROL
                ? (m_ScreenSolarForecast ?? m_Forecast).ReadSolarPanel(entity, m_RatedSolar, efficiency, solarOutput, tracked, true, null,
#else
                ? m_Forecast.ReadSolarPanel(entity, m_RatedSolar, efficiency, solarOutput, tracked, true, null,
#endif
                    inactive, disconnection) : null;

            m_WindEfficiency = m_RatedWind > 0 ? 100 * m_WindOutput / m_RatedWind : double.NaN;
            (m_Status, m_Reason) = GetStatus(inactive, disconnection != null, storm, efficiency,
                freeWindFraction, shadowOutputLoss);
            m_RestartMinute = !inactive && disconnection == null && efficiency != 0f && storm.Stopped
                ? m_Forecast.GetRestartMinute(entity, m_Simulation.frameIndex) : null;
            m_RunningCost = RunningCostSystem.IsActive(settings)
                ? 100f * (Mod.GetSystem<RunningCostSystem>()?.AppliedFactor(entity) ?? 1f) : float.NaN;
#if TESTCONTROL
            if (!(this is TurbineScreenProbe))
#endif
            {
                BuildCurve();
                LogSelection(entity);
            }
        }

        private void ReadSiteRating(Settings settings)
        {
            if (settings == null || m_RatedWind <= 0)
            {
                m_SiteClimate = null;
                m_SiteClimatePending = false;
                return;
            }

            var site = m_SiteRequest;
            var sites = m_Turbines.SitePlacement;
            long deadline = TurbineSystem.PlacementWind.ClimateDeadline(0.00075);
            sites.PrepareSiteClimate(m_Turbines, settings, deadline);
            var heights = m_Turbines.SiteSpeedMultipliers(site.Entity, site.Prefab, settings.HubHeight);
            bool boost = m_Turbines.PowerBoostEnabled(settings) && !(m_Turbines.MixedOutputFailed && m_RatedSolar > 0);
            var estimate = sites.ReadBuiltSiteClimate(m_Turbines, settings, site.Prefab, site.Entity, site.Position,
                site.Rating, heights, out m_SiteClimatePending, boost, deadline, selected: true);
            if (!m_SiteClimatePending)
            {
                m_SiteClimate = estimate;
                m_SiteRatedWind = m_RatedWind;
            }
        }

        private (string Status, string Reason) GetStatus(bool inactive, bool disconnected, TurbineSystem.StormState storm,
            float efficiency, float freeWindFraction, float shadowOutputLoss)
        {
            if (inactive)
                return (Localization.PanelKey("OffStatus"), Localization.PanelKey("OffReason"));
            if (disconnected || efficiency == 0f)
                return (Localization.PanelKey("StoppedStatus"), Localization.PanelKey("StoppedReason"));
            if (storm.Stopped)
                return (Localization.PanelKey("StormStatus"), Localization.PanelKey("StormReason"));
            if (storm.RestartFrame.HasValue)
                return (Localization.PanelKey("RestartingStatus"), Localization.PanelKey("RestartingReason"));
            if (storm.Factor < 1f)
                return (Localization.PanelKey("ThrottledStatus"), Localization.PanelKey("ThrottledReason"));
            if (efficiency < 1f)
                return (Localization.PanelKey("ReducedStatus"), Localization.PanelKey("ReducedReason"));
            if (!math.isfinite(m_WindFraction) || !math.isfinite(efficiency))
                return (Localization.PanelKey("UnknownStatus"), Localization.PanelKey("UnknownReason"));
            if (m_WindFraction < 1f)
            {
                if (m_WindEfficiency > 80)
                    return (Localization.PanelKey("NearFullStatus"), Localization.PanelKey("BelowFullReason"));
                return TurbinePanelStatus.HasDominantWindShadow(m_ShadowLoss, shadowOutputLoss, freeWindFraction)
                    ? (Localization.PanelKey("WindShadowStatus"), Localization.PanelKey("WindShadowReason"))
                    : (Localization.PanelKey("LightWindStatus"), Localization.PanelKey("BelowFullReason"));
            }
            return (Localization.PanelKey("RunningStatus"), null);
        }

        private void LogSelection(Entity entity)
        {
            if (m_LastLogged == entity || Mod.Options?.DetailedLogging != true)
                return;
            m_LastLogged = entity;
            Mod.Log.Info($"Turbine panel | entity={entity.Index}, status={m_Status}, " +
                $"wind={m_WindNow}, rated wind={m_RatedWind}, rated solar={m_RatedSolar}, output={m_WindOutput}, rows={m_CurveSpeeds.Count}");
        }

        private void BuildCurve()
        {
            m_CurveSpeeds.Clear();
            if (!math.isfinite(m_FullPowerWind))
                return;

            float start = 10f / WindSystemExtension.ToKilometresPerHour(1f);
            bool hasCutOut = math.isfinite(m_CutOut);
            float end = hasCutOut ? m_CutOut : math.max(start, m_FullPowerWind) * 1.25f;
            if (end <= start)
                start = end * 0.1f;
            AddCurveSpeed(start);
            AddCurveSpeed(m_FullPowerWind);
            AddCurveSpeed(end);
            if (hasCutOut)
                AddCurveSpeed(TurbineSystem.ThrottleStart(m_CutOut));

            int interior = CurveRows - m_CurveSpeeds.Count;
            for (int i = 1; i <= interior; i++)
                AddCurveSpeed(math.lerp(start, end, i / (interior + 1f)));
            m_CurveSpeeds.Sort();
        }

        private void AddCurveSpeed(float speed)
        {
            if (!m_CurveSpeeds.Contains(speed))
                m_CurveSpeeds.Add(speed);
        }

        // The game remembers the written shape. Write every property in the same order, with null for missing readings.
        internal void WriteSummary(IJsonWriter writer)
        {
            writer.PropertyName("status");
            writer.Write(m_Status);
            WriteWindNow(writer);
            WriteKnown(writer, "windShadow", m_ShadowLoss * 100f);
            WriteKnown(writer, "windShadowGain", m_ShadowGain);
            WriteKnown(writer, "rated", m_RatedWind / ForecastSystem.UnitsPerMegawatt);
            var rating = m_SiteClimate?.RatingBand;
            writer.PropertyName("siteClimatePending");
            writer.Write(m_SiteClimatePending);
            writer.PropertyName("siteRating");
            writer.Write(rating?.Rating.ToString() ?? string.Empty);
            writer.PropertyName("siteRatingColor");
            writer.Write(rating?.Color ?? string.Empty);
            WriteKnown(writer, "yearlyOutput", SiteYearlyOutput(m_SiteClimate, m_SiteRatedWind));
            WriteKnown(writer, "yearlyShare", m_SiteClimate?.OutputPercent ?? double.NaN);
            WriteKnown(writer, "restartMinute", m_RestartMinute ?? double.NaN);
            WriteSolar(writer);
        }

        public override void OnWriteProperties(IJsonWriter writer)
        {
            if (m_LastWritten != selectedEntity)
            {
                m_LastWritten = selectedEntity;
                if (Mod.Options?.DetailedLogging == true)
                    Mod.Log.Info($"Turbine panel sent to the UI | entity={selectedEntity.Index}, status={m_Status}");
            }
            writer.PropertyName("selection");
            writer.Write($"{selectedEntity.Index}:{selectedEntity.Version}");
            writer.PropertyName("reason");
            writer.Write(m_Reason ?? string.Empty);
            WriteWindNow(writer);
            WriteSpeed(writer, "fullPower", m_FullPowerWind);
            WriteKnown(writer, "hubHeight", m_HubHeight);
            WriteKnown(writer, "noiseNow", m_NoiseFactor * 100f);
            writer.PropertyName("stormProtection");
            writer.Write(m_StormProtection);
            WriteSpeed(writer, "throttleStart", m_StormProtection ? TurbineSystem.ThrottleStart(m_CutOut) : float.NaN);
            WriteSpeed(writer, "cutOut", m_CutOut);
            WriteSpeed(writer, "restartWind", m_StormProtection ? TurbineSystem.RestartWind(m_CutOut) : float.NaN);
            WriteSolar(writer);
            writer.PropertyName("trackerStatus");
            writer.Write(m_TrackerStatus ?? string.Empty);
            WriteKnown(writer, "trackerGain", m_TrackerGain / ForecastSystem.UnitsPerMegawatt);
            WriteKnown(writer, "floorLeak", m_FloorLeak > 0 ? m_FloorLeak / ForecastSystem.UnitsPerMegawatt : double.NaN);

            WriteKnown(writer, "runningCost", m_RunningCost);

            writer.PropertyName("curve");
            writer.ArrayBegin((uint)m_CurveSpeeds.Count);
            foreach (float speed in m_CurveSpeeds)
            {
                float fraction = TurbineWind.FractionAt(speed, m_FullPowerWind, 0f, m_LocalWind.Difference, m_LocalWind.Boost);
                if (math.isfinite(m_CutOut))
                    fraction *= TurbineSystem.StormThrottle(speed, m_CutOut);
                writer.TypeBegin("DynamicWindSolar.TurbineCurveRow");
                WriteSpeed(writer, "wind", speed);
                WriteKnown(writer, "efficiency", fraction * 100f);
                WriteKnown(writer, "output", fraction * m_RatedWind / ForecastSystem.UnitsPerMegawatt);
                writer.TypeEnd();
            }
            writer.ArrayEnd();
        }

        private void WriteWindNow(IJsonWriter writer)
        {
            WriteKnown(writer, "wind", m_DisplayedWind);
            WriteKnown(writer, "windEfficiency", m_WindEfficiency);
            WriteKnown(writer, "output", m_WindOutput / ForecastSystem.UnitsPerMegawatt);
        }

        private static double SiteYearlyOutput(WindSiteClimate? climate, int rated) =>
            climate is WindSiteClimate site ? site.Output * rated / ForecastSystem.UnitsPerMegawatt : double.NaN;

        private void WriteSolar(IJsonWriter writer)
        {
            writer.PropertyName("solar");
            writer.TypeBegin("DynamicWindSolar.SolarPanelData");
            SolarPanelData.WriteProperties(writer, m_Solar);
            writer.TypeEnd();
        }

        internal static float DisplayedWindSpeed(TurbineWind wind, float heightMultiplier) =>
            WindSystemExtension.ToKilometresPerHour(wind.StormWind * (1f + wind.Gust) * heightMultiplier);

        private void WriteSpeed(IJsonWriter writer, string name, float speed) =>
            WriteKnown(writer, name, WindSystemExtension.ToKilometresPerHour(speed * m_HeightMultiplier));

        private static void WriteKnown(IJsonWriter writer, string name, double value)
        {
            writer.PropertyName(name);
            if (math.isfinite(value))
                writer.Write(value);
            else
                writer.WriteNull();
        }
    }
}
