using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class DiagnosticsSystem : GameSystemBase
    {
        private const uint LogInterval = 8192;
        private const int ReportTurbines = 128;
        private const int LogTurbines = 12;

        private WindSystem m_Wind;
        private WindSystemExtension m_Weather;
        private SimulationSystem m_Simulation;
        private TurbineSystem m_Turbines;
        private PlanetarySystem m_Planet;
        private PrefabSystem m_Prefabs;
        private EntityQuery m_Producers;
        private uint? m_LastLog;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Planet = World.GetOrCreateSystemManaged<PlanetarySystem>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Producers = GetEntityQuery(
                ComponentType.ReadOnly<ElectricityProducer>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => WindSystemExtension.UpdateInterval;

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_LastLog = null;
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Diagnostics);
#endif
            if (Mod.Options?.DetailedLogging != true)
            {
                m_LastLog = null;
                return;
            }
            if (FeatureFailures.Disabled(Feature.Diagnostics) || !m_Turbines.WindReady || m_Turbines.SaveInProgress)
                return;

            uint frame = m_Simulation.frameIndex;
            if (m_LastLog.HasValue && frame >= m_LastLog.Value && frame - m_LastLog.Value < LogInterval)
                return;

            m_LastLog = frame;
            try
            {
                ReadProduction(frame, null);
            }
            catch (Exception e)
            {
                if (FeatureFailures.Record(Feature.Diagnostics, e))
                    FeatureFailures.Notify(Feature.Diagnostics);
            }
        }

        internal void WriteReport(TextWriter report)
        {
            if (m_Turbines.WindReady && !m_Turbines.SaveInProgress)
                ReadProduction(m_Simulation.frameIndex, report);
            else
                report.WriteLine("Turbine production is unavailable while wind data is being prepared or a save is in progress.");
        }

        private void ReadProduction(uint frame, TextWriter report)
        {
            double windOutput = 0, solarOutput = 0;
            long maxWind = 0, maxSolar = 0, measuredCapacity = 0;
            int windCount = 0, solarCount = 0;
            float sun = ForecastSystem.ReadCurrentSun(m_Planet);
            float solarFraction = m_Weather.CurrentSolarFraction();
            var details = report == null ? new StringBuilder() : null;
            var turbines = report == null ? null : new[] { new List<string>(), new List<string>(), new List<string>() };
            var map = WindSystemExtension.ReadWindMap(m_Wind);
            m_Producers.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<Transform>();

            var settings = Mod.Options;
            using var producers = m_Producers.ToEntityArray(Allocator.Temp);
            foreach (var entity in producers)
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out WindPoweredData windData);
                UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out SolarPoweredData solarData);
                int windCapacity = math.max(0, windData.m_Production);
                int solarCapacity = math.max(0, solarData.m_Production);
                if (windCapacity == 0 && solarCapacity == 0)
                    continue;

                var producer = EntityManager.GetComponentData<ElectricityProducer>(entity);
                maxWind += windCapacity;
                maxSolar += solarCapacity;
                measuredCapacity += math.max(0, producer.m_Capacity);
                bool inactive = EntityManager.HasComponent<Building>(entity) &&
                    BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
                var storm = m_Turbines.GetStormState(entity);
                float efficiency = ForecastSystem.ReadEfficiency(EntityManager, entity, inactive, m_Turbines);
                float wind = windCapacity > 0 && EntityManager.HasComponent<Transform>(entity)
                    ? WindSystemExtension.MeasureWind(EntityManager.GetComponentData<Transform>(entity).m_Position, map)
                    : float.NaN;
                var local = m_Turbines.GetLocalWind(entity, wind);
                wind = local.StormWind;
                float windFraction = local.Fraction(windData.m_MaximumWind);
                var (estimatedWind, estimatedSolar, _, _) = m_Turbines.ReadCurrentOutput(entity, producer,
                    windCapacity, solarCapacity, windFraction, efficiency, storm, sun, solarFraction);

                windOutput += estimatedWind;
                solarOutput += estimatedSolar;
                if (solarCapacity > 0)
                    solarCount++;
                if (windCapacity > 0)
                {
                    windCount++;
                    if (report != null)
                    {
                        int priority = storm.Stopped ? 0 : storm.Factor < 1f ? 1 : 2;
                        if (turbines[priority].Count < ReportTurbines)
                        {
                            float cutOut = EntityManager.HasComponent<WindPoweredData>(prefab)
                                ? TurbineSystem.CutOutWind(EntityManager.GetComponentData<WindPoweredData>(prefab), settings)
                                : float.NaN;
                            string state = storm.Stopped ? "Stopped" : storm.RestartFrame.HasValue ? "Restarting" :
                                storm.Factor < 1f ? "Throttled" : "Running";
                            string model = BugReport.SafeName(m_Prefabs.GetPrefabName(prefab));
                            turbines[priority].Add(string.Format(report.FormatProvider,
                                "Turbine={0}:{1}, model={2}, rated wind={3:R}, measured wind={4:R}, cut-out={5:R}, " +
                                "storm state={6}, factor={7:R}, restart frame={8}, inactive={9}, " +
                                "estimated wind output={10:R}, estimated solar output={11:R}, gust={12:R}, shadow loss={13:R}, difference={14:R}",
                                entity.Index, entity.Version, model, windData.m_MaximumWind, wind, cutOut,
                                state, storm.Factor, storm.RestartFrame, inactive, estimatedWind, estimatedSolar,
                                local.Gust, local.ShadowLoss(windData.m_MaximumWind), local.Difference));
                        }
                        continue;
                    }
                    if (windCount > LogTurbines)
                        continue;
                    string speeds = math.isfinite(windFraction)
                        ? $"{WindSystemExtension.ToKilometresPerHour(wind):F0}/{WindSystemExtension.ToKilometresPerHour(windData.m_MaximumWind):F0} km/h"
                        : "unknown";
                    details.Append($" [wind={speeds}, wind output={FormatOutput(estimatedWind)}, " +
                        $"solar output={FormatOutput(estimatedSolar)}]");
                }
            }

            if (report != null)
            {
                report.WriteLine("Frame={0}, wind producers={1}, solar producers={2}, sun factor={3:R}",
                    frame, windCount, solarCount, sun);
                report.WriteLine("Rated wind={0}, rated solar={1}, measured capacity={2}, " +
                    "estimated wind output={3:R}, estimated solar output={4:R}",
                    maxWind, maxSolar, measuredCapacity, windOutput, solarOutput);
                report.WriteLine("Power: 0.1 kW per unit. Wind speeds: raw game units.");
                int written = 0;
                foreach (var group in turbines)
                {
                    foreach (string line in group)
                    {
                        if (written == ReportTurbines)
                            break;
                        report.WriteLine(line);
                        written++;
                    }
                }
                if (written < windCount)
                    report.WriteLine("[truncated: {0} turbines omitted]", windCount - written);
                return;
            }

            var (naturalClouds, effectiveClouds) = m_Weather.SolarClouds;
            Mod.Log.Info($"Day={frame / WindSystemExtension.FramesPerDay:F3}, wind multiplier={m_Weather.Strength:F2}, " +
                $"turn={m_Weather.DirectionChange:F0}°, natural cloudiness={naturalClouds:F2}, " +
                $"effective solar cloudiness={effectiveClouds:F2}, front active={m_Weather.FrontActive}, " +
                $"estimated wind output={FormatOutput(windOutput)}/{maxWind}, estimated solar output={FormatOutput(solarOutput)}/{maxSolar}, " +
                $"measured capacity={measuredCapacity}, turbines={windCount}, readings={details}");
        }

        private static string FormatOutput(double output) => math.isfinite(output) ? output.ToString("F0") : "unknown";
    }
}
