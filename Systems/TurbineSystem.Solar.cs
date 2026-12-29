using System;
using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private sealed class MixedOutput
        {
            public WindSite Site;
            public TurbineWind Wind;
            public float2 ProductionWind;
            public float? Sun;
        }

        private readonly Dictionary<Entity, MixedOutput> m_MixedOutput = new Dictionary<Entity, MixedOutput>();
        private readonly Dictionary<Entity, float?> m_StormRotorFactors = new Dictionary<Entity, float?>();
        private readonly List<Entity> m_RestoredStormRotors = new List<Entity>();
        private float m_MixedSun = float.NaN;
        private bool m_MixedOutputFailed;
        private bool m_StormRotorFailed;

        internal bool MixedOutputFailed => m_MixedOutputFailed;

        private void TrackMixedOutput(WindSite site, TurbineWind wind)
        {
            if (!m_MixedOutput.TryGetValue(site.Entity, out var output))
                m_MixedOutput.Add(site.Entity, output = new MixedOutput());
            output.Site = site;
            output.Wind = wind;
            output.ProductionWind = site.Wind;
            output.Sun = null;
        }

        internal void RefreshMixedOutput(bool forProduction = true)
        {
            RestoreStormRotorFactors();
            RestoreOutputFactorsAfterSave();
            if (m_MixedOutput.Count == 0 || m_MixedOutputFailed)
                return;

            try
            {
                m_MixedSun = m_Weather.CurrentSolarFraction(forProduction);
                var map = WindSystemExtension.ReadWindMap(m_Wind);
                foreach (var entry in m_MixedOutput)
                {
                    var entity = entry.Key;
                    var output = entry.Value;
                    var site = output.Site;
                    if (m_OutputFactorsToRestore.ContainsKey(entity) || m_StormRotorFactors.ContainsKey(entity))
                        continue;
                    if (!CanWriteMixedOutput(entity))
                    {
                        ReleaseOutputFactor(entity);
                        continue;
                    }

                    // PowerPlantAI reads the current map. Keep the shadow, gust and storm state from our wind update.
                    output.ProductionWind = WindSystemExtension.MeasureWindVector(site.Position, map);
                    output.Sun = m_MixedSun;
                    var storm = GetStormState(entity);
                    float factor = MixedFactor(site, output.ProductionWind, output.Wind, storm.Factor, m_MixedSun);
                    if (factor == 1f)
                        ReleaseOutputFactor(entity);
                    else
                        SetOutputFactor(entity, factor, storm.Factor < 1f);
                }
            }
            catch (Exception e)
            {
                m_MixedOutputFailed = true;
                var cleanup = new Cleanup();
                cleanup.Record("separate turbine solar output", e, error =>
                {
                    Mod.Log.Error($"Separate turbine solar output failed. {error}");
                    Mod.Notify(NoticeKind.Failure, "Separate turbine solar output was turned off after an error.");
                });
                foreach (var entry in m_MixedOutput)
                {
                    var entity = entry.Key;
                    var site = entry.Value.Site;
                    var wind = entry.Value.Wind;
                    var storm = GetStormState(entity);
                    try
                    {
                        if (!CanWriteMixedOutput(entity))
                            ReleaseOutputFactor(entity);
                        else if (m_OutputFactorsToRestore.ContainsKey(entity) || m_StormRotorFactors.ContainsKey(entity))
                        {
                            QueueOutputRestoration(entity, reapply: true, storm.Factor * wind.OutputFactor(site.Rated));
                            m_SettingsUpdatePending = true;
                        }
                        else
                            ApplyOrdinaryOutput(site, wind, storm);
                    }
                    catch (Exception fallbackError)
                    {
                        m_SettingsUpdatePending = true;
                        cleanup.Record("ordinary turbine limit", fallbackError);
                    }
                }
                m_MixedOutput.Clear();
                cleanup.Report("Falling back to ordinary turbine output");
            }
        }

        private bool CanWriteMixedOutput(Entity entity) =>
            EntityManager.HasBuffer<Efficiency>(entity) && EntityManager.HasComponent<Building>(entity) &&
            !EntityManager.HasComponent<Deleted>(entity) &&
            !BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);

        private static float MixedFactor(WindSite site, float2 vector, TurbineWind sampled, float storm, float sun)
        {
            var wind = new TurbineWind(math.length(vector), sampled.Deficit, sampled.Gust, sampled.Difference);
            float ordinary = storm * wind.OutputFactor(site.Rated);
            float adjusted = wind.Fraction(site.Rated);
            if (site.Production <= 0 || !math.isfinite(sun) || sun <= 0f || !math.isfinite(adjusted))
                return ordinary;

            var rated = new WindPoweredData { m_Production = site.Production, m_MaximumWind = site.Rated };
            float baseline = PowerPlantAISystem.GetWindProduction(rated, new Wind { m_Wind = vector }, 1f).x;
            double solar = site.SolarProduction * (double)sun;
            double total = baseline + solar;
            if (!math.isfinite(total) || total <= 1e-6)
                return ordinary;

            return (float)((site.Production * (double)adjusted * storm + solar) / total);
        }

        internal (double Wind, double Solar, double FloorLeak, double Chargeable) ReadCurrentOutput(Entity entity,
            ElectricityProducer producer, int ratedWind, int ratedSolar, float windFraction, float efficiency,
            StormState storm, float clearSun, float solarFraction)
        {
            double measured = math.max(0, producer.m_Capacity);
            if (efficiency == 0f || measured == 0)
                return default;
            if (ratedWind <= 0)
            {
                double solar = math.min(measured, ratedSolar);
                return (0, solar, 0, solar);
            }

            bool floor = storm.Factor < 1f && HasStormBatteryFloor(entity);
            if (ratedSolar <= 0)
                return floor ? (0, 0, math.min(measured, 0.01 * ratedWind), 0) :
                    storm.Factor == 0f ? default : (measured, 0, 0, measured);

            bool mixed = m_MixedOutput.TryGetValue(entity, out var output);
            if (mixed)
            {
                var wind = new TurbineWind(math.length(output.ProductionWind), output.Wind.Deficit, output.Wind.Gust, output.Wind.Difference);
                windFraction = wind.Fraction(output.Site.Rated);
                solarFraction = output.Sun ?? solarFraction;
                mixed = math.isfinite(solarFraction) && math.isfinite(windFraction);
            }
            if (!mixed && storm.Factor == 1f && !floor)
            {
                // Preserve the 1.1 clear-sky split when no separate wind adjustment is in effect.
                double wind = ratedWind * (double)windFraction * efficiency;
                if (!math.isfinite(clearSun) || !math.isfinite(efficiency))
                    return (double.NaN, double.NaN, 0, measured);
                double limit = math.min(ratedSolar, ratedSolar * (double)efficiency * math.saturate(clearSun));
                double chargeable = math.min(measured, ratedWind + limit);
                if (!math.isfinite(wind))
                    return (double.NaN, double.NaN, 0, chargeable);
                double solar = math.clamp(measured - math.min(wind, ratedWind), 0, limit);
                return (math.min(measured - solar, ratedWind), solar, 0, chargeable);
            }
            if (!mixed)
                // The ordinary fallback limits the entire plant.
                solarFraction *= storm.Factor;

            double availableSolar = ratedSolar * (double)solarFraction * efficiency;
            if (!math.isfinite(availableSolar))
                availableSolar = 0;
            availableSolar = math.clamp(availableSolar, 0, ratedSolar);
            if (floor || storm.Factor == 0f)
            {
                double solar = math.min(measured, availableSolar);
                double leak = floor ? math.min(measured - solar, 0.01 * (ratedWind + (double)ratedSolar)) : 0;
                return (0, solar, leak, solar);
            }
            if (!mixed)
            {
                double solar = math.min(measured, availableSolar);
                return (measured - solar, solar, 0, measured);
            }

            // Both shares use the same production inputs. A previous producer reading can only lower this estimate.
            double availableWind = ratedWind * (double)windFraction * efficiency * storm.Factor;
            if (!math.isfinite(availableWind))
                return (double.NaN, double.NaN, 0, measured);
            double total = availableWind + availableSolar;
            double scale = total > 0 ? math.min(1, measured / total) : 0;
            return (availableWind * scale, availableSolar * scale, 0, total * scale);
        }

        // Procedural rotor speeds are shared by every instance of a mesh. Object interpolation
        // needs a per-turbine zero for storm stops that leave solar production or battery efficiency.
        internal void StopStormRotors()
        {
            if (SaveInProgress)
                return;

            RestoreStormRotorFactors();
            if (!HasStormLimits || m_StormRotorFailed)
                return;

            try
            {
                bool completed = false;
                foreach (var entry in m_StormLimits)
                {
                    var entity = entry.Key;
                    if (!entry.Value.State.Stopped || m_StormRotorFactors.ContainsKey(entity))
                        continue;

                    bool mixed = m_MixedOutput.ContainsKey(entity);
                    bool battery = m_OutputFactors.TryGetValue(entity, out var output) && output.BatteryFloor;
                    if (!mixed && !battery)
                        continue;

                    if (!completed)
                    {
                        EntityManager.CompleteDependencyBeforeRO<Building>();
                        EntityManager.CompleteDependencyBeforeRO<Efficiency>();
                        completed = true;
                    }
                    if (!CanWriteMixedOutput(entity) || EntityManager.HasComponent<Temp>(entity))
                        continue;

                    var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
                    float? original = ReadDisabledFactor(buffer, out int index);
                    if ((!mixed && original != output.Written) || RoundedEfficiency(original ?? 1f, OtherEfficiency(buffer)) < 1f)
                        continue;
                    m_StormRotorFactors.Add(entity, original);
                    WriteDisabledFactor(entity, index, 0f);
                }
            }
            catch (Exception e)
            {
                var cleanup = new Cleanup();
                cleanup.Run("storm rotor efficiency", () => RestoreStormRotorFactors(cleanup));
                cleanup.Record("storm rotor stop", e, DisableStormRotorStop);
                cleanup.Report("Disabling storm rotor stop");
            }
        }

        internal void RestoreStormRotorFactors(Cleanup cleanup = null)
        {
            if (m_StormRotorFactors.Count == 0)
                return;
            try
            {
                EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            }
            catch (Exception e)
            {
                ReportStormRotorRestoreFailure(e, cleanup);
                return;
            }

            Exception failure = null;
            foreach (var entry in m_StormRotorFactors)
            {
                try
                {
                    var entity = entry.Key;
                    if (EntityManager.HasBuffer<Efficiency>(entity))
                    {
                        var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
                        if (ReadDisabledFactor(buffer, out int index) == 0f)
                            WriteDisabledFactor(entity, index, entry.Value);
                    }
                    m_RestoredStormRotors.Add(entity);
                }
                catch (Exception e)
                {
                    failure ??= e;
                }
            }
            foreach (var entity in m_RestoredStormRotors)
                m_StormRotorFactors.Remove(entity);
            m_RestoredStormRotors.Clear();

            if (failure != null)
                ReportStormRotorRestoreFailure(failure, cleanup);
        }

        private void ReportStormRotorRestoreFailure(Exception error, Cleanup cleanup)
        {
            if (cleanup != null)
            {
                cleanup.Record("storm rotor efficiency restoration", error);
                cleanup.Record("storm rotor stop", error, DisableStormRotorStop);
            }
            else
                DisableStormRotorStop(error);
        }

        private void DisableStormRotorStop(Exception error)
        {
            if (m_StormRotorFailed)
                return;
            m_StormRotorFailed = true;
            Mod.Log.Error($"Storm rotor stop failed. {error}");
            Mod.Notify(NoticeKind.Failure, "Storm rotor animation control was turned off after an error.");
        }
    }

    public partial class StormRotorStopSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            var interpolation = World.GetExistingSystemManaged<ObjectInterpolateSystem>();
            if (interpolation?.Enabled == true && interpolation.ShouldRunSystem())
                World.GetExistingSystemManaged<TurbineSystem>()?.StopStormRotors();
        }
    }

    public partial class StormRotorRestoreSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            var turbines = World.GetExistingSystemManaged<TurbineSystem>();
            if (turbines?.SaveInProgress == false)
                turbines.RestoreStormRotorFactors();
        }
    }
}
