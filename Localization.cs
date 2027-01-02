using System.Collections.Generic;
using Colossal;
using DynamicWindSolar.Systems;

namespace DynamicWindSolar
{
    internal sealed partial class Localization : IDictionarySource
    {
        private static readonly Dictionary<string, string> ForecastWarnings = new()
        {
            ["ForecastCloudy"] = "Cloudy tomorrow, batteries likely will not fill",
            ["ForecastStorageAdvice"] = "have charged storage or backup power ready",
            ["ForecastShortage"] = "Power shortage likely {0}, so {1}",
            ["ForecastBatteryStorage"] = "{0}, so {1}",
            ["ForecastBatteryEmpty"] = "Battery is empty",
            ["ForecastBatterySoon"] = "Battery runs out soon",
            ["ForecastBatteryRunsOut"] = "Battery runs out {0}",
            ["ForecastBatteryConsequence"] = "{0} · {1}",
            ["ForecastBatteryNextConsequence"] = "{0} · then {1}",
            ["ForecastCityShortage"] = "the city faces a shortage",
            ["ForecastMoreImports"] = "the city needs more imports",
            ["ForecastNeedsImports"] = "the city needs imports",
            ["ForecastBatteryNearlyEmpty"] = "Battery nearly empty {0} (about {1:0}%)",
            ["ForecastLessThanHour"] = "less than 1 h",
            ["ForecastAboutHours"] = "about {0:0} h",
            ["ForecastCityOnBattery"] = "The city runs on battery, likely empty in {0}",
        };

        internal static string ForecastWarning(string key, params object[] args)
        {
            var dictionary = Game.SceneFlow.GameManager.instance?.localizationManager?.activeDictionary;
            string template = dictionary != null && dictionary.TryGetValue($"DynamicWindSolar.FORECAST[{key}]", out var translated)
                ? translated : ForecastWarnings.TryGetValue(key, out string warning) ? warning : WeatherTemplates[key];
            return string.Format(template, args);
        }

        internal const string PreviewSitePending = "DynamicWindSolar.TOOLTIP[SitePending]";
        internal const string PreviewSiteUnavailable = "DynamicWindSolar.TOOLTIP[SiteUnavailable]";
        internal const string PreviewSite = "DynamicWindSolar.TOOLTIP[Site]";
        internal const string PreviewSiteStorm = "DynamicWindSolar.TOOLTIP[SiteStorm]";
        internal const string PreviewYearlyAverage = "DynamicWindSolar.TOOLTIP[YearlyAverage]";
        internal const string PreviewYearlyPending = "DynamicWindSolar.TOOLTIP[YearlyPending]";
        internal const string PreviewYearlyUnavailable = "DynamicWindSolar.TOOLTIP[YearlyUnavailable]";
        internal const string PreviewWind = "DynamicWindSolar.TOOLTIP[WindNow]";
        internal const string PreviewWindWithShadow = "DynamicWindSolar.TOOLTIP[WindNowWithShadow]";
        internal const string PreviewShadow = "DynamicWindSolar.TOOLTIP[WindShadow]";
        internal const string PreviewWindOutputOutlook = "DynamicWindSolar.TOOLTIP[WindOutputOutlook]";
        internal const string PreviewWindSpeedOutlook = "DynamicWindSolar.TOOLTIP[WindSpeedOutlook]";
        internal const string PreviewShadowOutlook = "DynamicWindSolar.TOOLTIP[ShadowOutlook]";
        internal const string PreviewStormOutlook = "DynamicWindSolar.TOOLTIP[StormOutlook]";
        internal const string PreviewOtherTurbines = "DynamicWindSolar.TOOLTIP[OtherTurbines]";
        internal const string SolarOutlook = "DynamicWindSolar.TOOLTIP[SolarOutlook]";
        internal const string SolarBestHours = "DynamicWindSolar.TOOLTIP[SolarBestHours]";
        internal const string SolarBestSingle = "DynamicWindSolar.TOOLTIP[SolarBestSingle]";
        internal const string SolarBestRange = "DynamicWindSolar.TOOLTIP[SolarBestRange]";
        internal const string SolarPlacementHint = "DynamicWindSolar.TOOLTIP[SolarPlacementHint]";
        internal const string SolarTrackerOutlook = "DynamicWindSolar.TOOLTIP[SolarTrackerOutlook]";
        internal const string SolarTrackerNeedsAssist = "DynamicWindSolar.TOOLTIP[SolarTrackerNeedsAssist]";
        private const string Solar = "DynamicWindSolar.SOLAR";
        private const string Panel = "DynamicWindSolar.PANEL";
        internal static string PanelKey(string name) => Panel + "[" + name + "]";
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

        internal const string WindChangesOverTimeLabel = "Wind changes over time";
        internal const string WeatherFrontsLabel = "Weather fronts";

        private readonly Settings m_Settings;

        internal Localization(Settings settings)
        {
            m_Settings = settings;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            yield return new KeyValuePair<string, string>(m_Settings.GetSettingsLocaleID(), Mod.Name);
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionTabLocaleID(Settings.Gameplay), "Gameplay");
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionTabLocaleID(Settings.Forecast), "Forecast");
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionTabLocaleID(Settings.Advanced), "Advanced");
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionTabLocaleID(Settings.Help), "Help");

            yield return Group(Settings.Wind, "Wind");
            yield return Group(Settings.Turbines, "Turbines");
            yield return Group(Settings.Solar, "Solar");
            yield return Group(Settings.Batteries, "Batteries");
            yield return Group(Settings.Costs, "Running costs");
            yield return Group(Settings.Placement, "Placement");

            yield return Group(Settings.WarningsAndNotifications, "Warnings and notifications");
            yield return Group(Settings.ForecastWindow, "Forecast window");

            yield return Group(Settings.AdvancedWind, "Wind");
            yield return Group(Settings.TurbineOutput, "Turbine output");
            yield return Group(Settings.TurbineAppearanceAndNoise, "Turbine appearance and noise");
            yield return Group(Settings.Clouds, "Clouds");
            yield return Group(Settings.ForecastOptions, "Forecast");
            yield return Group(Settings.Reset, "Reset");

            yield return Group(Settings.News, "News");
            yield return Group(Settings.Tips, "Tips");
            yield return Group(Settings.BugReports, "Bug reports");
            yield return Group(Settings.Diagnostics, "Diagnostics");

            foreach (var (option, label, description) in new[]
            {
                (nameof(Settings.WindBalance), "Wind balance",
                    "Balanced is the default, with Gentle for less wind and Strong for more. Classic uses the older 1.4.1 wind model and can give much stronger wind on many maps."),
                (nameof(Settings.DynamicWind), WindChangesOverTimeLabel,
                    "Varies wind speed and direction, softens very strong local wind and helps turbines produce in light wind. Seasonal wind, Weather fronts and Wind balance work independently."),
                (nameof(Settings.WindVariation), "Wind speed variation",
                    "Higher values make windy and calm periods more noticeable. The default is 60%."),
                (nameof(Settings.WindDirectionRange), "Wind direction range",
                    "By default, the wind can turn up to 120 degrees each way around its usual direction. Seasonal wind and Weather fronts can turn it further."),
                (nameof(Settings.SeasonalWind), "Seasonal wind",
                    "Wind speed and direction follow the seasons. Maps without usable location data get seasonal changes in speed only."),
                (nameof(Settings.WeatherFronts), WeatherFrontsLabel,
                    "Every few days a weather front brings stronger wind, a change in direction and more clouds. Weather fronts work even when Wind changes over time is off."),
                (nameof(Settings.WindShadow), "Wind shadow",
                    "Turbines slow the wind behind them, so nearby turbines may produce less power."),
                (nameof(Settings.WindShadowStrength), "Wind shadow strength",
                    "Higher values make turbines slow the wind behind them more. The default is 50%."),
                (nameof(Settings.StormControl), "Storm protection",
                    "Very strong wind reduces wind power and can stop turbines. Turbines gradually restart once the wind drops far enough."),
                (nameof(Settings.CutOutWind), "Storm shutdown speed",
                    "Sets when turbines stop in strong wind. The default is twice the wind speed the base turbine needs for full power."),
                (nameof(Settings.EnhancedSolarLoss), "Cloud effect on solar power",
                    "Uses the cloud loss setting below in place of the game's usual solar power loss."),
                (nameof(Settings.OvercastSolarLoss), "Solar loss under full cloud cover",
                    "Sets how much solar power is lost under full cloud cover. The default is 75%, leaving 25% of clear-sky output."),
                (nameof(Settings.SunTracking), "Sun tracking",
                    "Tracking upgrades improve morning and evening power. A turbine's Solar Tracker needs Solar Assist."),
                (nameof(Settings.SnowOnSolarPanels), "Snow on solar panels",
                    "Snow can reduce solar power by up to 80%. Sunlight and warmth clear snow twice as fast when a tracker is active."),
                (nameof(Settings.SolarBatteriesAtNight), "Battery power without sun or wind",
                    "Charged batteries in working solar plants and turbines can supply power when sunlight or wind is too low to generate power."),
                (nameof(Settings.RunningCosts), "Running costs",
                    "Balanced is the default and scales wind and solar upkeep from 30% to 100% as output rises. Choose Base game for normal upkeep or Custom for a fixed target."),
                (nameof(Settings.CustomRunningCost), "Custom running cost",
                    "Sets the target share of normal wind and solar upkeep. The default is 60%, and fixed upgrade costs can raise the total."),
                (nameof(Settings.ShowWindShadowWhenPlacing), "Show placement details",
                    "See the site rating and a 24-hour forecast when placing or moving turbines. See expected output when placing solar plants or upgrades."),
                (nameof(Settings.ShowWindMapWhilePlacingTurbines), "Show wind map when placing turbines",
                    "Opens the wind map automatically at the rotor height of the turbine you are placing."),
                (nameof(Settings.SmartWarnings), "Smart warnings",
                    "Shows power shortage and battery warnings in the forecast and on its toolbar button. Pop-ups also need Weather and power notifications."),
                (nameof(Settings.ShowNotifications), "Weather and power notifications",
                    "Shows alerts when weather fronts arrive, turbines stop in storms or snow covers panels. With Smart warnings on, it also shows power and battery alerts."),
                (nameof(Settings.ForecastNotifications), "Advance weather notifications",
                    "Warns you up to six game hours before major wind changes, weather fronts or storm shutdowns."),
                (nameof(Settings.ShowAddOns), "Show add-ons",
                    "Shows optional add-ons and their installation status in the forecast window."),
                (nameof(Settings.WindStrength), "Wind strength",
                    "Adjusts wind speed across the map, even when Wind changes over time is off. At 100%, the selected wind balance sets the strength."),
                (nameof(Settings.PrevailingDirectionOffset), "Wind direction offset",
                    "Positive values turn the wind clockwise and negative values turn it counterclockwise. At zero, the wind gets no extra turn."),
                (nameof(Settings.HubHeight), "Turbine height effect",
                    "Taller turbines reach full power in lighter wind and may stop sooner in storms."),
                (nameof(Settings.LocalGusts), "Local gusts",
                    "Short gusts vary the output of nearby turbines. Storm protection and forecasts of later hours ignore these gusts."),
                (nameof(Settings.SmallTurbineDifferences), "Small differences between turbines",
                    "Each turbine gets a fixed output adjustment of up to 2% based on its location. Its output stays within its maximum power."),
                (nameof(Settings.RealisticRotorSpeed), "Rotor speed follows wind",
                    "Rotors turn faster in stronger wind, even after reaching full power. Storm shutdown speed shapes their speed in strong wind, even with Storm protection off."),
                (nameof(Settings.WindDependentNoise), "Wind-dependent noise",
                    "Turbines cause less noise pollution in light wind and none when stopped."),
                (nameof(Settings.PassingClouds), "Passing clouds",
                    "Solar power rises and falls as clouds pass, especially under partly cloudy skies."),
                (nameof(Settings.SeasonalSunshine), "Seasonal cloud cover",
                    "Solar power follows the usual cloud cover for each month when the map has usable location data."),
                (nameof(Settings.ForecastUncertainty), "Forecast uncertainty",
                    "Higher values make later forecasts less certain without changing the weather. The default is 50%, and 0% removes added forecast errors."),
                (nameof(Settings.ResetToDefaults), "Reset all settings",
                    "Restores the default settings on every tab. Your current choices will be replaced."),
                (nameof(Settings.ShowWhatsNew), "Show what's new",
                    "Open the news card. If you are in the main menu, it will open in your next city."),
                (nameof(Settings.ShowNewsAfterUpdates), "Show news after updates",
                    "Show the news card in a city after the mod is updated."),
                (nameof(Settings.CompareAverageTip), "Compare yearly output\n" +
                    "Check the site rating and yearly average before building. A windy moment can be misleading.",
                    "The site rating is based on yearly output at that location."),
                (nameof(Settings.SpaceRowsTip), "Leave space between turbines\n" +
                    "Place rows across the usual wind direction. Leave enough space to reduce wind shadow.",
                    "Wind shadow slows the wind behind each turbine."),
                (nameof(Settings.MixSitesTip), "Try different sites\n" +
                    "Compare hilltops, slopes and valleys. Exposed turbines may stop more often in storms.",
                    "The yearly average accounts for storm shutdowns when Storm protection is on."),
                (nameof(Settings.TrySmallerTurbinesTip), "Try shorter turbines\n" +
                    "In very strong wind, a shorter turbine may keep running when a taller one stops.",
                    "With Turbine height effect on, taller turbines experience stronger wind."),
                (nameof(Settings.MixSizesTip), "Mix turbine sizes\n" +
                    "Try smaller turbines in gaps. Check how much wind shadow they cause for nearby turbines.",
                    "Turbine height, rotor size and spacing all affect wind shadow."),
                (nameof(Settings.CheckWindShadowTip), "Check wind shadow\n" +
                    "Wind shadow can cost more power in light or moderate wind. Check the turbine's wind shadow reading before adding another row.",
                    "The placement preview shows wind shadow before you build."),
                (nameof(Settings.AddSolarTip), "Add solar panels\n" +
                    "Solar panels can still produce power in daylight when the wind drops or a storm stops the turbine.",
                    "A turbine's solar upgrade uses sunlight and cloud cover."),
                (nameof(Settings.CreateBugReport), "Create bug report",
                    "Saves settings, mods, readings and errors in a local file and tries to open its folder. Check custom asset and mod names before sharing the file yourself."),
                (nameof(Settings.BugReportResult), "Bug report status",
                    "Shows the saved file name or explains why the report could not be saved."),
                (nameof(Settings.EmailBugReport), "Open email app",
                    $"Opens an email to {BugReport.Email}. Attach the report and describe what happened before sending."),
                (nameof(Settings.OpenBugReportPage), "Report on GitHub",
                    "Opens the public bug report form. Sign in to GitHub and check the report before attaching it."),
                (nameof(Settings.DetailedLogging), "Detailed logging",
                    "Adds regular wind and power readings to the log for troubleshooting. Leave it off unless you are investigating a problem."),
                (nameof(Settings.Version), "Mod version",
                    "Shows the installed version of Dynamic Wind & Solar.")
            })
            {
                yield return new KeyValuePair<string, string>(m_Settings.GetOptionLabelLocaleID(option), label);
                yield return new KeyValuePair<string, string>(m_Settings.GetOptionDescLocaleID(option), description);
            }

            yield return new KeyValuePair<string, string>(m_Settings.GetEnumValueLocaleID(WindBalanceMode.Gentle), "Gentle");
            yield return new KeyValuePair<string, string>(m_Settings.GetEnumValueLocaleID(WindBalanceMode.Balanced), "Balanced");
            yield return new KeyValuePair<string, string>(m_Settings.GetEnumValueLocaleID(WindBalanceMode.Strong), "Strong");
            yield return new KeyValuePair<string, string>(m_Settings.GetEnumValueLocaleID(WindBalanceMode.Classic), "Classic");
            yield return CostMode(RunningCostMode.BaseGame, "Base game");
            yield return CostMode(RunningCostMode.Balanced, "Balanced");
            yield return CostMode(RunningCostMode.Custom, "Custom");
            foreach (var (key, value) in new (string, string)[]
            {
                ("None", "None"),
                ("Poor", "Poor"),
                ("Fair", "Average"),
                ("Good", "Good"),
                ("Excellent", "Excellent"),
                ("SiteRating", "Site rating"),
                ("SiteYearlyAverage", "Yearly average"),
                ("SiteYearlyValue", "{POWER} ({SHARE}%)"),
                ("SiteCalculating", "Calculating…"),
                ("SiteUnavailable", "Unavailable"),
                ("Wind", "Wind"),
                ("Solar", "Solar"),
                ("Output", "Output"),
                ("Efficiency", "Efficiency"),
                ("WindSpeed", "Wind speed"),
                ("WindTooltip", "Displayed wind includes shadow effects and local gusts. Storm protection ignores local gusts."),
                ("WindShadowStatus", "Wind shadow"),
                ("WindShadowReason", "Other turbines take part of the wind."),
                ("SmallShadowLoss", "<1% loss"),
                ("ForecastRestart", "Forecast restart"),
                ("Details", "Details"),
                ("FullPowerAt", "Full power at"),
                ("SlowsDownFrom", "Slows down from"),
                ("StopsAt", "Stops at"),
                ("StormShutdownThresholds", "Wind power falls above 90% of the storm shutdown speed and stops at 100%. Turbines can restart below 85%."),
                ("RestartsBelow", "Restarts below"),
                ("TurbineHeight", "Turbine height"),
                ("RunningCost", "Running cost"),
                ("FloorGeneration", "Battery floor generation"),
                ("SmallFloorGeneration", "<0.001 MW"),
                ("FloorGenerationTooltip", "Residual generation from keeping the battery available during storm protection. It is excluded from output-based running costs."),
                ("PowerCurve", "Power curve"),
                ("CurveNow", "Now"),
                ("CurveUnavailable", "Curve unavailable"),
                ("OffStatus", "Switched off"),
                ("OffReason", "The building is inactive."),
                ("StoppedStatus", "Stopped"),
                ("StoppedReason", "The building cannot generate power."),
                ("StormStatus", "Stopped by storm protection"),
                ("StormReason", "Waiting for wind to fall below restart speed."),
                ("RestartingStatus", "Restarting"),
                ("RestartingReason", "Wind output is ramping back up."),
                ("ThrottledStatus", "Throttled by storm protection"),
                ("ThrottledReason", "High wind is limiting wind output."),
                ("ReducedStatus", "Reduced efficiency"),
                ("ReducedReason", "Building efficiency is limiting output."),
                ("UnknownStatus", "Unknown"),
                ("UnknownReason", "Current readings are unavailable."),
                ("NearFullStatus", "Near full power"),
                ("LightWindStatus", "Light wind"),
                ("BelowFullReason", "Wind is below full-power speed."),
                ("RunningStatus", "Running"),
                ("Today", "Today"),
                ("Tomorrow", "Tomorrow"),
            })
                yield return new KeyValuePair<string, string>(PanelKey(key), value);

            foreach (var (key, value) in new (string, string)[]
            {
                ("BatteryCharge", "Battery charge"),
                ("FullPower", "Full power"),
                ("ClearSky", "Clear sky"),
                ("Charging", "Charging {POWER}"),
                ("Discharging", "Discharging {POWER}"),
                ("Idle", "Idle"),
                ("NextHourTip", "Next hour: about {POWER}"),
                ("GridBatteryTip", "The triangle shows stored charge. Charging and discharging show grid flow through regular batteries."),
                ("ResultNow", "Wind & solar result"),
                ("PerMonth", " /month"),
                ("ChangesWithWeather", "changes with the weather"),
                ("Exporting", "exporting {POWER}"),
                ("SoldInCity", "Sold in the city"),
                ("Exported", "Exported"),
                ("Upkeep", "Upkeep"),
                ("Result", "Result"),
                ("ForecastTitle", "Wind & Solar Forecast"),
                ("NowTime", "Now {TIME}"),
                ("ElectricityAvailability", "Electricity availability"),
                ("ElectricityTrade", "Electricity trade"),
                ("Production", "Production"),
                ("Consumption", "Consumption"),
                ("Missing", "Missing"),
                ("Surplus", "Surplus"),
                ("Import", "Import"),
                ("Export", "Export"),
                ("Price", "Price"),
                ("TradePrice", "{MONEY} per MW"),
                ("TradePriceHelp", "Per month, at the current flow."),
                ("NoOutsideConnection", "No outside connection"),
                ("TradeUnavailable", "Trade reading unavailable"),
                ("MeterValue", "{LABEL}: {POWER}"),
                ("Rising", "Rising"),
                ("Falling", "Falling"),
                ("FlowImport", "Importing electricity"),
                ("FlowExport", "Exporting electricity"),
                ("CityPowerPaused", "Production is estimated while paused."),
                ("Wasted", "{POWER} wasted"),
                ("WasteBottleneck", "Bottleneck: {POWER}"),
                ("WasteExport", "Export is full: {POWER}"),
                ("WasteUnconnected", "{POWER}: no outside connection"),
                ("WasteBottleneckHelp", "A power line is full. Add another line or a transformer."),
                ("WasteExportHelp", "The outside power line is full. Add another line to the edge of the map."),
                ("WasteUnconnectedHelp", "Connect a power line to the edge of the map to sell it."),
                ("PriceNow", "Price now"),
                ("PricePerMWh", "{CURRENCY} per MWh"),
                ("SellExport", "Sell (export)"),
                ("BuyImport", "Buy (import)"),
                ("CityServiceFee", "Service fee (your city)"),
                ("MoneyByModel", "Money by model"),
                ("Model", "Model"),
                ("Number", "No."),
                ("ServiceFee", "Service Fee"),
                ("Wind", "Wind"),
                ("Solar", "Solar"),
                ("Battery", "Battery"),
                ("SolarPanels", "Solar panels"),
                ("Total", "Total"),
                ("CityImport", "City imports"),
                ("PerInstalledMW", "{MONEY} per installed MW"),
                ("PanelsNeedTurbine", "Panels need a turbine."),
                ("TurbineList", "Turbine list"),
                ("Height", "Height"),
                ("Now", "Now"),
                ("NowMaxMW", "Now / max (MW)"),
                ("RangeMW", "24 h range (MW)"),
                ("Status", "Status"),
                ("Range", "24 h range"),
                ("OutputPercent", "Output (% of maximum)"),
                ("WindAtTurbines", "Wind at your turbines"),
                ("WindByHeight", "Wind by height"),
                ("PrevailingWind", "Prevailing wind this month"),
                ("Timing", "Forecast timing"),
                ("Updates", "Updated {LAST} · Next update {NEXT}"),
                ("LessCertain", "Less certain later"),
                ("Details", "Details"),
                ("Next24Hours", "Next 24 hours"),
                ("ChartLabel", "24-hour power chart"),
                ("Cause", "Main loss"),
                ("PlantsOff", "Wind and solar plants are switched off"),
                ("Calculating", "Reading city power and weather…"),
                ("NoPlants", "Build a wind turbine or solar plant to see the forecast."),
                ("WarningsOn", "Smart warnings: on"),
                ("WarningsOff", "Smart warnings: off"),
                ("Alerts", "Forecast alerts"),
                ("NotEnough", "Not enough electricity: {POWER} missing"),
                ("StormStopTooltip", "Up to {STOPPED} of {TOTAL} may stop"),
                ("MayStart", "May start"),
                ("Today", "Today"),
                ("Tomorrow", "Tomorrow"),
                ("DayPlus", "Day +{DAY}"),
                ("DirectionUnknown", "Wind direction unknown"),
                ("WindHeading", "Wind heading {DIRECTION}"),
                ("WindFrom", "Wind from {DIRECTION} ({DEGREES}°)"),
                ("North", "north"),
                ("Northeast", "northeast"),
                ("East", "east"),
                ("Southeast", "southeast"),
                ("South", "south"),
                ("Southwest", "southwest"),
                ("West", "west"),
                ("Northwest", "northwest"),
                ("Running", "Running"),
                ("Throttled", "Slowing down"),
                ("StormStopped", "Stopped by storm"),
                ("Unavailable", "Unavailable"),
                ("Mixed", "Mixed"),
                ("AddOns", "Add-ons"),
                ("Installed", "Installed"),
                ("GetIt", "Get it"),
                ("WindPower", "Wind power"),
                ("SolarPower", "Solar power"),
                ("NoTurbines", "No wind turbines"),
                ("NoSolar", "No solar plants"),
                ("NoConnectedTurbines", "No connected wind turbines"),
                ("SwitchedOff", "Switched off"),
                ("SomeSwitchedOff", "{COUNT} switched off"),
                ("WeakWind", "Weak wind"),
                ("WeakWindShort", "Weak"),
                ("LowWind", "Low wind"),
                ("GoodWind", "Good wind"),
                ("SlowingDown", "Slowing down"),
                ("StoppedByStorm", "Stopped by storm"),
                ("WindShadow", "Wind shadow"),
                ("WindNow", "Wind now"),
                ("WindSpeed", "Wind speed"),
                ("UsualWindOutput", "Usual {POWER}"),
                ("UsualWindCalculating", "Usual: calculating…"),
                ("ReadingUnavailable", "Reading unavailable"),
                ("Daylight", "Daylight"),
                ("Sunrise", "Sunrise"),
                ("SolarNoon", "Solar noon"),
                ("Sunset", "Sunset"),
                ("AllDay", "All day"),
                ("Night", "Night"),
                ("LowSun", "Low sun"),
                ("Clouds", "Clouds"),
                ("SnowOnPanels", "Snow on panels"),
                ("Maximum", "Maximum"),
                ("GoodWindFrom", "Good wind from"),
                ("StormStopFrom", "Storm stops from"),
                ("Disconnected", "Disconnected"),
                ("Storm", "Storm"),
                ("SharedStormLimit", "Shared storm limit"),
                ("LiveReadingAdjustment", "Live reading adjustment"),
                ("NextHour", "Next hour"),
                ("Calm", "Calm"),
                ("CalmTip", "Light wind expected."),
                ("StrongWind", "Strong wind"),
                ("StrongWindShort", "Strong"),
                ("BatteryWithCloudOutlook", "{BATTERY}. {CLOUDS}"),
                ("Weather", "Weather"),
                ("CityUse", "City use"),
                ("CityUseForecastTip", "Expected city electricity use."),
                ("CityUseCurrentTip", "Where a forecast is unavailable, the line shows current city use."),
                ("CityUseCurrent", "{POWER} (current reading)"),
            })
                yield return new KeyValuePair<string, string>($"DynamicWindSolar.FORECAST[{key}]", value);

            foreach (var pair in ForecastWarnings)
                yield return new KeyValuePair<string, string>($"DynamicWindSolar.FORECAST[{pair.Key}]", pair.Value);
            foreach (var pair in WeatherTemplates)
                yield return new KeyValuePair<string, string>($"DynamicWindSolar.FORECAST[{pair.Key}]", pair.Value);

            yield return new KeyValuePair<string, string>(PreviewSite, "Site rating: {RATING}");
            yield return new KeyValuePair<string, string>(PreviewSitePending, "Site rating: Calculating…");
            yield return new KeyValuePair<string, string>(PreviewSiteUnavailable, "Site rating: Unavailable");
            yield return new KeyValuePair<string, string>(PreviewYearlyAverage, "Yearly average: {OUTPUT} ({SHARE})");
            yield return new KeyValuePair<string, string>(PreviewYearlyPending, "Yearly average: Calculating…");
            yield return new KeyValuePair<string, string>(PreviewYearlyUnavailable, "Yearly average: Unavailable");
            yield return new KeyValuePair<string, string>(PreviewSiteStorm, "Stopped by storms about {HOURS} h/month.");
            yield return new KeyValuePair<string, string>(PreviewWind, "Wind now: {WIND} · {OUTPUT}");
            yield return new KeyValuePair<string, string>(PreviewWindWithShadow, "With wind shadow: {WIND} · {OUTPUT}");
            yield return new KeyValuePair<string, string>(PreviewShadow, "Wind shadow: {NOW} now · {USUAL} usual");
            yield return new KeyValuePair<string, string>(PreviewWindOutputOutlook, "24 h average / maximum: {AVERAGE} / {MAX} MW");
            yield return new KeyValuePair<string, string>(PreviewWindSpeedOutlook, "24 h wind average / maximum: {AVERAGE} / {MAX} {UNIT}");
            yield return new KeyValuePair<string, string>(PreviewShadowOutlook, "24 h wind shadow: {SHADOW}");
            yield return new KeyValuePair<string, string>(PreviewStormOutlook, "Shutdown likely in the next 24 h.");
            yield return new KeyValuePair<string, string>(PreviewOtherTurbines, "Other turbines: {VALUE}");
            yield return new KeyValuePair<string, string>(SolarOutlook, "24 h average / maximum: {AVERAGE} / {MAX} MW");
            yield return new KeyValuePair<string, string>(SolarBestHours, "Best hours: {HOURS}");
            yield return new KeyValuePair<string, string>(SolarBestSingle, "{DAY} {TIME}");
            yield return new KeyValuePair<string, string>(SolarBestRange, "{START} - {END}");
            yield return new KeyValuePair<string, string>(SolarPlacementHint, "Sun and clouds are map-wide. Snow can vary with elevation.");
            yield return new KeyValuePair<string, string>(SolarTrackerOutlook, "Solar 24 h average: {BEFORE} -> {AFTER} MW");
            yield return new KeyValuePair<string, string>(SolarTrackerNeedsAssist, "Buy Solar Assist first");
            yield return new KeyValuePair<string, string>(SolarProducing, "Producing");
            yield return new KeyValuePair<string, string>(SolarTurnedOff, "Switched off");
            yield return new KeyValuePair<string, string>(SolarHighVoltageDisconnected, "No high-voltage connection");
            yield return new KeyValuePair<string, string>(SolarDisconnected, "Disconnected from the electricity grid");
            yield return new KeyValuePair<string, string>(SolarNight, "Night");
            yield return new KeyValuePair<string, string>(SolarHeavyClouds, "Heavy clouds");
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
            yield return new KeyValuePair<string, string>("DynamicWindSolar.TURBINE[NoiseNow]", "Noise now");
            yield return new KeyValuePair<string, string>(Solar + "[Tracker]", "Sun tracking");
            yield return new KeyValuePair<string, string>(Solar + "[TrackerGain]", "Tracker gain now");
            yield return new KeyValuePair<string, string>(Solar + "[Status]", "Solar status");
            yield return new KeyValuePair<string, string>(Solar + "[SunHeight]", "Sun height");
            yield return new KeyValuePair<string, string>(Solar + "[CloudCover]", "Cloud cover");
            yield return new KeyValuePair<string, string>(Solar + "[SnowCover]", "Snow on panels");
            yield return new KeyValuePair<string, string>(Solar + "[SnowLoss]", "Output lost to snow");
            yield return new KeyValuePair<string, string>(Solar + "[SmallSnowLoss]", "<0.01 MW");
            yield return new KeyValuePair<string, string>(Solar + "[CloudLoss]", "Output lost to clouds");
            yield return new KeyValuePair<string, string>(Solar + "[WorkerLoss]", "Output lost to missing workers");
            yield return new KeyValuePair<string, string>(Solar + "[Output]", "Solar output");
            yield return new KeyValuePair<string, string>(Solar + "[Efficiency]", "Solar efficiency");
            yield return new KeyValuePair<string, string>(Solar + "[Average]", "24 h average");
            yield return new KeyValuePair<string, string>(Solar + "[Max]", "24 h maximum");
            yield return new KeyValuePair<string, string>(Solar + "[Panels]", "Solar panels");
            yield return new KeyValuePair<string, string>(Solar + "[UpgradeAverage]", "Solar 24 h average");
            yield return new KeyValuePair<string, string>(Solar + "[UpgradeMax]", "Solar peak, next 24 h");
            yield return new KeyValuePair<string, string>(Solar + "[MixedOutputTooltip]",
                "Estimated from combined output. Solar generation follows sunlight and cloud cover.");
            yield return new KeyValuePair<string, string>(Solar + "[RunningCost]", "Running cost");
            yield return new KeyValuePair<string, string>($"Infoviews.INFOVIEW[{WindMapSystem.InfoviewId}]", WindMapName);
            yield return new KeyValuePair<string, string>($"Infoviews.INFOMODE[{WindMapSystem.InfoviewId}]", WindMapName);
            yield return new KeyValuePair<string, string>($"Infoviews.INFOMODE_TOOLTIP[{WindMapSystem.InfoviewId}]",
                "See where the wind is strong at turbine height.");
            foreach (var (key, text) in new[]
            {
                ("Title", WindMapName), ("Height", "Height"), ("UpdatingHeight", "Showing {HEIGHT} while updating"),
                ("Now", "Now"), ("Average", "Average"), ("YearlyOutput", "Yearly output (%)"),
                ("Rotor", "Height: {HEIGHT}"), ("Speed", "Wind speed ({UNIT})"), ("Shadow", "Wind shadow"),
                ("Close", "Turn off wind map"), ("CloseSymbol", "×"), ("Unavailable", "Wind map unavailable")
            })
                yield return new KeyValuePair<string, string>($"DynamicWindSolar.WINDMAP[{key}]", text);

            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Title]", "IMPORTANT: less wind power");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[BalanceTitle]", "Wind balance");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[BalanceMessage]",
                "Turbines now get windy and quiet days. It is normal that they do not run at full power all day. See Wind balance on the Gameplay tab in Options.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Intro]", $"Version 1.2 adds wind shadow. Turbines standing behind each other now get less wind.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Impact]", "In this city right now: {LOSS}");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Calm]", "The loss depends on wind speed and direction.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[WindSpeed]", "The loss is highest in light wind and close to zero in strong wind.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Advice]", "Check your power supply, or spread your turbines out.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Keep]", "Keep wind shadow");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Disable]", "Turn it off");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.NOTICE[Options]", "You can change this at any time in Options.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[Title]", $"What's new in {Settings.ReleaseVersion}");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[ModName]", Mod.Name);
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[Wind]", "{BALANCED_WIND} less power on calm days, but lower upkeep too.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[Panels]", "{WIND_GOAL} find the windy hills on the Wind map and build there.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[BalancedWind]", "New Balanced wind:");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[WindGoal]", "Your new goal:");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[WindChoice]", "Choose {CLASSIC} to keep the 1.4.1 wind.");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[Classic]", "Classic");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[OpenModPage]", "Open mod page");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[GotIt]", "Got it");
            yield return new KeyValuePair<string, string>("DynamicWindSolar.WHATS_NEW[Support]", "Enjoying the mod? A like helps other players find it.");
            yield return new KeyValuePair<string, string>(m_Settings.GetOptionWarningLocaleID(nameof(Settings.ResetToDefaults)),
                "Reset all Dynamic Wind & Solar settings to their defaults? Your current choices will be replaced.");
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
