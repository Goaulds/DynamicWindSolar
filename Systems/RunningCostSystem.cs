using System;
using System.Collections.Generic;
using System.Diagnostics;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class RunningCostSystem : GameSystemBase, IPreSerialize
    {
        private const int NoMoney = -1;
        private const int UnsafeUpkeep = -2;

        private PowerPlantAISystem m_PowerPlants;
        private SaveGameSystem m_SaveGame;
        private SimulationSystem m_Simulation;
        private TurbineSystem m_Turbines;
        private WindSystemExtension m_Weather;
        private EntityQuery m_Plants;
        private EntityQuery m_RenewablePrefabs;
        private EntityQuery m_UpgradeOwners;
        private bool m_Loaded;
        private bool m_Failed;
        private bool m_RefreshPending;
        private (RunningCostMode Mode, int CustomPercent) m_AppliedCostSettings;
        private uint? m_LastDiscovery;

        private readonly Dictionary<Entity, (Entity Prefab, double Rated, int Wind, int Solar)> m_PlantCosts =
            new Dictionary<Entity, (Entity Prefab, double Rated, int Wind, int Solar)>();
        private readonly Dictionary<Entity, (Entity Prefab, Entity Parent)> m_UpgradeCosts =
            new Dictionary<Entity, (Entity Prefab, Entity Parent)>();
        private readonly Dictionary<Entity, int> m_Money = new Dictionary<Entity, int>();
        private readonly HashSet<Entity> m_PlantPrefabs = new HashSet<Entity>();
        private readonly HashSet<Entity> m_UpgradePrefabs = new HashSet<Entity>();
        private readonly Dictionary<Entity, HashSet<Entity>> m_Connections = new Dictionary<Entity, HashSet<Entity>>();
        private readonly HashSet<Entity> m_Blocked = new HashSet<Entity>();
        private readonly Queue<Entity> m_BlockedQueue = new Queue<Entity>();
        private readonly HashSet<Entity> m_ReportedUpgrades = new HashSet<Entity>();
        private readonly HashSet<Entity> m_ForeignPrefabs = new HashSet<Entity>();
        private readonly HashSet<Entity> m_ReportedFlagRestorations = new HashSet<Entity>();

        // Only false-to-true flags are owned. Keep the amount for identifying the entry if the buffer changes.
        private readonly Dictionary<Entity, int> m_OwnedFlags = new Dictionary<Entity, int>();
        private readonly Dictionary<Entity, (float Original, float Written)> m_Usage =
            new Dictionary<Entity, (float Original, float Written)>();
        // Share of the base game cost charged for a plant and its upgrades together.
        private readonly Dictionary<Entity, float> m_Share = new Dictionary<Entity, float>();
        private readonly Dictionary<Entity, float> m_Target = new Dictionary<Entity, float>();
        private readonly List<Entity> m_Released = new List<Entity>();

        protected override void OnCreate()
        {
            base.OnCreate();
            m_PowerPlants = World.GetOrCreateSystemManaged<PowerPlantAISystem>();
            m_SaveGame = World.GetOrCreateSystemManaged<SaveGameSystem>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_Plants = GetEntityQuery(ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<ElectricityProducer>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Game.Buildings.ServiceUpgrade>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_RenewablePrefabs = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<BuildingData>(), ComponentType.ReadOnly<PrefabData>() },
                Any = new[] { ComponentType.ReadOnly<WindPoweredData>(), ComponentType.ReadOnly<SolarPoweredData>() },
                None = new[] { ComponentType.ReadOnly<ServiceUpgradeData>(), ComponentType.ReadOnly<Deleted>() }
            });
            m_UpgradeOwners = GetEntityQuery(ComponentType.ReadOnly<InstalledUpgrade>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => m_PowerPlants.GetUpdateInterval(phase);

        public override int GetUpdateOffset(SystemUpdatePhase phase) => m_PowerPlants.GetUpdateOffset(phase);

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_Loaded = false;
            ReleaseCosts();
            m_ForeignPrefabs.Clear();
            m_ReportedUpgrades.Clear();
            m_ReportedFlagRestorations.Clear();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Loaded = mode.IsGame();
            m_Failed = m_OwnedFlags.Count != 0 || m_Usage.Count != 0;
            m_RefreshPending = m_Loaded && IsActive(Mod.Options);
        }

        protected override void OnDestroy()
        {
            ReleaseCosts();
            base.OnDestroy();
        }

        internal static bool IsActive(Settings settings) =>
            settings?.RunningCosts == RunningCostMode.Balanced || settings?.RunningCosts == RunningCostMode.Custom;

        internal void ApplySettings(Settings settings)
        {
            if (!IsActive(settings))
                ReleaseCosts();
            else if (m_Loaded && m_AppliedCostSettings != (settings.RunningCosts, settings.CustomRunningCost))
                m_RefreshPending = true;
        }

        internal float AppliedFactor(Entity entity) => m_Share.TryGetValue(entity, out float share) ? share : 1f;

        internal bool OwnsUpkeepFlag(Entity prefab) => m_OwnedFlags.ContainsKey(prefab);

        // The save system stays enabled through the serialization write job.
        internal bool SaveInProgress => m_SaveGame.Enabled;

        public void PreSerialize(Context context)
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Costs);
#endif
            ReleaseCosts(forSave: true);
            m_RefreshPending = m_Loaded && IsActive(Mod.Options);
        }

        internal bool RefreshAfterLoadOrSave()
        {
            if (!m_RefreshPending || SaveInProgress)
                return false;

            // Write the same upkeep inputs as the simulation update. The game's own systems charge them.
            UpdateCosts();
            return true;
        }

        // Before the game rewrites usage, detect edits made since our last write.
        internal void CheckUsageOwnership()
        {
            if (!m_Loaded || m_Failed || m_Usage.Count == 0 || SaveInProgress)
                return;
            try
            {
                EntityManager.CompleteDependencyBeforeRO<ServiceUsage>();
                EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
                foreach (var entry in m_Usage)
                {
                    if (EntityManager.HasComponent<ServiceUsage>(entry.Key) &&
                        EntityManager.GetComponentData<ServiceUsage>(entry.Key).m_Usage != entry.Value.Written &&
                        EntityManager.HasComponent<PrefabRef>(entry.Key))
                    {
                        m_ForeignPrefabs.Add(EntityManager.GetComponentData<PrefabRef>(entry.Key).m_Prefab);
                        m_LastDiscovery = null;
                    }
                }
            }
            catch (Exception e)
            {
                ReleaseCosts(failure: e);
            }
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Costs);
#endif
            if (!SaveInProgress && m_Turbines.WindReady)
                UpdateCosts();
        }

        private void UpdateCosts()
        {
            m_RefreshPending = false;
            var settings = Mod.Options;
            if (!m_Loaded || m_Failed || !IsActive(settings))
            {
                if (m_LastDiscovery.HasValue || m_OwnedFlags.Count != 0 || m_Usage.Count != 0)
                    ReleaseCosts();
                return;
            }

            try
            {
                m_AppliedCostSettings = (settings.RunningCosts, settings.CustomRunningCost);
                uint frame = m_Simulation.frameIndex;
                if (!m_LastDiscovery.HasValue || unchecked(frame - m_LastDiscovery.Value) >= TurbineSystem.UpdateInterval)
                {
                    m_LastDiscovery = frame;
                    DiscoverCosts();
                }
                if (!m_Failed)
                    WriteUsage(settings);
                if (m_Failed)
                    ReleaseCosts();
            }
            catch (Exception e)
            {
                ReleaseCosts(failure: e);
            }
        }

        private void DiscoverCosts()
        {
            ClearPlan();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<PowerPlantData>();
            EntityManager.CompleteDependencyBeforeRO<ServiceUpgradeBuilding>();
            EntityManager.CompleteDependencyBeforeRO<BuildingUpgradeElement>();
            EntityManager.CompleteDependencyBeforeRW<ServiceUpkeepData>();

            // Include currently unbuilt renewable models when checking an upgrade shared by several models.
            using var prefabs = m_RenewablePrefabs.ToEntityArray(Allocator.Temp);
            foreach (var prefab in prefabs)
            {
                bool renewable = (EntityManager.HasComponent<WindPoweredData>(prefab) &&
                    EntityManager.GetComponentData<WindPoweredData>(prefab).m_Production > 0) ||
                    (EntityManager.HasComponent<SolarPoweredData>(prefab) &&
                    EntityManager.GetComponentData<SolarPoweredData>(prefab).m_Production > 0);
                if (renewable && !HasOtherGeneration(prefab) && ReadUpkeep(prefab, requireMoney: true))
                    m_PlantPrefabs.Add(prefab);
            }

            using var plants = m_Plants.ToEntityArray(Allocator.Temp);
            foreach (var plant in plants)
                ReadPlant(plant);

            // Set matching flags on compatible upgrades before they can be installed.
            foreach (var prefab in m_PlantPrefabs)
            {
                if (EntityManager.HasBuffer<BuildingUpgradeElement>(prefab))
                {
                    foreach (var upgrade in EntityManager.GetBuffer<BuildingUpgradeElement>(prefab, true))
                        ReadUpgrade(prefab, upgrade.m_Upgrade);
                }
            }

            if (m_UpgradePrefabs.Count > 0)
                CheckUpgradeSharing();

            while (m_BlockedQueue.Count > 0)
            {
                var prefab = m_BlockedQueue.Dequeue();
                if (m_Connections.TryGetValue(prefab, out var connected))
                {
                    foreach (var neighbour in connected)
                        Block(neighbour);
                }
            }

            foreach (var upgrade in m_UpgradePrefabs)
            {
                if (m_Blocked.Contains(upgrade))
                    ReportSkippedUpgrade(upgrade);
            }

            RestoreFlags(keepPlan: true);
            if (m_Failed)
                return;

            foreach (var entry in m_Money)
            {
                if (m_Blocked.Contains(entry.Key))
                    continue;

                if (!TryGetMoney(entry.Key, entry.Value, out var upkeep))
                    continue;

                if (!upkeep.m_ScaleWithUsage)
                {
                    var buffer = EntityManager.GetBuffer<ServiceUpkeepData>(entry.Key);
                    m_OwnedFlags.Add(entry.Key, upkeep.m_Upkeep.m_Amount);
                    upkeep.m_ScaleWithUsage = true;
                    buffer[entry.Value] = upkeep;
                }
            }
        }

        private void ReadPlant(Entity plant)
        {
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(plant).m_Prefab;
            if (!EntityManager.HasComponent<ServiceUsage>(plant) || HasOtherGeneration(prefab) || !ReadUpkeep(prefab, requireMoney: true))
            {
                Block(prefab);
                return;
            }

            UpgradeUtils.TryGetCombinedComponent(EntityManager, plant, prefab, out WindPoweredData wind);
            UpgradeUtils.TryGetCombinedComponent(EntityManager, plant, prefab, out SolarPoweredData solar);
            double rated = math.max(0, wind.m_Production) + (double)math.max(0, solar.m_Production);
            if (rated <= 0)
            {
                Block(prefab);
                return;
            }

            m_PlantCosts.Add(plant, (prefab, rated, math.max(0, wind.m_Production), math.max(0, solar.m_Production)));
            m_PlantPrefabs.Add(prefab);
            if (!EntityManager.HasBuffer<InstalledUpgrade>(plant))
                return;

            foreach (var installed in EntityManager.GetBuffer<InstalledUpgrade>(plant, true))
            {
                var upgrade = installed.m_Upgrade;
                if (!EntityManager.HasComponent<PrefabRef>(upgrade))
                {
                    Block(prefab);
                    continue;
                }

                if (EntityManager.HasBuffer<InstalledUpgrade>(upgrade) && EntityManager.GetBuffer<InstalledUpgrade>(upgrade, true).Length > 0)
                    Block(prefab);
                ReadUpgrade(prefab, EntityManager.GetComponentData<PrefabRef>(upgrade).m_Prefab);
            }
        }

        private void ReadUpgrade(Entity plant, Entity upgrade)
        {
            if (HasOtherGeneration(upgrade) || !ReadUpkeep(upgrade, requireMoney: false))
            {
                Block(plant);
                ReportSkippedUpgrade(upgrade);
                return;
            }

            if (m_Money.ContainsKey(upgrade))
            {
                m_UpgradePrefabs.Add(upgrade);
                Connect(plant, upgrade);
            }
        }

        private bool HasOtherGeneration(Entity prefab) =>
            !EntityManager.Exists(prefab) || EntityManager.HasComponent<WaterPoweredData>(prefab) ||
            EntityManager.HasComponent<GroundWaterPoweredData>(prefab) || EntityManager.HasComponent<GarbagePoweredData>(prefab) ||
            EntityManager.HasComponent<ResourceConsumerData>(prefab) ||
            (EntityManager.HasComponent<PowerPlantData>(prefab) &&
                EntityManager.GetComponentData<PowerPlantData>(prefab).m_ElectricityProduction > 0);

        private bool ReadUpkeep(Entity prefab, bool requireMoney)
        {
            if (m_ForeignPrefabs.Contains(prefab))
                return false;

            int money = NoMoney;
            if (EntityManager.HasBuffer<ServiceUpkeepData>(prefab))
            {
                var buffer = EntityManager.GetBuffer<ServiceUpkeepData>(prefab, true);
                for (int i = 0; i < buffer.Length; i++)
                {
                    var upkeep = buffer[i];
                    if (upkeep.m_Upkeep.m_Resource == Resource.Money)
                    {
                        if (money != NoMoney)
                            return false;
                        money = i;
                    }
                    else if (upkeep.m_ScaleWithUsage)
                        return false;
                }

                if (money != NoMoney)
                {
                    bool owned = m_OwnedFlags.ContainsKey(prefab);
                    if (buffer[money].m_ScaleWithUsage != owned)
                    {
                        m_ForeignPrefabs.Add(prefab);
                        return false;
                    }
                    m_Money[prefab] = money;
                }
            }

            return !requireMoney || money != NoMoney;
        }

        private void CheckUpgradeSharing()
        {
            // Validate declared hosts as well as current installations, including owners outside the plant query.
            foreach (var upgrade in m_UpgradePrefabs)
            {
                if (m_PlantPrefabs.Contains(upgrade) || !EntityManager.HasComponent<ServiceUpgradeData>(upgrade) ||
                    !EntityManager.HasBuffer<ServiceUpgradeBuilding>(upgrade))
                {
                    Block(upgrade);
                    continue;
                }

                var hosts = EntityManager.GetBuffer<ServiceUpgradeBuilding>(upgrade, true);
                if (hosts.Length == 0)
                    Block(upgrade);
                foreach (var host in hosts)
                {
                    if (m_PlantPrefabs.Contains(host.m_Building))
                        Connect(host.m_Building, upgrade);
                    else
                        Block(upgrade);
                }
            }

            using var owners = m_UpgradeOwners.ToEntityArray(Allocator.Temp);
            foreach (var owner in owners)
            {
                foreach (var installed in EntityManager.GetBuffer<InstalledUpgrade>(owner, true))
                {
                    Entity upgrade = installed.m_Upgrade;
                    if (!EntityManager.HasComponent<PrefabRef>(upgrade))
                        continue;

                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(upgrade).m_Prefab;
                    if (!m_UpgradePrefabs.Contains(prefab))
                        continue;

                    if (!m_PlantCosts.TryGetValue(owner, out var parent))
                        Block(prefab);
                    else
                        Connect(parent.Prefab, prefab);

                    if (m_UpgradeCosts.TryGetValue(upgrade, out var other) && other.Parent != owner)
                        Block(prefab);
                    else
                        m_UpgradeCosts[upgrade] = (prefab, owner);
                }
            }
        }

        private void ReportSkippedUpgrade(Entity upgrade)
        {
            if (m_ReportedUpgrades.Add(upgrade))
                Mod.Log.Warn($"Running costs skipped for plants with upgrade prefab {upgrade.Index}/{upgrade.Version} because compatible upkeep could not be guaranteed.");
        }

        private void Connect(Entity plant, Entity upgrade)
        {
            if (!m_Connections.TryGetValue(plant, out var upgrades))
                m_Connections.Add(plant, upgrades = new HashSet<Entity>());
            upgrades.Add(upgrade);
            if (!m_Connections.TryGetValue(upgrade, out var plants))
                m_Connections.Add(upgrade, plants = new HashSet<Entity>());
            plants.Add(plant);
        }

        private void Block(Entity prefab)
        {
            if (m_Blocked.Add(prefab))
                m_BlockedQueue.Enqueue(prefab);
        }

        private void WriteUsage(Settings settings)
        {
            if (m_Money.Count == 0 && m_Usage.Count == 0)
                return;

            EntityManager.CompleteDependencyBeforeRW<ServiceUsage>();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<ElectricityProducer>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<ServiceUpkeepData>();
            if (settings.RunningCosts == RunningCostMode.Balanced)
                EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            RestoreUsage(keepPlan: true);
            m_Share.Clear();
            m_Target.Clear();
            if (m_Failed)
                return;

            float? clearSun = null, solarFraction = null;
            foreach (var entry in m_PlantCosts)
            {
                Entity plant = entry.Key;
                if (m_Blocked.Contains(entry.Value.Prefab) || !IsCurrent(plant, entry.Value.Prefab) ||
                    !EntityManager.HasComponent<ElectricityProducer>(plant) || !EntityManager.HasComponent<Building>(plant))
                    continue;

                float factor = math.clamp(settings.CustomRunningCost, 25, 100) / 100f;
                if (settings.RunningCosts == RunningCostMode.Balanced)
                {
                    var storm = m_Turbines.GetStormState(plant);
                    bool inactive = BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(plant), BuildingOption.Inactive);
                    bool mixed = entry.Value.Wind > 0 && entry.Value.Solar > 0;
                    float sun = mixed ? solarFraction ??= m_Weather.CurrentSolarFraction() : 0f;
                    float clear = mixed ? clearSun ??= m_Weather.CurrentClearSun() : 0f;
                    float efficiency = ForecastSystem.ReadEfficiency(EntityManager, plant, inactive, m_Turbines);
                    double output = m_Turbines.ReadCurrentOutput(plant, EntityManager.GetComponentData<ElectricityProducer>(plant),
                        entry.Value.Wind, entry.Value.Solar, float.NaN, efficiency, storm, clear, sun).Chargeable;
                    factor = 0.30f + 0.70f * (float)math.clamp(output / entry.Value.Rated, 0, 1);
                }
                m_Target[plant] = factor;
                SetUsage(plant, OffsetFixedUpgrades(plant, entry.Value.Prefab, factor));
            }

            foreach (var entry in m_UpgradeCosts)
            {
                if (!m_Blocked.Contains(entry.Value.Prefab) && IsCurrent(entry.Key, entry.Value.Prefab) &&
                    m_Target.TryGetValue(entry.Value.Parent, out float factor))
                    SetUsage(entry.Key, factor);
            }
        }

        // The game charges upgrades without ServiceUsage in full. Lower the plant's own part so that the total follows output.
        private float OffsetFixedUpgrades(Entity plant, Entity prefab, float factor)
        {
            double own = MoneyAmount(prefab), scaled = 0, constant = 0;
            if (own > 0 && EntityManager.HasBuffer<InstalledUpgrade>(plant))
            {
                foreach (var installed in EntityManager.GetBuffer<InstalledUpgrade>(plant, true))
                {
                    if (!EntityManager.HasComponent<PrefabRef>(installed.m_Upgrade))
                        continue;
                    double amount = MoneyAmount(EntityManager.GetComponentData<PrefabRef>(installed.m_Upgrade).m_Prefab);
                    if (BuildingUtils.CheckOption(installed, BuildingOption.Inactive))
                        amount *= 0.1;
                    if (EntityManager.HasComponent<ServiceUsage>(installed.m_Upgrade))
                        scaled += amount;
                    else
                        constant += amount;
                }
            }
            if (constant <= 0)
            {
                m_Share[plant] = factor;
                return factor;
            }

            float ownFactor = (float)math.clamp((factor * (own + constant) - constant) / own, 0, 1);
            m_Share[plant] = (float)((own * ownFactor + scaled * factor + constant) / (own + scaled + constant));
            return ownFactor;
        }

        private double MoneyAmount(Entity prefab) => m_Money.TryGetValue(prefab, out int index) &&
            TryGetMoney(prefab, index, out var upkeep) ? math.max(0, upkeep.m_Upkeep.m_Amount) : 0;

        private bool TryGetMoney(Entity prefab, int index, out ServiceUpkeepData upkeep)
        {
            upkeep = default;
            if (EntityManager.HasBuffer<ServiceUpkeepData>(prefab))
            {
                var buffer = EntityManager.GetBuffer<ServiceUpkeepData>(prefab, true);
                if ((uint)index < (uint)buffer.Length)
                {
                    upkeep = buffer[index];
                    if (upkeep.m_Upkeep.m_Resource == Resource.Money)
                        return true;
                }
            }
            m_LastDiscovery = null;
            return false;
        }

        private bool IsCurrent(Entity entity, Entity prefab) => EntityManager.HasComponent<PrefabRef>(entity) &&
            EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab == prefab &&
            !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Temp>(entity);

        private void SetUsage(Entity entity, float factor)
        {
            if (!EntityManager.HasComponent<ServiceUsage>(entity))
                return;

            var usage = EntityManager.GetComponentData<ServiceUsage>(entity);
            float original = m_Usage.TryGetValue(entity, out var previous) && usage.m_Usage == previous.Written
                ? previous.Original : usage.m_Usage;
            if (usage.m_Usage != factor)
            {
                usage.m_Usage = factor;
                EntityManager.SetComponentData(entity, usage);
            }
            m_Usage[entity] = (original, factor);
        }

        private void ReleaseCosts(bool forSave = false, Exception failure = null)
        {
            m_LastDiscovery = null;
            if (!forSave)
            {
                m_RefreshPending = false;
                m_AppliedCostSettings = default;
                m_Share.Clear();
            }
            m_Target.Clear();
            ClearPlan();

            var cleanup = new Cleanup();
            if (failure != null)
                cleanup.Record("running costs", failure, DisableCosts);
            cleanup.Run("upkeep flags", () => RestoreFlags(keepPlan: false, cleanup: cleanup));
            cleanup.Run("service usage", () => RestoreUsage(keepPlan: false, cleanup: cleanup));
            cleanup.Report(forSave ? "Running cost save cleanup" : "Running cost cleanup");
        }

        private void ClearPlan()
        {
            m_PlantCosts.Clear();
            m_UpgradeCosts.Clear();
            m_Money.Clear();
            m_PlantPrefabs.Clear();
            m_UpgradePrefabs.Clear();
            m_Connections.Clear();
            m_Blocked.Clear();
            m_BlockedQueue.Clear();
        }

        private void RestoreFlags(bool keepPlan, Cleanup cleanup = null)
        {
            foreach (var entry in m_OwnedFlags)
            {
                if (keepPlan && m_Money.ContainsKey(entry.Key) && !m_Blocked.Contains(entry.Key))
                    continue;
                try
                {
                    if (EntityManager.HasBuffer<ServiceUpkeepData>(entry.Key))
                    {
                        EntityManager.CompleteDependencyBeforeRW<ServiceUpkeepData>();
                        var buffer = EntityManager.GetBuffer<ServiceUpkeepData>(entry.Key);
                        int index = FindOwnedMoney(buffer, entry.Value);
                        if (index == UnsafeUpkeep)
                        {
                            if (m_ReportedFlagRestorations.Add(entry.Key))
                                Mod.Log.Warn($"Could not identify the original Money entry on prefab {entry.Key.Index}/{entry.Key.Version} for running-cost cleanup.");
                            continue;
                        }
                        if (index >= 0)
                        {
                            var upkeep = buffer[index];
                            if (upkeep.m_ScaleWithUsage)
                            {
                                upkeep.m_ScaleWithUsage = false;
                                buffer[index] = upkeep;
                            }
                            else
                                m_ForeignPrefabs.Add(entry.Key);
                        }
                    }
                    m_Released.Add(entry.Key);
                }
                catch (Exception e)
                {
                    if (cleanup != null)
                        cleanup.Record("upkeep flag restoration", e, DisableCosts);
                    else
                        DisableCosts(e);
                }
            }
            foreach (var prefab in m_Released)
                m_OwnedFlags.Remove(prefab);
            m_Released.Clear();
        }

        private static int FindOwnedMoney(DynamicBuffer<ServiceUpkeepData> buffer, int originalAmount)
        {
            int money = NoMoney, matchingAmount = NoMoney;
            for (int i = 0; i < buffer.Length; i++)
            {
                var stack = buffer[i].m_Upkeep;
                if (stack.m_Resource != Resource.Money)
                    continue;

                money = money == NoMoney ? i : UnsafeUpkeep;
                if (stack.m_Amount == originalAmount)
                    matchingAmount = matchingAmount == NoMoney ? i : UnsafeUpkeep;
            }
            return money == UnsafeUpkeep && matchingAmount >= 0 ? matchingAmount : money;
        }

        private void RestoreUsage(bool keepPlan, Cleanup cleanup = null)
        {
            foreach (var entry in m_Usage)
            {
                if (keepPlan && HasPlannedUsage(entry.Key))
                    continue;
                try
                {
                    if (EntityManager.HasComponent<ServiceUsage>(entry.Key))
                    {
                        EntityManager.CompleteDependencyBeforeRW<ServiceUsage>();
                        var usage = EntityManager.GetComponentData<ServiceUsage>(entry.Key);
                        if (usage.m_Usage == entry.Value.Written && usage.m_Usage != entry.Value.Original)
                        {
                            usage.m_Usage = entry.Value.Original;
                            EntityManager.SetComponentData(entry.Key, usage);
                        }
                    }
                    m_Released.Add(entry.Key);
                }
                catch (Exception e)
                {
                    if (cleanup != null)
                        cleanup.Record("service usage restoration", e, DisableCosts);
                    else
                        DisableCosts(e);
                }
            }
            foreach (var entity in m_Released)
                m_Usage.Remove(entity);
            m_Released.Clear();
        }

        private bool HasPlannedUsage(Entity entity)
        {
            if (!EntityManager.HasComponent<ServiceUsage>(entity))
                return false;
            if (m_PlantCosts.TryGetValue(entity, out var plant))
                return !m_Blocked.Contains(plant.Prefab) && IsCurrent(entity, plant.Prefab);
            return m_UpgradeCosts.TryGetValue(entity, out var upgrade) && !m_Blocked.Contains(upgrade.Prefab) &&
                IsCurrent(entity, upgrade.Prefab) && m_PlantCosts.TryGetValue(upgrade.Parent, out var parent) &&
                !m_Blocked.Contains(parent.Prefab) && IsCurrent(upgrade.Parent, parent.Prefab) &&
                EntityManager.HasComponent<ServiceUsage>(upgrade.Parent);
        }

        private void DisableCosts(Exception error)
        {
            if (m_Failed)
                return;
            m_Failed = true;
            Mod.Log.Error("Running costs failed | " + error.GetType().FullName + "\n" + new StackTrace(error, false));
            Mod.Notify(NoticeKind.Failure, "Running costs were turned off after an error. Create a bug report in Options > Dynamic Wind & Solar.");
        }
    }

    public partial class RunningCostOwnershipSystem : GameSystemBase
    {
        private RunningCostSystem m_Costs;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Costs = World.GetOrCreateSystemManaged<RunningCostSystem>();
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => m_Costs.GetUpdateInterval(phase);

        public override int GetUpdateOffset(SystemUpdatePhase phase) => m_Costs.GetUpdateOffset(phase);

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.CostOwner);
#endif
            m_Costs.CheckUsageOwnership();
        }
    }
}
