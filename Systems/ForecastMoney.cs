using System;
using System.Collections.Generic;
using Game.Prefabs;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private sealed class MoneyModel
        {
            public int Id;
            public string Name;
            public int Count;
            public double Upkeep;
            public double Output;
        }

        private (Entity Plant, Entity Prefab, Entity Service) m_UpkeepSelection;
        private double m_NextUpkeepRefresh;
        private double m_UpkeepSaving;

        private bool TryReadUpkeep(out RenewableUpkeep upkeep)
        {
            upkeep = default;
            m_EconomyParameters.CompleteDependency();
            if (!m_EconomyParameters.TryGetSingleton<EconomyParameterData>(out var economy))
                return false;

            upkeep = new RenewableUpkeep(EntityManager, m_City.City, m_Budget, m_Costs,
                GetBufferLookup<Game.Companies.Employee>(true), economy);
            return true;
        }

        private void WriteMoney(JsonTextWriter json)
        {
            if (m_MoneyPlants.Count == 0)
                return;

            var models = new Dictionary<Entity, MoneyModel>();
            double baseCost = 0, charged = 0, outputNow = 0;
            OutsideTradeParameterData trade;
            try
            {
                m_TradeParameters.CompleteDependency();
                if (!m_TradeParameters.TryGetSingleton(out trade) ||
                    !math.isfinite(trade.m_ElectricityExportPrice) || !math.isfinite(trade.m_ElectricityImportPrice) ||
                    !TryReadUpkeep(out var upkeep))
                    return;

                foreach (var (plant, prefab, output) in m_MoneyPlants)
                {
                    if (!RenewableUpkeep.TryGetPlantService(EntityManager, plant, out var currentPrefab, out var service) ||
                        currentPrefab != prefab)
                        return;

                    if (!models.TryGetValue(prefab, out var model))
                    {
                        string name = m_KnownModels.TryGetValue(prefab, out var windModel)
                            ? windModel.Name : ReadName(prefab, "Solar power plant");
                        models.Add(prefab, model = new MoneyModel { Id = prefab.Index, Name = name });
                    }
                    var (plantBase, plantCharged, wages) = upkeep.Read(plant, prefab, service);
                    model.Count++;
                    model.Upkeep += plantCharged + wages;
                    model.Output += output;
                    outputNow += output;
                    baseCost += plantBase + wages;
                    charged += plantCharged + wages;
                }
            }
            catch (Exception)
            {
                // Missing budget, trade or prefab data leaves the rest of the forecast available.
                return;
            }

            var rows = new List<MoneyModel>(models.Values);
            rows.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            // The forecast stores current output in the game electricity units used by the trade prices.
            json.WritePropertyName("money");
            json.WriteStartObject();
            json.WritePropertyName("baseUpkeep");
            json.WriteValue(baseCost);
            WriteMoneyValues(json, charged, outputNow * trade.m_ElectricityExportPrice);
            json.WritePropertyName("importValue");
            json.WriteValue(Known(outputNow * trade.m_ElectricityImportPrice));
            json.WritePropertyName("models");
            json.WriteStartArray();
            foreach (var row in rows)
            {
                json.WriteStartObject();
                json.WritePropertyName("id");
                json.WriteValue(row.Id);
                json.WritePropertyName("name");
                json.WriteValue(row.Name);
                json.WritePropertyName("count");
                json.WriteValue(row.Count);
                WriteMoneyValues(json, row.Upkeep, row.Output * trade.m_ElectricityExportPrice);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }

        private static void WriteMoneyValues(JsonTextWriter json, double upkeep, double exportValue)
        {
            json.WritePropertyName("upkeep");
            json.WriteValue(upkeep);
            json.WritePropertyName("exportValue");
            json.WriteValue(Known(exportValue));
            json.WritePropertyName("balance");
            json.WriteValue(Known(exportValue - upkeep));
        }

        private double ReadSelectedUpkeep(Entity plant)
        {
            if (!m_Loaded || m_Costs.AppliedFactor(plant) == 1f)
            {
                m_NextUpkeepRefresh = 0;
                return 0;
            }

            try
            {
                EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
                EntityManager.CompleteDependencyBeforeRO<ServiceObjectData>();
                if (!RenewableUpkeep.TryGetPlantService(EntityManager, plant, out var prefab, out var service))
                {
                    m_NextUpkeepRefresh = 0;
                    return 0;
                }

                double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                var selection = (plant, prefab, service);
                if (selection == m_UpkeepSelection && now < m_NextUpkeepRefresh)
                    return m_UpkeepSaving;

                m_UpkeepSelection = selection;
                m_NextUpkeepRefresh = now + OpenRefreshSeconds;
                m_UpkeepSaving = 0;
                if (TryReadUpkeep(out var upkeep))
                {
                    var (baseCost, charged, _) = upkeep.Read(plant, prefab, service);
                    m_UpkeepSaving = baseCost - charged;
                }
            }
            catch (Exception)
            {
                // The selected-info panel keeps its original values if the estimate is unavailable.
                m_NextUpkeepRefresh = 0;
                return 0;
            }
            return m_UpkeepSaving;
        }

#if TESTCONTROL
        private (double Base, double Charged, int GameUpkeep) ReadBudgetCheck()
        {
            m_ElectricityParameters.CompleteDependency();
            if (!m_ElectricityParameters.TryGetSingleton<ElectricityParameterData>(out var electricity) ||
                !EntityManager.Exists(electricity.m_ElectricityServicePrefab) || !TryReadUpkeep(out var upkeep))
                throw new InvalidOperationException("Electricity service or economy parameters are unavailable.");

            m_Producers.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            double baseCost = 0, charged = 0;
            using var producers = m_Producers.ToEntityArray(Allocator.Temp);
            foreach (var plant in producers)
            {
                if (!RenewableUpkeep.TryGetPlantService(EntityManager, plant, out var prefab, out var service))
                    continue;

                UpgradeUtils.TryGetCombinedComponent(EntityManager, plant, prefab, out WindPoweredData wind);
                UpgradeUtils.TryGetCombinedComponent(EntityManager, plant, prefab, out SolarPoweredData solar);
                if (wind.m_Production <= 0 && solar.m_Production <= 0)
                    continue;

                var (plantBase, plantCharged, wages) = upkeep.Read(plant, prefab, service);
                baseCost += plantBase + wages;
                charged += plantCharged + wages;
            }
            m_Budget.GetEstimatedServiceBudget(electricity.m_ElectricityServicePrefab, out int gameUpkeep);
            return (baseCost, charged, gameUpkeep);
        }
#endif
    }
}
