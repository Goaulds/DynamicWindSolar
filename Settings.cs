using Colossal.IO.AssetDatabase;
using DynamicWindSolar.Systems;
using Game.Modding;
using Game.Settings;
using Game.UI;

namespace DynamicWindSolar
{
    [FileLocation(nameof(DynamicWindSolar))]
    [SettingsUIGroupOrder(Wind, Turbines, CloudsAndSolar, Fronts, Forecast, General, Support)]
    [SettingsUIShowGroupName(Wind, Turbines, CloudsAndSolar, Fronts, Forecast, General, Support)]
    public sealed class Settings : ModSetting
    {
        internal const string ReleaseVersion = "1.0.0";
        internal const string Main = "Main";
        internal const string Wind = "Wind";
        internal const string Turbines = "Turbines";
        internal const string CloudsAndSolar = "CloudsAndSolar";
        internal const string Fronts = "WeatherFronts";
        internal const string Forecast = "Forecast";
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

        [SettingsUISection(Main, Fronts)]
        public bool WeatherFronts { get; set; }

        [SettingsUISection(Main, General)]
        public bool ShowNotifications { get; set; }

        [SettingsUISection(Main, Forecast)]
        public bool ForecastNotifications { get; set; }

        [SettingsUISection(Main, Forecast)]
        [SettingsUISlider(min = 0, max = 100, step = 10, unit = Unit.kPercentage)]
        public int ForecastUncertainty { get; set; }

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
        public bool CreateBugReport { set => m_BugReportResult = BugReport.Create(this); }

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
        public bool IsEnhancedSolarLossOff() => !EnhancedSolarLoss;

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
            PassingClouds = true;
            SeasonalSunshine = true;
            EnhancedSolarLoss = true;
            OvercastSolarLoss = 75;
            WeatherFronts = true;
            ShowNotifications = true;
            ForecastNotifications = true;
            ForecastUncertainty = 50;
            DetailedLogging = false;
        }
    }
}
