using System;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Buildings;
using Game.Prefabs;
using Game.UI.InGame;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class SolarInfoSection : InfoSectionBase
    {
        private const double RefreshSeconds = 1.0;
        private TurbineSystem m_Turbines;
        private ForecastSystem m_Forecast;
        private double m_NextRefresh;
        private bool m_Failed;
        private SolarPanelData? m_Solar;

        protected override string group => nameof(SolarInfoSection);
        protected override bool displayForOutsideConnections => true;
        protected override bool displayForUpgrades => false;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Forecast = World.GetOrCreateSystemManaged<ForecastSystem>();
            World.GetOrCreateSystemManaged<SelectedInfoUISystem>().AddMiddleSection(this);
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_Failed = false;
            m_NextRefresh = 0;
            base.OnGamePreload(purpose, mode);
        }

        private bool IsSelectedSolarPlant() =>
            EntityManager.HasComponent<Building>(selectedEntity) &&
            EntityManager.HasComponent<SolarPoweredData>(selectedPrefab) &&
            !EntityManager.HasComponent<WindPoweredData>(selectedPrefab) &&
            !UnderConstruction && !Destroyed;

        protected override void OnPreUpdate()
        {
            if (m_Failed)
                return;
            try
            {
                double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                if (now >= m_NextRefresh && IsSelectedSolarPlant())
                {
                    m_NextRefresh = now + RefreshSeconds;
                    RequestUpdate();
                }
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.SolarInfo);
#endif
            if (m_Failed)
                return;
            try
            {
                visible = IsSelectedSolarPlant();
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        protected override void Reset()
        {
            visible = false;
            m_Solar = null;
        }

        protected override void OnProcess()
        {
#if TESTCONTROL
            TestDiary.MarkSystem(TestDiary.DiarySystem.SolarInfo);
#endif
            if (m_Failed || m_Turbines.SaveInProgress)
                return;
            try
            {
                ReadPlant();
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        private void DisableSection(Exception exception)
        {
            m_Failed = true;
            Reset();
            Mod.Log.Error($"Solar info failed. {exception.GetType().FullName}\n" +
                new System.Diagnostics.StackTrace(exception, false));
        }

        private void ReadPlant()
        {
            m_NextRefresh = UnityEngine.Time.realtimeSinceStartupAsDouble + RefreshSeconds;
            Entity entity = selectedEntity;
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            EntityManager.CompleteDependencyBeforeRO<ElectricityProducer>();

            UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, selectedPrefab, out SolarPoweredData solar);
            int rated = math.max(0, solar.m_Production);
            bool inactive = BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
            float efficiency = ForecastSystem.ReadEfficiency(EntityManager, entity, inactive, m_Turbines);
            double? output = EntityManager.HasComponent<ElectricityProducer>(entity)
                ? m_Turbines.ReadCurrentOutput(entity, EntityManager.GetComponentData<ElectricityProducer>(entity),
                    0, rated, 0f, efficiency, TurbineSystem.StormState.Running, 0f, 0f).Solar
                : null;
            var upgrades = m_Turbines.ReadSolarUpgrades(entity, selectedPrefab);
            var settings = Mod.Options;
            bool tracking = m_Turbines.PlantTrackingEnabled(settings);
            int tracked = tracking ? upgrades.PlantRating : 0;
            m_Solar = m_Forecast.ReadSolarPanel(entity, rated, efficiency, output, tracked, false,
                upgrades.Status(settings, tracking, false, inactive), inactive, !inactive && HasMissingWorkers(entity));
        }

        private bool HasMissingWorkers(Entity entity)
        {
            if (EntityManager.HasBuffer<Efficiency>(entity))
                foreach (var factor in EntityManager.GetBuffer<Efficiency>(entity, true))
                    if (factor.m_Factor == EfficiencyFactor.NotEnoughEmployees && factor.m_Efficiency >= 0f && factor.m_Efficiency < 1f)
                        return true;
            return false;
        }

        public override void OnWriteProperties(IJsonWriter writer)
        {
            SolarPanelData.WriteProperties(writer, m_Solar);
            SolarPanelData.WriteKnown(writer, "runningCost", RunningCostSystem.IsActive(Mod.Options)
                ? 100f * (Mod.GetSystem<RunningCostSystem>()?.AppliedFactor(selectedEntity) ?? 1f) : float.NaN);
        }
    }
}
