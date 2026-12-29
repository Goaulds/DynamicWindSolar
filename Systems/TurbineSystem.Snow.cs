using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private readonly SolarSnow.Weather[] m_SnowHistory = new SolarSnow.Weather[SolarSnow.StepsPerDay];
        private Dictionary<Entity, float> m_PanelSnow = new Dictionary<Entity, float>();
        private Dictionary<Entity, float> m_NextPanelSnow = new Dictionary<Entity, float>();
        private uint? m_SnowFrame;
        private float m_AverageSnow;
        private bool m_SnowAnnounced;
        private bool m_InitialSnowWarningQueued;
        private bool m_SnowFailed;
#if TESTCONTROL
        private long? m_SnowLogHour;
#endif

        internal bool PanelSnowEnabled(Settings settings, bool turbine) =>
            settings?.SnowOnSolarPanels == true && !m_SnowFailed && !(turbine && m_MixedOutputFailed);

        internal float ReadPanelSnow(Entity entity, bool turbine) =>
            PanelSnowEnabled(Mod.Options, turbine) && m_PanelSnow.TryGetValue(entity, out float cover) ? cover : 0f;

        internal float ReadPanelHeight(Entity entity)
        {
            EntityManager.CompleteDependencyBeforeRO<Transform>();
            return EntityManager.HasComponent<Transform>(entity)
                ? EntityManager.GetComponentData<Transform>(entity).m_Position.y : float.NaN;
        }

        private void ResetPanelSnow()
        {
            m_PanelSnow.Clear();
            m_NextPanelSnow.Clear();
            m_SnowFrame = null;
            m_AverageSnow = 0f;
            m_SnowAnnounced = false;
#if TESTCONTROL
            m_SnowLogHour = null;
#endif
        }

        private void RefreshPanelSnow(Settings settings)
        {
            if (!PanelSnowEnabled(settings, turbine: false) || !m_Weather.Loaded)
                return;
            try
            {
                UpdatePanelSnow(settings, m_Simulation.frameIndex);
            }
            catch (Exception e)
            {
                m_SnowFailed = true;
                ResetPanelSnow();
                Mod.Log.Error($"Solar panel snow failed. {e}");
            }
        }

        private void UpdatePanelSnow(Settings settings, uint frame)
        {
            if (m_SnowFrame is uint previousFrame)
            {
                if (frame < previousFrame)
                    ResetPanelSnow();
                else if (frame - previousFrame < UpdateInterval)
                    return;
            }

            var live = m_Weather.ReadLiveSolarSnow();
            bool initialize = !m_SnowFrame.HasValue;
            if (initialize)
                m_Weather.ReadSolarSnowHistory(m_SnowHistory);
            double hours = initialize ? 0 : (frame - m_SnowFrame.Value) * (24.0 / WindSystemExtension.FramesPerDay);
#if TESTCONTROL
            float? forced = TestControl.TakeSnowCover();
            long logHour = m_Weather.GameHour;
            bool log = logHour != m_SnowLogHour;
            m_SnowLogHour = logHour;
#endif
            CompleteSolarUpgradeReads();
            m_NextPanelSnow.Clear();
            double total = 0;
            bool snowing = false;
            foreach (var (building, prefabRef, transform, entity) in
                SystemAPI.Query<RefRO<Building>, RefRO<PrefabRef>, RefRO<Transform>>()
                    .WithAll<ElectricityProducer>().WithNone<Game.Buildings.ServiceUpgrade, Deleted, Temp>().WithEntityAccess())
            {
                Entity prefab = prefabRef.ValueRO.m_Prefab;
                bool standalone = EntityManager.HasComponent<SolarPoweredData>(prefab) &&
                    !EntityManager.HasComponent<WindPoweredData>(prefab);
                if (!standalone && !PanelSnowEnabled(settings, turbine: true))
                    continue;
                var upgrades = ReadSolarUpgradeSnapshot(entity, prefab);
                if (!upgrades.HasPanels)
                    continue;

                int tracked = standalone
                    ? (PlantTrackingEnabled(settings) ? upgrades.PlantRating : 0)
                    : TrackedAssistRating(settings, upgrades);
                bool active = !BuildingUtils.CheckOption(building.ValueRO, BuildingOption.Inactive);
                float correction = m_Weather.SnowHeightCorrection(transform.ValueRO.m_Position.y);
                float cover = 0f;
                if (initialize)
                    foreach (var sample in m_SnowHistory)
                        cover = sample.Advance(cover, SolarSnow.StepHours, correction, tracked > 0 && active);
                else if (m_PanelSnow.TryGetValue(entity, out float previous))
                    cover = live.Advance(previous, hours, correction, tracked > 0 && active);
#if TESTCONTROL
                cover = forced ?? cover;
                if (log)
                    Mod.Log.Info(FormattableString.Invariant(
                        $"Test control | panel snow {entity.Index}:{entity.Version} | cover={cover:F4}, temp={live.Temperature - correction:F2}, precipitation={live.Precipitation:F4}, factor={SolarSnow.Factor(cover):F4}."));
#endif
                m_NextPanelSnow.Add(entity, cover);
                total += cover;
                snowing |= live.Snowing(correction);
            }

            (m_PanelSnow, m_NextPanelSnow) = (m_NextPanelSnow, m_PanelSnow);
            m_NextPanelSnow.Clear();
            m_SnowFrame = frame;
            float average = m_PanelSnow.Count > 0 ? (float)(total / m_PanelSnow.Count) : 0f;
            bool initialWarning = initialize && !m_InitialSnowWarningQueued;
            if (settings.ShowNotifications && average > 0.5f &&
                (initialWarning || (!initialize && snowing && !m_SnowAnnounced && m_AverageSnow <= 0.5f)))
            {
                m_InitialSnowWarningQueued |= initialWarning;
                m_SnowAnnounced = true;
                Mod.Notify(initialWarning ? NoticeKind.InitialSnow : NoticeKind.Snow, "Snow is covering solar panels.");
            }
            else if (!snowing)
                m_SnowAnnounced = false;
            m_AverageSnow = average;
        }
    }
}
