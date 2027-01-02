using Colossal.IO.AssetDatabase;
using DynamicWindSolar.Systems;
using Game.Modding;
using Game.Settings;
using Game.UI;

namespace DynamicWindSolar
{
    public enum RunningCostMode { BaseGame, Balanced, Custom }

    [FileLocation(nameof(DynamicWindSolar))]
    [SettingsUITabOrder(Gameplay, Forecast, Advanced, Help)]
    [SettingsUIGroupOrder(Wind, Turbines, Solar, Batteries, Costs, Placement,
        WarningsAndNotifications, ForecastWindow,
        AdvancedWind, TurbineOutput, TurbineAppearanceAndNoise, Clouds, ForecastOptions, Reset,
        News, Tips, BugReports, Diagnostics)]
    [SettingsUIShowGroupName(Wind, Turbines, Solar, Batteries, Costs, Placement,
        WarningsAndNotifications, ForecastWindow,
        AdvancedWind, TurbineOutput, TurbineAppearanceAndNoise, Clouds, ForecastOptions, Reset,
        News, Tips, BugReports, Diagnostics)]
    public sealed class Settings : ModSetting
    {
#if TESTCONTROL
        internal Settings ScreenSnapshot() => (Settings)MemberwiseClone();
#endif
        internal const string ReleaseVersion = "1.5.0";
        internal const string Gameplay = "Gameplay";
        internal const string Forecast = "Forecast";
        internal const string Advanced = "Advanced";
        internal const string Help = "Help";

        internal const string Wind = "Wind";
        internal const string Turbines = "Turbines";
        internal const string Solar = "Solar";
        internal const string Batteries = "Batteries";
        internal const string Costs = "Costs";
        internal const string Placement = "Placement";
        internal const string WarningsAndNotifications = "WarningsAndNotifications";
        internal const string ForecastWindow = "ForecastWindow";
        internal const string AdvancedWind = "AdvancedWind";
        internal const string TurbineOutput = "TurbineOutput";
        internal const string TurbineAppearanceAndNoise = "TurbineAppearanceAndNoise";
        internal const string Clouds = "Clouds";
        internal const string ForecastOptions = "ForecastOptions";
        internal const string Reset = "Reset";
        internal const string News = "News";
        internal const string Tips = "Tips";
        internal const string BugReports = "BugReports";
        internal const string Diagnostics = "Diagnostics";
        private string m_BugReportResult = string.Empty;

        public Settings(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        [SettingsUISection(Gameplay, Wind)]
        public WindBalanceMode WindBalance { get; set; }

        [SettingsUISection(Gameplay, Wind)]
        public bool DynamicWind { get; set; }

        [SettingsUISection(Gameplay, Wind)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsDynamicWindOff))]
        [SettingsUISlider(min = 10, max = 100, step = 5, unit = Unit.kPercentage)]
        public int WindVariation { get; set; }

        [SettingsUISection(Gameplay, Wind)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsDynamicWindOff))]
        [SettingsUISlider(min = 0, max = 180, step = 10, unit = Unit.kInteger)]
        public int WindDirectionRange { get; set; }

        [SettingsUISection(Gameplay, Wind)]
        public bool SeasonalWind { get; set; }

        [SettingsUISection(Gameplay, Wind)]
        public bool WeatherFronts { get; set; }

        [SettingsUISection(Gameplay, Turbines)]
        public bool WindShadow { get; set; }

        [SettingsUISection(Gameplay, Turbines)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsWindShadowOff))]
        [SettingsUISlider(min = 10, max = 100, step = 10, unit = Unit.kPercentage)]
        public int WindShadowStrength { get; set; }

        [SettingsUISection(Gameplay, Turbines)]
        public bool StormControl { get; set; }

        [SettingsUISection(Gameplay, Turbines)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsStormControlOff))]
        [SettingsUISlider(min = 150, max = 300, step = 5, unit = Unit.kPercentage)]
        public int CutOutWind { get; set; }

        [SettingsUISection(Gameplay, Solar)]
        public bool EnhancedSolarLoss { get; set; }

        [SettingsUISection(Gameplay, Solar)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsEnhancedSolarLossOff))]
        [SettingsUISlider(min = 10, max = 90, step = 5, unit = Unit.kPercentage)]
        public int OvercastSolarLoss { get; set; }

        [SettingsUISection(Gameplay, Solar)]
        public bool SunTracking { get; set; }

        [SettingsUISection(Gameplay, Solar)]
        public bool SnowOnSolarPanels { get; set; }

        [SettingsUISection(Gameplay, Batteries)]
        public bool SolarBatteriesAtNight { get; set; }

        [SettingsUISection(Gameplay, Costs)]
        public RunningCostMode RunningCosts { get; set; }

        [SettingsUISection(Gameplay, Costs)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsCustomRunningCostOff))]
        [SettingsUISlider(min = 25, max = 100, step = 5, unit = Unit.kPercentage)]
        public int CustomRunningCost { get; set; }

        [SettingsUISection(Gameplay, Placement)]
        // Keep the existing settings key for players who changed the placement toggle.
        public bool ShowWindShadowWhenPlacing { get; set; }

        [SettingsUISection(Gameplay, Placement)]
        public bool ShowWindMapWhilePlacingTurbines { get; set; }

        [SettingsUISection(Forecast, WarningsAndNotifications)]
        public bool SmartWarnings { get; set; }

        [SettingsUISection(Forecast, WarningsAndNotifications)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(AreWeatherAndPowerNotificationsInactive))]
        public bool ShowNotifications { get; set; }

        [SettingsUISection(Forecast, WarningsAndNotifications)]
        public bool ForecastNotifications { get; set; }

        [SettingsUISection(Forecast, ForecastWindow)]
        [SettingsUIHideByCondition(typeof(Settings), nameof(AreAddOnsHidden))]
        public bool ShowAddOns { get; set; }

        [SettingsUISection(Advanced, AdvancedWind)]
        [SettingsUISlider(min = 25, max = 200, step = 5, unit = Unit.kPercentage)]
        public int WindStrength { get; set; }

        [SettingsUISection(Advanced, AdvancedWind)]
        [SettingsUISlider(min = -180, max = 180, step = 10, unit = Unit.kInteger)]
        public int PrevailingDirectionOffset { get; set; }

        [SettingsUISection(Advanced, TurbineOutput)]
        public bool HubHeight { get; set; }

        [SettingsUISection(Advanced, TurbineOutput)]
        public bool LocalGusts { get; set; }

        [SettingsUISection(Advanced, TurbineOutput)]
        public bool SmallTurbineDifferences { get; set; }

        [SettingsUISection(Advanced, TurbineAppearanceAndNoise)]
        public bool RealisticRotorSpeed { get; set; }

        [SettingsUISection(Advanced, TurbineAppearanceAndNoise)]
        public bool WindDependentNoise { get; set; }

        [SettingsUISection(Advanced, Clouds)]
        public bool PassingClouds { get; set; }

        [SettingsUISection(Advanced, Clouds)]
        public bool SeasonalSunshine { get; set; }

        [SettingsUISection(Advanced, ForecastOptions)]
        [SettingsUISlider(min = 0, max = 100, step = 10, unit = Unit.kPercentage)]
        public int ForecastUncertainty { get; set; }

        [SettingsUISection(Advanced, Reset)]
        [SettingsUIButton]
        [SettingsUIConfirmation]
        public bool ResetToDefaults
        {
            set
            {
                SetDefaults();
                ApplyAndSave();
            }
        }

        [SettingsUISection(Help, News)]
        [SettingsUIButton]
        public bool ShowWhatsNew { set => Mod.RequestWhatsNew(); }

        [SettingsUISection(Help, News)]
        public bool ShowNewsAfterUpdates { get; set; }

        [SettingsUISection(Help, Tips)]
        [SettingsUIMultilineText]
        public string CompareAverageTip => string.Empty;

        [SettingsUISection(Help, Tips)]
        [SettingsUIMultilineText]
        public string SpaceRowsTip => string.Empty;

        [SettingsUISection(Help, Tips)]
        [SettingsUIMultilineText]
        public string MixSitesTip => string.Empty;

        [SettingsUISection(Help, Tips)]
        [SettingsUIMultilineText]
        public string TrySmallerTurbinesTip => string.Empty;

        [SettingsUISection(Help, Tips)]
        [SettingsUIMultilineText]
        public string MixSizesTip => string.Empty;

        [SettingsUISection(Help, Tips)]
        [SettingsUIMultilineText]
        public string CheckWindShadowTip => string.Empty;

        [SettingsUISection(Help, Tips)]
        [SettingsUIMultilineText]
        public string AddSolarTip => string.Empty;

        [SettingsUISection(Help, BugReports)]
        [SettingsUIButton]
        public bool CreateBugReport
        {
            set
            {
                // The report lists sliders under Settings and includes this entry in its history.
                Mod.Log.Info($"Bug report settings | running costs={RunningCosts}, custom running cost={CustomRunningCost}%.");
                m_BugReportResult = BugReport.Create(this);
            }
        }

        [SettingsUISection(Help, BugReports)]
        public string BugReportResult => string.IsNullOrEmpty(m_BugReportResult) ? "No report yet" : m_BugReportResult;

        [SettingsUISection(Help, BugReports)]
        [SettingsUIButton]
        public bool EmailBugReport { set => UnityEngine.Application.OpenURL(BugReport.EmailLink); }

        [SettingsUISection(Help, BugReports)]
        [SettingsUIButton]
        public bool OpenBugReportPage { set => UnityEngine.Application.OpenURL(BugReport.IssuePage); }

        [SettingsUISection(Help, Diagnostics)]
        public bool DetailedLogging { get; set; }

        [SettingsUISection(Help, Diagnostics)]
        public string Version => ReleaseVersion;

        [SettingsUIHidden]
        public string FirstVersion { get; set; } = string.Empty;

        [SettingsUIHidden]
        public string LastRunVersion { get; set; } = string.Empty;

        [SettingsUIHidden]
        public bool WindBalanceNoticeShown { get; set; }

        [SettingsUIHidden]
        public string LastSeenNewsVersion { get; set; } = string.Empty;

        [SettingsUIHidden]
        public WindBalanceNoticeStatus WindBalanceNoticeEligibility { get; set; }

        [SettingsUIHidden]
        public bool WindShadowNoticeAnswered { get; set; }

        [SettingsUIHidden]
        public bool ForecastDetailsOpen { get; set; }

        [SettingsUIHidden]
        public bool ForecastAddOnsOpen { get; set; }

        internal static bool AddOnsAvailable => true;

        public bool IsDynamicWindOff() => !DynamicWind;
        public bool IsStormControlOff() => !StormControl;
        public bool IsWindShadowOff() => !WindShadow;
        public bool IsEnhancedSolarLossOff() => !EnhancedSolarLoss;
        public bool IsCustomRunningCostOff() => RunningCosts != RunningCostMode.Custom;
        public bool AreWeatherAndPowerNotificationsInactive() => !WeatherFronts && !StormControl && !SnowOnSolarPanels && !SmartWarnings;
        public bool AreAddOnsHidden() => !AddOnsAvailable;

        public override void Apply()
        {
            base.Apply();
            if (ReferenceEquals(this, Mod.Options))
                Mod.SettingsChanged();
        }

        public override void SetDefaults()
        {
            DynamicWind = true;
            WindBalance = WindBalanceMode.Balanced;
            WindStrength = 100;
            PrevailingDirectionOffset = 0;
            SeasonalWind = true;
            WindVariation = 60;
            WindDirectionRange = 120;
            HubHeight = true;
            StormControl = true;
            CutOutWind = 200;
            RealisticRotorSpeed = true;
            WindDependentNoise = true;
            SmallTurbineDifferences = true;
            LocalGusts = true;
            WindShadow = true;
            WindShadowStrength = 50;
            ShowWindShadowWhenPlacing = true;
            ShowWindMapWhilePlacingTurbines = true;
            PassingClouds = true;
            SeasonalSunshine = true;
            EnhancedSolarLoss = true;
            OvercastSolarLoss = 75;
            SunTracking = true;
            SnowOnSolarPanels = true;
            SolarBatteriesAtNight = true;
            RunningCosts = RunningCostMode.Balanced;
            CustomRunningCost = 60;
            WeatherFronts = true;
            ShowNotifications = true;
            ForecastNotifications = true;
            ShowNewsAfterUpdates = true;
            SmartWarnings = true;
            ForecastDetailsOpen = false;
            ShowAddOns = true;
            ForecastAddOnsOpen = false;
            ForecastUncertainty = 50;
            DetailedLogging = false;
        }
    }
}
