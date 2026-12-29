using System.Collections.Generic;
using Colossal;

namespace DynamicWindSolar
{
    internal sealed class Localization : IDictionarySource
    {
        private readonly Settings m_Settings;

        internal Localization(Settings settings)
        {
            m_Settings = settings;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            yield return new KeyValuePair<string, string>(m_Settings.GetSettingsLocaleID(), Mod.Name);
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionTabLocaleID(Settings.Main), "Settings");
            yield return Group(Settings.Wind, "Wind");
            yield return Group(Settings.Turbines, "Turbines");
            yield return Group(Settings.CloudsAndSolar, "Clouds and solar");
            yield return Group(Settings.Costs, "Costs");
            yield return Group(Settings.Fronts, "Weather fronts");
            yield return Group(Settings.Forecast, "Forecast");
            yield return Group(Settings.General, "General");
            yield return Group(Settings.Support, "Support");

            foreach (var (option, label, description) in new[]
            {
                (nameof(Settings.DynamicWind), "Dynamic wind",
                    "On by default. Wind speed and direction vary over time."),
                (nameof(Settings.WindStrength), "Prevailing wind strength",
                    "100% keeps the base strength before seasonal and weather adjustments. Applies even when dynamic wind is off."),
                (nameof(Settings.PrevailingDirectionOffset), "Prevailing wind direction offset",
                    "0 adds no manual rotation. Seasonal wind and weather can still change direction."),
                (nameof(Settings.SeasonalWind), "Seasonal wind",
                    "Wind strength and prevailing direction follow real monthly averages for the map's location. " +
                    "Maps without usable coordinates use a generic 12% seasonal variation in strength with no seasonal change in direction."),
                (nameof(Settings.WindVariation), "Wind speed variation",
                    "Default is 60%. Higher values let wind speed vary more around its prevailing strength."),
                (nameof(Settings.WindDirectionRange), "Wind direction range",
                    "Default is 120°. Wind can turn this far to either side of the prevailing direction. Weather fronts can turn it further."),
                (nameof(Settings.HubHeight), "Turbine height effect",
                    "On by default. Taller turbine models experience stronger wind and reach full power at lower map wind speeds. " +
                    "Height is estimated from the model's dimensions."),
                (nameof(Settings.StormControl), "Storm protection",
                    "On by default. Turbines slow down and shut off in high winds, then restart as winds ease. " +
                    "After loading a save, previously stopped turbines can resume between 85% and 100% of the cut-out speed."),
                (nameof(Settings.CutOutWind), "Cut-out wind speed",
                    "Default is 200% of the base turbine model's rated wind speed. Output starts falling at 90% of the cut-out speed and reaches zero at cut-out. " +
                    "Turbines restart once wind drops below 85% of it."),
                (nameof(Settings.RealisticRotorSpeed), "Realistic rotor speed",
                    "On by default. Rotor animation is capped based on the average wind at turbines of the same model."),
                (nameof(Settings.PassingClouds), "Passing clouds",
                    "On by default. Passing clouds vary solar output under partly cloudy skies. The effect fades under clear or fully overcast skies."),
                (nameof(Settings.SeasonalSunshine), "Seasonal sunshine",
                    "Cloud cover for solar plants follows real monthly averages for the map's location when usable coordinates are available."),
                (nameof(Settings.EnhancedSolarLoss), "Stronger cloud effect",
                    "On by default. Increases solar losses from cloud cover, including seasonal sunshine, passing clouds and weather fronts."),
                (nameof(Settings.OvercastSolarLoss), "Solar loss under overcast skies",
                    "Sets the solar output loss at full cloud cover. Default is 75%. The base game uses 10%."),
                (nameof(Settings.RunningCosts), "Running costs",
                    "Balanced is the default. It scales wind and solar upkeep from 30% at zero output to 100% at rated output, so calm weather costs less. Base game keeps the original fixed upkeep. Custom uses a fixed percentage."),
                (nameof(Settings.CustomRunningCost), "Custom running cost",
                    "Sets wind and solar upkeep in Custom mode. Default is 60%."),
                (nameof(Settings.WeatherFronts), "Weather fronts",
                    "On by default. Passing fronts temporarily strengthen and turn the wind and increase cloud cover. " +
                    "The game handles natural disasters independently of the mod's clouds."),
                (nameof(Settings.ShowNotifications), "Weather notifications",
                    "On by default. Show alerts when a front arrives or turbines shut down in a storm."),
                (nameof(Settings.ForecastNotifications), "Forecast notifications",
                    "On by default. Warn about six in-game hours before a weather front or predicted storm shutdown."),
                (nameof(Settings.ForecastUncertainty), "Forecast uncertainty",
                    "Applies only to predictions. Actual weather runs independently. Default is 50%."),
                (nameof(Settings.DetailedLogging), "Detailed logging",
                    "Off by default. Adds periodic wind and power readings to the log."),
                (nameof(Settings.ResetToDefaults), "Reset to defaults",
                    "Restore all Dynamic Wind & Solar settings to their defaults."),
                (nameof(Settings.CreateBugReport), "Create bug report",
                    "Creates a text file with your settings, enabled mods, turbine state and recent errors, and opens its folder. " +
                    "Custom asset and mod names may appear and may contain identifying information. Nothing is uploaded. " +
                    "Read the file, then send it with one of the buttons below."),
                (nameof(Settings.BugReportResult), "Bug report status", "Shows the result of the last report attempt."),
                (nameof(Settings.EmailBugReport), "Send report by email",
                    $"Opens your email app. Attach the report file and describe what happened. You can also write to {Systems.BugReport.Email} from any email account."),
                (nameof(Settings.OpenBugReportPage), "Report on GitHub",
                    "Opens the public bug report form in your browser. Drag the report file onto the form. A free GitHub account is required."),
                (nameof(Settings.Version), "Version", "The installed mod version.")
            })
            {
                yield return new KeyValuePair<string, string>(m_Settings.GetOptionLabelLocaleID(option), label);
                yield return new KeyValuePair<string, string>(m_Settings.GetOptionDescLocaleID(option), description);
            }

            yield return CostMode(RunningCostMode.BaseGame, "Base game");
            yield return CostMode(RunningCostMode.Balanced, "Balanced");
            yield return CostMode(RunningCostMode.Custom, "Custom");
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionWarningLocaleID(nameof(Settings.ResetToDefaults)),
                "Reset all Dynamic Wind & Solar settings to their defaults?");
        }

        private KeyValuePair<string, string> Group(string group, string label) =>
            new KeyValuePair<string, string>(m_Settings.GetOptionGroupLocaleID(group), label);

        private KeyValuePair<string, string> CostMode(RunningCostMode mode, string label) =>
            new KeyValuePair<string, string>(m_Settings.GetEnumValueLocaleID(mode), label);

        public void Unload()
        {
        }
    }
}
