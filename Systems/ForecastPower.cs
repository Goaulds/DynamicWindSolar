using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.UI.Binding;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Battery = Game.Buildings.Battery;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private static readonly PrefabID EmergencyStation = new PrefabID(nameof(BuildingPrefab), "EmergencyBatteryStation01");
        private static readonly double BatteryTicksPerMegawattHour =
            new BatteryData { m_Capacity = (int)UnitsPerMegawatt }.capacityTicks;
        private const uint PowerRefreshFrames = ((uint)WindSystemExtension.FramesPerDay + 95) / 96;
        private const double ClosedPowerAssetRefreshSeconds = 5;
        private ElectricityFlowSystem m_PowerFlow;
        private ElectricityStatisticsSystem m_PowerStatistics;
        private ElectricityTradeSystem m_PowerTrade;
        private EntityQuery m_Batteries, m_TradeNodes, m_PowerAssets;
        private uint m_BatteryInterval;
        private double m_BatteryTicksPerDay;
        private double m_Demand, m_OtherPower, m_NormalWind, m_ImportPower, m_AvailableDischargeNow;
        private double m_BatteryCapacity, m_BatteryCharge, m_LiveDischarge, m_LiveUsableCharge;
        private double m_ActiveBatteryCapacity, m_StoredBatteryCharge;
        private double m_GridBatteryMaxPower;
        private int m_BatteryCount, m_SwitchedOffBatteries;
        private double? m_GridBatteryCharging, m_GridBatteryDischarging;
        private double? m_BatteryMinimumPercent;
        private bool? m_BatteryMayDeplete;
        private double m_PowerDay, m_PowerClock, m_PowerSampleEnd;
        private double m_NextPowerAssetCheck;
        private uint? m_GridFrame, m_PowerFrame, m_GridReadySince, m_PowerAssetsChangedFrame;
        private long? m_PowerRun;
        private bool m_ReadPower, m_SampleBatterySun, m_PowerReady, m_HasDiesel;
        private bool m_PowerGridReadable, m_PowerPaused;
        private struct PowerAssetState
        {
            public bool Inactive, ProducerConnected, BatteryConnected;
            public int Observations;
            public bool Pending => Observations < 3;
        }

        private Dictionary<Entity, PowerAssetState> m_PowerAssetStates = new Dictionary<Entity, PowerAssetState>();
        private Dictionary<Entity, PowerAssetState> m_PreviousPowerAssetStates = new Dictionary<Entity, PowerAssetState>();
        private readonly List<StoredPower> m_Storage = new List<StoredPower>();
        private readonly List<Entity> m_OtherProducers = new List<Entity>();
        private readonly Dictionary<Entity, bool> m_ChargeRoutes = new Dictionary<Entity, bool>();
        private readonly Dictionary<Entity, bool> m_DischargeRoutes = new Dictionary<Entity, bool>();
        private readonly Queue<Entity> m_RouteQueue = new Queue<Entity>();
        private readonly HashSet<Entity> m_RouteVisited = new HashSet<Entity>();
        private readonly List<(double Day, PowerSample Sample)> m_PowerSamples = new List<(double, PowerSample)>();
        private readonly Dictionary<Entity, float[]> m_WindBatterySamples = new Dictionary<Entity, float[]>();
        private readonly List<float[]> m_WindBatterySampleBuffers = new List<float[]>();
        private readonly List<(double Day, double Charge)> m_BatteryCurve = new List<(double, double)>();
        private readonly List<(double Day, double Charge)> m_ActiveBatteryCurve = new List<(double, double)>();
        private double m_UnmodelledBatteryCharge;
        private ValueBinding<string> m_PowerForecast;
        private ValueBinding<bool> m_SmartWarningsEnabled, m_SmartBadge;
        private bool m_HasWeatherPowerAssets;
#if TESTCONTROL
        private string m_ScreenSmartText;
#endif

        private void BindPowerForecast()
        {
            m_PowerFlow = World.GetOrCreateSystemManaged<ElectricityFlowSystem>();
            m_PowerStatistics = World.GetOrCreateSystemManaged<ElectricityStatisticsSystem>();
            m_PowerTrade = World.GetOrCreateSystemManaged<ElectricityTradeSystem>();
            int interval = World.GetOrCreateSystemManaged<BatteryAISystem>().GetUpdateInterval(Game.SystemUpdatePhase.GameSimulation);
            m_BatteryInterval = (uint)Math.Max(1, interval);
            m_BatteryTicksPerDay = WindSystemExtension.FramesPerDay / (double)m_BatteryInterval;
            m_Batteries = GetEntityQuery(ComponentType.ReadOnly<Battery>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Game.Buildings.ServiceUpgrade>(), ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Destroyed>(), ComponentType.Exclude<Temp>());
            m_PowerAssets = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>() },
                Any = new[] { ComponentType.ReadOnly<Battery>(), ComponentType.ReadOnly<ElectricityProducer>() },
                None = new[] { ComponentType.ReadOnly<Game.Buildings.ServiceUpgrade>(), ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>() }
            });
            m_TradeNodes = GetEntityQuery(ComponentType.ReadOnly<TradeNode>(), ComponentType.ReadOnly<ConnectedFlowEdge>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
#if TESTCONTROL
            if (this is ForecastScreenProbe || this is ForecastTurbineScreenProbe)
            {
                m_PowerForecast = new ValueBinding<string>(Group, "powerForecast", "{}");
                m_SmartWarningsEnabled = new ValueBinding<bool>(Group, "smartWarnings", false);
                m_SmartBadge = new ValueBinding<bool>(Group, "smartBadge", false);
                return;
            }
#endif
            AddBinding(m_PowerForecast = new ValueBinding<string>(Group, "powerForecast", "{}"));
            AddBinding(m_SmartWarningsEnabled = new ValueBinding<bool>(Group, "smartWarnings", Mod.Options?.SmartWarnings ?? true));
            AddBinding(m_SmartBadge = new ValueBinding<bool>(Group, "smartBadge", false));
            AddBinding(new TriggerBinding(Group, "toggleSmartWarnings", () =>
            {
                var settings = Mod.Options;
                if (!m_Loaded || settings == null)
                    return;
                settings.SmartWarnings = !settings.SmartWarnings;
                settings.ApplyAndSave();
            }));
        }

        private void ApplySmartWarningSetting(Settings settings)
        {
            m_PowerFrame = null;
            m_SmartWarningsEnabled.Update(settings.SmartWarnings);
            if (!settings.SmartWarnings)
                ClearSmartWarnings();
        }

        private void ResetPowerForecast()
        {
            ResetWastedPower();
            m_GridFrame = m_PowerFrame = m_GridReadySince = null;
            m_PowerReady = m_PowerGridReadable = false;
            m_PowerAssetsChangedFrame = null;
            m_NextPowerAssetCheck = 0;
            m_HasWeatherPowerAssets = false;
            m_CapacityWait = default;
            m_PreviousPowerAssetStates.Clear();
            m_PowerRun = null;
            m_PowerSamples.Clear();
            m_WindBatterySamples.Clear();
            m_WindBatterySampleBuffers.Clear();
            m_BatteryCurve.Clear();
            m_ActiveBatteryCurve.Clear();
            m_BatteryMinimumPercent = null;
            m_BatteryMayDeplete = null;
            m_TradeScale = 10;
            m_PowerForecast.Update("{}");
            ClearSmartWarnings();
#if TESTCONTROL
            m_BatterySummary = null;
            m_BatteryChecks.Clear();
            m_LoggedBatteryRun = null;
            ResetDiaryPower();
#endif
        }

        private bool PowerAssetsChanged(double now, uint frame)
        {
            if (now < m_NextPowerAssetCheck
#if TESTCONTROL
                && !TestPowerCheckDue(frame)
#endif
                )
                return false;
            m_NextPowerAssetCheck = now + (m_PanelOpen.value ? OpenRefreshSeconds : ClosedPowerAssetRefreshSeconds);
            m_PowerAssetStates.Clear();
            bool changed = false;
            bool hadWeatherPowerAssets = m_HasWeatherPowerAssets;
            m_HasWeatherPowerAssets = false;
            if (!m_PowerAssets.IsEmptyIgnoreFilter)
            {
                EntityManager.CompleteDependencyBeforeRO<Building>();
                using var assets = m_PowerAssets.ToEntityArray(Allocator.Temp);
                bool upgradesReady = false;
                foreach (Entity entity in assets)
                {
                    bool inactive = PowerBuildingInactive(entity);
                    changed |= RecordPowerAsset(entity, inactive, upgrade: false);
                    if (EntityManager.HasBuffer<InstalledUpgrade>(entity))
                    {
                        if (!upgradesReady)
                        {
                            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
                            upgradesReady = true;
                        }
                        foreach (var upgrade in EntityManager.GetBuffer<InstalledUpgrade>(entity, true))
                            changed |= RecordPowerAsset(upgrade.m_Upgrade, BuildingUtils.CheckOption(upgrade, BuildingOption.Inactive),
                                upgrade: true);
                    }
                }
            }
            if (hadWeatherPowerAssets && !m_HasWeatherPowerAssets)
            {
                ClearSmartWarnings();
                m_ShortageNotice = m_BatteryNotice = default;
                m_Notices.RemoveAll(notice => notice.Kind != NoticeKind.Failure);
                if (m_ActiveNotice is { Kind: not NoticeKind.Failure })
                    ClearActiveNotice();
            }
            changed |= hadWeatherPowerAssets != m_HasWeatherPowerAssets;
            changed |= m_PowerAssetStates.Count != m_PreviousPowerAssetStates.Count;
#if TESTCONTROL
            if (changed)
                NoteDiaryPowerChange();
            m_DiaryHasAssets = true;
#endif
            (m_PreviousPowerAssetStates, m_PowerAssetStates) = (m_PowerAssetStates, m_PreviousPowerAssetStates);
            // Read again after the battery and grid jobs have caught up with a switch.
            bool settled = m_PowerAssetsChangedFrame is uint previous && frame - previous >= 2 * m_BatteryInterval;
            if (changed)
            {
                m_PowerAssetsChangedFrame = frame;
            }
            else if (settled)
                m_PowerAssetsChangedFrame = null;
            if (changed || settled)
                m_GridFrame = null;
            return changed || settled;
        }

        private bool RecordPowerAsset(Entity entity, bool inactive, bool upgrade)
        {
            if (!m_HasWeatherPowerAssets && EntityManager.HasComponent<PrefabRef>(entity))
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                m_HasWeatherPowerAssets = EntityManager.HasComponent<Battery>(entity) ||
                    EntityManager.HasComponent<BatteryData>(prefab) ||
                    EntityManager.HasComponent<WindPoweredData>(prefab) ||
                    EntityManager.HasComponent<SolarPoweredData>(prefab);
            }
            bool known = m_PreviousPowerAssetStates.TryGetValue(entity, out var previous);
            // Give newly built assets two observations for the grid jobs to establish their links.
            // Once established, a link change takes effect on the very next observation.
            var state = new PowerAssetState
            {
                Inactive = inactive,
                Observations = upgrade ? 3 : math.min(3, previous.Observations + 1)
            };
            if (!state.Pending && !inactive && !upgrade)
            {
                state.ProducerConnected = EntityManager.HasComponent<ElectricityProducer>(entity) &&
                    m_TurbineSystem.ReadDisconnectionStatus(entity) == null;
                state.BatteryConnected = EntityManager.HasComponent<Battery>(entity) &&
                    m_TurbineSystem.ReadDisconnectionStatus(entity, battery: true) == null;
            }
            m_PowerAssetStates[entity] = state;
            return !known || state.Inactive != previous.Inactive || state.Pending != previous.Pending ||
                state.ProducerConnected != previous.ProducerConnected || state.BatteryConnected != previous.BatteryConnected;
        }

        private bool PowerBuildingInactive(Entity entity) => EntityManager.HasComponent<Building>(entity) &&
            BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);

        private void PreparePowerSamples(Settings settings, bool open)
        {
#if TESTCONTROL
            m_ReadPower = true;
#else
            m_ReadPower = open || settings.SmartWarnings;
#endif
            m_NormalWind = 0;
            m_PowerSamples.Clear();
            m_WindBatterySamples.Clear();
            m_OtherProducers.Clear();
            m_SampleBatterySun = m_ReadPower && !m_Batteries.IsEmptyIgnoreFilter;
            m_PowerSampleEnd = !m_ReadPower ? 0 : m_SampleBatterySun
                ? m_Day + (2 - m_Clock) : m_Day + 1 + ForecastRun.Interval;
            EntityManager.CompleteDependencyBeforeRO<ElectricityBuildingConnection>();
            EntityManager.CompleteDependencyBeforeRO<ElectricityFlowEdge>();
            EntityManager.CompleteDependencyBeforeRO<ConnectedFlowEdge>();
        }

        private float[] CollectWindBatterySamples(Entity entity)
        {
            int index = m_WindBatterySamples.Count;
            if (index == m_WindBatterySampleBuffers.Count)
                m_WindBatterySampleBuffers.Add(new float[MaxScanSamples]);
            var samples = m_WindBatterySampleBuffers[index];
            m_WindBatterySamples.Add(entity, samples);
            return samples;
        }

#if TESTCONTROL
        private void RefreshPowerForecast(Settings settings, bool open, uint frame, double day, double clock, bool force)
        {
            foreach (int _ in RefreshPowerSteps(settings, open, frame, day, clock, force, sliced: false)) { }
        }

        private IEnumerable<int> RefreshPowerSteps(Settings settings, bool open, uint frame, double day, double clock,
            bool force, bool sliced)
#else
        private void RefreshPowerForecast(Settings settings, bool open, uint frame, double day, double clock, bool force)
#endif
        {
#if TESTCONTROL
            bool gridReadable = m_ProbeHour?.GridReadable ?? m_PowerFlow.ready;
            bool paused = m_ProbeHour?.Stamp.paused ?? (m_Simulation.selectedSpeed == 0f);
#else
            bool gridReadable = m_PowerFlow.ready;
            bool paused = m_Simulation.selectedSpeed == 0f;
#endif
            if (!gridReadable)
            {
                m_GridReadySince = null;
                m_GridFrame = null;
            }
            else
                m_GridReadySince ??= frame;
            if (!m_ReadPower || m_PowerSamples.Count == 0)
#if TESTCONTROL
                yield break;
#else
                return;
#endif

            // The electricity panel uses wanted consumption from city consumers. Storage and trade have separate totals.
#if TESTCONTROL
            double demand = m_ProbeHour?.Demand ?? math.max(0, m_PowerStatistics.consumption);
#else
            double demand = math.max(0, m_PowerStatistics.consumption);
#endif
            bool ready = m_GridReadySince.HasValue && frame - m_GridReadySince.Value >= PowerRefreshFrames;
            if (!force && gridReadable == m_PowerGridReadable && paused == m_PowerPaused &&
                ready == m_PowerReady && m_PowerFrame is uint previous &&
                frame - previous < PowerRefreshFrames &&
                (frame == previous || math.abs(demand - m_Demand) <= math.max(1, m_Demand * 0.10))
#if TESTCONTROL
                && !m_BatteryChecks.Exists(check => day >= check.Day)
#endif
                )
#if TESTCONTROL
                yield break;
#else
                return;
#endif

            m_PowerDay = day;
            m_PowerClock = clock;
            m_PowerFrame = frame;
            m_PowerRun = m_Run.Index;
            m_PowerReady = ready;
            m_PowerGridReadable = gridReadable;
            m_PowerPaused = paused;
            m_Demand = demand;
            ReadDemandTemperature();
#if TESTCONTROL
            foreach (int step in ReadPowerGridSteps(frame, settings.SolarBatteriesAtNight, open, sliced))
                yield return step;
            if (sliced)
                yield return 0;
#else
            ReadPowerGrid(frame, settings.SolarBatteriesAtNight, open);
#endif
            m_AvailableDischargeNow = DischargeLimit(
                m_PowerSamples[0].Sample.Sun == 0f && !settings.SolarBatteriesAtNight, out _, out _, out _);
#if TESTCONTROL
            if (!(this is ForecastScreenProbe))
                ReadWastedPower(frame, open, force);
#else
            if (open)
                ReadWastedPower(frame, open, force);
#endif
#if TESTCONTROL
            foreach (int step in FinishPowerForecastSteps(settings, sliced))
                yield return step;
#else
            FinishPowerForecast(settings);
#endif
            PublishPowerForecast(open);
        }

#if TESTCONTROL
        private IEnumerable<int> ReadPowerGridSteps(uint frame, bool solarBatteriesAtNight, bool open, bool sliced)
#else
        private void ReadPowerGrid(uint frame, bool solarBatteriesAtNight, bool open)
#endif
        {
            m_BatteryCapacity = m_BatteryCharge = m_LiveDischarge = m_LiveUsableCharge = m_OtherPower = 0;
            m_ActiveBatteryCapacity = m_StoredBatteryCharge = m_GridBatteryMaxPower = 0;
            m_BatteryCount = m_SwitchedOffBatteries = 0;
            // Live meters and battery flow use the latest solved grid, even while the forecast warms up.
            bool readBatteryFlow = m_PowerGridReadable && open;
            m_GridBatteryCharging = m_GridBatteryDischarging = readBatteryFlow ? 0 : (double?)null;
            m_HasDiesel = false;
            m_Storage.Clear();
#if TESTCONTROL
            m_TestForecastBatteries.Clear();
            if (sliced)
                while (!m_ProbeHour.PlantReads.GetDependency().IsCompleted)
                    yield return -1;
#endif
            PrepareGridReads();
#if TESTCONTROL
            int gridReadFrame = UnityEngine.Time.frameCount;
#endif
#if TESTCONTROL
            if (m_ProbeHour is { } hour)
                m_ImportPower = m_PowerReady ? hour.ImportCapacity : 0;
            else
#endif
            if (!m_GridFrame.HasValue || frame - m_GridFrame.Value >= ClosedRefreshFrames)
            {
                m_ChargeRoutes.Clear();
                m_DischargeRoutes.Clear();
                m_ImportPower = m_PowerReady ? ReadImportCapacity() : 0;
                if (m_PowerReady)
                    m_GridFrame = frame;
            }

            foreach (Entity entity in m_OtherProducers)
            {
#if TESTCONTROL
                if (sliced)
                {
                    yield return 0;
                    if (UnityEngine.Time.frameCount != gridReadFrame)
                    {
                        while (!m_ProbeHour.PlantReads.GetDependency().IsCompleted)
                            yield return -1;
                        gridReadFrame = UnityEngine.Time.frameCount;
                        PrepareGridReads();
                    }
                    if (!EntityManager.Exists(entity))
                        continue;
                }
#endif
                if (!PowerBuildingInactive(entity) && TryReadProducerEdge(entity, out var edge))
                    m_OtherPower += math.max(0, edge.m_Capacity);
            }
            Entity emergencyPrefab = m_Prefabs.TryGetPrefab(EmergencyStation, out var station) &&
                m_Prefabs.TryGetEntity(station, out var stationEntity) ? stationEntity : Entity.Null;
#if TESTCONTROL
            using var liveBatteries = sliced ? default : m_Batteries.ToEntityArray(Allocator.Temp);
            var batteries = sliced ? m_ProbeHour.Batteries.AsArray() : liveBatteries;
#else
            using var batteries = m_Batteries.ToEntityArray(Allocator.Temp);
#endif
            var efficiencies = GetBufferLookup<Efficiency>(true);
            for (int i = 0; i < batteries.Length; i++)
            {
                var entity = batteries[i];
#if TESTCONTROL
                if (sliced)
                {
                    yield return 0;
                    if (UnityEngine.Time.frameCount != gridReadFrame)
                    {
                        while (!m_ProbeHour.PlantReads.GetDependency().IsCompleted)
                            yield return -1;
                        gridReadFrame = UnityEngine.Time.frameCount;
                        PrepareGridReads();
                        efficiencies = GetBufferLookup<Efficiency>(true);
                    }
                    if (!EntityManager.HasComponent<Battery>(entity) || !EntityManager.HasComponent<PrefabRef>(entity))
                        continue;
                }
#endif
                ReadBattery(entity, emergencyPrefab, solarBatteriesAtNight, readBatteryFlow, ref efficiencies
#if TESTCONTROL
                    , sliced ? m_ProbeHour.BatteryValues[i] : (Battery?)null
#endif
                    );
            }
        }

        private void PrepareGridReads()
        {
            EntityManager.CompleteDependencyBeforeRO<ElectricityBuildingConnection>();
            EntityManager.CompleteDependencyBeforeRO<ElectricityFlowEdge>();
            EntityManager.CompleteDependencyBeforeRO<ConnectedFlowEdge>();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Battery>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<BatteryData>();
            EntityManager.CompleteDependencyBeforeRO<EmergencyGeneratorData>();
            EntityManager.CompleteDependencyBeforeRO<Game.Buildings.EmergencyGenerator>();
            EntityManager.CompleteDependencyBeforeRO<Game.Buildings.ResourceConsumer>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
        }

        private void ReadBattery(Entity entity, Entity emergencyPrefab, bool solarBatteriesAtNight, bool readBatteryFlow,
            ref BufferLookup<Efficiency> efficiencies
#if TESTCONTROL
            , Battery? capturedBattery
#endif
            )
        {
#if TESTCONTROL
            var observedAssets = m_ProbeHour?.Assets ?? m_PreviousPowerAssetStates;
            bool observed = observedAssets.TryGetValue(entity, out var state);
#else
            bool observed = m_PreviousPowerAssetStates.TryGetValue(entity, out var state);
#endif
            bool inactive = observed ? state.Inactive : PowerBuildingInactive(entity);
            // On load an existing battery can already have a physical link on the first observation.
            if (!inactive && (observed && !state.Pending
                ? !state.BatteryConnected
                : m_TurbineSystem.ReadDisconnectionStatus(entity, battery: true) != null))
                return;

            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            bool emergency = prefab == emergencyPrefab && emergencyPrefab != Entity.Null;
            var battery =
#if TESTCONTROL
                capturedBattery ??
#endif
                EntityManager.GetComponentData<Battery>(entity);
            UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out BatteryData data);
            if (!emergency)
                CountBatteries(entity, prefab, inactive);
            if (inactive || data.capacityTicks <= 0)
                return;

            var cell = new StoredPower
            {
                Capacity = data.capacityTicks,
                Charge = math.clamp(battery.m_StoredEnergy, 0, data.capacityTicks),
                Emergency = emergency
            };
            if (!emergency)
            {
                m_ActiveBatteryCapacity += cell.Capacity;
                m_StoredBatteryCharge += cell.Charge;
                if (readBatteryFlow)
                {
                    // Same reading as the game's own battery panel.
                    m_GridBatteryCharging += math.max(0, battery.m_LastFlow);
                    m_GridBatteryDischarging += math.max(0, -(double)battery.m_LastFlow);
                    m_GridBatteryMaxPower += math.max(0, data.m_PowerOutput);
                }
            }
            if (data.m_PowerOutput <= 0)
                return;
            if (!EntityManager.HasComponent<ElectricityBuildingConnection>(entity))
                return;
            var connection = EntityManager.GetComponentData<ElectricityBuildingConnection>(entity);
            bool hasCharge = TryReadPowerEdge(connection.m_ChargeEdge, out var charge);
            bool hasDischarge = TryReadPowerEdge(connection.m_DischargeEdge, out var discharge);
            float efficiency = ReadEfficiency(EntityManager, entity, false, m_TurbineSystem);
            if (!math.isfinite(efficiency) || efficiency <= 0)
                return;

            bool wind = UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out WindPoweredData w) && w.m_Production > 0;
            cell.Solar = !wind && UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out SolarPoweredData s) && s.m_Production > 0;
            bool weatherBlocked = (wind || cell.Solar) && efficiencies.HasBuffer(entity) &&
                m_TurbineSystem.WeatherBlocksBattery(entity, efficiencies[entity], wind);
            bool fixedNight = cell.Solar && m_FixedDaylight && m_CurrentSun == 0f;
            if (!fixedNight && hasCharge && HasBatteryRoute(charge.m_Start, charging: true))
            {
                cell.ChargeLimit = math.round(data.m_PowerOutput * (double)efficiency);
                float[] windSamples = null;
                if (!emergency && wind)
                    m_WindBatterySamples.TryGetValue(entity, out windSamples);
                bool readEdgeLimit = !weatherBlocked && cell.Capacity - cell.Charge > charge.m_Capacity;
                double liveLimit = windSamples != null || readEdgeLimit
                    ? math.round(data.m_PowerOutput * (double)BuildingUtils.GetEfficiency(entity, ref efficiencies)) : double.NaN;
                // A temporary weather or room limit does not cap later charging.
                if (readEdgeLimit && liveLimit > charge.m_Capacity && liveLimit > 0)
                {
                    cell.ChargeLimit *= math.max(0, charge.m_Capacity) / liveLimit;
                    liveLimit = math.max(0, charge.m_Capacity);
                }
                if (windSamples != null && math.isfinite(liveLimit) && cell.ChargeLimit > 0)
                    cell.WindCharging = new WindChargeForecast(windSamples, liveLimit, cell.ChargeLimit);
            }
            if ((!fixedNight || solarBatteriesAtNight) && hasDischarge &&
                HasBatteryRoute(discharge.m_End, charging: false))
            {
                cell.DischargeLimit = data.m_PowerOutput;
                if (!weatherBlocked && cell.Charge > discharge.m_Capacity)
                    cell.DischargeLimit = math.min(cell.DischargeLimit, math.max(0, discharge.m_Capacity));
            }
            if (cell.ChargeLimit <= 0 && cell.DischargeLimit <= 0)
                return;
            // Both types exchange power with the grid. The charge readout tracks regular batteries.
            bool usableNow = cell.DischargeLimit > 0 && discharge.m_Capacity > 0;
            if (!emergency)
            {
#if TESTCONTROL
                m_TestForecastBatteries.Add((entity, cell.Capacity));
#endif
                m_BatteryCapacity += cell.Capacity;
                m_BatteryCharge += cell.Charge;
                if (usableNow)
                {
                    m_LiveDischarge -= battery.m_LastFlow;
                    m_LiveUsableCharge += cell.Charge;
                }
            }
            if (emergency)
                ReadBatteryDiesel(entity, efficiency, ref cell);
            m_Storage.Add(cell);
        }

        private void CountBatteries(Entity entity, Entity prefab, bool inactive)
        {
            CountBattery(prefab, inactive);
            if (!EntityManager.HasBuffer<InstalledUpgrade>(entity))
                return;
            foreach (var upgrade in EntityManager.GetBuffer<InstalledUpgrade>(entity, true))
            {
                if (EntityManager.HasComponent<PrefabRef>(upgrade.m_Upgrade))
                    CountBattery(EntityManager.GetComponentData<PrefabRef>(upgrade.m_Upgrade).m_Prefab,
                        inactive || BuildingUtils.CheckOption(upgrade, BuildingOption.Inactive));
            }
        }

        private void CountBattery(Entity prefab, bool inactive)
        {
            if (!EntityManager.HasComponent<BatteryData>(prefab) ||
                EntityManager.GetComponentData<BatteryData>(prefab).capacityTicks <= 0)
                return;
            m_BatteryCount++;
            if (inactive)
                m_SwitchedOffBatteries++;
        }

        private void ReadBatteryDiesel(Entity entity, float efficiency, ref StoredPower cell)
        {
            if (!EntityManager.HasComponent<Game.Buildings.EmergencyGenerator>(entity) ||
                !EntityManager.HasBuffer<InstalledUpgrade>(entity))
                return;
            cell.DieselRunning = EntityManager.GetComponentData<Game.Buildings.EmergencyGenerator>(entity).m_Production > 0;
            foreach (var upgrade in EntityManager.GetBuffer<InstalledUpgrade>(entity, true))
            {
                if (BuildingUtils.CheckOption(upgrade, BuildingOption.Inactive) ||
                    !EntityManager.HasComponent<PrefabRef>(upgrade.m_Upgrade))
                    continue;
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(upgrade.m_Upgrade).m_Prefab;
                if (!EntityManager.HasComponent<EmergencyGeneratorData>(prefab))
                    continue;
                var diesel = EntityManager.GetComponentData<EmergencyGeneratorData>(prefab);
                cell.DieselStart = math.max(cell.DieselStart, diesel.m_ActivationThreshold.min);
                cell.DieselStop = math.max(cell.DieselStop, diesel.m_ActivationThreshold.max);
                if (!EntityManager.HasComponent<Game.Buildings.ResourceConsumer>(upgrade.m_Upgrade) ||
                    EntityManager.GetComponentData<Game.Buildings.ResourceConsumer>(upgrade.m_Upgrade).m_ResourceAvailability > 0)
                    cell.DieselOutput += math.ceil(efficiency * diesel.m_ElectricityProduction);
            }
            m_HasDiesel |= cell.DieselOutput > 0;
        }

        private bool TryReadPowerEdge(Entity entity, out ElectricityFlowEdge edge)
        {
            edge = default;
            if (entity == Entity.Null || !EntityManager.HasComponent<ElectricityFlowEdge>(entity) ||
                EntityManager.HasComponent<Deleted>(entity))
                return false;
            edge = EntityManager.GetComponentData<ElectricityFlowEdge>(entity);
            return true;
        }

        private bool HasPowerLink(Entity node)
        {
            if (!EntityManager.HasBuffer<ConnectedFlowEdge>(node))
                return false;
            foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(node, true))
                if (TryReadPowerEdge(link.m_Edge, out var edge) && edge.m_Capacity > 0 && !edge.isDisconnected &&
                    edge.m_Start != m_PowerFlow.sourceNode && edge.m_End != m_PowerFlow.sinkNode)
                    return true;
            return false;
        }

        private bool TryReadProducerEdge(Entity entity, out ElectricityFlowEdge edge)
        {
            edge = default;
            return EntityManager.HasComponent<ElectricityBuildingConnection>(entity) &&
                TryReadPowerEdge(EntityManager.GetComponentData<ElectricityBuildingConnection>(entity).m_ProducerEdge, out edge);
        }

        private static Entity FollowPowerEdge(ElectricityFlowEdge edge, Entity node, bool reverse)
        {
            if (edge.m_Start == node && (edge.direction & (reverse ? FlowDirection.Backward : FlowDirection.Forward)) != 0)
                return edge.m_End;
            if (edge.m_End == node && (edge.direction & (reverse ? FlowDirection.Forward : FlowDirection.Backward)) != 0)
                return edge.m_Start;
            return Entity.Null;
        }

        private bool HasBatteryRoute(Entity start, bool charging)
        {
#if TESTCONTROL
            if (m_ProbeHour is { } hour)
                return (charging ? hour.ChargeRoutes : hour.DischargeRoutes).TryGetValue(start, out bool observed) && observed;
#endif
            var routes = charging ? m_ChargeRoutes : m_DischargeRoutes;
            if (routes.TryGetValue(start, out bool connected))
                return connected;

            Entity source = m_PowerFlow.sourceNode, sink = m_PowerFlow.sinkNode;
            m_RouteQueue.Clear();
            m_RouteVisited.Clear();
            m_RouteQueue.Enqueue(start);
            m_RouteVisited.Add(start);
            while (m_RouteQueue.Count > 0 && !connected)
            {
                Entity node = m_RouteQueue.Dequeue();
                if (!EntityManager.HasBuffer<ConnectedFlowEdge>(node) || EntityManager.HasComponent<TradeNode>(node))
                    continue;
                // The solver only enables the battery's own grid link during its battery pass.
                bool batteryLink = node == start && (charging
                    ? EntityManager.HasComponent<BatteryChargeNode>(node)
                    : EntityManager.HasComponent<BatteryDischargeNode>(node));
                foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(node, true))
                {
                    if (!TryReadPowerEdge(link.m_Edge, out var edge))
                        continue;
                    if (charging && edge.m_Start == source && edge.m_End == node &&
                        (!edge.isDisconnected || edge.m_Capacity == 0) &&
                        !EntityManager.HasComponent<BatteryDischargeNode>(node))
                    {
                        // Solar and wind producer edges can have zero capacity right now.
                        connected = true;
                        break;
                    }
                    if (!charging && edge.m_Start == node && edge.m_End == sink && edge.m_Capacity > 0 &&
                        !EntityManager.HasComponent<BatteryChargeNode>(node))
                    {
                        connected = true;
                        break;
                    }
                    if (edge.m_Capacity <= 0)
                        continue;
                    Entity next = batteryLink
                        ? (charging && edge.m_End == node ? edge.m_Start :
                            !charging && edge.m_Start == node ? edge.m_End : Entity.Null)
                        : FollowPowerEdge(edge, node, reverse: charging);
                    if (next != Entity.Null && next != source && next != sink && m_RouteVisited.Add(next))
                        m_RouteQueue.Enqueue(next);
                }
            }
            routes[start] = connected;
            return connected;
        }

        private double ReadImportCapacity()
        {
            double total = 0;
            using var nodes = m_TradeNodes.ToEntityArray(Allocator.Temp);
            if (nodes.Length == 0)
                return total;

            var paths = new SortedSet<(int Power, int Index, int Version)>();
            var visited = new HashSet<Entity>();
            var residual = new Dictionary<Entity, int>();
            var previous = new Dictionary<Entity, (int Power, Entity Node, Entity Edge)>();
            Entity source = m_PowerFlow.sourceNode, sink = m_PowerFlow.sinkNode;
            foreach (Entity outside in nodes)
            {
                paths.Clear();
                visited.Clear();
                previous.Clear();
                paths.Add((int.MaxValue, outside.Index, outside.Version));
                // Reserve the widest remaining physical path per border node.
                while (paths.Count != 0)
                {
                    var path = paths.Max;
                    paths.Remove(path);
                    var node = new Entity { Index = path.Index, Version = path.Version };
                    if (!visited.Add(node) || !EntityManager.HasBuffer<ConnectedFlowEdge>(node))
                        continue;
                    bool cityLoad = false;
                    foreach (var connection in EntityManager.GetBuffer<ConnectedFlowEdge>(node, true))
                    {
                        if (!TryReadPowerEdge(connection.m_Edge, out var edge) || edge.m_Capacity <= 0)
                            continue;
                        if (edge.m_End == sink && edge.m_Start == node)
                        {
                            cityLoad |= !EntityManager.HasComponent<TradeNode>(node) &&
                                !EntityManager.HasComponent<BatteryChargeNode>(node);
                            continue;
                        }
                        Entity next = FollowPowerEdge(edge, node, reverse: false);
                        if (next == Entity.Null || next == source || next == sink || visited.Contains(next))
                            continue;
                        int capacity = residual.TryGetValue(connection.m_Edge, out int left) ? left : edge.m_Capacity;
                        int power = math.min(path.Power, capacity);
                        if (power <= 0)
                            continue;
                        if (previous.TryGetValue(next, out var old))
                        {
                            if (old.Power >= power)
                                continue;
                            paths.Remove((old.Power, next.Index, next.Version));
                        }
                        previous[next] = (power, node, connection.m_Edge);
                        paths.Add((power, next.Index, next.Version));
                    }
                    if (cityLoad)
                    {
                        total += path.Power;
                        while (previous.TryGetValue(node, out var leg))
                        {
                            int capacity = residual.TryGetValue(leg.Edge, out int left) ? left :
                                EntityManager.GetComponentData<ElectricityFlowEdge>(leg.Edge).m_Capacity;
                            residual[leg.Edge] = capacity - path.Power;
                            node = leg.Node;
                        }
                        break;
                    }
                }
            }
            return total;
        }

#if TESTCONTROL
        private double ChargeAt(double day)
        {
            int i = m_BatteryCurve.FindIndex(point => point.Day >= day);
            if (i < 0)
                return m_BatteryCurve[m_BatteryCurve.Count - 1].Charge;
            var next = m_BatteryCurve[i];
            if (i == 0)
                return next.Charge;
            var previous = m_BatteryCurve[i - 1];
            return math.lerp(previous.Charge, next.Charge, (day - previous.Day) / (next.Day - previous.Day));
        }
#endif

        internal static double MegawattHours(double ticks) => ticks / BatteryTicksPerMegawattHour;

        private double BatteryHours(double energy, double flow) => 24 * energy / (flow * m_BatteryTicksPerDay);

        private void PublishPowerForecast(bool open)
        {
            using var output = new System.IO.StringWriter(CultureInfo.InvariantCulture);
            using var json = new JsonTextWriter(output);
            json.WriteStartObject();
            if (open)
            {
                json.WritePropertyName("sampleMinute");
                json.WriteValue(m_PowerClock * 1440);
                WriteCityPower(json);
                if (m_ShowWaste && m_WastedPower is double wasted)
                {
                    json.WritePropertyName("wasted");
                    json.WriteValue(wasted);
                    json.WritePropertyName("wasteCause");
                    json.WriteValue(m_WasteCause);
                }
            }
            if (open && (m_ActiveBatteryCapacity > 0 || m_BatteryCount > 0))
            {
                json.WritePropertyName("batteryNow");
                json.WriteStartObject();
                json.WritePropertyName("charge");
                json.WriteValue(MegawattHours(m_StoredBatteryCharge));
                json.WritePropertyName("capacity");
                json.WriteValue(MegawattHours(m_ActiveBatteryCapacity));
                WriteMegawatts(json, "charging", m_GridBatteryCharging);
                WriteMegawatts(json, "discharging", m_GridBatteryDischarging);
                WriteMegawatts(json, "maxPower", m_GridBatteryMaxPower);
                json.WritePropertyName("switchedOff");
                json.WriteValue(m_SwitchedOffBatteries);
                json.WritePropertyName("count");
                json.WriteValue(m_BatteryCount);
                json.WritePropertyName("minimumPercent");
                json.WriteValue(m_BatteryMinimumPercent);
                if (m_BatteryMayDeplete is bool mayDeplete)
                {
                    json.WritePropertyName("mayDeplete");
                    json.WriteValue(mayDeplete);
                }
                json.WriteEndObject();
            }
            if (open && m_ActiveBatteryCurve.Count != 0)
            {
                json.WritePropertyName("battery");
                json.WriteStartArray();
                foreach (var point in m_ActiveBatteryCurve)
                {
                    if (point.Day > m_PowerDay + 1)
                        break;
                    json.WriteStartObject();
                    json.WritePropertyName("minute");
                    json.WriteValue((m_PowerClock + point.Day - m_PowerDay) * 1440);
                    json.WritePropertyName("percent");
                    json.WriteValue(math.round(1000 * math.saturate(point.Charge / m_ActiveBatteryCapacity)) / 10);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WritePropertyName("smartAlerts");
            json.WriteStartArray();
#if TESTCONTROL
            m_ScreenSmartText = null;
#endif
            foreach (var (priority, message, currentShortage) in m_SmartAlerts)
            {
#if TESTCONTROL
                string display = GameClock.UsesTwelveHours
                    ? (priority == 0 ? m_ShortageTwelveHourText : priority == 1 ? m_BatteryTwelveHourText : null) ?? message
                    : message;
                m_ScreenSmartText = m_ScreenSmartText == null ? display : m_ScreenSmartText + "\n" + display;
#endif
                json.WriteStartObject();
                json.WritePropertyName("priority");
                json.WriteValue(priority == 1 && m_BatteryBeforeRestart ? -1 : priority);
                json.WritePropertyName("text");
                json.WriteValue(message);
                if (currentShortage)
                {
                    json.WritePropertyName("currentShortage");
                    json.WriteValue(true);
                }
                if (priority == 1 && m_BatteryWarningTone != null)
                {
                    json.WritePropertyName("tone");
                    json.WriteValue(m_BatteryWarningTone);
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            m_PowerForecast.Update(output.ToString());
        }
    }
}
