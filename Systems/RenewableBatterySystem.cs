using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Prefabs;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Battery = Game.Buildings.Battery;

namespace DynamicWindSolar.Systems
{
    public partial class RenewableBatterySystem : GameSystemBase, IPreSerialize
    {
        private readonly Dictionary<Entity, (Entity Edge, int Capacity)> m_Protected =
            new Dictionary<Entity, (Entity, int)>();
        private readonly List<(Entity Plant, Entity Edge)> m_Suspended = new List<(Entity, Entity)>();
        private readonly HashSet<Entity> m_LoggedFailures = new HashSet<Entity>();
        private EntityQuery m_Plants;
        private BatteryAISystem m_Batteries;
        private TurbineSystem m_Turbines;
        private CityServiceBudgetSystem m_Budget;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Batteries = World.GetOrCreateSystemManaged<BatteryAISystem>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Budget = World.GetOrCreateSystemManaged<CityServiceBudgetSystem>();
            m_Plants = GetEntityQuery(ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Battery>(),
                ComponentType.ReadOnly<ElectricityProducer>(), ComponentType.ReadOnly<Efficiency>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<ElectricityBuildingConnection>(),
                ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => m_Batteries.GetUpdateInterval(phase);

        public override int GetUpdateOffset(SystemUpdatePhase phase) => m_Batteries.GetUpdateOffset(phase);

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_Protected.Clear();
            m_Suspended.Clear();
            m_LoggedFailures.Clear();
#if TESTCONTROL
            m_ActiveNightBatteries.Clear();
            m_LoggedNightBatteries.Clear();
#endif
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Battery);
#endif
            if (m_Suspended.Count != 0)
                return;
            if (!BatteryUpdateEnabled())
                RemoveOverrides();
            else
            {
                // BatteryAISystem has just refreshed these capacities. The grid snapshots them on the next frame.
                m_Protected.Clear();
                if (Mod.Options?.SolarBatteriesAtNight == true)
                {
                    using var plants = m_Plants.ToEntityArray(Allocator.Temp);
                    EntityManager.CompleteDependencyBeforeRO<Efficiency>();
                    var efficiencies = GetBufferLookup<Efficiency>(true);
                    foreach (Entity plant in plants)
                        TryProtectDischarge(plant, ref efficiencies);
                }
            }

#if TESTCONTROL
            LogNightProtection();
#endif
        }

        private bool BatteryUpdateEnabled() => m_Batteries.Enabled && m_Batteries.ShouldRunSystem();

        private void TryProtectDischarge(Entity plant, ref BufferLookup<Efficiency> efficiencies, Entity savedEdge = default)
        {
            try
            {
                if (savedEdge != Entity.Null && (!EntityManager.Exists(plant) || !m_Plants.Matches(plant)))
                    return;
                if (BuildingUtils.GetEfficiency(plant, ref efficiencies) == 0f)
                    ProtectDischarge(plant, efficiencies[plant], savedEdge);
            }
            catch (Exception e)
            {
                if (m_LoggedFailures.Add(plant))
                    Mod.Log.Error($"Renewable battery protection failed for {plant.Index}:{plant.Version}. {e}");
            }
        }

        private void ProtectDischarge(Entity plant, DynamicBuffer<Efficiency> efficiency, Entity savedEdge)
        {
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(plant).m_Prefab;
            bool wind = EntityManager.HasComponent<WindPoweredData>(prefab);
            if (!wind && !EntityManager.HasComponent<SolarPoweredData>(prefab))
                return;

            var building = EntityManager.GetComponentData<Building>(plant);
            if (BuildingUtils.CheckOption(building, BuildingOption.Inactive) ||
                !m_Turbines.WeatherBlocksBattery(plant, efficiency, wind))
                return;

            var connection = EntityManager.GetComponentData<ElectricityBuildingConnection>(plant);
            Entity discharge = connection.m_DischargeEdge;
            if ((savedEdge != Entity.Null && discharge != savedEdge) ||
                !EntityManager.HasComponent<ElectricityFlowEdge>(discharge) ||
                !EntityManager.HasComponent<ElectricityFlowEdge>(connection.m_ChargeEdge) ||
                EntityManager.HasComponent<Deleted>(discharge) || EntityManager.HasComponent<Deleted>(connection.m_ChargeEdge))
                return;
            var edge = EntityManager.GetComponentData<ElectricityFlowEdge>(discharge);
            if (edge.m_Capacity != 0)
                return;

            // The employee efficiency penalty ramps in, so check the live roster as well.
            if (EntityManager.HasComponent<WorkProvider>(plant) &&
                EntityManager.GetComponentData<WorkProvider>(plant).m_MaxWorkers > 0 &&
                (!EntityManager.HasBuffer<Employee>(plant) || EntityManager.GetBuffer<Employee>(plant, true).Length == 0))
                return;
            if (EntityManager.HasComponent<ServiceObjectData>(prefab) &&
                m_Budget.GetServiceBudget(EntityManager.GetComponentData<ServiceObjectData>(prefab).m_Service) <= 0)
                return;

            EntityManager.CompleteDependencyBeforeRO<BatteryData>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            if (!UpgradeUtils.TryGetCombinedComponent(EntityManager, plant, prefab, out BatteryData battery) ||
                battery.m_Capacity <= 0)
                return;

            long stored = EntityManager.GetComponentData<Battery>(plant).m_StoredEnergy;
            int capacity = (int)math.min(battery.m_PowerOutput, stored);
            if (capacity <= 0)
                return;

            // Open only the discharge gate. Efficiency also controls charge capacity and emergency generation.
            m_Protected[plant] = (discharge, capacity);
            edge.m_Capacity = capacity;
            EntityManager.SetComponentData(discharge, edge);
        }

        public void PreSerialize(Context context)
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Battery);
#endif
            RemoveOverrides(forSave: true);
        }

        internal void RemoveOverrides(bool forSave = false)
        {
            foreach (var entry in m_Protected)
            {
                var (entity, capacity) = entry.Value;
                if (!EntityManager.HasComponent<ElectricityFlowEdge>(entity))
                    continue;
                var edge = EntityManager.GetComponentData<ElectricityFlowEdge>(entity);
                if (edge.m_Capacity == capacity)
                {
                    // Keep the solved flow so BatteryAISystem can account for energy already delivered.
                    edge.m_Capacity = 0;
                    EntityManager.SetComponentData(entity, edge);
                    if (forSave)
                        m_Suspended.Add((entry.Key, entity));
                }
            }
            m_Protected.Clear();
            if (!forSave)
                m_Suspended.Clear();
        }

        internal void RestoreAfterSave()
        {
            if (m_Suspended.Count == 0)
                return;
            try
            {
                if (Mod.Options?.SolarBatteriesAtNight != true || !BatteryUpdateEnabled())
                    return;
                EntityManager.CompleteDependencyBeforeRO<Efficiency>();
                var efficiencies = GetBufferLookup<Efficiency>(true);
                foreach (var (plant, edge) in m_Suspended)
                    TryProtectDischarge(plant, ref efficiencies, edge);
            }
            finally
            {
                m_Suspended.Clear();
            }
        }

#if TESTCONTROL
        private readonly HashSet<Entity> m_ActiveNightBatteries = new HashSet<Entity>();
        private readonly HashSet<Entity> m_LoggedNightBatteries = new HashSet<Entity>();

        private void LogNightProtection()
        {
            var (sine, _) = ForecastSystem.ReadSolarLight(World.GetExistingSystemManaged<PlanetarySystem>());
            if (!sine.HasValue)
                return;
            bool night = sine.Value <= 0f;
            m_ActiveNightBatteries.RemoveWhere(plant =>
            {
                if (night && m_Protected.ContainsKey(plant))
                    return false;
                Mod.Log.Info($"Night battery | {plant.Index}:{plant.Version}, protection ended.");
                return true;
            });
            if (!night)
            {
                m_LoggedNightBatteries.Clear();
                return;
            }
            foreach (var plant in m_Protected.Keys)
                if (m_LoggedNightBatteries.Add(plant))
                {
                    m_ActiveNightBatteries.Add(plant);
                    Mod.Log.Info($"Night battery | {plant.Index}:{plant.Version}, protection started.");
                }
        }
#endif
    }

    public partial class RenewableBatteryRestoreSystem : GameSystemBase
    {
        private RenewableBatterySystem m_Batteries;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Batteries = World.GetOrCreateSystemManaged<RenewableBatterySystem>();
        }

        // SerializerSystem finishes reading the edges before returning. MainLoop covers a failed save.
        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.BatteryRestore);
#endif
            m_Batteries.RestoreAfterSave();
        }
    }
}
