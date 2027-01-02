using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Game;
using Game.SceneFlow;
using Game.Simulation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DynamicWindSolar.Systems
{
    internal static class BugReport
    {
        private const int ReportLimit = 512 * 1024;
        private const int LogTail = 2 * 1024 * 1024;
        private const int ExceptionLimit = 64 * 1024;
        private const int ExceptionBlockLimit = 4096;
        private const int MaxExceptions = 10;
        private const string Truncated = "\n[truncated]\n";
        private static readonly UTF8Encoding s_Utf8 = new UTF8Encoding(false);
        private static readonly Regex s_Path = new Regex(
            @"(?:\bfile:/+|\b[A-Z]:[\\/]|\\\\|(?<![\w\\/])[/\\](?=[\w.~$]))[^\r\n""<>|]*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex s_SteamId = new Regex(@"(?<!\d)76561\d{12}(?!\d)");
        private static readonly Regex s_ExceptionHeader = new Regex(
            @"^\s*(?:\[[^\]\r\n]{1,80}\]\s*)*(?:--->\s*)?(?<type>(?:[\w+]+\.)*[\w+]*Exception)(?=[:\s]|$)");
        private static readonly Regex s_StackMethod = new Regex(
            "^\\s*(?:at\\s+)?(?<method>[\\w$.+<>/[\\]\u0060]+[.:][\\w$+<>/]+)\\s*\\(");

        // Names are read on the main thread while one report is collected.
        private static readonly Dictionary<string, int> s_HiddenNames = new Dictionary<string, int>(StringComparer.Ordinal);

        internal const string Email = "Goaulds.Mod@gmail.com";
        internal const string EmailLink = "mailto:" + Email + "?subject=Dynamic%20Wind%20%26%20Solar%20bug%20report" +
            "&body=What%20happened%3F%0D%0A%0D%0A%0D%0APlease%20attach%20the%20DynamicWindSolar-report%20file.";
        internal const string IssuePage = "https://github.com/Goaulds/DynamicWindSolar/issues/new?template=bug_report.yml";

        internal static string Create(Settings settings)
        {
            s_HiddenNames.Clear();
            string directory;
            string name;
            try
            {
                DateTime utc = DateTime.UtcNow;
                directory = Path.Combine(Application.persistentDataPath, "ModsData", nameof(DynamicWindSolar), "Reports");
                name = "DynamicWindSolar-report-" + utc.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".txt";
                string path = Path.Combine(directory, name);
                byte[] bytes = BoundedUtf8(Collect(settings, utc), ReportLimit);
                Directory.CreateDirectory(directory);
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                file.Write(bytes, 0, bytes.Length);
            }
            catch (Exception e)
            {
                return $"Could not save report ({e.GetType().Name}).";
            }

            try
            {
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception)
            {
                // The filename is still useful if Windows could not open the folder.
            }
            return $"Saved: {name}";
        }

        private static string Collect(Settings settings, DateTime utc)
        {
            using var report = new StringWriter(CultureInfo.InvariantCulture);
            report.WriteLine($"Send this file to {Email} or attach it here: {IssuePage}");
            Section(report, "Header", section =>
            {
                section.WriteLine("Dynamic Wind & Solar bug report");
                section.WriteLine("Report format: 1");
                section.WriteLine("Note: custom asset and mod names may appear below. Check them before sharing.");
                section.WriteLine("UTC time: {0:O}", utc);
                section.WriteLine($"Mod version: {settings.Version} (assembly {typeof(Mod).Assembly.GetName().Version})");
                section.WriteLine($"Previous mod version: {Mod.PreviousReleaseVersion}");
                section.WriteLine($"Game version: {Game.Version.current.fullVersion}");
                section.WriteLine($"Unity version: {Application.unityVersion}");
                section.WriteLine($"OS: {SystemInfo.operatingSystem}");
            });
            Section(report, "Settings", section => WriteSettings(section, settings));
            Section(report, "Enabled mods", WriteEnabledMods, 64 * 1024);
            Section(report, "Simulation", WriteSimulation);
            Section(report, "Weather", section => CitySystem<WindSystemExtension>().WriteReport(section));
            Section(report, "Electricity and turbines", section => CitySystem<DiagnosticsSystem>().WriteReport(section), 112 * 1024);
            Section(report, "Forecast", section => CitySystem<ForecastSystem>().WriteReport(section), 96 * 1024);
            Section(report, "Failures", FeatureFailures.WriteReport, 32 * 1024);
            Section(report, "History", Mod.Log.WriteHistory, 128 * 1024);
            Section(report, "Game exceptions", WriteGameExceptions, ExceptionLimit);
            return report.ToString();
        }

        private static void Section(TextWriter report, string name, Action<TextWriter> collect, int limit = ReportLimit)
        {
            report.WriteLine($"[{name}]");
            try
            {
                using var section = new StringWriter(CultureInfo.InvariantCulture);
                collect(section);
                byte[] bytes = BoundedUtf8(Redact(section.ToString()), limit);
                report.Write(s_Utf8.GetString(bytes));
            }
            catch (Exception e)
            {
                report.WriteLine($"unavailable: {e.GetType().Name}");
            }
            report.WriteLine();
        }

        private static byte[] BoundedUtf8(string text, int limit)
        {
            if (s_Utf8.GetByteCount(text) <= limit)
                return s_Utf8.GetBytes(text);

            byte[] marker = s_Utf8.GetBytes(Truncated);
            var bytes = new byte[limit];
            var chars = text.ToCharArray();
            s_Utf8.GetEncoder().Convert(chars, 0, chars.Length, bytes, 0, limit - marker.Length, true,
                out _, out int used, out _);
            Array.Copy(marker, 0, bytes, used, marker.Length);
            Array.Resize(ref bytes, used + marker.Length);
            return bytes;
        }

        private static string Redact(string text)
        {
            text = s_SteamId.Replace(s_Path.Replace(text, "<path>"), "<account>");
            text = RedactIdentity(text, Environment.UserName, "<user>");
            return RedactIdentity(text, Environment.MachineName, "<machine>");
        }

        private static string RedactIdentity(string text, string identity, string marker) =>
            string.IsNullOrEmpty(identity) ? text : Regex.Replace(text, Regex.Escape(identity), marker,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string SafeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "unknown";
            if (name.IndexOfAny(new[] { '/', '\\' }) >= 0)
            {
                if (!s_HiddenNames.TryGetValue(name, out int id))
                    s_HiddenNames.Add(name, id = s_HiddenNames.Count + 1);
                return $"<custom name {id}>";
            }
            string safe = Redact(name).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            return safe.Length > 256 ? safe.Substring(0, 256) + " [truncated]" : safe;
        }

        internal static string SafeForecastJson(string json)
        {
            var data = JObject.Parse(json);
            foreach (var name in data.SelectTokens("$..name"))
            {
                if (name.Type == JTokenType.String)
                    ((JValue)name).Value = SafeName((string)name);
            }
            return data.ToString(Formatting.None);
        }

        private static void WriteSettings(TextWriter report, Settings settings)
        {
            foreach (var property in typeof(Settings).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (!property.CanRead || !property.CanWrite)
                    continue;

                var type = property.PropertyType;
                if (type != typeof(bool) && type != typeof(int) &&
                    type != typeof(WindBalanceMode) && type != typeof(RunningCostMode))
                    continue;

                string name = property.Name switch
                {
                    nameof(Settings.DynamicWind) => Localization.WindChangesOverTimeLabel,
                    nameof(Settings.WeatherFronts) => Localization.WeatherFrontsLabel,
                    _ => property.Name,
                };
                report.WriteLine("{0}={1}", name, property.GetValue(settings));
            }
        }

        private static void WriteEnabledMods(TextWriter report)
        {
            var manager = GameManager.instance.modManager;
            if (manager == null || !manager.isInitialized)
                throw new InvalidOperationException();

            var versions = new Dictionary<string, System.Version>(StringComparer.Ordinal);
            foreach (var mod in manager)
            {
                if (mod.isLoaded)
                    versions[mod.name] = mod.asset.version;
            }

            string[] enabled = manager.ListModsEnabled();
            int count = Math.Min(512, enabled.Length);
            for (int i = 0; i < count; i++)
            {
                string name = enabled[i];
                versions.TryGetValue(name, out var version);
                report.WriteLine($"{SafeName(name)} | version={version?.ToString() ?? "unavailable"}");
            }
            if (enabled.Length > count)
                report.WriteLine("[truncated: {0} enabled mods omitted]", enabled.Length - count);
        }

        private static void WriteSimulation(TextWriter report)
        {
            var game = GameManager.instance;
            report.WriteLine($"Game mode: {game.gameMode}");
            if (!game.gameMode.IsGame() || game.isGameLoading)
            {
                report.WriteLine("City simulation: unavailable");
                return;
            }

            var simulation = CitySystem<SimulationSystem>();
            var time = CitySystem<TimeSystem>();
            var weather = CitySystem<WindSystemExtension>();
            var planet = CitySystem<PlanetarySystem>();
            report.WriteLine("Paused={0}, speed={1:R}, frame={2}", simulation.selectedSpeed == 0f,
                simulation.selectedSpeed, simulation.frameIndex);
            report.WriteLine("Normalized time={0:R}, climate date={1:R}, days per year={2}, latitude={3:R}, longitude={4:R}",
                time.normalizedTime, weather.ClimateDate, time.daysPerYear, planet.latitude, planet.longitude);
        }

        private static T CitySystem<T>() where T : GameSystemBase
        {
            var game = GameManager.instance;
            if (!game.gameMode.IsGame() || game.isGameLoading)
                throw new InvalidOperationException();
            return Mod.GetSystem<T>() ?? throw new InvalidOperationException();
        }

        private static void WriteGameExceptions(TextWriter report)
        {
            int remaining = MaxExceptions;
            bool truncated = false;
            foreach (string name in new[] { "Player.log", "Player-prev.log" })
            {
                try
                {
                    var blocks = ReadExceptionBlocks(Path.Combine(Application.persistentDataPath, name));
                    for (int i = blocks.Count - 1; i >= 0; i--)
                    {
                        if (remaining == 0)
                        {
                            truncated = true;
                            break;
                        }
                        report.WriteLine(name);
                        report.WriteLine(blocks[i]);
                        remaining--;
                    }
                    truncated |= blocks.Count > MaxExceptions;
                }
                catch (Exception e)
                {
                    report.WriteLine($"{name} unavailable: {e.GetType().Name}");
                }
            }
            if (truncated)
                report.WriteLine("[truncated: newer exceptions shown]");
            if (remaining == MaxExceptions)
                report.WriteLine("No matching exceptions found.");
        }

        private static List<string> ReadExceptionBlocks(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bool partial = file.Length > LogTail;
            if (partial)
                file.Seek(-LogTail, SeekOrigin.End);
            byte[] bytes = new byte[Math.Min(LogTail, file.Length - file.Position)];
            int read = 0, count;
            while (read < bytes.Length && (count = file.Read(bytes, read, bytes.Length - read)) > 0)
                read += count;
            using var log = new StringReader(s_Utf8.GetString(bytes, 0, read));
            if (partial)
                log.ReadLine();

            var blocks = new List<string>(MaxExceptions + 1);
            var block = new StringBuilder();
            bool relevant = false;
            string line;
            while ((line = log.ReadLine()) != null)
            {
                int length = Math.Min(line.Length, 2048);
                var header = s_ExceptionHeader.Match(line, 0, length);
                var stack = s_StackMethod.Match(line, 0, length);
                if (header.Success || !stack.Success)
                {
                    AddExceptionBlock(blocks, block, relevant);
                    block.Clear();
                    relevant = false;
                    if (header.Success)
                    {
                        block.AppendLine(header.Groups["type"].Value);
                        relevant = MentionsMod(line);
                    }
                }
                else if (block.Length > 0)
                {
                    string method = stack.Groups["method"].Value;
                    relevant |= MentionsMod(method);
                    if (block.Length < ExceptionBlockLimit)
                        block.Append("  at ").AppendLine(method);
                }
            }
            AddExceptionBlock(blocks, block, relevant);
            return blocks;
        }

        private static bool MentionsMod(string line) =>
            line.IndexOf(nameof(DynamicWindSolar), StringComparison.OrdinalIgnoreCase) >= 0;

        private static void AddExceptionBlock(List<string> blocks, StringBuilder block, bool relevant)
        {
            if (!relevant)
                return;
            if (blocks.Count > MaxExceptions)
                blocks.RemoveAt(0);
            if (block.Length >= ExceptionBlockLimit)
            {
                block.Length = ExceptionBlockLimit;
                block.Append(Truncated);
            }
            blocks.Add(block.ToString());
        }
    }
}
