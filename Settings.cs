using Colossal.IO.AssetDatabase;
using DynamicWindSolar.Systems;
using Game.Modding;
using Game.Settings;
using Game.UI;

namespace DynamicWindSolar
{
    public enum RunningCostMode { BaseGame, Balanced, Custom }

    [FileLocation(nameof(DynamicWindSolar))]
    [SettingsUIGroupOrder(Wind, Turbines, CloudsAndSolar, Costs, Fronts, Forecast, Tips, General, Support)]
    [SettingsUIShowGroupName(Wind, Turbines, CloudsAndSolar, Costs, Fronts, Forecast, Tips, General, Support)]
    public sealed class Settings : ModSetting
    {
        internal const string ReleaseVersion = "1.4.1";
        internal const string Main = "Main";
        internal const string Wind = "Wind";
        internal const string Turbines = "Turbines";
        internal const string CloudsAndSolar = "CloudsAndSolar";
        internal const string Costs = "Costs";
        internal const string Fronts = "WeatherFronts";
        internal const string Forecast = "Forecast";
        internal const string Tips = "Tips";
        internal const string General = "General";
        internal const string Support = "Support";
        private string m_BugReportResult = string.Empty;

        public Settings(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        [SettingsUISection(Main, Wind)]
        public bool DynamicWind { get; set; }

        [SettingsUISection(Main, Wind)]
        [SettingsUISlider(min = 25, max = 200, step = 5, unit = Unit.kPercentage)]
        public int WindStrength { get; set; }

        [SettingsUISection(Main, Wind)]
        [SettingsUISlider(min = -180, max = 180, step = 10, unit = Unit.kInteger)]
        public int PrevailingDirectionOffset { get; set; }

        [SettingsUISection(Main, Wind)]
        public bool SeasonalWind { get; set; }

        [SettingsUISection(Main, Wind)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsDynamicWindOff))]
        [SettingsUISlider(min = 10, max = 100, step = 5, unit = Unit.kPercentage)]
        public int WindVariation { get; set; }

        [SettingsUISection(Main, Wind)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsDynamicWindOff))]
        [SettingsUISlider(min = 0, max = 180, step = 10, unit = Unit.kInteger)]
        public int WindDirectionRange { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool HubHeight { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool StormControl { get; set; }

        [SettingsUISection(Main, Turbines)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsStormControlOff))]
        [SettingsUISlider(min = 150, max = 300, step = 5, unit = Unit.kPercentage)]
        public int CutOutWind { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool RealisticRotorSpeed { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool WindDependentNoise { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool SmallTurbineDifferences { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool LocalGusts { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool WindShadow { get; set; }

        [SettingsUIHidden]
        public bool WindShadowNoticeAnswered { get; set; }

        [SettingsUISection(Main, Turbines)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsWindShadowOff))]
        [SettingsUISlider(min = 10, max = 100, step = 10, unit = Unit.kPercentage)]
        public int WindShadowStrength { get; set; }

        [SettingsUISection(Main, Turbines)]
        // Keep the existing settings key for players who changed the placement toggle.
        public bool ShowWindShadowWhenPlacing { get; set; }

        [SettingsUISection(Main, Turbines)]
        public bool ShowWindMapWhilePlacingTurbines { get; set; }

        [SettingsUISection(Main, CloudsAndSolar)]
        public bool PassingClouds { get; set; }

        [SettingsUISection(Main, CloudsAndSolar)]
        public bool SeasonalSunshine { get; set; }

        [SettingsUISection(Main, CloudsAndSolar)]
        public bool EnhancedSolarLoss { get; set; }

        [SettingsUISection(Main, CloudsAndSolar)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsEnhancedSolarLossOff))]
        [SettingsUISlider(min = 10, max = 90, step = 5, unit = Unit.kPercentage)]
        public int OvercastSolarLoss { get; set; }

        [SettingsUISection(Main, CloudsAndSolar)]
        public bool SunTracking { get; set; }

        [SettingsUISection(Main, CloudsAndSolar)]
        public bool SnowOnSolarPanels { get; set; }

        [SettingsUISection(Main, CloudsAndSolar)]
        public bool SolarBatteriesAtNight { get; set; }

        [SettingsUISection(Main, Costs)]
        public RunningCostMode RunningCosts { get; set; }

        [SettingsUISection(Main, Costs)]
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsCustomRunningCostOff))]
        [SettingsUISlider(min = 25, max = 100, step = 5, unit = Unit.kPercentage)]
        public int CustomRunningCost { get; set; }

        [SettingsUISection(Main, Fronts)]
        public bool WeatherFronts { get; set; }

        [SettingsUISection(Main, General)]
        public bool ShowNotifications { get; set; }

        [SettingsUISection(Main, Forecast)]
        public bool ForecastNotifications { get; set; }

        [SettingsUISection(Main, Forecast)]
        public bool SmartWarnings { get; set; }

        [SettingsUIHidden]
        public bool ForecastDetailsOpen { get; set; }

        [SettingsUISection(Main, Forecast)]
        [SettingsUIHideByCondition(typeof(Settings), nameof(AreAddOnsHidden))]
        public bool ShowAddOns { get; set; }

        [SettingsUIHidden]
        public bool ForecastAddOnsOpen { get; set; }

        internal static bool AddOnsAvailable => true;

        [SettingsUISection(Main, Forecast)]
        [SettingsUISlider(min = 0, max = 100, step = 10, unit = Unit.kPercentage)]
        public int ForecastUncertainty { get; set; }

        [SettingsUISection(Main, Tips)]
        [SettingsUIMultilineText]
        public string CompareAverageTip => string.Empty;

        [SettingsUISection(Main, Tips)]
        [SettingsUIMultilineText]
        public string SpaceRowsTip => string.Empty;

        [SettingsUISection(Main, Tips)]
        [SettingsUIMultilineText]
        public string MixSitesTip => string.Empty;

        [SettingsUISection(Main, Tips)]
        [SettingsUIMultilineText]
        public string TrySmallerTurbinesTip => string.Empty;

        [SettingsUISection(Main, Tips)]
        [SettingsUIMultilineText]
        public string MixSizesTip => string.Empty;

        [SettingsUISection(Main, Tips)]
        [SettingsUIMultilineText]
        public string CheckWindShadowTip => string.Empty;

        [SettingsUISection(Main, Tips)]
        [SettingsUIMultilineText]
        public string AddSolarTip => string.Empty;

        [SettingsUISection(Main, General)]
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

        [SettingsUISection(Main, Support)]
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

        [SettingsUISection(Main, Support)]
        public string BugReportResult => m_BugReportResult;

        [SettingsUISection(Main, Support)]
        [SettingsUIButton]
        public bool EmailBugReport { set => UnityEngine.Application.OpenURL(BugReport.EmailLink); }

        [SettingsUISection(Main, Support)]
        [SettingsUIButton]
        public bool OpenBugReportPage { set => UnityEngine.Application.OpenURL(BugReport.IssuePage); }

        [SettingsUISection(Main, Support)]
        public bool DetailedLogging { get; set; }

        [SettingsUISection(Main, Support)]
        public string Version => ReleaseVersion;

        public bool IsDynamicWindOff() => !DynamicWind;
        public bool IsStormControlOff() => !StormControl;
        public bool IsWindShadowOff() => !WindShadow;
        public bool IsEnhancedSolarLossOff() => !EnhancedSolarLoss;
        public bool IsCustomRunningCostOff() => RunningCosts != RunningCostMode.Custom;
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
            SmartWarnings = true;
            ForecastDetailsOpen = false;
            ShowAddOns = true;
            ForecastAddOnsOpen = false;
            ForecastUncertainty = 50;
            DetailedLogging = false;
        }
    }
}
