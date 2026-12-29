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

        private Entity m_UpkeepSelection;
        private double m_NextUpkeepRefresh;
        private double m_UpkeepSaving;

        private RenewableUpkeep ReadUpkeep()
        {
            m_EconomyParameters.CompleteDependency();
            return new RenewableUpkeep(EntityManager, m_City.City, m_Budget, m_Costs,
                GetBufferLookup<Game.Companies.Employee>(true), m_EconomyParameters.GetSingleton<EconomyParameterData>());
        }

        private void WriteMoney(JsonTextWriter json)
        {
            if (m_MoneyPlants.Count == 0)
                return;

            var models = new Dictionary<Entity, MoneyModel>();
            double baseCost = 0, charged = 0;
            OutsideTradeParameterData trade;
            try
            {
                m_TradeParameters.CompleteDependency();
                trade = m_TradeParameters.GetSingleton<OutsideTradeParameterData>();
                if (!math.isfinite(trade.m_ElectricityExportPrice) || !math.isfinite(trade.m_ElectricityImportPrice))
                    return;

                var upkeep = ReadUpkeep();
                foreach (var (plant, prefab, output) in m_MoneyPlants)
                {
                    if (!models.TryGetValue(prefab, out var model))
                    {
                        string name = m_KnownModels.TryGetValue(prefab, out var windModel)
                            ? windModel.Name : ReadName(prefab, "Solar power plant");
                        models.Add(prefab, model = new MoneyModel { Id = prefab.Index, Name = name });
                    }
                    var (plantBase, plantCharged, wages) = upkeep.Read(plant, prefab);
                    model.Count++;
                    model.Upkeep += plantCharged + wages;
                    model.Output += output;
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
            double outputNow = m_UnknownNowWind || m_UnknownNowSolar ? double.NaN : m_NowWind + m_NowSolar;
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

            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (plant == m_UpkeepSelection && now < m_NextUpkeepRefresh)
                return m_UpkeepSaving;

            m_UpkeepSelection = plant;
            m_NextUpkeepRefresh = now + OpenRefreshSeconds;
            m_UpkeepSaving = 0;
            try
            {
                var (baseCost, charged, _) = ReadUpkeep().Read(plant, EntityManager.GetComponentData<PrefabRef>(plant).m_Prefab);
                m_UpkeepSaving = baseCost - charged;
            }
            catch (Exception)
            {
                // The selected-info panel keeps its original values if the estimate is unavailable.
            }
            return m_UpkeepSaving;
        }

#if TESTCONTROL
        private (double Base, double Charged, int GameUpkeep) ReadBudgetCheck()
        {
            m_ElectricityParameters.CompleteDependency();
            Entity service = m_ElectricityParameters.GetSingleton<ElectricityParameterData>().m_ElectricityServicePrefab;
            var upkeep = ReadUpkeep();
            m_Producers.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            double baseCost = 0, charged = 0;
            using var producers = m_Producers.ToEntityArray(Allocator.Temp);
            foreach (var plant in producers)
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(plant).m_Prefab;
                UpgradeUtils.TryGetCombinedComponent(EntityManager, plant, prefab, out WindPoweredData wind);
                UpgradeUtils.TryGetCombinedComponent(EntityManager, plant, prefab, out SolarPoweredData solar);
                if (wind.m_Production <= 0 && solar.m_Production <= 0)
                    continue;

                var (plantBase, plantCharged, wages) = upkeep.Read(plant, prefab);
                baseCost += plantBase + wages;
                charged += plantCharged + wages;
            }
            m_Budget.GetEstimatedServiceBudget(service, out int gameUpkeep);
            return (baseCost, charged, gameUpkeep);
        }
#endif
    }
}
