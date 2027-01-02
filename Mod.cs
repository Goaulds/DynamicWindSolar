using Colossal.IO.AssetDatabase;
using DynamicWindSolar.Systems;
using Game;
using Game.Common;
using Game.Modding;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Serialization;
using Game.Simulation;
using Game.UI.Tooltip;
using Unity.Entities;

namespace DynamicWindSolar
{
    public sealed class Mod : IMod
    {
        internal const string Name = "Dynamic Wind & Solar";
        internal static readonly SupportLog Log = new SupportLog();

        private static World s_World;
        private static object s_AppliedSimulationSettings;
        private static bool s_SettingsUpdatePending;
        private Localization m_Localization;

        internal static Settings Options { get; private set; }
        internal static WhatsNew News { get; private set; }
        internal static string PreviousReleaseVersion => News?.PreviousVersion ?? "unknown";
        internal static bool IsCurrentWorld(World world) => s_World == world;

        internal static T GetSystem<T>() where T : ComponentSystemBase =>
            s_World != null && s_World.IsCreated ? s_World.GetExistingSystemManaged<T>() : null;

        private sealed class WindBalanceSettingsProbe
        {
            public WindBalanceMode WindBalance { get; set; } = (WindBalanceMode)(-1);
        }

        public void OnLoad(UpdateSystem updateSystem)
        {
            Api.RegionalWeather.Clear();

            bool hadSettings = false, hadWindBalance = false;
            AssetDatabase.global.LoadSettings<WindBalanceSettingsProbe>(nameof(DynamicWindSolar), (settings, _) =>
            {
                hadSettings = true;
                hadWindBalance |= settings.WindBalance != (WindBalanceMode)(-1);
            });
            Options = new Settings(this);
            Options.RegisterInOptionsUI();
            m_Localization = new Localization(Options);
            var localizationManager = GameManager.instance.localizationManager;
            foreach (var locale in localizationManager.GetSupportedLocales())
                localizationManager.AddSource(locale, m_Localization);
            var defaults = new Settings(this);
            AssetDatabase.global.LoadSettings(nameof(DynamicWindSolar), Options, defaults);
            News = new WhatsNew(Settings.ReleaseVersion, Options.LastRunVersion);
            var startup = News.PrepareStartup(Options.FirstVersion, Options.LastSeenNewsVersion,
                Options.WindBalanceNoticeEligibility, hadSettings, hadWindBalance);
            Log.Info($"{Name} loaded | previous version={PreviousReleaseVersion}, current version={Settings.ReleaseVersion}.");
            if (startup.NeedsSave)
            {
                Options.FirstVersion = startup.FirstVersion;
                Options.LastRunVersion = Settings.ReleaseVersion;
                Options.LastSeenNewsVersion = startup.SeenVersion;
                Options.WindBalanceNoticeEligibility = startup.Eligibility;
                var cleanup = new Cleanup();
                cleanup.Run("saving settings", () => Options.ApplyAndSave());
                cleanup.Report("Mod startup");
            }
            s_AppliedSimulationSettings = SimulationSettings(Options);

            s_World = updateSystem.World;
            updateSystem.UpdateBefore<SolarTrackerPrefabSystem, PrefabInitializeSystem>(SystemUpdatePhase.PrefabUpdate);
            s_World.GetOrCreateSystemManaged<SolarTrackerPrefabSystem>().TryRegister();
            updateSystem.UpdateAfter<WindSystemExtension, WindSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<DiagnosticsSystem, WindSystemExtension>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<TurbineSystem, PowerPlantAISystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<RegionalWeatherSystem, PowerPlantAISystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<RegionalWeatherSystem>(SystemUpdatePhase.MainLoop);
#if TESTCONTROL
            updateSystem.UpdateAt<MapSurveySystem>(SystemUpdatePhase.MainLoop);
            s_World.GetOrCreateSystemManaged<MapSurveySystem>().SetDefaults(defaults);
#endif
            updateSystem.UpdateBefore<RunningCostOwnershipSystem, PowerPlantAISystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<SolarCloudApplySystem, PowerPlantAISystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<SolarCloudRestoreSystem, PowerPlantAISystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<RunningCostSystem, SolarCloudRestoreSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<RenewableBatterySystem, BatteryAISystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<StormRotorStopSystem, Game.Rendering.ObjectInterpolateSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateAfter<StormRotorRestoreSystem, Game.Rendering.ObjectInterpolateSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateBefore<HazardCloudSuspendSystem, WeatherHazardSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<HazardCloudRestoreSystem, WeatherHazardSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<SolarTrackerLockSystem, Game.UI.InGame.UpgradeMenuUISystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<ForecastSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateBefore<WindMapSystem, Game.Rendering.OverlayRenderSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateAfter<WindShadowTooltipSystem, TempRenewableElectricityProductionTooltipSystem>(SystemUpdatePhase.UITooltip);
            s_World.GetOrCreateSystemManaged<TurbineInfoSection>();
            s_World.GetOrCreateSystemManaged<SolarInfoSection>();
            s_World.GetOrCreateSystemManaged<TurbineSummarySection>();
            updateSystem.UpdateBefore<PreSerialize<WindSystemExtension>>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateBefore<PreSerialize<WindMapSystem>, PreSerialize<WindSystemExtension>>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateBefore<PreSerialize<TurbineSystem>>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateBefore<PreSerialize<RunningCostSystem>>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateBefore<PreSerialize<RenewableBatterySystem>>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateAfter<RenewableBatteryRestoreSystem, SerializerSystem>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateAfter<RenewableBatteryRestoreSystem, SaveGameSystem>(SystemUpdatePhase.MainLoop);
            updateSystem.UpdateBefore<PreSerialize<SolarTrackerPrefabSystem>, BeginPrefabSerializationSystem>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateAfter<SolarTrackerBoundsRestoreSystem, SerializerSystem>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateAfter<SolarTrackerBoundsRestoreSystem, SaveGameSystem>(SystemUpdatePhase.MainLoop);
            LogSettings();
        }

        internal static void RequestWhatsNew()
        {
            News?.Request();
            GetSystem<ForecastSystem>()?.RefreshWhatsNew();
        }

        internal static void SettingsChanged()
        {
            if (s_World == null || !s_World.IsCreated)
                return;
            GetSystem<ForecastSystem>()?.RefreshWhatsNew();
            // Defer settings changes until the save finishes writing.
            s_SettingsUpdatePending = GetSystem<WindSystemExtension>()?.SaveInProgress == true;
            if (s_SettingsUpdatePending)
                return;

            var cleanup = new Cleanup();
            if (!Options.SolarBatteriesAtNight)
                cleanup.Run("battery discharge capacities", () => GetSystem<RenewableBatterySystem>()?.RemoveOverrides());
            object simulationSettings = SimulationSettings(Options);
            if (!Equals(simulationSettings, s_AppliedSimulationSettings))
            {
                cleanup.Run("weather settings", () => GetSystem<WindSystemExtension>()?.ApplySettings(Options));
                cleanup.Run("turbine settings", () => GetSystem<TurbineSystem>()?.ApplySettings(Options));
                cleanup.Run("wind refresh", () => GetSystem<WindSystemExtension>()?.RefreshWindMap(Options));
                s_AppliedSimulationSettings = simulationSettings;
            }
            cleanup.Run("running cost settings", () => GetSystem<RunningCostSystem>()?.ApplySettings(Options));
            cleanup.Run("forecast settings", () => GetSystem<ForecastSystem>()?.ApplySettings(Options));
            cleanup.Run("wind map settings", () => GetSystem<WindMapSystem>()?.ApplySettings(Options));
            cleanup.Report("Applying settings");
            LogSettings();
        }

        internal static void ApplyPendingSettings()
        {
            if (s_SettingsUpdatePending)
                SettingsChanged();
        }

        private static object SimulationSettings(Settings settings) =>
            (settings.DynamicWind, settings.WindBalance, settings.WindStrength, settings.PrevailingDirectionOffset, settings.SeasonalWind,
                settings.WindVariation, settings.WindDirectionRange, settings.HubHeight, settings.StormControl,
                settings.CutOutWind, settings.RealisticRotorSpeed, settings.WindDependentNoise, settings.SmallTurbineDifferences, settings.LocalGusts,
                settings.WindShadow, settings.WindShadowStrength, settings.PassingClouds, settings.SeasonalSunshine,
                settings.EnhancedSolarLoss, settings.OvercastSolarLoss, settings.SunTracking, settings.SnowOnSolarPanels,
                settings.WeatherFronts, settings.DetailedLogging);

        internal static void Notify(NoticeKind kind, string message, string title = null)
        {
            title ??= ForecastSystem.NoticeTitle(kind);
            if (Options?.DetailedLogging == true)
                Log.Info($"Notice | {title}: {message}");
            if (s_World != null && s_World.IsCreated)
                s_World.GetExistingSystemManaged<ForecastSystem>()?.ShowNotice(kind, message, title);
        }

        private static void LogSettings()
        {
            var settings = Options;
            Log.Info($"Settings changed | {Localization.WindChangesOverTimeLabel}={settings.DynamicWind}, prevailing strength={settings.WindStrength}%, " +
                $"prevailing offset={settings.PrevailingDirectionOffset} degrees, seasonal wind={settings.SeasonalWind}, " +
                $"variation={settings.WindVariation}%, direction range={settings.WindDirectionRange} degrees, " +
                $"hub height={settings.HubHeight}, storm control={settings.StormControl}, cut-out={settings.CutOutWind}%, " +
                $"realistic rotor speed={settings.RealisticRotorSpeed}, wind-dependent noise={settings.WindDependentNoise}, " +
                $"turbine differences={settings.SmallTurbineDifferences}, " +
                $"local gusts={settings.LocalGusts}, wind shadow={settings.WindShadow}, shadow strength={settings.WindShadowStrength}%, " +
                $"show wind details when placing={settings.ShowWindShadowWhenPlacing}, " +
                $"passing clouds={settings.PassingClouds}, " +
                $"seasonal sunshine={settings.SeasonalSunshine}, enhanced solar loss={settings.EnhancedSolarLoss}, " +
                $"overcast solar loss={settings.OvercastSolarLoss}%, sun tracking={settings.SunTracking}, snow on solar panels={settings.SnowOnSolarPanels}, " +
                $"batteries work without sun or wind={settings.SolarBatteriesAtNight}, " +
                $"{Localization.WeatherFrontsLabel}={settings.WeatherFronts}, " +
                $"running costs={settings.RunningCosts}, custom running cost={settings.CustomRunningCost}%, " +
                $"notifications={settings.ShowNotifications}, forecast notifications={settings.ForecastNotifications}, " +
                $"forecast uncertainty={settings.ForecastUncertainty}%, " +
                $"detailed logging={settings.DetailedLogging}.");
        }

        public void OnDispose()
        {
            Api.RegionalWeather.Clear();
            News = null;
            var cleanup = new Cleanup();
#if TESTCONTROL
            cleanup.Run("map survey", () => GetSystem<MapSurveySystem>()?.FinishLoad());
#endif
            cleanup.Run("wind map", () => GetSystem<WindMapSystem>()?.Stop());
            cleanup.Run("solar tracker lock", () => GetSystem<SolarTrackerLockSystem>()?.Release());
            cleanup.Run("solar tracker bounds", () => GetSystem<SolarTrackerPrefabSystem>()?.RestoreBounds());
            cleanup.Run("wind shadow notice", () => GetSystem<ForecastSystem>()?.CloseWindShadowNotice());
            cleanup.Run("wind balance notice", () => GetSystem<ForecastSystem>()?.CloseWindBalanceNotice());
            cleanup.Run("update news", () => GetSystem<ForecastSystem>()?.CloseWhatsNew());
            cleanup.Run("running costs", () => GetSystem<RunningCostSystem>()?.ApplySettings(null));
            cleanup.Run("weather", () => GetSystem<WindSystemExtension>()?.ApplySettings(null));
            cleanup.Run("turbines", () => GetSystem<TurbineSystem>()?.ApplySettings(null));
            cleanup.Run("battery discharge capacities", () => GetSystem<RenewableBatterySystem>()?.RemoveOverrides());
            s_World = null;
            s_SettingsUpdatePending = false;

            if (Options != null)
            {
                cleanup.Run("options panel", Options.UnregisterInOptionsUI);
                Options = null;
            }
            if (m_Localization != null)
            {
                cleanup.Run("localization", () =>
                {
                    var localizationManager = GameManager.instance.localizationManager;
                    foreach (var locale in localizationManager.GetSupportedLocales())
                        cleanup.Run("localization source", () => localizationManager.RemoveSource(locale, m_Localization));
                });
                m_Localization = null;
            }
            cleanup.Report("Mod disposal");
        }
    }
}
