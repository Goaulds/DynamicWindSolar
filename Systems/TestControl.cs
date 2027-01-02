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
    ///   field=old|30|50|land                                      select the wind field (default land)
    ///   mapdraw=0|1|2                                             no overlay, normal overlay, or no purple shadow bands
    ///   mapoutline=0|1                                            turn the wind-line outline off/on (default on)
    ///   dump=1                                                    overwrite wind-field.csv once and log old/new field and turbine readings
    ///   speed=8
    ///   money=1000000                                             end unlimited money in this city and start with this amount
    ///   month=7|summer|winter                                     jump forward to this month, 1-12, or to the season of this map
    ///   front at=now|HH:mm|+hours strength=1.8 turn=120 clouds=0.5 hours=4
    /// Dump shares use the original speed histogram median and classify depth over 0.1 m as water.
    /// Turbine readings estimate wind-only MW with steady storm throttling and the wakes for each field.
    /// </summary>
    internal static class TestControl
    {
        internal enum WindFieldMode { Land, Old, Thirty, Fifty }

        private static readonly string s_File =
            Path.Combine(Application.persistentDataPath, "ModsData", nameof(DynamicWindSolar), "weather-test.txt");
        private static readonly List<WeatherModel.Front> s_Fronts = new List<WeatherModel.Front>();
        private static DateTime? s_LastWrite;
        private static uint s_NextSlot = uint.MaxValue;
        private static double s_NextPausedPoll;

        internal static bool AutomaticFronts { get; private set; } = true;
        internal static uint WeatherRevision { get; private set; }
        internal static float? Temperature { get; private set; }
        internal static WindFieldMode WindField { get; private set; }
        internal static int MapDraw { get; private set; } = 1;
        internal static bool MapOutline { get; private set; } = true;
        internal static bool WindDumpRequested { get; private set; }
        internal static string WindDumpPath => Path.Combine(Path.GetDirectoryName(s_File), "wind-field.csv");
        private static float? s_SnowCover;

        // Does nothing in a city that already has limited money, so a file left behind cannot refill it.
        private static void LimitMoney(int amount)
        {
            var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
            var configuration = world?.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
            var city = world?.GetExistingSystemManaged<Game.Simulation.CitySystem>()?.City ?? Unity.Entities.Entity.Null;
            if (configuration == null || !configuration.unlimitedMoney || city == Unity.Entities.Entity.Null)
                return;
            // The loaded flag is private and wins over the public setter.
            var loaded = typeof(Game.City.CityConfigurationSystem).GetField("m_LoadedUnlimitedMoney",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (loaded == null)
            {
                Mod.Log.Warn("Test control | unlimited money flag not found");
                return;
            }
            loaded.SetValue(configuration, false);
            configuration.unlimitedMoney = false;
            world.EntityManager.SetComponentData(city, new Game.City.PlayerMoney(amount));
            Mod.Log.Info($"Test control | unlimited money ended, money={amount}, unlimited={configuration.unlimitedMoney}");
        }

        internal static bool TakeWindDump()
        {
            bool requested = WindDumpRequested;
            WindDumpRequested = false;
            return requested;
        }

        internal static float? TakeSnowCover()
        {
            float? cover = s_SnowCover;
            s_SnowCover = null;
            return cover;
        }

        internal struct WindMapTiming
        {
            private static readonly string[] s_Gates = Enum.GetNames(typeof(WindMapSystem.NowWait));
            private int m_Slices;
            private long m_Started, m_Ticks, m_Longest;
            private long m_FrameStart;
            private long m_LastStall;
            private int m_WaitMask;
            private (int Frames, long Ticks)[] m_Waits;

            internal bool Waiting => m_WaitMask != 0;

            internal void BeginFrame(long start)
            {
                for (int i = 0; m_WaitMask != 0 && i < s_Gates.Length; i++)
                    if ((m_WaitMask & (1 << i)) != 0)
                        m_Waits[i].Ticks += start - m_FrameStart;
                m_FrameStart = start;
                m_WaitMask = 0;
            }

            internal void Wait(WindMapSystem.NowWait gate)
            {
                int index = (int)gate;
                int bit = 1 << index;
                if ((m_WaitMask & bit) != 0)
                    return;
                m_Waits ??= new (int, long)[s_Gates.Length];
                m_Waits[index].Frames++;
                m_WaitMask |= bit;
            }

            private string GateSummary()
            {
                var gates = new string[s_Gates.Length];
                for (int i = 0; i < gates.Length; i++)
                {
                    var (frames, ticks) = m_Waits == null ? default : m_Waits[i];
                    gates[i] = FormattableString.Invariant(
                        $"{s_Gates[i]}={frames} fr/{ticks * 1000d / System.Diagnostics.Stopwatch.Frequency:F1} ms");
                }
                return string.Join(", ", gates);
            }

            internal void Record(long start)
            {
                if (m_Slices == 0)
                    m_Started = start;
                long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                m_Slices++;
                m_Ticks += elapsed;
                m_Longest = Math.Max(m_Longest, elapsed);
            }

            internal void LogIfStalled(long now)
            {
                if (Waiting && now - m_Started >= System.Diagnostics.Stopwatch.Frequency / 2 &&
                    (m_LastStall == 0 || now - m_LastStall >= System.Diagnostics.Stopwatch.Frequency))
                {
                    m_LastStall = now;
                    Mod.Log.Info($"Wind map Now | waiting | {Summary}");
                }
            }

            internal string Summary
            {
                get
                {
                    double milliseconds = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    double wall = (System.Diagnostics.Stopwatch.GetTimestamp() - m_Started) * milliseconds;
                    return FormattableString.Invariant(
                        $"wall={wall:F1} ms, slice time={m_Ticks * milliseconds:F1} ms, slices={m_Slices}, longest slice={m_Longest * milliseconds:F2} ms | gates: {GateSummary()}");
                }
            }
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
            WeatherRevision++;
            s_Fronts.Clear();
            AutomaticFronts = true;
            Temperature = s_SnowCover = null;
            WindField = WindFieldMode.Land;
            MapDraw = 1;
            MapOutline = true;
            WindDumpRequested = false;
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

        internal static bool TryGetWindFront(double day, out WeatherModel.Front front)
        {
            for (int i = s_Fronts.Count - 1; i >= 0; i--)
            {
                front = s_Fronts[i];
                if (WeatherModel.WindPhaseDistance(day - front.StartDay, front.Hold) < WeatherModel.SlowWindTransition)
                    return true;
            }
            front = default;
            return false;
        }

        internal static void Poll(double day, float timeOfDay, bool whilePaused = false)
        {
            if (whilePaused)
            {
                double now = Time.realtimeSinceStartupAsDouble;
                if (now < s_NextPausedPoll)
                    return;
                s_NextPausedPoll = now + 0.25;
            }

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

        // A game day is a month, so moving the starting month changes the season and keeps the clock. Test cities only.
        private static void JumpToMonth(int month)
        {
            var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
            int current = world.GetExistingSystemManaged<Game.Simulation.TimeSystem>().GetCurrentDateTime().Month;
            int ahead = (Mathf.Clamp(month, 1, 12) - current + 12) % 12;
            using var query = world.EntityManager.CreateEntityQuery(Unity.Entities.ComponentType.ReadWrite<Game.Common.TimeData>());
            var time = query.GetSingleton<Game.Common.TimeData>();
            int start = time.m_StartingMonth + ahead;
            time.m_StartingYear += start / 12;
            time.m_StartingMonth = (byte)(start % 12);
            query.SetSingleton(time);
            Mod.Log.Info($"Test control | clock moved from month {current} to {month}");
        }

        private static void Run(string line, double day, float timeOfDay)
        {
            if (line.Length == 0 || line[0] == '#')
                return;

            switch (line)
            {
                case "field=old": WindField = WindFieldMode.Old; return;
                case "field=30": WindField = WindFieldMode.Thirty; return;
                case "field=50": WindField = WindFieldMode.Fifty; return;
                case "field=land": WindField = WindFieldMode.Land; return;
                case "mapdraw=0": MapDraw = 0; return;
                case "mapdraw=1": MapDraw = 1; return;
                case "mapdraw=2": MapDraw = 2; return;
                case "mapoutline=0": MapOutline = false; return;
                case "mapoutline=1": MapOutline = true; return;
            }
            if (line == "dump=1")
            {
                WindDumpRequested = true;
                return;
            }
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

            if (line.StartsWith("speed=", StringComparison.Ordinal))
            {
                // The game runs at most 8 steps per drawn frame, so higher values need more FPS, not a bigger number.
                var simulation = Unity.Entities.World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<Game.Simulation.SimulationSystem>();
                if (simulation != null)
                    simulation.selectedSpeed = Mathf.Clamp(Number(line.Substring(6)), 0f, 24f);
                return;
            }

            if (line.StartsWith("money=", StringComparison.Ordinal))
            {
                LimitMoney((int)Number(line.Substring(6)));
                return;
            }

            if (line.StartsWith("month=", StringComparison.Ordinal))
            {
                string month = line.Substring(6);
                bool south = Unity.Entities.World.DefaultGameObjectInjectionWorld
                    .GetExistingSystemManaged<Game.Simulation.PlanetarySystem>().latitude < 0f;
                JumpToMonth(month == "summer" ? (south ? 1 : 7) : month == "winter" ? (south ? 7 : 1) : (int)Number(month));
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
