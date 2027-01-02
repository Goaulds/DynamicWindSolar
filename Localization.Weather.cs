using System.Collections.Generic;

namespace DynamicWindSolar
{
    internal sealed partial class Localization
    {
        internal static readonly Dictionary<string, string> WeatherTemplates = new()
        {
            ["WeatherCalm"] = "Calm",
            ["WeatherWeak"] = "Weak wind",
            ["WeatherStrong"] = "Strong wind",
            ["WeatherClouds"] = "More clouds",
            ["WeatherPicksUp"] = "Wind picks up",
            ["WeatherDrops"] = "Wind drops",
            ["WeatherPicksUpClouds"] = "Wind picks up and clouds move in",
            ["WeatherDropsClouds"] = "Wind drops and clouds move in",
            ["WeatherPicksUpNow"] = "Stronger wind now",
            ["WeatherPicksUpCloudsNow"] = "Wind is stronger with more clouds",
            ["WeatherDropsNow"] = "Weaker wind now",
            ["WeatherDropsCloudsNow"] = "Weaker wind and clouds now",
            ["WeatherWeakFollows"] = "Weak wind follows.",
            ["WeatherAndClouds"] = "{0} and clouds",
            ["WeatherFrom"] = "from {0}",
            ["WeatherAround"] = "around {0}",
            ["WeatherUntil"] = "until {0}",
            ["WeatherRange"] = "{0} {1}",
            ["WeatherPeak"] = "{0}, up to {1:0} MW",
            ["WeatherTurn"] = "Wind turns from {0} to {1} {2}, wind shadow {3:0}% to {4:0}%",
            ["WeatherStorm"] = "Storm shutdown {0}",
            ["WeatherStormLikely"] = "Storm shutdown likely {0}",
            ["WeatherStormNow"] = "Storm shutdown now",
            ["WeatherStormRestart"] = "Storm shutdown now. Restart {0}.",
            ["WeatherReducedPower"] = "Turbines may run at reduced power {0}",
            ["WeatherFrontArrival"] = "Weather front expected {0}",
            ["WeatherFrontArrived"] = "The weather front has arrived.",
            ["WeatherYesterday"] = "yesterday {0}",
            ["WeatherTomorrow"] = "tomorrow {0}",
            ["WeatherDay"] = "day {0:+0;-0} {1}",
            ["WeatherNoticeTitle"] = "Weather notice",
        };
    }
}
