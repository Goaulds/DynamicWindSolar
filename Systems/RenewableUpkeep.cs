using System;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;

namespace DynamicWindSolar.Systems
{
    internal readonly struct RenewableUpkeep
    {
        private readonly EntityManager m_Entities;
        private readonly CityServiceBudgetSystem m_Budget;
        private readonly RunningCostSystem m_Costs;
        private readonly DynamicBuffer<CityModifier> m_Modifiers;
        private readonly BufferLookup<Employee> m_Employees;
        private readonly EconomyParameterData m_Economy;

        internal RenewableUpkeep(EntityManager entities, Entity city, CityServiceBudgetSystem budget,
            RunningCostSystem costs, BufferLookup<Employee> employees, EconomyParameterData economy)
        {
            entities.CompleteDependencyBeforeRO<Building>();
            entities.CompleteDependencyBeforeRO<PrefabRef>();
            entities.CompleteDependencyBeforeRO<InstalledUpgrade>();
            entities.CompleteDependencyBeforeRO<ServiceObjectData>();
            entities.CompleteDependencyBeforeRO<ServiceUpkeepData>();
            entities.CompleteDependencyBeforeRO<ServiceUsage>();
            entities.CompleteDependencyBeforeRO<CityModifier>();
            entities.CompleteDependencyBeforeRO<Employee>();
            m_Entities = entities;
            m_Budget = budget;
            m_Costs = costs;
            if (!entities.Exists(city))
                throw new InvalidOperationException("City entity is unavailable.");
            m_Modifiers = entities.HasBuffer<CityModifier>(city) ? entities.GetBuffer<CityModifier>(city, true) : default;
            m_Employees = employees;
            m_Economy = economy;
        }

        internal static bool TryGetPlantService(EntityManager entities, Entity plant, out Entity prefab, out Entity service)
        {
            prefab = service = Entity.Null;
            if (!entities.HasComponent<PrefabRef>(plant) || entities.HasComponent<Deleted>(plant) || entities.HasComponent<Temp>(plant))
                return false;
            prefab = entities.GetComponentData<PrefabRef>(plant).m_Prefab;
            if (!entities.HasComponent<ServiceObjectData>(prefab))
                return false;
            service = entities.GetComponentData<ServiceObjectData>(prefab).m_Service;
            return entities.Exists(service);
        }

        internal (double Base, double Charged, double Wages, double Solar, double? Battery) Read(
            Entity plant, Entity prefab, Entity service, bool splitUpgrades = false)
        {
            float budget = m_Budget.GetServiceBudget(service) / 100f;
            bool inactive = m_Entities.HasComponent<Building>(plant) &&
                BuildingUtils.CheckOption(m_Entities.GetComponentData<Building>(plant), BuildingOption.Inactive);
            var (baseCost, charged, wages) = ReadPart(plant, prefab, budget, inactive);
            double solar = 0;
            double? battery = null;

            if (m_Entities.HasBuffer<InstalledUpgrade>(plant))
            {
                foreach (var installed in m_Entities.GetBuffer<InstalledUpgrade>(plant, true))
                {
                    Entity upgrade = installed.m_Upgrade;
                    if (!m_Entities.HasComponent<PrefabRef>(upgrade) || m_Entities.HasComponent<Deleted>(upgrade))
                        continue;
                    Entity upgradePrefab = m_Entities.GetComponentData<PrefabRef>(upgrade).m_Prefab;
                    if (!m_Entities.Exists(upgradePrefab))
                        continue;
                    bool disabled = inactive || BuildingUtils.CheckOption(installed, BuildingOption.Inactive);
                    var (upgradeBase, upgradeCharged, upgradeWages) = ReadPart(upgrade, upgradePrefab, budget, disabled);
                    baseCost += upgradeBase;
                    charged += upgradeCharged;
                    wages += upgradeWages;
                    if (splitUpgrades)
                    {
                        if (m_Entities.HasComponent<SolarPoweredData>(upgradePrefab) &&
                            m_Entities.GetComponentData<SolarPoweredData>(upgradePrefab).m_Production > 0)
                            solar += upgradeCharged + upgradeWages;
                        else if (m_Entities.HasComponent<BatteryData>(upgradePrefab))
                            battery = (battery ?? 0) + upgradeCharged + upgradeWages;
                    }
                }
            }
            return (baseCost, charged, wages, solar, battery);
        }

        private (double Base, double Charged, double Wages) ReadPart(Entity entity, Entity prefab, float budget, bool inactive)
        {
            double baseCost = 0, charged = 0;
            if (m_Entities.HasBuffer<ServiceUpkeepData>(prefab))
            {
                bool hasUsage = m_Entities.HasComponent<ServiceUsage>(entity);
                float usage = hasUsage ? m_Entities.GetComponentData<ServiceUsage>(entity).m_Usage : 1f;
                foreach (var upkeep in m_Entities.GetBuffer<ServiceUpkeepData>(prefab, true))
                {
                    if (upkeep.m_Upkeep.m_Resource != Resource.Money)
                        continue;

                    // This estimate includes city modifiers. District modifiers are omitted.
                    float amount = upkeep.m_Upkeep.m_Amount;
                    if (m_Modifiers.IsCreated)
                        CityUtils.ApplyModifier(ref amount, m_Modifiers, CityModifierType.CityServiceBuildingBaseUpkeepCost);
                    double cost = amount * budget * (inactive ? 0.1 : 1);
                    double actual = upkeep.m_ScaleWithUsage ? cost * usage : cost;
                    baseCost += m_Costs.OwnsUpkeepFlag(prefab) ? cost : actual;
                    charged += actual;
                }
            }

            double wages = m_Employees.HasBuffer(entity)
                ? CityServiceUpkeepSystem.GetUpkeepOfEmployeeWage(m_Employees, entity, m_Economy, inactive) * (double)budget * (inactive ? 0.1 : 1) : 0;
            if (double.IsNaN(baseCost) || double.IsInfinity(baseCost) || double.IsNaN(charged) || double.IsInfinity(charged))
                throw new InvalidOperationException("Non-finite renewable upkeep.");
            return (baseCost, charged, wages);
        }
    }
}
