using Game.Settings;

namespace DynamicWindSolar.Systems
{
    internal static class GameClock
    {
        internal static bool UsesTwelveHours =>
            SharedSettings.instance?.userInterface?.timeFormat == InterfaceSettings.TimeFormat.TwelveHours;
    }
}
