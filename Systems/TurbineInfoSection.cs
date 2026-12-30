using System;
using System.Collections.Generic;
using Colossal.UI.Binding;
using Game.Buildings;
using Game.Prefabs;
using Game.Simulation;
using Game.UI.InGame;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineInfoSection : InfoSectionBase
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
        private string m_Status;
        private string m_Reason;
        private float m_WindNow;
        private float m_WindFraction;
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
        private SolarPanelData? m_Solar;
        private string m_TrackerStatus;
        private double m_WindOutput;
        private double m_SolarOutput;
        private double m_TrackerGain;
        private double m_FloorLeak;
        private bool m_StormProtection;
        private int? m_RestartMinute;
        private Entity m_LastLogged;
        private Entity m_LastSelected;
        private Entity m_LastWritten;

        protected override string group => nameof(TurbineInfoSection);
        protected override bool displayForOutsideConnections => true;
        protected override bool displayForUpgrades => true;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Forecast = World.GetOrCreateSystemManaged<ForecastSystem>();
            World.GetOrCreateSystemManaged<SelectedInfoUISystem>().AddMiddleSection(this);
        }

        protected override void OnPreUpdate()
        {
            if (FeatureFailures.Disabled(Feature.TurbinePanel))
                return;
            try
            {
                RefreshSelection();
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        private void RefreshSelection()
        {
            if (m_LastSelected != selectedEntity)
            {
                m_LastSelected = selectedEntity;
                if (Mod.Options?.DetailedLogging == true && selectedEntity != Entity.Null)
                    Mod.Log.Info($"Selected | entity={selectedEntity.Index}, prefab={selectedPrefab.Index}, " +
                        $"building={EntityManager.HasComponent<Building>(selectedEntity)}, " +
                        $"wind={EntityManager.HasComponent<WindPoweredData>(selectedPrefab)}, construction={UnderConstruction}, " +
                        $"destroyed={Destroyed}, outside={OutsideConnection}, upgrade={Upgrade}");
            }
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (now >= m_NextRefresh && IsSelectedTurbine())
            {
                m_NextRefresh = now + RefreshSeconds;
                RequestUpdate();
            }
        }

        private bool IsSelectedTurbine() =>
            EntityManager.HasComponent<Building>(selectedEntity) &&
            EntityManager.HasComponent<WindPoweredData>(selectedPrefab);

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.TurbineInfo);
#endif
            if (FeatureFailures.Disabled(Feature.TurbinePanel))
                return;
            try
            {
                visible = IsSelectedTurbine() && !UnderConstruction && !Destroyed;
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        protected override void Reset()
        {
            visible = false;
            m_Status = "Unknown";
            m_Reason = null;
            m_WindNow = m_WindFraction = m_FullPowerWind = m_CutOut = m_HubHeight = float.NaN;
            m_HeightMultiplier = 1f;
            m_RatedWind = m_RatedSolar = 0;
            m_Solar = null;
            m_TrackerStatus = string.Empty;
            m_WindOutput = m_SolarOutput = double.NaN;
            m_TrackerGain = double.NaN;
            m_FloorLeak = 0;
            m_StormProtection = false;
            m_ShadowLoss = m_NoiseFactor = float.NaN;
            m_ShadowGain = double.NaN;
            m_LocalWind = new TurbineWind(float.NaN, 0f, 0f, 1f);
            m_RestartMinute = null;
            m_CurveSpeeds.Clear();
        }

        protected override void OnProcess()
        {
#if TESTCONTROL
            TestDiary.MarkSystem(TestDiary.DiarySystem.TurbineInfo);
#endif
            if (FeatureFailures.Disabled(Feature.TurbinePanel) || m_Turbines.SaveInProgress || !m_Turbines.WindReady)
                return;
            try
            {
                ReadTurbine();
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        private void DisableSection(Exception exception)
        {
            Reset();
            if (FeatureFailures.Record(Feature.TurbinePanel, exception))
                FeatureFailures.Notify(Feature.TurbinePanel);
        }

        private void ReadTurbine()
        {
            m_NextRefresh = UnityEngine.Time.realtimeSinceStartupAsDouble + RefreshSeconds;
            Entity entity = selectedEntity;
            Entity prefab = selectedPrefab;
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
            if (EntityManager.HasComponent<Transform>(entity))
            {
                var position = EntityManager.GetComponentData<Transform>(entity).m_Position;
                m_WindNow = WindSystemExtension.MeasureWind(position, WindSystemExtension.ReadWindMap(m_Wind));
            }
            m_LocalWind = m_Turbines.GetLocalWind(entity, m_WindNow);
            m_WindNow = m_LocalWind.StormWind;
            m_WindFraction = TurbineSystem.WindFraction(m_WindNow * (1f + m_LocalWind.Gust), m_FullPowerWind);

            m_StormProtection = settings?.StormControl == true && !FeatureFailures.Disabled(Feature.Storm);
            var storm = m_StormProtection ? m_Turbines.GetStormState(entity) : TurbineSystem.StormState.Running;
            if (m_StormProtection)
            {
                float cutOut = TurbineSystem.CutOutWind(EntityManager.GetComponentData<WindPoweredData>(prefab), settings);
                if (math.isfinite(cutOut) && cutOut > 0f)
                    m_CutOut = cutOut;
            }

            bool inactive = BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
            float efficiency = ForecastSystem.ReadEfficiency(EntityManager, entity, inactive, m_Turbines);
            m_NoiseFactor = float.NaN;
            if (m_Turbines.NoiseEnabled(settings) && EntityManager.HasComponent<PollutionEmitModifier>(entity))
            {
                EntityManager.CompleteDependencyBeforeRO<PollutionEmitModifier>();
                m_NoiseFactor = efficiency == 0f ? 0f : m_Turbines.ReadNoiseFactor(entity);
            }
            m_ShadowLoss = float.NaN;
            m_ShadowGain = double.NaN;
            if (settings?.WindShadow == true && m_Turbines.LocalWindEnabled(settings))
            {
                if (inactive || efficiency == 0f)
                    m_ShadowLoss = 0f;
                else
                {
                    float unshaded = m_LocalWind.UnshadedFraction(m_FullPowerWind) * m_Turbines.GetUnshadedStorm(entity).Factor;
                    float shaded = m_LocalWind.Fraction(m_FullPowerWind) * storm.Factor;
                    m_ShadowLoss = TurbineWind.ShadowImpact(unshaded, shaded);
                    if (unshaded == 0f && shaded > 0f)
                        m_ShadowGain = shaded * (double)m_RatedWind * efficiency / ForecastSystem.UnitsPerMegawatt;
                }
            }
            if (inactive || efficiency == 0f)
                m_WindOutput = m_SolarOutput = 0;
            else if (EntityManager.HasComponent<ElectricityProducer>(entity))
            {
                var producer = EntityManager.GetComponentData<ElectricityProducer>(entity);
                float sun = m_RatedSolar > 0 ? m_Weather.CurrentSolarFraction() : 0f;
                (m_WindOutput, m_SolarOutput, m_FloorLeak, _) = m_Turbines.ReadCurrentOutput(entity, producer,
                    m_RatedWind, m_RatedSolar, m_LocalWind.Fraction(m_FullPowerWind), efficiency, storm,
                    m_Weather.CurrentClearSun(), sun);
            }
            var upgrades = m_Turbines.ReadSolarUpgrades(entity, prefab);
            m_TrackerStatus = upgrades.Status(settings, m_Turbines.TurbineTrackingEnabled(settings), true, inactive);
            int tracked = m_Turbines.TrackedAssistRating(settings, upgrades);
            m_TrackerGain = tracked <= 0 ? double.NaN
                : inactive ? 0 : m_Turbines.ReadTrackerGain(entity, m_RatedSolar, tracked);
            m_Solar = m_RatedSolar > 0
                ? m_Forecast.ReadSolarPanel(entity, m_RatedSolar, efficiency, m_SolarOutput, tracked, true, null, inactive) : null;

            (m_Status, m_Reason) = GetStatus(inactive, storm, efficiency);
            if (!inactive && efficiency != 0f && storm.Stopped)
                m_RestartMinute = m_Forecast.GetRestartMinute(entity, m_Simulation.frameIndex);
            BuildCurve();
            LogSelection();
        }

        private (string Status, string Reason) GetStatus(bool inactive, TurbineSystem.StormState storm, float efficiency)
        {
            if (inactive)
                return ("Turned off", "The building is inactive.");
            if (efficiency == 0f)
                return ("Stopped", "The building cannot generate power.");
            if (storm.Stopped)
                return ("Stopped by storm protection", "Waiting for wind to fall below restart speed.");
            if (storm.RestartFrame.HasValue)
                return ("Restarting", "Wind output is ramping back up.");
            if (storm.Factor < 1f)
                return ("Throttled by storm protection", "High wind is limiting wind output.");
            if (efficiency < 1f)
                return ("Reduced efficiency", "Building efficiency is limiting output.");
            if (!math.isfinite(m_WindFraction) || !math.isfinite(efficiency))
                return ("Unknown", "Current readings are unavailable.");
            if (m_WindFraction < 1f)
                return ("Light wind", "Wind is below full-power speed.");
            return ("Running", null);
        }

        private void LogSelection()
        {
            if (m_LastLogged == selectedEntity || Mod.Options?.DetailedLogging != true)
                return;
            m_LastLogged = selectedEntity;
            Mod.Log.Info($"Turbine panel | entity={selectedEntity.Index}, visible={visible}, status={m_Status}, " +
                $"wind={m_WindNow}, rated wind={m_RatedWind}, rated solar={m_RatedSolar}, output={m_WindOutput}, rows={m_CurveSpeeds.Count}");
        }

        private void BuildCurve()
        {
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

        public override void OnWriteProperties(IJsonWriter writer)
        {
            if (m_LastWritten != selectedEntity)
            {
                m_LastWritten = selectedEntity;
                if (Mod.Options?.DetailedLogging == true)
                    Mod.Log.Info($"Turbine panel sent to the UI | entity={selectedEntity.Index}, status={m_Status}");
            }
            // The game's UI remembers the shape of each written type. Every property must therefore be written every time,
            // in the same order, with null for a missing value; a varying set of properties can crash the game.
            writer.PropertyName("status");
            writer.Write(m_Status);
            writer.PropertyName("reason");
            writer.Write(m_Reason ?? string.Empty);
            writer.PropertyName("windUnknown");
            writer.Write(!math.isfinite(m_WindNow));
            WriteKnown(writer, "wind", DisplayedWindSpeed(m_LocalWind, m_HeightMultiplier));
            double efficiency = m_Turbines.LocalWindEnabled(Mod.Options)
                ? (m_RatedWind > 0 ? 100 * m_WindOutput / m_RatedWind : double.NaN)
                : m_WindFraction * 100f;
            WriteKnown(writer, "windEfficiency", efficiency);
            WriteKnown(writer, "windShadow", m_ShadowLoss * 100f);
            WriteKnown(writer, "windShadowGain", m_ShadowGain);
            WriteKnown(writer, "noiseNow", m_Turbines.NoiseEnabled(Mod.Options) ? m_NoiseFactor * 100f : float.NaN);
            WriteKnown(writer, "output", m_WindOutput / ForecastSystem.UnitsPerMegawatt);
            WriteKnown(writer, "rated", m_RatedWind / ForecastSystem.UnitsPerMegawatt);
            WriteSpeed(writer, "fullPower", m_FullPowerWind);
            WriteKnown(writer, "hubHeight", m_HubHeight);
            writer.PropertyName("stormProtection");
            writer.Write(m_StormProtection);
            WriteSpeed(writer, "throttleStart", m_StormProtection ? TurbineSystem.ThrottleStart(m_CutOut) : float.NaN);
            WriteSpeed(writer, "cutOut", m_CutOut);
            WriteSpeed(writer, "restartWind", m_StormProtection ? TurbineSystem.RestartWind(m_CutOut) : float.NaN);
            WriteKnown(writer, "restartMinute", m_RestartMinute ?? double.NaN);
            writer.PropertyName("solar");
            writer.TypeBegin("DynamicWindSolar.SolarPanelData");
            SolarPanelData.WriteProperties(writer, m_Solar);
            writer.TypeEnd();
            writer.PropertyName("trackerStatus");
            writer.Write(m_TrackerStatus ?? string.Empty);
            WriteKnown(writer, "trackerGain", m_TrackerGain / ForecastSystem.UnitsPerMegawatt);
            WriteKnown(writer, "floorLeak", m_FloorLeak > 0 ? m_FloorLeak / ForecastSystem.UnitsPerMegawatt : double.NaN);

            WriteKnown(writer, "runningCost", RunningCostSystem.IsActive(Mod.Options)
                ? 100f * (Mod.GetSystem<RunningCostSystem>()?.AppliedFactor(selectedEntity) ?? 1f) : float.NaN);

            writer.PropertyName("curve");
            writer.ArrayBegin((uint)m_CurveSpeeds.Count);
            foreach (float speed in m_CurveSpeeds)
            {
                float fraction = TurbineWind.FractionAt(speed, m_FullPowerWind, 0f, m_LocalWind.Difference);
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
