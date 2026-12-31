using System.Collections.Generic;
using Colossal;
using DynamicWindSolar.Systems;

namespace DynamicWindSolar
{
    internal sealed class Localization : IDictionarySource
    {
        internal const string ShadowNow = "DynamicWindSolar.TOOLTIP[WindShadowNow]";
        internal const string ShadowNowGain = "DynamicWindSolar.TOOLTIP[WindShadowNowGain]";
        internal const string ShadowNowNone = "DynamicWindSolar.TOOLTIP[WindShadowNowNone]";
        internal const string ShadowNowNoLoss = "DynamicWindSolar.TOOLTIP[WindShadowNowNoLoss]";
        internal const string ShadowUsual = "DynamicWindSolar.TOOLTIP[WindShadowUsual]";
        internal const string ShadowUsualGain = "DynamicWindSolar.TOOLTIP[WindShadowUsualGain]";
        internal const string ShadowUsualNone = "DynamicWindSolar.TOOLTIP[WindShadowUsualNone]";
        internal const string ShadowOther = "DynamicWindSolar.TOOLTIP[WindShadowOther]";
        internal const string OutlookAverage = "DynamicWindSolar.TOOLTIP[OutlookAverage]";
        internal const string OutlookAverageShadowGain = "DynamicWindSolar.TOOLTIP[OutlookAverageShadowGain]";
        internal const string OutlookAverageShadow = "DynamicWindSolar.TOOLTIP[OutlookAverageShadow]";
        internal const string OutlookMax = "DynamicWindSolar.TOOLTIP[OutlookMax]";
        internal const string OutlookMaxStorm = "DynamicWindSolar.TOOLTIP[OutlookMaxStorm]";
        internal const string SolarOutlookAverage = "DynamicWindSolar.TOOLTIP[SolarOutlookAverage]";
        internal const string SolarOutlookMax = "DynamicWindSolar.TOOLTIP[SolarOutlookMax]";
        internal const string SolarTrackerOutlook = "DynamicWindSolar.TOOLTIP[SolarTrackerOutlook]";
        internal const string SolarTrackerNeedsAssist = "DynamicWindSolar.TOOLTIP[SolarTrackerNeedsAssist]";
        private const string Solar = "DynamicWindSolar.SOLAR";
        internal const string SolarProducing = Solar + "[Producing]";
        internal const string SolarTurnedOff = Solar + "[TurnedOff]";
        internal const string SolarHighVoltageDisconnected = Solar + "[HighVoltageDisconnected]";
        internal const string SolarDisconnected = Solar + "[Disconnected]";
        internal const string SolarNight = Solar + "[Night]";
        internal const string SolarHeavyClouds = Solar + "[HeavyClouds]";
        internal const string TrackerActive = Solar + "[TrackerActive]";
        internal const string TrackerNeedsAssist = Solar + "[TrackerNeedsAssist]";
        internal const string TrackerOff = Solar + "[TrackerOff]";
        internal const string TrackerFailed = Solar + "[TrackerFailed]";
        internal const string TrackerInactive = Solar + "[TrackerInactive]";

        internal const string WindMapName = "Wind map";

        internal const string CompareAverageTip = "Use the daily average to pick a spot. Even a spot with wind shadow can do well.";
        internal const string SpaceRowsTip = "Leave space between turbines and place rows across the usual wind direction.";
        internal const string MixSitesTip = "Build on slopes and in valleys too. Hilltop turbines may stop in storms.";
        internal const string TrySmallerTurbinesTip = "In very strong wind, a shorter turbine can make more power than a taller one.";
        internal const string MixSizesTip = "Small turbines can fill gaps and have little effect on tall ones.";
        internal const string CheckWindShadowTip = "Wind shadow matters most when winds are light or moderate.";
        internal const string AddSolarTip = "Solar panels can still make power in calm weather and storms when there is sunlight.";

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
            yield return Group(Settings.Fronts, "Stronger wind and clouds");
            yield return Group(Settings.Forecast, "Forecast");
            yield return Group(Settings.Tips, "Tips");
            yield return Group(Settings.General, "General");
            yield return Group(Settings.Support, "Support");

            foreach (var (option, label, description) in new[]
            {
                (nameof(Settings.DynamicWind), "Dynamic wind",
                    "Varies wind speed and direction over time and softens wind on exposed hilltops."),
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
                    "Default is 120°. Wind can turn this far to either side of the prevailing direction. It can turn further when stronger wind and clouds move in."),
                (nameof(Settings.HubHeight), "Turbine height effect",
                    "On by default. Taller turbine models experience stronger wind and reach full power at lower map wind speeds. " +
                    "Height is estimated from the model's dimensions."),
                (nameof(Settings.StormControl), "Storm protection",
                    "On by default. High winds reduce wind power and can stop the rotor. Solar and battery upgrades keep working. " +
                    "After loading a save, previously stopped turbines can resume between 85% and 100% of the cut-out speed."),
                (nameof(Settings.CutOutWind), "Cut-out wind speed",
                    "Default is 200% of the base turbine model's rated wind speed. Wind output starts falling at 90% of the cut-out speed and reaches zero at cut-out. " +
                    "Turbines restart once wind drops below 85% of it."),
                (nameof(Settings.RealisticRotorSpeed), "Realistic rotor speed",
                    "On by default. Rotor animation is capped based on the average wind at turbines of the same model."),
                (nameof(Settings.WindDependentNoise), "Wind-dependent noise",
                    "On by default. Turbines are quieter in light wind and silent when stopped."),
                (nameof(Settings.SmallTurbineDifferences), "Small turbine differences",
                    "On by default. Each turbine gets a fixed output adjustment of up to 2% based on its location. Output stays within rated capacity. " +
                    "A turbine may stay up to 2% below rated output, even in strong wind."),
                (nameof(Settings.LocalGusts), "Local gusts",
                    "On by default. Passing gusts vary wind speed slightly across a farm. Storm protection and predictions use wind without these gusts."),
                (nameof(Settings.WindShadow), "Wind shadow",
                    "On by default. Turbines slow the wind for turbines behind them. Solar upgrades continue generating from sunlight and cloud cover."),
                (nameof(Settings.WindShadowStrength), "Wind shadow strength",
                    "Default is 50%. Higher values increase how much turbines slow the wind behind them."),
                (nameof(Settings.ShowWindShadowWhenPlacing), "Show wind and solar details when placing",
                    "On by default. Preview 24-hour average and maximum output when placing a turbine or solar plant. " +
                    "The turbine preview also works when moving a turbine and shows wind speed and wind shadow when enabled."),
                (nameof(Settings.ShowWindMapWhilePlacingTurbines), "Show wind map while placing turbines",
                    "Shows the wind at the rotor height of the turbine you are placing."),
                (nameof(Settings.PassingClouds), "Passing clouds",
                    "On by default. Passing clouds vary solar output under partly cloudy skies. The effect fades under clear or fully overcast skies."),
                (nameof(Settings.SeasonalSunshine), "Seasonal sunshine",
                    "Adjusts cloud cover for solar plants based on how cloudy the month usually is at the map's location. Requires usable map coordinates."),
                (nameof(Settings.EnhancedSolarLoss), "Stronger cloud effect",
                    "On by default. Increases solar losses from cloud cover, including seasonal changes, passing clouds and clouds that come with stronger wind."),
                (nameof(Settings.OvercastSolarLoss), "Solar loss under overcast skies",
                    "Sets the solar output loss at full cloud cover. Default is 75%. The base game uses 10%."),
                (nameof(Settings.SunTracking), "Sun tracking",
                    "On by default. Flattens the solar plant upgrade's production curve and enables the turbine's Solar Tracker. " +
                    "The Solar Tracker gives more power in the morning and evening, never less at noon, and about 25% more over a clear day. It needs Solar Assist. " +
                    "Purchased Solar Tracker upgrades are stored in city saves."),
                (nameof(Settings.SnowOnSolarPanels), "Snow on solar panels",
                    "On by default. Snowfall covers solar panels and reduces their output. Sunlight and warm air clear the panels. An active tracker sheds snow twice as fast. Works even if snow visuals are hidden in the game."),
                (nameof(Settings.SolarBatteriesAtNight), "Batteries work without sun or wind",
                    "Base game batteries in solar plants stop at night. This lets them power your city."),
                (nameof(Settings.RunningCosts), "Running costs",
                    "Balanced is the default. It targets 30% of normal upkeep at zero output and 100% at rated output for wind and solar. " +
                    "Base game keeps the original upkeep. Custom targets a fixed percentage. Fixed upgrade costs can limit the savings."),
                (nameof(Settings.CustomRunningCost), "Custom running cost",
                    "Sets the target share of normal wind and solar upkeep in Custom mode. Default is 60%."),
                (nameof(Settings.WeatherFronts), "Stronger wind and clouds",
                    "On by default. Every few days the wind briefly picks up, turns and brings more clouds. " +
                    "The game handles natural disasters independently of the mod's clouds."),
                (nameof(Settings.ShowNotifications), "Weather notifications",
                    "On by default. Show alerts when stronger wind arrives or turbines shut down in a storm."),
                (nameof(Settings.ForecastNotifications), "Forecast notifications",
                    "On by default. Warns up to six in-game hours before stronger wind arrives or turbines may shut down in a storm."),
                (nameof(Settings.SmartWarnings), "Smart warnings",
                    "Show power warnings in the forecast and on its toolbar button."),
                (nameof(Settings.ShowAddOns), "Show add-ons",
                    "Shows the Add-ons section in the forecast window."),
                (nameof(Settings.ForecastUncertainty), "Forecast uncertainty",
                    "Applies only to predictions. Actual weather runs independently. Default is 50%."),
                (nameof(Settings.CompareAverageTip), "Compare averages: " + CompareAverageTip, CompareAverageTip),
                (nameof(Settings.SpaceRowsTip), "Space the rows: " + SpaceRowsTip, SpaceRowsTip),
                (nameof(Settings.MixSitesTip), "Mix sites: " + MixSitesTip, MixSitesTip),
                (nameof(Settings.TrySmallerTurbinesTip), "Try smaller turbines: " + TrySmallerTurbinesTip, TrySmallerTurbinesTip),
                (nameof(Settings.MixSizesTip), "Mix sizes: " + MixSizesTip, MixSizesTip),
                (nameof(Settings.CheckWindShadowTip), "Check wind shadow: " + CheckWindShadowTip, CheckWindShadowTip),
                (nameof(Settings.AddSolarTip), "Add solar panels: " + AddSolarTip, AddSolarTip),
                (nameof(Settings.DetailedLogging), "Detailed logging",
                    "Off by default. Adds periodic wind and power readings to the log."),
                (nameof(Settings.ResetToDefaults), "Reset to defaults",
                    "Restore the options on this page to their defaults."),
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
            yield return new KeyValuePair<string, string>("DynamicWindSolar.TURBINE[NoiseNow]", "Noise now");
            yield return new KeyValuePair<string, string>(ShadowNow, "Wind shadow now: {SHADOW}% ({OUTPUT} MW)");
            yield return new KeyValuePair<string, string>(ShadowNowGain, "Wind shadow now: {GAIN} MW");
            yield return new KeyValuePair<string, string>(ShadowNowNone, "Wind shadow now: none");
            yield return new KeyValuePair<string, string>(ShadowNowNoLoss, "Wind shadow now: no power lost now");
            yield return new KeyValuePair<string, string>(ShadowUsual, "Shadow in usual wind: {SHADOW}%");
            yield return new KeyValuePair<string, string>(ShadowUsualGain, "Shadow in usual wind: {GAIN} MW");
            yield return new KeyValuePair<string, string>(ShadowUsualNone, "Shadow in usual wind: none");
            yield return new KeyValuePair<string, string>(ShadowOther, "Other turbines: {VALUE} MW");
            yield return new KeyValuePair<string, string>(OutlookAverage, "24 h average: {OUTPUT} MW, {WIND} km/h");
            yield return new KeyValuePair<string, string>(OutlookAverageShadowGain, "24 h average: {OUTPUT} MW, {WIND} km/h, shadow {GAIN} MW");
            yield return new KeyValuePair<string, string>(OutlookAverageShadow, "24 h average: {OUTPUT} MW, {WIND} km/h, shadow {SHADOW}%");
            yield return new KeyValuePair<string, string>(OutlookMax, "24 h max: {OUTPUT} MW, {WIND} km/h");
            yield return new KeyValuePair<string, string>(OutlookMaxStorm, "24 h max: {OUTPUT} MW, {WIND} km/h, storm stop");
            yield return new KeyValuePair<string, string>(SolarOutlookAverage, "24 h average: {OUTPUT} MW");
            yield return new KeyValuePair<string, string>(SolarOutlookMax, "24 h maximum: {OUTPUT} MW");
            yield return new KeyValuePair<string, string>(SolarTrackerOutlook, "Solar 24 h average: {BEFORE} -> {AFTER} MW");
            yield return new KeyValuePair<string, string>(SolarTrackerNeedsAssist, "Buy Solar Assist first");
            yield return new KeyValuePair<string, string>(SolarProducing, "Producing");
            yield return new KeyValuePair<string, string>(SolarTurnedOff, "Turned off");
            yield return new KeyValuePair<string, string>(SolarHighVoltageDisconnected, "No high-voltage connection");
            yield return new KeyValuePair<string, string>(SolarDisconnected, "Disconnected from the electricity grid");
            yield return new KeyValuePair<string, string>(SolarNight, "Night");
            yield return new KeyValuePair<string, string>(SolarHeavyClouds, "Heavy clouds");
            yield return new KeyValuePair<string, string>(Solar + "[Tracker]", "Sun tracking");
            yield return new KeyValuePair<string, string>(Solar + "[TrackerGain]", "Tracker gain now");
            yield return new KeyValuePair<string, string>(TrackerActive, "active");
            yield return new KeyValuePair<string, string>(TrackerNeedsAssist, "needs Solar Assist");
            yield return new KeyValuePair<string, string>(TrackerOff, "off in Options");
            yield return new KeyValuePair<string, string>(TrackerFailed, "disabled after an error");
            yield return new KeyValuePair<string, string>(TrackerInactive, "inactive");
            const string tracker = SolarTrackerPrefabSystem.Tracker;
            const string trackerDescription = "Turns the solar panels toward the sun. More power in the morning and evening, never less at noon, and about 25% more over a clear day. Needs Solar Assist. Sheds snow twice as fast.";
            yield return new KeyValuePair<string, string>($"Assets.NAME[{tracker}]", "Solar Tracker");
            yield return new KeyValuePair<string, string>($"Assets.UPGRADE_NAME[{tracker}]", "Solar Tracker");
            yield return new KeyValuePair<string, string>($"Assets.UPGRADE_DESCRIPTION[{tracker}]", trackerDescription);
            yield return new KeyValuePair<string, string>($"Assets.DESCRIPTION[{tracker}]", trackerDescription);
            yield return new KeyValuePair<string, string>(Solar + "[Status]", "Solar status");
            yield return new KeyValuePair<string, string>(Solar + "[SunHeight]", "Sun height");
            yield return new KeyValuePair<string, string>(Solar + "[CloudCover]", "Cloud cover");
            yield return new KeyValuePair<string, string>(Solar + "[SnowCover]", "Snow on panels");
            yield return new KeyValuePair<string, string>(Solar + "[SnowLoss]", "Output lost to snow");
            yield return new KeyValuePair<string, string>(Solar + "[CloudLoss]", "Output lost to clouds");
            yield return new KeyValuePair<string, string>(Solar + "[WorkerLoss]", "Output lost to missing workers");
            yield return new KeyValuePair<string, string>(Solar + "[Output]", "Solar output");
            yield return new KeyValuePair<string, string>(Solar + "[Average]", "24 h average");
            yield return new KeyValuePair<string, string>(Solar + "[Max]", "24 h maximum");
            yield return new KeyValuePair<string, string>(Solar + "[Panels]", "Solar panels");
            yield return new KeyValuePair<string, string>(Solar + "[UpgradeAverage]", "Solar 24 h average");
            yield return new KeyValuePair<string, string>(Solar + "[UpgradeMax]", "Solar 24 h maximum");
            yield return new KeyValuePair<string, string>(Solar + "[MixedOutputTooltip]",
                "Estimated from combined output. Solar generation follows sunlight and cloud cover.");
            yield return new KeyValuePair<string, string>(Solar + "[RunningCost]", "Running cost");
            yield return new KeyValuePair<string, string>($"Infoviews.INFOVIEW[{WindMapSystem.InfoviewId}]", WindMapName);
            yield return new KeyValuePair<string, string>($"Infoviews.INFOMODE[{WindMapSystem.InfoviewId}]", WindMapName);
            yield return new KeyValuePair<string, string>($"Infoviews.INFOMODE_TOOLTIP[{WindMapSystem.InfoviewId}]",
                "See where the wind is strong at turbine height.");
            foreach (var (key, text) in new[]
            {
                ("Title", WindMapName), ("Height", "Height"),
                ("Metres", "{HEIGHT} m"), ("Rotor", "Rotor: {HEIGHT} m"), ("Speed", "Wind speed (km/h)"), ("Shadow", "Wind shadow"),
                ("Close", "Turn off wind map"), ("CloseSymbol", "×"), ("Unavailable", "Wind map unavailable")
            })
                yield return new KeyValuePair<string, string>($"DynamicWindSolar.WINDMAP[{key}]", text);

            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Title]", "IMPORTANT: less wind power");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Intro]", $"Version 1.2 adds wind shadow. Turbines standing behind each other now get less wind.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Impact]", "In this city right now: {LOSS}");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Calm]", "The loss depends on wind speed and direction.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[WindSpeed]", "The loss is highest in light wind and close to zero in strong wind.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Advice]", "Check your power supply, or spread your turbines out.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Keep]", "Keep wind shadow");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Disable]", "Turn it off");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Options]", "You can change this at any time in Options.");
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionWarningLocaleID(nameof(Settings.ResetToDefaults)),
                "Restore the options on this page to their defaults?");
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
