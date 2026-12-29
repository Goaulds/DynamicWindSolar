#if TESTCONTROL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace DynamicWindSolar.Systems
{
    /// <summary>
    /// Development builds only. Reads weather commands from ModsData/DynamicWindSolar/weather-test.txt whenever the file changes.
    /// Each version of the file replaces all earlier commands:
    ///   notice                                                    reopen the wind shadow update warning
    ///   auto off                                                  no random fronts
    ///   snow=0.5                                                  set all panel covers once
    ///   temp=-2                                                   override live panel temperature at the game's reference height
    ///   front at=now|HH:mm|+hours strength=1.8 turn=120 clouds=0.5 hours=4
    /// </summary>
    internal static class TestControl
    {
        private static readonly string s_File =
            Path.Combine(Application.persistentDataPath, "ModsData", nameof(DynamicWindSolar), "weather-test.txt");
        private static readonly List<WeatherModel.Front> s_Fronts = new List<WeatherModel.Front>();
        private static DateTime? s_LastWrite;
        private static uint s_NextSlot = uint.MaxValue;

        internal static bool AutomaticFronts { get; private set; } = true;
        internal static float? Temperature { get; private set; }
        private static float? s_SnowCover;

        internal static float? TakeSnowCover()
        {
            float? cover = s_SnowCover;
            s_SnowCover = null;
            return cover;
        }

        internal sealed class UpkeepLog
        {
            private RunningCostMode m_Mode;
            private double m_ChangedAt;
            private int m_Next;

            internal void Schedule(RunningCostMode mode)
            {
                m_Mode = mode;
                m_ChangedAt = Time.realtimeSinceStartupAsDouble;
                m_Next = 5;
            }

            internal void ModeChanged(RunningCostMode mode)
            {
                if (m_Mode != mode)
                    Schedule(mode);
            }

            internal void Poll(Func<(double Base, double Charged, int GameUpkeep)> read)
            {
                if (m_Next == 0 || Time.realtimeSinceStartupAsDouble - m_ChangedAt < m_Next)
                    return;

                int delay = m_Next;
                m_Next = delay == 5 ? 20 : 0;
                try
                {
                    var (baseCost, charged, gameUpkeep) = read();
                    Mod.Log.Info($"Test control | upkeep +{delay}s | mode={m_Mode}, renewable base={baseCost:F0}, " +
                        $"renewable charged={charged:F0}, electricity service upkeep={gameUpkeep}");
                }
                catch (Exception e)
                {
                    Mod.Log.Warn($"Test control | upkeep +{delay}s | mode={m_Mode}, estimate unavailable: {e.Message}");
                }
            }
        }

        internal static void Clear()
        {
            s_Fronts.Clear();
            AutomaticFronts = true;
            Temperature = s_SnowCover = null;
        }

        internal static bool TryGetFront(double day, out WeatherModel.Front front)
        {
            for (int i = s_Fronts.Count - 1; i >= 0; i--)
            {
                front = s_Fronts[i];
                if (day >= front.StartDay && day < front.StartDay + front.Duration)
                    return true;
            }
            front = default;
            return false;
        }

        internal static void Poll(double day, float timeOfDay)
        {
            try
            {
                // A missing file returns a fixed old date. A file left over from an earlier session is ignored.
                var written = File.GetLastWriteTimeUtc(s_File);
                if (s_LastWrite == null)
                    s_LastWrite = written;
                if (s_LastWrite == written)
                    return;

                string[] lines = File.ReadAllLines(s_File);
                s_LastWrite = written;
                Clear();
                foreach (string line in lines)
                    Run(line.Trim(), day, timeOfDay);
            }
            catch (IOException)
            {
                // The file is still being written. Try again at the next update.
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Test control | command rejected: {e.Message}");
            }
        }

        // Moves only the clock forward. Batteries, snow and wind stay as they are. Test cities only.
        private static void JumpToHour(float hour, float timeOfDay)
        {
            var entities = Unity.Entities.World.DefaultGameObjectInjectionWorld.EntityManager;
            using var query = entities.CreateEntityQuery(Unity.Entities.ComponentType.ReadWrite<Game.Common.TimeData>());
            var time = query.GetSingleton<Game.Common.TimeData>();
            uint frames = (uint)Mathf.RoundToInt(Mathf.Repeat(hour / 24f - timeOfDay, 1f) * 262144f);
            if (time.m_FirstFrame >= frames)
                time.m_FirstFrame -= frames;
            else
            {
                // A city started at frame 0 has no room below it, so its starting time moves instead.
                int minutes = time.m_StartingHour * 60 + time.m_StartingMinutes + Mathf.RoundToInt(frames / 262144f * 1440f);
                time.m_StartingMonth += (byte)(minutes / 1440);
                time.m_StartingHour = (byte)(minutes / 60 % 24);
                time.m_StartingMinutes = (byte)(minutes % 60);
            }
            query.SetSingleton(time);
            Mod.Log.Info($"Test control | clock moved to {hour:F1} h, {frames} frames ahead");
        }

        private static void Run(string line, double day, float timeOfDay)
        {
            if (line.Length == 0 || line[0] == '#')
                return;

            if (line.StartsWith("snow=", StringComparison.Ordinal))
            {
                s_SnowCover = Mathf.Clamp01(Number(line.Substring(5)));
                return;
            }
            if (line.StartsWith("temp=", StringComparison.Ordinal))
            {
                Temperature = Number(line.Substring(5));
                return;
            }

            if (line.StartsWith("hour=", StringComparison.Ordinal))
            {
                JumpToHour(Number(line.Substring(5)), timeOfDay);
                return;
            }

            string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] == "auto" && parts.Length == 2 && (parts[1] == "on" || parts[1] == "off"))
            {
                AutomaticFronts = parts[1] == "on";
                Mod.Log.Info($"Test control | automatic fronts={AutomaticFronts}");
                return;
            }
            if (parts[0] == "notice" && parts.Length == 1)
            {
                Mod.GetSystem<ForecastSystem>()?.RequestWindShadowNotice();
                return;
            }
            if (parts[0] != "front")
                throw new FormatException(line);

            double start = day;
            float strength = 1.6f, turn = 90f, clouds = 0.5f, hours = 3.6f;
            for (int i = 1; i < parts.Length; i++)
            {
                string[] pair = parts[i].Split('=');
                if (pair.Length != 2)
                    throw new FormatException(line);
                switch (pair[0])
                {
                    case "at": start = ParseStart(pair[1], day, timeOfDay); break;
                    case "strength": strength = Mathf.Clamp(Number(pair[1]), 0.1f, 2.5f); break;
                    case "turn": turn = Mathf.Clamp(Number(pair[1]), -180f, 180f); break;
                    case "clouds": clouds = Mathf.Clamp01(Number(pair[1])); break;
                    case "hours": hours = Mathf.Clamp(Number(pair[1]), 0f, 240f); break;
                    default: throw new FormatException(line);
                }
            }
            s_Fronts.Add(new WeatherModel.Front(s_NextSlot--, start, turn, strength, clouds, hours / 24.0, scripted: true));
            Mod.Log.Info($"Test control | front on day {start:F3} (now {day:F3}), strength={strength:F2}, turn={turn:F0}, " +
                $"clouds=+{clouds:F2}, full strength for {hours:F1} h");
        }

        private static double ParseStart(string value, double day, float timeOfDay)
        {
            if (value == "now")
                return day;
            if (value[0] == '+')
                return day + Number(value.Substring(1)) / 24.0;
            double target = TimeSpan.ParseExact(value, @"h\:mm", CultureInfo.InvariantCulture).TotalDays;
            double wait = target - timeOfDay;
            return day + (wait < 0 ? wait + 1 : wait);
        }

        private static float Number(string value)
        {
            float number = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (float.IsNaN(number) || float.IsInfinity(number))
                throw new FormatException(value);
            return number;
        }
    }
}
#endif
