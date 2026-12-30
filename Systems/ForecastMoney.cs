using System;
using System.Collections.Generic;
using Colossal.UI.Binding;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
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
            public int SolarCount;
            public long InstalledWind, InstalledSolar;
            public double SolarOutput, SolarUpkeep;
        }

        private (Entity Plant, Entity Prefab, Entity Service) m_UpkeepSelection;
        private double m_NextUpkeepRefresh;
        private double m_UpkeepSaving;
        private EntityQuery m_BilledElectricityBuildings;
        private ValueBinding<double> m_ElectricityFee;
        private ValueBinding<double> m_ImportPricePerMegawatt, m_ExportPricePerMegawatt;

        private void BindForecastMoney()
        {
            m_BilledElectricityBuildings = GetEntityQuery(ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<ElectricityConsumer>(), ComponentType.ReadOnly<Renter>(),
                ComponentType.ReadOnly<UpdateFrame>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            AddBinding(m_ElectricityFee = new ValueBinding<double>(Group, "electricityFee", -1));
            AddBinding(m_ImportPricePerMegawatt = new ValueBinding<double>(Group, "importPricePerMegawatt", 0));
            AddBinding(m_ExportPricePerMegawatt = new ValueBinding<double>(Group, "exportPricePerMegawatt", 0));
        }

        private void UpdateForecastPrices()
        {
            EntityManager.CompleteDependencyBeforeRO<ServiceFee>();
            double? fee = EntityManager.HasBuffer<ServiceFee>(m_City.City)
                ? Known(ServiceFeeSystem.GetFee(PlayerResource.Electricity, EntityManager.GetBuffer<ServiceFee>(m_City.City, true)))
                : null;
            m_ElectricityFee.Update(fee ?? -1);
            var (import, export) = ReadTradePrices();
            m_ImportPricePerMegawatt.Update(import * UnitsPerMegawatt);
            m_ExportPricePerMegawatt.Update(export * UnitsPerMegawatt);
        }

        private (double Import, double Export) ReadTradePrices()
        {
            m_TradeParameters.CompleteDependency();
            return m_TradeParameters.TryGetSingleton<OutsideTradeParameterData>(out var trade)
                ? (trade.m_ElectricityImportPrice, trade.m_ElectricityExportPrice) : default;
        }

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
            double charged = 0, outputNow = 0;
            double generation, cityPower, billablePower, exportPower, exportPrice;
            try
            {
                if (!TryReadUpkeep(out var upkeep))
                    return;

                EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
                EntityManager.CompleteDependencyBeforeRO<BatteryData>();
                foreach (var (plant, prefab, supplied, solar, installedWind, installedSolar) in m_MoneyPlants)
                {
                    if (!RenewableUpkeep.TryGetPlantService(EntityManager, plant, out var currentPrefab, out var service) ||
                        currentPrefab != prefab)
                        continue;

                    if (!models.TryGetValue(prefab, out var model))
                    {
                        string name = m_KnownModels.TryGetValue(prefab, out var windModel)
                            ? windModel.Name : ReadName(prefab, "Solar power plant");
                        models.Add(prefab, model = new MoneyModel { Id = prefab.Index, Name = name });
                    }
                    var (_, plantCharged, wages, solarUpkeep, _) =
                        upkeep.Read(plant, prefab, service, splitUpgrades: installedWind > 0);
                    model.Count++;
                    model.Upkeep += plantCharged + wages;
                    model.Output += supplied;
                    model.InstalledWind += installedWind;
                    model.InstalledSolar += installedWind > 0 ? installedSolar :
                        m_TurbineSystem.ReadSolarUpgrades(plant, prefab).InstalledSolar;
                    if (installedSolar > 0)
                        model.SolarCount++;
                    model.SolarOutput += solar;
                    model.SolarUpkeep += solarUpkeep;
                    outputNow += supplied;
                    charged += plantCharged + wages;
                }
                if (models.Count == 0)
                    return;
                (generation, cityPower, billablePower, exportPower) = ReadElectricitySales();
                exportPrice = ReadTradePrices().Export;
            }
            catch (Exception)
            {
                // Missing budget, trade or prefab data leaves the rest of the forecast available.
                return;
            }

            var rows = new List<MoneyModel>(models.Values);
            rows.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            json.WritePropertyName("money");
            json.WriteStartObject();
            double totalShare = generation > 0 ? outputNow / generation : 0;
            WriteMoneyValues(json, charged, totalShare * cityPower, totalShare * billablePower, totalShare * exportPower, exportPrice);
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
                WriteMegawatts(json, "installed", row.InstalledWind + row.InstalledSolar);
                double share = generation > 0 ? row.Output / generation : 0;
                WriteMoneyValues(json, row.Upkeep, share * cityPower, share * billablePower, share * exportPower, exportPrice);
                if (row.SolarCount > 0)
                {
                    double solarShare = generation > 0 ? row.SolarOutput / generation : 0;
                    WriteMoneyPart(json, "wind", row.Count, row.InstalledWind, row.Upkeep - row.SolarUpkeep,
                        share - solarShare, cityPower, billablePower, exportPower, exportPrice);
                    WriteMoneyPart(json, "solar", row.SolarCount, row.InstalledSolar, row.SolarUpkeep,
                        solarShare, cityPower, billablePower, exportPower, exportPrice);
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }

        private (double Generation, double City, double Billable, double Export) ReadElectricitySales()
        {
            Entity source = m_PowerFlow.sourceNode;
            if (!m_PowerFlow.ready || !EntityManager.HasBuffer<ConnectedFlowEdge>(source))
                return default;

            double generation = 0, otherSupply = 0;
            foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(source, true))
            {
                if (!TryReadPowerEdge(link.m_Edge, out var edge) || edge.m_Start != source || edge.m_Flow <= 0)
                    continue;
                if (EntityManager.HasComponent<TradeNode>(edge.m_End) || EntityManager.HasComponent<BatteryDischargeNode>(edge.m_End))
                    otherSupply += edge.m_Flow;
                else
                    generation += edge.m_Flow;
            }
            if (generation == 0)
                return default;

            double exported = math.min(generation, ReadGridExport());
            double fulfilled = math.max(0, m_PowerStatistics.fulfilledConsumption);
            double cityGeneration = generation - exported;
            double citySupply = cityGeneration + otherSupply;
            // Share the remaining grid supply across city load and any storage charging.
            double local = citySupply > 0 ? cityGeneration * math.min(1, fulfilled / citySupply) : 0;
            double billable = local > 0 ? ReadBillableElectricity() * (local / fulfilled) : 0;
            return (generation, local, math.min(local, billable), exported);
        }

        private double ReadGridExport()
        {
            double exported = 0;
            Entity sink = m_PowerFlow.sinkNode;
            using var connections = m_TradeNodes.ToEntityArray(Allocator.Temp);
            foreach (Entity connection in connections)
            {
                foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(connection, true))
                {
                    if (TryReadPowerEdge(link.m_Edge, out var edge) && edge.m_Start == connection && edge.m_End == sink)
                        exported += math.max(0, edge.m_Flow);
                }
            }
            return exported;
        }

        private double ReadBillableElectricity()
        {
            m_BilledElectricityBuildings.CompleteDependency();
            using var buildings = m_BilledElectricityBuildings.ToEntityArray(Allocator.Temp);
            double total = 0;
            foreach (Entity building in buildings)
            {
                // UtilityFeeSystem charges fulfilled consumption at occupied buildings and splits the bill among renters.
                if (EntityManager.GetBuffer<Renter>(building, true).Length != 0)
                    total += math.max(0, EntityManager.GetComponentData<ElectricityConsumer>(building).m_FulfilledConsumption);
            }
            return total;
        }

        private static void WriteMoneyPart(JsonTextWriter json, string name, int count, long installed, double upkeep,
            double share, double city, double billable, double export, double exportPrice)
        {
            json.WritePropertyName(name);
            json.WriteStartObject();
            json.WritePropertyName("count");
            json.WriteValue(count);
            WriteMegawatts(json, "installed", installed);
            WriteMoneyValues(json, upkeep, city == 0 ? 0 : share * city, billable == 0 ? 0 : share * billable,
                export == 0 ? 0 : share * export, exportPrice);
            json.WriteEndObject();
        }

        private static void WriteMoneyValues(JsonTextWriter json, double upkeep, double city, double billable, double export,
            double exportPrice)
        {
            json.WritePropertyName("upkeep");
            json.WriteValue(upkeep);
            WriteMegawatts(json, "cityPower", city);
            WriteMegawatts(json, "exportPower", export);
            // Utility fees settle 128 building slices per day and trade settles 2,048 samples per day.
            // At a steady load the divisors cancel when summed over the budget month.
            json.WritePropertyName("billableUnits");
            json.WriteValue(Known(billable));
            json.WritePropertyName("exportValue");
            json.WriteValue(Known(export * exportPrice));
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
                    var (baseCost, charged, _, _, _) = upkeep.Read(plant, prefab, service);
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

                var (plantBase, plantCharged, wages, _, _) = upkeep.Read(plant, prefab, service);
                baseCost += plantBase + wages;
                charged += plantCharged + wages;
            }
            m_Budget.GetEstimatedServiceBudget(electricity.m_ElectricityServicePrefab, out int gameUpkeep);
            return (baseCost, charged, gameUpkeep);
        }
#endif
    }
}
