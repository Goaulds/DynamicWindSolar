using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        internal struct SolarUpgrades
        {
            internal int PlantRating, AssistRating;
            internal long InstalledSolar, InactiveWindRating;
            internal bool TrackerInstalled, TrackerEnabled, HasPanels;
            internal SolarPoweredData Combined;
            internal WindPoweredData CombinedWind;

            internal string Status(Settings settings, bool trackingEnabled, bool turbine, bool inactive) =>
                !(turbine ? TrackerInstalled : PlantRating > 0) ? string.Empty :
                inactive ? Localization.TrackerInactive :
                settings?.SunTracking != true ? Localization.TrackerOff :
                !trackingEnabled ? Localization.TrackerFailed :
                turbine && AssistRating == 0 ? Localization.TrackerNeedsAssist :
                turbine && !TrackerEnabled ? Localization.TrackerInactive : Localization.TrackerActive;
        }

        private enum SolarUpgradeKind { Other, Tracker, PlantTracker, Assist }

        private EntityQuery m_SolarBuildings;
        private readonly Dictionary<Entity, SolarUpgradeKind> m_SolarUpgradePrefabs = new Dictionary<Entity, SolarUpgradeKind>();
        private readonly Dictionary<Entity, SolarUpgrades> m_SolarUpgradeSnapshots = new Dictionary<Entity, SolarUpgrades>();
        private HashSet<Entity> m_TrackedSolarPlants = new HashSet<Entity>();
        private HashSet<Entity> m_NextTrackedSolarPlants = new HashSet<Entity>();
        private bool m_PlantTrackingFailed;

        private void CreateSolarBuildingQuery()
        {
            m_SolarBuildings = GetEntityQuery(
                ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<ElectricityProducer>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Efficiency>(),
                ComponentType.Exclude<Game.Buildings.ServiceUpgrade>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        private SolarUpgradeKind ReadSolarUpgradeKind(Entity prefab)
        {
            if (m_SolarUpgradePrefabs.TryGetValue(prefab, out var kind))
                return kind;
            if (!m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var asset))
                return SolarUpgradeKind.Other;
            kind = asset.name switch
            {
                SolarTrackerPrefabSystem.Tracker => SolarUpgradeKind.Tracker,
                SolarTrackerPrefabSystem.PlantTracker => SolarUpgradeKind.PlantTracker,
                SolarTrackerPrefabSystem.SolarAssist => SolarUpgradeKind.Assist,
                _ => SolarUpgradeKind.Other
            };
            m_SolarUpgradePrefabs.Add(prefab, kind);
            return kind;
        }

        private void CompleteSolarUpgradeReads()
        {
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
        }

        private SolarUpgrades ReadSolarUpgradeSnapshot(Entity entity, Entity prefab)
        {
            if (!m_SolarUpgradeSnapshots.TryGetValue(entity, out var upgrades))
                m_SolarUpgradeSnapshots.Add(entity, upgrades = ReadSolarUpgrades(entity, prefab, includeWind: true));
            return upgrades;
        }

        /// <summary>True for a turbine with neither Solar Assist nor a Solar Tracker.</summary>
        internal bool CanAddOnlyAssist(Entity turbine)
        {
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            if (!EntityManager.HasBuffer<InstalledUpgrade>(turbine))
                return true;
            foreach (var installed in EntityManager.GetBuffer<InstalledUpgrade>(turbine, true))
                if (EntityManager.HasComponent<PrefabRef>(installed.m_Upgrade) && !EntityManager.HasComponent<Deleted>(installed.m_Upgrade) &&
                    ReadSolarUpgradeKind(EntityManager.GetComponentData<PrefabRef>(installed.m_Upgrade).m_Prefab) is SolarUpgradeKind.Assist or SolarUpgradeKind.Tracker)
                    return false;
            return true;
        }

        internal SolarUpgrades ReadSolarUpgrades(Entity entity, Entity prefab, bool includeWind = false)
        {
            var upgrades = new SolarUpgrades();
            if (EntityManager.HasComponent<SolarPoweredData>(prefab))
            {
                upgrades.Combined = EntityManager.GetComponentData<SolarPoweredData>(prefab);
                upgrades.InstalledSolar = math.max(0, upgrades.Combined.m_Production);
                upgrades.HasPanels = upgrades.Combined.m_Production > 0;
            }
            bool turbine = includeWind && EntityManager.HasComponent<WindPoweredData>(prefab);
            if (turbine)
                upgrades.CombinedWind = EntityManager.GetComponentData<WindPoweredData>(prefab);
            if (!EntityManager.HasBuffer<InstalledUpgrade>(entity))
                return upgrades;

            bool deletingUpgrade = false;
            foreach (var installed in EntityManager.GetBuffer<InstalledUpgrade>(entity, true))
            {
                Entity upgrade = installed.m_Upgrade;
                if (!EntityManager.HasComponent<PrefabRef>(upgrade))
                    continue;
                if (EntityManager.HasComponent<Deleted>(upgrade))
                {
                    deletingUpgrade = true;
                    continue;
                }
                Entity upgradePrefab = EntityManager.GetComponentData<PrefabRef>(upgrade).m_Prefab;
                var kind = ReadSolarUpgradeKind(upgradePrefab);
                bool active = !BuildingUtils.CheckOption(installed, BuildingOption.Inactive);
                if (kind == SolarUpgradeKind.Tracker)
                {
                    upgrades.TrackerInstalled = true;
                    upgrades.TrackerEnabled |= active;
                }
                if (turbine && EntityManager.HasComponent<WindPoweredData>(upgradePrefab))
                {
                    var wind = EntityManager.GetComponentData<WindPoweredData>(upgradePrefab);
                    if (active)
                        upgrades.CombinedWind.Combine(wind);
                    else
                        upgrades.InactiveWindRating += math.max(0, wind.m_Production);
                }
                if (EntityManager.HasComponent<SolarPoweredData>(upgradePrefab))
                {
                    var solar = EntityManager.GetComponentData<SolarPoweredData>(upgradePrefab);
                    int rated = math.max(0, solar.m_Production);
                    upgrades.InstalledSolar += rated;
                    upgrades.HasPanels |= rated > 0;
                    if (!active)
                        continue;
                    upgrades.Combined.Combine(solar);
                    if (kind == SolarUpgradeKind.PlantTracker)
                        upgrades.PlantRating += rated;
                    else if (kind == SolarUpgradeKind.Assist)
                        upgrades.AssistRating += rated;
                }
            }
            if (deletingUpgrade)
            {
                // Use the game's combined ratings while a deleted upgrade is still installed.
                UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out upgrades.Combined);
                upgrades.HasPanels |= upgrades.Combined.m_Production > 0;
                if (turbine)
                    UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out upgrades.CombinedWind);
            }
            return upgrades;
        }

        internal bool PlantTrackingEnabled(Settings settings) => settings?.SunTracking == true && !m_PlantTrackingFailed;

        internal bool TurbineTrackingEnabled(Settings settings) => settings?.SunTracking == true && !m_MixedOutputFailed;

        internal int TrackedAssistRating(Settings settings, SolarUpgrades upgrades) =>
            TurbineTrackingEnabled(settings) && upgrades.TrackerEnabled ? upgrades.AssistRating : 0;

        private void RefreshPlantTracking(Settings settings, SolarLight light, bool forProduction)
        {
            try
            {
                bool tracking = PlantTrackingEnabled(settings);
                if (tracking || PanelSnowEnabled(settings, turbine: false))
                {
                    CompleteSolarUpgradeReads();
                    m_SolarBuildings.CompleteDependency();
                    using var buildings = m_SolarBuildings.ToEntityArray(Allocator.Temp);
                    foreach (Entity entity in buildings)
                    {
                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                        if (!EntityManager.HasComponent<SolarPoweredData>(prefab) ||
                            EntityManager.HasComponent<WindPoweredData>(prefab) || !CanWriteMixedOutput(entity))
                            continue;
                        float cover = ReadPanelSnow(entity, turbine: false);
                        if (!tracking && cover <= 0f)
                            continue;
                        var upgrades = ReadSolarUpgradeSnapshot(entity, prefab);
                        int rated = upgrades.Combined.m_Production;
                        int tracked = tracking ? upgrades.PlantRating : 0;
                        if (rated <= 0 || (tracked <= 0 && cover <= 0f))
                            continue;

                        ApplyPlantSolarFactor(entity, rated, tracked, light, cover, forProduction);
                    }
                }
            }
            catch (Exception e)
            {
                m_PlantTrackingFailed = true;
                m_TrackedSolarPlants.UnionWith(m_NextTrackedSolarPlants);
                m_NextTrackedSolarPlants.Clear();
                Mod.Log.Error($"Solar plant tracking failed. {e}");
            }
            foreach (Entity entity in m_TrackedSolarPlants)
                if (!m_NextTrackedSolarPlants.Contains(entity))
                    ReleaseOutputFactor(entity);
            (m_TrackedSolarPlants, m_NextTrackedSolarPlants) = (m_NextTrackedSolarPlants, m_TrackedSolarPlants);
            m_NextTrackedSolarPlants.Clear();
        }

        private void ApplyPlantSolarFactor(Entity entity, int rated, int tracked, SolarLight light, float cover, bool forProduction)
        {
            // The cloud term cancels in the ratio.
            float baseline = light.Fixed > 0f ? SolarSnow.Factor(cover) : 1f;
            float factor = PlantSolarFactor(light, TrackingShare(tracked, rated), baseline);
            if (baseline != 1f || (forProduction && factor != 1f))
            {
                m_NextTrackedSolarPlants.Add(entity);
                ApplySolarOutputFactor(entity, baseline, factor, cover > 0f, forProduction);
            }
#if TESTCONTROL
            if (forProduction && tracked > 0)
                TrackSolarLog(entity, light, light.K.Plant, factor);
#endif
        }

        internal static float PlantSolarFactor(SolarLight light, float share, float snowFactor) => light.Fixed > 0f
            ? math.min(SolarLight.MaxTrackingFactor, light.Combined(share, turbine: false) / light.Fixed) * snowFactor : 1f;

        internal static float TrackingShare(int tracked, int rated) => rated > 0 ? math.saturate(tracked / (float)rated) : 0f;

#if TESTCONTROL
        private readonly Dictionary<Entity, long> m_TrackingLoggedHours = new Dictionary<Entity, long>();
        private readonly List<(Entity Entity, SolarLight Light, float K, float Factor)> m_TrackingLogs =
            new List<(Entity, SolarLight, float, float)>();

        private void TrackSolarLog(Entity entity, SolarLight light, float k, float factor)
        {
            long hour = m_Weather.GameHour;
            if (m_TrackingLoggedHours.TryGetValue(entity, out long logged) && logged == hour)
                return;
            m_TrackingLoggedHours[entity] = hour;
            m_TrackingLogs.Add((entity, light, k, factor));
        }

        internal void PollTrackingLog()
        {
            if (m_TrackingLogs.Count == 0)
                return;
            try
            {
                EntityManager.CompleteDependencyBeforeRO<ElectricityProducer>();
                foreach (var (entity, light, k, factor) in m_TrackingLogs)
                {
                    if (!EntityManager.HasComponent<ElectricityProducer>(entity))
                        continue;
                    int output = EntityManager.GetComponentData<ElectricityProducer>(entity).m_Capacity;
                    Mod.Log.Info(FormattableString.Invariant(
                        $"Test control | solar tracking {entity.Index}:{entity.Version} | s={light.Sine:F5}, I={light.Intensity:F5}, k={k:F5}, factor={factor:F5}, output={output / ForecastSystem.UnitsPerMegawatt:F3} MW."));
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Test control | solar tracking output unavailable: {e.Message}");
            }
            finally
            {
                m_TrackingLogs.Clear();
            }
        }
#endif
    }
}
