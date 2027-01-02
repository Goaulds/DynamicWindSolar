using System;
using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Notifications;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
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
            public (float ClearSun, float Transmission, float Snow) SolarWeather;
            public bool BatteryFloor;
        }

        private readonly Dictionary<Entity, MixedOutput> m_MixedOutput = new Dictionary<Entity, MixedOutput>();
        private readonly Dictionary<Entity, (int Rated, int Tracked, double Gain)> m_TrackerGains =
            new Dictionary<Entity, (int, int, double)>();
        private (bool Tracking, bool Snow, bool PassingClouds, bool SeasonalSunshine, int OvercastLoss, bool WeatherFronts)
            m_TrackerGainSettings;
        private readonly Dictionary<Entity, (float Baseline, bool ProtectBattery)> m_TrackingFactorsToRestore =
            new Dictionary<Entity, (float, bool)>();
        private readonly List<Entity> m_RestoredTrackingFactors = new List<Entity>();
        private readonly Dictionary<Entity, (float? Production, float? Visual)> m_RotorFactorsToRestore = new();
        private readonly List<Entity> m_RestoredRotorFactors = new List<Entity>();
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
            var settings = Mod.Options;
            InvalidateTrackerGains(settings, forProduction);
            RestoreRotorFactors();
            RestoreOutputFactorsAfterSave();
            RestoreTrackingFactors();
            // Read live membership once per refresh, even if a paused edit leaves the frame unchanged.
            m_SolarUpgradeSnapshots.Clear();
            RefreshPanelSnow(settings);
            bool tracking = settings?.SunTracking == true;
            var light = m_Weather.CurrentSolarLight(tracking);
            RefreshPlantTracking(settings, light, forProduction);
            if (m_MixedOutput.Count == 0 || m_MixedOutputFailed)
                return;

            try
            {
                CompleteSolarUpgradeReads();
                float transmission = light.Fixed > 0f ? m_Weather.ApplySolarCover(1f, forProduction) : 1f;
                m_MixedSun = light.Fixed * transmission;
                float? productionSun = null;
                var map = WindSystemExtension.ReadWindMap(m_Wind);
                foreach (var entry in m_MixedOutput)
                {
                    var entity = entry.Key;
                    var output = entry.Value;
                    if (m_OutputFactorsToRestore.ContainsKey(entity) || m_RotorFactorsToRestore.ContainsKey(entity) ||
                        m_TrackingFactorsToRestore.ContainsKey(entity))
                        continue;
                    if (!CanWriteMixedOutput(entity) || !EntityManager.HasComponent<PrefabRef>(entity))
                    {
                        output.Sun = null;
                        ReleaseOutputFactor(entity);
                        continue;
                    }

                    // Refresh ratings from installed upgrades. The last wind scan can predate an upgrade edit.
                    var site = output.Site;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    var upgrades = ReadSolarUpgradeSnapshot(entity, prefab);
                    site.SolarProduction = math.max(0, upgrades.Combined.m_Production);
                    if (upgrades.CombinedWind.m_MaximumWind > 0f)
                    {
                        site.Production = upgrades.CombinedWind.m_Production;
                        site.Rated = upgrades.CombinedWind.m_MaximumWind;
                    }
                    output.Site = site;
                    output.ProductionWind = WindSystemExtension.MeasureWindVector(site.Position, map);
                    var storm = GetStormState(entity);
                    if (site.SolarProduction <= 0)
                    {
                        output.Sun = null;
                        var currentWind = new TurbineWind(math.length(output.ProductionWind), output.Wind.Deficit,
                            output.Wind.Gust, output.Wind.Difference, output.Wind.Boost, output.Wind.G45);
                        ApplyOrdinaryOutput(site, currentWind, storm);
                        continue;
                    }

                    int tracked = TrackedAssistRating(settings, upgrades);
                    float share = TrackingShare(tracked, site.SolarProduction);
                    float cover = ReadPanelSnow(entity, turbine: true);
                    float snow = SolarSnow.Factor(cover);
                    float fixedSun = m_MixedSun * snow;
                    float clearSun = light.Combined(share, turbine: true);
                    float targetSun = clearSun * transmission * snow;
                    float baseline = MixedFactor(site, output.ProductionWind, output.Wind, storm.Factor, m_MixedSun, fixedSun);
                    float factor = tracked > 0
                        ? MixedFactor(site, output.ProductionWind, output.Wind, storm.Factor, m_MixedSun, targetSun)
                        : baseline;
                    // Trial F uses the solar cap in SolarLight.Combined. Keep the legacy combined cap for Classic.
                    float cap = math.max(SolarLight.MaxTrackingFactor, baseline);
                    if (!output.Wind.Boost && factor > cap)
                    {
                        float blend = (cap - baseline) / (factor - baseline);
                        targetSun = math.lerp(fixedSun, targetSun, blend);
                        clearSun = math.lerp(light.Fixed, clearSun, blend);
                        factor = cap;
                    }
                    bool protectBattery = storm.Factor < 1f || cover > 0f;
                    bool compareTracking = forProduction && factor > baseline;
                    float fixedEfficiency = compareTracking ? ReadFixedSolarEfficiency(entity, baseline, protectBattery) : 0f;
                    output.BatteryFloor = ApplySolarOutputFactor(entity, baseline, factor, protectBattery, forProduction);
                    output.Sun = targetSun;
                    output.SolarWeather = (clearSun, transmission, snow);
                    if (compareTracking)
                        RecordTrackerGain(entity, output, tracked, fixedEfficiency,
                            productionSun ??= m_Weather.ReadProductionSunlight());
#if TESTCONTROL
                    if (tracked > 0 && forProduction)
                        TrackSolarLog(entity, light, light.K.Turbine, factor);
#endif
                }
            }
            catch (Exception e)
            {
                m_MixedOutputFailed = true;
                m_TrackerGains.Clear();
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
                    var wind = site.SolarProduction > 0 ? entry.Value.Wind.WithoutBoost() : entry.Value.Wind;
                    if (m_LocalWind.ContainsKey(entity))
                        m_LocalWind[entity] = wind;
                    var storm = GetStormState(entity);
                    try
                    {
                        if (!CanWriteMixedOutput(entity))
                            ReleaseOutputFactor(entity);
                        else if (m_OutputFactorsToRestore.ContainsKey(entity) || m_RotorFactorsToRestore.ContainsKey(entity))
                        {
                            QueueOutputRestoration(entity, reapply: true, storm.Factor * OrdinaryWindFactor(site, wind));
                            m_SettingsUpdatePending = true;
                        }
                        else
                            ApplyOrdinaryOutput(site, wind, storm);
                        m_TrackingFactorsToRestore.Remove(entity);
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

        private bool ApplySolarOutputFactor(Entity entity, float baseline, float tracked, bool protectBattery, bool forProduction)
        {
            if (m_OutputFactorsToRestore.ContainsKey(entity) || m_RotorFactorsToRestore.ContainsKey(entity) ||
                m_TrackingFactorsToRestore.ContainsKey(entity))
                return false;
            if (forProduction && tracked != baseline && math.isfinite(tracked))
            {
                m_TrackingFactorsToRestore[entity] = (baseline, protectBattery);
                baseline = tracked;
            }
            if (baseline != 1f)
                return SetOutputFactor(entity, baseline, protectBattery);
            ReleaseOutputFactor(entity);
            return false;
        }

        internal void RestoreTrackingFactors()
        {
            if (m_TrackingFactorsToRestore.Count == 0)
                return;
            var cleanup = new Cleanup();
            foreach (var entry in m_TrackingFactorsToRestore)
            {
                Entity entity = entry.Key;
                if (m_RotorFactorsToRestore.ContainsKey(entity) || m_OutputFactorsToRestore.ContainsKey(entity))
                    continue;
                try
                {
                    if (entry.Value.Baseline == 1f || !CanWriteMixedOutput(entity))
                        RestoreOutputFactor(entity);
                    else
                        SetOutputFactor(entity, entry.Value.Baseline, entry.Value.ProtectBattery);
                    m_RestoredTrackingFactors.Add(entity);
                }
                catch (Exception e)
                {
                    cleanup.Record("solar tracking efficiency", e);
                    cleanup.Run("releasing solar tracking efficiency", () =>
                    {
                        RestoreOutputFactor(entity);
                        m_RestoredTrackingFactors.Add(entity);
                    });
                }
            }
            foreach (var entity in m_RestoredTrackingFactors)
                m_TrackingFactorsToRestore.Remove(entity);
            m_RestoredTrackingFactors.Clear();
            cleanup.Report("Restoring efficiency after power production");
        }

        private bool CanWriteMixedOutput(Entity entity) =>
            EntityManager.HasBuffer<Efficiency>(entity) && EntityManager.HasComponent<Building>(entity) &&
            !EntityManager.HasComponent<Deleted>(entity) &&
            !BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);

        private static float MixedFactor(WindSite site, float2 vector, TurbineWind sampled, float storm,
            float vanillaSun, float targetSun)
        {
            var wind = new TurbineWind(math.length(vector), sampled.Deficit, sampled.Gust, sampled.Difference, sampled.Boost, sampled.G45);
            float adjusted = wind.Fraction(site.Rated);
            // A valid nighttime sample still has a wind contribution to fit in Trial F.
            bool noSolar = wind.Boost && vanillaSun == 0f && targetSun == 0f;
            if (site.Production <= 0 || !math.isfinite(targetSun) || (!noSolar && vanillaSun <= 0f) || !math.isfinite(adjusted))
                return storm * OrdinaryWindFactor(site, wind);

            var rated = new WindPoweredData { m_Production = site.Production, m_MaximumWind = site.Rated };
            float baseline = PowerPlantAISystem.GetWindProduction(rated, new Wind { m_Wind = vector }, 1f).x;
            double total = baseline + site.SolarProduction * (double)vanillaSun;
            if (!math.isfinite(total) || total <= 1e-6)
                return storm * OrdinaryWindFactor(site, wind);

            // Fit the shared building factor to total output using the same wind target with or without tracking.
            double targetWind = (wind.Neutral && !wind.Lifted(site.Rated) ? baseline : site.Production * (double)adjusted) * storm;
            return (float)((targetWind + site.SolarProduction * (double)targetSun) / total);
        }

        internal bool TryReadMixedWeather(Entity entity, int ratedSolar, ref TurbineWind wind,
            out (float ClearSun, float Transmission, float Snow) solar)
        {
            solar = default;
            if (ratedSolar <= 0 || !m_MixedOutput.TryGetValue(entity, out var output) ||
                output.Site.SolarProduction != ratedSolar || !math.isfinite(output.Sun ?? float.NaN))
                return false;

            var sample = ProductionWind(output);
            if (!math.isfinite(sample.Fraction(output.Site.Rated)))
                return false;
            wind = sample;
            solar = output.SolarWeather;
            return true;
        }

        private static TurbineWind ProductionWind(MixedOutput output) =>
            new TurbineWind(math.length(output.ProductionWind), output.Wind.Deficit, output.Wind.Gust,
                output.Wind.Difference, output.Wind.Boost, output.Wind.G45);

        internal (double Wind, double Solar, double FloorLeak, double Chargeable) ReadCurrentOutput(Entity entity,
            ElectricityProducer producer, int ratedWind, int ratedSolar, float windFraction, float efficiency,
            StormState storm, float clearSun, float solarFraction, bool? disconnected = null, bool estimatePausedWind = false)
        {
            double measured = math.max(0, producer.m_Capacity);
            if (estimatePausedWind && ratedWind > 0 && m_Simulation.selectedSpeed == 0f)
            {
                if (efficiency == 0f || (disconnected ?? ReadDisconnectionStatus(entity) != null))
                    return default;

                // While paused, the producer has not run with the new wind.
                double wind = storm.Factor == 0f ? 0 : ratedWind * (double)windFraction * efficiency * storm.Factor;
                double solar = 0;
                if (ratedSolar > 0)
                {
                    if (m_MixedOutput.TryGetValue(entity, out var pausedOutput) && pausedOutput.Site.SolarProduction == ratedSolar &&
                        pausedOutput.Sun is float effectiveSun)
                        solarFraction = effectiveSun;
                    else
                        solarFraction *= storm.Factor;
                    solar = ForecastSystem.SolarOutput(ratedSolar, efficiency, solarFraction);
                }
                return (wind, solar, 0, measured);
            }

            if (efficiency == 0f || measured == 0 || (disconnected ?? (ratedSolar > 0 && ReadDisconnectionStatus(entity) != null)))
                return default;
            if (ratedWind <= 0)
            {
                double maximum = ForecastSystem.SolarOutput(ratedSolar, efficiency, 1f);
                double solar = math.isfinite(maximum) ? math.min(measured, maximum) : measured;
                return (0, solar, 0, solar);
            }

            if (ratedSolar <= 0)
                return storm.Factor < 1f && HasStormBatteryFloor(entity) ? (0, 0, math.min(measured, 0.01 * ratedWind), 0) :
                    storm.Factor == 0f ? default : (measured, 0, 0, measured);

            bool mixed = m_MixedOutput.TryGetValue(entity, out var output) && output.Sun.HasValue &&
                output.Site.SolarProduction == ratedSolar;
            if (mixed)
            {
                var wind = ProductionWind(output);
                windFraction = wind.Fraction(output.Site.Rated);
                solarFraction = output.Sun ?? solarFraction;
                mixed = math.isfinite(solarFraction) && math.isfinite(windFraction);
            }
            bool floor = storm.Factor < 1f && (mixed ? output.BatteryFloor : HasStormBatteryFloor(entity));
            if (!mixed && storm.Factor == 1f && !floor)
            {
                // Preserve the 1.1 clear-sky split when no separate wind adjustment is in effect.
                double wind = ratedWind * (double)windFraction * efficiency;
                if (!math.isfinite(clearSun) || !math.isfinite(efficiency))
                    return (double.NaN, double.NaN, 0, measured);
                double maximumWind = ratedWind * (double)efficiency;
                double limit = ForecastSystem.SolarOutput(ratedSolar, efficiency, clearSun);
                double chargeable = math.min(measured, maximumWind + limit);
                if (!math.isfinite(wind))
                    return (double.NaN, double.NaN, 0, chargeable);
                double solar = math.clamp(measured - math.min(wind, maximumWind), 0, limit);
                return (math.min(measured - solar, maximumWind), solar, 0, chargeable);
            }
            if (!mixed)
                // The ordinary fallback limits the entire plant.
                solarFraction *= storm.Factor;

            double availableSolar = ForecastSystem.SolarOutput(ratedSolar, efficiency, solarFraction);
            if (!math.isfinite(availableSolar))
                availableSolar = 0;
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

        private static float SolarProductionEfficiency(DynamicBuffer<Efficiency> buffer, float disabled, bool fullStaff = false)
        {
            // PowerPlantAISystem multiplies factors in enum order and resets the production-specific entries.
            var factors = new FixedList512Bytes<float> { Length = (int)EfficiencyFactor.Count };
            for (int i = 0; i < factors.Length; i++)
                factors[i] = 1f;
            foreach (var factor in buffer)
                if (factor.m_Factor is not (EfficiencyFactor.MaterialSupply or EfficiencyFactor.WindSpeed or
                    EfficiencyFactor.WaterDepth or EfficiencyFactor.SunIntensity))
                    factors[(int)factor.m_Factor] = factor.m_Efficiency;
            factors[(int)EfficiencyFactor.Disabled] = disabled;
            if (fullStaff)
                factors[(int)EfficiencyFactor.NotEnoughEmployees] = 1f;

            float combined = 1f;
            foreach (float factor in factors)
                combined *= math.max(0f, factor);
            return combined > 0f ? math.max(0.01f, RoundedEfficiency(combined, 1f) / 100f) : 0f;
        }

        internal (float Current, float FullStaff) ReadSolarStaffEfficiencies(Entity entity, float factor, bool protectBattery)
        {
            var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
            float original = OriginalOutputFactor(entity, ReadDisabledFactor(buffer, out _) ?? 1f);
            float current = ResolveOutputFactor(entity, buffer, original, factor, protectBattery, out _);
            float fullStaff = ResolveOutputFactor(entity, buffer, original, factor, protectBattery, out _, fullStaff: true);
            return (SolarProductionEfficiency(buffer, current), SolarProductionEfficiency(buffer, fullStaff, fullStaff: true));
        }

        private float ReadFixedSolarEfficiency(Entity entity, float baseline, bool protectBattery)
        {
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
            float current = ReadDisabledFactor(buffer, out _) ?? 1f;
            float original = OriginalOutputFactor(entity, current);
            float fixedFactor = baseline == 1f ? original : ResolveOutputFactor(entity, buffer, original, baseline, protectBattery, out _);
            if (baseline != 1f && !ProductionFactorChanged(entity, buffer, current, fixedFactor))
                fixedFactor = current;
            return SolarProductionEfficiency(buffer, fixedFactor);
        }

        private void RecordTrackerGain(Entity entity, MixedOutput output, int tracked, float fixedEfficiency, float sun)
        {
            var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
            float trackedEfficiency = SolarProductionEfficiency(buffer, ReadDisabledFactor(buffer, out _) ?? 1f);
            if (trackedEfficiency <= fixedEfficiency)
                return;

            int ratedSolar = output.Site.SolarProduction;
            var wind = new Wind { m_Wind = output.ProductionWind };
            var rating = new WindPoweredData { m_Production = output.Site.Production, m_MaximumWind = output.Site.Rated };
            float fixedOutput = PowerPlantAISystem.GetWindProduction(rating, wind, fixedEfficiency).x +
                ratedSolar * fixedEfficiency * sun;
            float trackedOutput = PowerPlantAISystem.GetWindProduction(rating, wind, trackedEfficiency).x +
                ratedSolar * trackedEfficiency * sun;
            m_TrackerGains[entity] = (ratedSolar, tracked, math.round(trackedOutput) - math.round(fixedOutput));
        }

        private void InvalidateTrackerGains(Settings settings, bool forProduction = false)
        {
            var solarSettings = settings == null ? default : (settings.SunTracking, settings.SnowOnSolarPanels,
                settings.PassingClouds, settings.SeasonalSunshine,
                settings.EnhancedSolarLoss ? math.clamp(settings.OvercastSolarLoss, 10, 90) : 0, settings.WeatherFronts);
            if (forProduction || settings == null || solarSettings != m_TrackerGainSettings)
                m_TrackerGains.Clear();
            m_TrackerGainSettings = solarSettings;
        }

        internal double ReadTrackerGain(Entity entity, int ratedSolar, int tracked) =>
            m_TrackerGains.TryGetValue(entity, out var gain) && gain.Rated == ratedSolar && gain.Tracked == tracked &&
            ReadDisconnectionStatus(entity) == null ? gain.Gain : 0;

        internal string ReadDisconnectionStatus(Entity entity, bool battery = false)
        {
            if (EntityManager.HasBuffer<IconElement>(entity))
            {
                EntityManager.CompleteDependencyBeforeRO<IconElement>();
                var icons = EntityManager.GetBuffer<IconElement>(entity, true);
                Entity warning = icons.Length > 0 ? m_Weather.HighVoltageWarningPrefab() : Entity.Null;
                if (warning != Entity.Null)
                {
                    EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
                    foreach (var icon in icons)
                        if (EntityManager.HasComponent<PrefabRef>(icon.m_Icon) && !EntityManager.HasComponent<Deleted>(icon.m_Icon) &&
                            EntityManager.GetComponentData<PrefabRef>(icon.m_Icon).m_Prefab == warning)
                            return Localization.SolarHighVoltageDisconnected;
                }
            }

            if (!EntityManager.HasComponent<ElectricityBuildingConnection>(entity))
                return Localization.SolarDisconnected;

            EntityManager.CompleteDependencyBeforeRO<ElectricityBuildingConnection>();
            EntityManager.CompleteDependencyBeforeRO<ElectricityFlowEdge>();
            EntityManager.CompleteDependencyBeforeRO<ConnectedFlowEdge>();
            var connection = EntityManager.GetComponentData<ElectricityBuildingConnection>(entity);
            bool connected = battery
                ? HasGridLink(connection.m_ChargeEdge, charging: true) || HasGridLink(connection.m_DischargeEdge)
                : HasGridLink(connection.m_ProducerEdge);
            return connected ? null : Localization.SolarDisconnected;
        }

        private bool HasGridLink(Entity buildingEdge, bool charging = false)
        {
            if (!EntityManager.HasComponent<ElectricityFlowEdge>(buildingEdge) || EntityManager.HasComponent<Deleted>(buildingEdge))
                return false;

            var flow = EntityManager.GetComponentData<ElectricityFlowEdge>(buildingEdge);
            Entity node = charging ? flow.m_Start : flow.m_End;
            if (!EntityManager.HasBuffer<ConnectedFlowEdge>(node))
                return false;

            // Capacity and solver flags can change with weather or building efficiency. Follow the
            // installed links and ignore the solver's virtual producer and consumer terminals.
            var grid = World.GetExistingSystemManaged<ElectricityFlowSystem>();
            foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(node, true))
            {
                if (link.m_Edge == buildingEdge || !EntityManager.HasComponent<ElectricityFlowEdge>(link.m_Edge) ||
                    EntityManager.HasComponent<Deleted>(link.m_Edge))
                    continue;
                var edge = EntityManager.GetComponentData<ElectricityFlowEdge>(link.m_Edge);
                if (edge.m_Start != grid.sourceNode && edge.m_End != grid.sinkNode)
                    return true;
            }
            return false;
        }

        // Rotors driven by wind speed alone never read building efficiency, so nothing has to be swapped for them.
        private bool RotorsReadEfficiency()
        {
            if (m_RotorLimits.Count == 0)
                return true;
            foreach (var entry in m_RotorLimits)
                if (!entry.Value.WindOnly)
                    return true;
            return false;
        }

        // Procedural rotor speeds are shared by every instance of a mesh. Object interpolation
        // needs a per-turbine zero for storm stops that leave solar production or battery efficiency.
        internal void PrepareRotorFactors()
        {
            if (SaveInProgress)
                return;

            RestoreRotorFactors();
            bool boost = PowerBoostEnabled(Mod.Options) && RotorsReadEfficiency();
            if ((!HasStormLimits && !boost) || m_StormRotorFailed)
                return;

            try
            {
                bool completed = false;
                foreach (var entry in m_StormLimits)
                {
                    var entity = entry.Key;
                    if (!entry.Value.State.Stopped || m_RotorFactorsToRestore.ContainsKey(entity))
                        continue;

                    bool mixed = m_MixedOutput.TryGetValue(entity, out var solar) && solar.Site.SolarProduction > 0;
                    bool battery = m_OutputFactors.TryGetValue(entity, out var output) && output.BatteryFloor;
                    if (!mixed && !battery)
                        continue;

                    CompleteRotorReads();
                    if (!CanWriteMixedOutput(entity) || EntityManager.HasComponent<Temp>(entity))
                        continue;

                    var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
                    float? original = ReadDisabledFactor(buffer, out int index);
                    if ((!mixed && original != output.Written) || RoundedEfficiency(original ?? 1f, OtherEfficiency(buffer)) < 1f)
                        continue;
                    m_RotorFactorsToRestore.Add(entity, (original, 0f));
                    WriteDisabledFactor(entity, index, 0f);
                }

                if (boost)
                {
                    // Shared meshes can still read building efficiency. Give interpolation the same
                    // underlying factor used for rotor compensation, while keeping storm stops above.
                    foreach (var entry in m_OutputFactors)
                    {
                        var entity = entry.Key;
                        var output = entry.Value;
                        if (output.Original == output.Written || !m_LocalWind.ContainsKey(entity) ||
                            m_RotorFactorsToRestore.ContainsKey(entity) || GetStormState(entity).Stopped)
                            continue;

                        CompleteRotorReads();
                        if (!CanWriteMixedOutput(entity) || EntityManager.HasComponent<Temp>(entity))
                            continue;

                        var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
                        if (ReadDisabledFactor(buffer, out int index) != output.Written)
                            continue;

                        m_RotorFactorsToRestore.Add(entity, (output.Written, output.Original));
                        WriteDisabledFactor(entity, index, output.Original);
                    }
                }

                void CompleteRotorReads()
                {
                    if (completed)
                        return;
                    EntityManager.CompleteDependencyBeforeRO<Building>();
                    EntityManager.CompleteDependencyBeforeRO<Efficiency>();
                    completed = true;
                }
            }
            catch (Exception e)
            {
                var cleanup = new Cleanup();
                cleanup.Run("storm rotor efficiency", () => RestoreRotorFactors(cleanup));
                cleanup.Record("storm rotor stop", e, DisableStormRotorStop);
                cleanup.Report("Disabling storm rotor stop");
            }
        }

        internal void RestoreRotorFactors(Cleanup cleanup = null)
        {
            if (m_RotorFactorsToRestore.Count == 0)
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
            foreach (var entry in m_RotorFactorsToRestore)
            {
                try
                {
                    var entity = entry.Key;
                    if (EntityManager.HasBuffer<Efficiency>(entity))
                    {
                        var buffer = EntityManager.GetBuffer<Efficiency>(entity, true);
                        if (ReadDisabledFactor(buffer, out int index) == entry.Value.Visual)
                            WriteDisabledFactor(entity, index, entry.Value.Production);
                    }
                    m_RestoredRotorFactors.Add(entity);
                }
                catch (Exception e)
                {
                    failure ??= e;
                }
            }
            foreach (var entity in m_RestoredRotorFactors)
                m_RotorFactorsToRestore.Remove(entity);
            m_RestoredRotorFactors.Clear();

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
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.RotorsStop);
#endif
            var interpolation = World.GetExistingSystemManaged<ObjectInterpolateSystem>();
            if (interpolation?.Enabled == true && interpolation.ShouldRunSystem())
                World.GetExistingSystemManaged<TurbineSystem>()?.PrepareRotorFactors();
        }
    }

    public partial class StormRotorRestoreSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.RotorsRestore);
#endif
            var turbines = World.GetExistingSystemManaged<TurbineSystem>();
            if (turbines?.SaveInProgress == false)
                turbines.RestoreRotorFactors();
        }
    }
}
