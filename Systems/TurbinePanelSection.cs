using System;
using Game.Buildings;
using Game.Prefabs;
using Game.UI.InGame;

namespace DynamicWindSolar.Systems
{
    public abstract partial class TurbinePanelSection : InfoSectionBase
    {
        protected abstract TurbineInfoSection Readings { get; }
        protected override bool displayForOutsideConnections => true;
        protected override bool displayForUpgrades => true;

        private bool CanDisplay() =>
            EntityManager.HasComponent<Building>(selectedEntity) &&
            EntityManager.HasComponent<WindPoweredData>(selectedPrefab) &&
            !UnderConstruction && !Destroyed;

        protected override void OnPreUpdate()
        {
            if (FeatureFailures.Disabled(Feature.TurbinePanel))
                return;
            try
            {
                if (Readings.ShouldRefresh(selectedEntity, selectedPrefab, CanDisplay()))
                    RequestUpdate();
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        protected override void OnUpdate()
        {
            if (FeatureFailures.Disabled(Feature.TurbinePanel))
            {
                Reset();
                return;
            }
            try
            {
                Readings.Select(selectedEntity, selectedPrefab);
                visible = CanDisplay();
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        protected override void OnProcess()
        {
            if (FeatureFailures.Disabled(Feature.TurbinePanel))
                return;
            try
            {
                if (CanDisplay())
                    Readings.RefreshReadings(selectedEntity, selectedPrefab);
            }
            catch (Exception e)
            {
                DisableSection(e);
            }
        }

        protected override void Reset() => visible = false;

        private void DisableSection(Exception exception)
        {
            Reset();
            Readings.ClearReadings();
            if (FeatureFailures.Record(Feature.TurbinePanel, exception))
                FeatureFailures.Notify(Feature.TurbinePanel);
        }
    }
}
