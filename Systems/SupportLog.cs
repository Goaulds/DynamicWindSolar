using System;
using System.Diagnostics;
using System.IO;
using Colossal.Logging;
using Game.Simulation;

namespace DynamicWindSolar.Systems
{
    internal sealed class SupportLog
    {
        private readonly ILog m_Log = LogManager.GetLogger(nameof(DynamicWindSolar)).SetShowsErrorsInUI(false);
        private readonly string[] m_History = new string[256];
        private int m_Next;
        private int m_Count;
        private bool m_OldEventsOmitted;

        internal void Info(string message)
        {
            Record("Info", message);
            m_Log.Info(message);
        }

        // Test control can put arbitrary command text in a warning.
        internal void Warn(string message)
        {
            int detail = message.IndexOf(':');
            Record("Warning", detail < 0 ? message : message.Substring(0, detail));
            m_Log.Warn(message);
        }

        internal void WarnSaveFailure(ref bool reported, string message, Exception exception)
        {
            if (reported)
                return;
            reported = true;
            try
            {
                Warn($"{message}: {exception.GetType().Name}");
            }
            catch (Exception)
            {
                // Saving can continue if logging is unavailable.
            }
        }

        internal void Error(string message)
        {
            Record("Error", message);
            m_Log.Error(message);
        }

        internal void StormTransition(string message) => Record("Info", message);

        private void Record(string severity, string message)
        {
            if (message.Length > 2048)
                message = message.Substring(0, 2048) + " [truncated]";
            uint? frame = Mod.GetSystem<SimulationSystem>()?.frameIndex;
            m_History[m_Next] = FormattableString.Invariant(
                $"{DateTime.UtcNow:O} | frame={frame?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable"} | {severity} | {message}");
            m_Next = (m_Next + 1) % m_History.Length;
            if (m_Count < m_History.Length)
                m_Count++;
            else
                m_OldEventsOmitted = true;
        }

        internal void WriteHistory(TextWriter report)
        {
            report.WriteLine("Newest first");
            for (int i = 1; i <= m_Count; i++)
                report.WriteLine(m_History[(m_Next - i + m_History.Length) % m_History.Length]);
            if (m_OldEventsOmitted)
                report.WriteLine("[truncated: older events omitted]");
        }
    }

    internal enum Feature { Forecast, TurbinePanel, Diagnostics, Storm, Rotor, HubHeight, Solar, FrontClouds }

    internal static class FeatureFailures
    {
        private enum State { Enabled, Disabled, NoticeUnavailable }

        private static readonly string[] s_Names =
        {
            "Forecast", "Turbine info", "Periodic diagnostics", "Storm protection",
            "Rotor speed", "Turbine hub height", "Solar cloud effects", "Clouds from weather changes"
        };

        private struct Failure
        {
            public State State;
            public int Count;
            public uint Frame;
            public string Exception;
        }

        private static readonly Failure[] s_Failures = new Failure[s_Names.Length];

        internal static bool Disabled(Feature feature) => s_Failures[(int)feature].State != State.Enabled;
        internal static bool NoticeUnavailable => s_Failures[(int)Feature.Forecast].State == State.NoticeUnavailable;
        internal static void Reset() => Array.Clear(s_Failures, 0, s_Failures.Length);

        internal static bool Record(Feature feature, Exception exception, bool noticeFailed = false)
        {
            int index = (int)feature;
            ref var failure = ref s_Failures[index];
            failure.Count++;
            if (noticeFailed)
                failure.State = State.NoticeUnavailable;
            else if (failure.State == State.Enabled)
                failure.State = State.Disabled;
            if (failure.Count != 1)
                return false;

            failure.Frame = Mod.GetSystem<SimulationSystem>()?.frameIndex ?? 0;
            failure.Exception = exception.GetType().FullName + "\n" + new StackTrace(exception, false);
            Mod.Log.Error(FormattableString.Invariant(
                $"{s_Names[index]} failed at frame {failure.Frame}.\n{failure.Exception}"));
            return true;
        }

        internal static void Notify(Feature feature) =>
            Mod.Notify(NoticeKind.Failure, $"{s_Names[(int)feature]} was turned off after an error. " +
                "Create a bug report in Options > Dynamic Wind & Solar.");

        internal static void WriteReport(TextWriter report)
        {
            for (int i = 0; i < s_Failures.Length; i++)
            {
                var failure = s_Failures[i];
                if (failure.Count == 0)
                    report.WriteLine($"{s_Names[i]}: enabled");
                else
                    report.WriteLine("{0}: disabled, first frame={1}, repeated errors={2}\n{3}",
                        s_Names[i], failure.Frame, failure.Count - 1, failure.Exception);
            }
        }
    }
}
