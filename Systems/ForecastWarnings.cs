using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private struct WarningWindow
        {
            public double? Start;
            public double End;

            public bool Overlaps(double from, double to) => Start.HasValue && from < End && to > Start.Value;

            public void Observe(double from, double to, bool active, double hours, WarningWindow previous, double now)
            {
                if (Start.HasValue && End - Start.Value >= hours / 24 - 1e-8 && (!active || from > End))
                    return;
                if (!active)
                {
                    Start = null;
                    return;
                }
                if (!Start.HasValue || from > End)
                    Start = from == now && previous.Overlaps(from, to) && previous.Start < now ? previous.Start : from;
                End = to;
            }

            public WarningWindow Qualified(double hours) =>
                End - Start >= hours / 24 - 1e-8 ? this : default;
        }

        private const double BatterySoon = 15.0 / 1440;

        private struct SmartNoticeState
        {
            public bool Shown;
            public double? ClearSince;

            public void ResetAfterClear(double day)
            {
                if (day - ClearSince >= 6.0 / 24)
                    Shown = false;
            }
        }

        private WarningWindow m_Calm, m_Cloudy, m_Shortage;
        private double? m_LiveSince, m_LiveClearSince;
        private bool m_LiveWarning;
        private readonly List<(int Priority, string Text, bool CurrentShortage)> m_SmartAlerts =
            new List<(int, string, bool)>(4);
        private string m_BatteryWarningTone;
        private bool m_BatteryBeforeRestart;
        private bool m_BatteryDepletionForecast;
        private SmartNoticeState m_ShortageNotice, m_BatteryNotice;

        private void ClearSmartWarnings()
        {
            m_Calm = m_Cloudy = m_Shortage = default;
            m_LiveSince = m_LiveClearSince = null;
            m_LiveWarning = false;
            m_BatteryWarningTone = null;
            m_BatteryBeforeRestart = false;
            m_SmartAlerts.Clear();
            m_SmartBadge.Update(false);
            m_ShortageNotice.ClearSince = m_BatteryNotice.ClearSince = null;
            m_Notices.RemoveAll(notice => notice.IsSmartWarning);
        }

        private void RefreshSmartNotice(Settings settings, NoticeKind kind, ref SmartNoticeState state,
            string message, bool confirmedClear)
        {
            if (message == null)
            {
                state.ClearSince = confirmedClear ? state.ClearSince ?? m_PowerDay : null;
                m_Notices.RemoveAll(notice => notice.Kind == kind);
                return;
            }

            state.ClearSince = null;
            if (state.Shown || m_ActiveNotice?.Kind == kind ||
                FeatureFailures.NoticeUnavailable || !NoticeEnabled(kind, settings))
                return;

            string text = NoticeTitle(kind) + "\n" + message;
            var pending = m_Notices.Find(notice => notice.Kind == kind);
            if (pending == null)
                QueueNotice(new Notice { Kind = kind, Text = text });
            else
                pending.Text = text;
        }

        private void FinishPowerForecast(Settings settings)
        {
            m_BatteryCurve.Clear();
            m_ActiveBatteryCurve.Clear();
            m_BatterySummary = m_BatteryOutlookTone = m_BatteryLowest = null;
            m_SmartAlerts.Clear();
            bool warnings = settings.SmartWarnings && m_HasWeatherPowerAssets && m_PowerReady && m_Demand > 0;
            bool hasBattery = m_BatteryCapacity > 0;
            bool predictBattery = m_Storage.Count > 0 && m_PowerReady;
            double horizon = m_PowerDay + 1;
            double tomorrow = m_PowerDay + (1 - m_PowerClock);
            double end = hasBattery ? tomorrow + 1 : horizon;
            double tomorrowPeak = -1;
            (double Day, double Deficit)? firstDepletion = null;
            double? firstRecovery = null;
            double charge = m_BatteryCharge;
            if (hasBattery)
                m_BatteryCurve.Add((m_PowerDay, charge));
            bool trackBattery = (m_PanelOpen.value || warnings) && m_ActiveBatteryCapacity > 0;
            bool plotBattery = trackBattery && predictBattery;
            if (trackBattery)
            {
                m_UnmodelledBatteryCharge = m_StoredBatteryCharge - ModelledBatteryCharge();
                m_ActiveBatteryCurve.Add((m_PowerDay, m_StoredBatteryCharge));
                if (!plotBattery && m_PowerReady)
                    m_ActiveBatteryCurve.Add((horizon, m_StoredBatteryCharge));
            }

            double renewable = m_NormalWind;
            foreach (var point in m_PowerSamples)
                if (point.Day >= m_PowerDay && point.Day <= horizon)
                    renewable = math.max(renewable, math.max(m_NormalWind, point.Sample.GridWind) + point.Sample.GridUncloudedSolar);

            WarningWindow calm = default, cloudy = default, shortage = default;
            double imported = math.max(0, m_PowerTrade.import);
            double importCapacity = math.max(m_ImportPower, imported);
            double missing = math.max(0, m_Demand - m_PowerStatistics.fulfilledConsumption);
            double last = m_PowerDay;
            for (int i = 1; (warnings || predictBattery) && i < m_PowerSamples.Count; i++)
            {
                var (left, a) = m_PowerSamples[i - 1];
                var (right, b) = m_PowerSamples[i];
                if (right <= m_PowerDay)
                    continue;
                if (left >= end || a.UnknownGrid || b.UnknownGrid ||
                    (predictBattery && (!math.isfinite(a.Sun) || !math.isfinite(b.Sun))))
                    break;

                // Split at the chart limit, midnight, and a switch between surplus and deficit.
                double demandA = DemandAt(left), demandB = DemandAt(right);
                double deficitA = demandA - m_OtherPower - a.GridWind - a.GridSolar;
                double deficitB = demandB - m_OtherPower - b.GridWind - b.GridSolar;
                double crossing = (deficitA < 0) != (deficitB < 0)
                    ? math.lerp(left, right, deficitA / (deficitA - deficitB)) : right;
                double limit = math.min(right, end);
                for (double from = math.max(left, m_PowerDay); from < limit;)
                {
                    double to = limit;
                    if (from < horizon) to = math.min(to, horizon);
                    if (from < tomorrow) to = math.min(to, tomorrow);
                    if (from < crossing) to = math.min(to, crossing);
                    double startMix = (from - left) / (right - left);
                    double endMix = (to - left) / (right - left);
                    double mix = (startMix + endMix) / 2;
                    double demand = math.lerp(demandA, demandB, mix);
                    double solar = math.lerp(a.GridSolar, b.GridSolar, mix);
                    double wind = math.lerp(a.GridWind, b.GridWind, mix);
                    bool dark = a.Sun == 0f && b.Sun == 0f;
                    bool solarBlocked = dark && !settings.SolarBatteriesAtNight;
                    double startDeficit = math.lerp(deficitA, deficitB, startMix);
                    double endDeficit = math.lerp(deficitA, deficitB, endMix);
                    bool shortageHeld = m_Shortage.Overlaps(from, to);
                    double threshold = warnings && from < horizon && (predictBattery ||
                        renewable >= demand * (shortageHeld ? 0.10 : 0.15))
                        ? importCapacity + demand * (shortageHeld ? 0.02 : 0.05) : double.PositiveInfinity;
                    float sunlight = math.isfinite(a.BatterySun) && math.isfinite(b.BatterySun)
                        ? math.saturate(math.lerp(a.BatterySun, b.BatterySun, (float)mix)) : 0f;
                    SimulateStorage(from, to, startDeficit, endDeficit, predictBattery, solarBlocked, sunlight,
                        threshold, ref shortage, ref charge, ref firstDepletion, ref firstRecovery);

                    if (predictBattery && hasBattery)
                    {
                        m_BatteryCurve.Add((to, charge));
                        if (from >= tomorrow)
                            tomorrowPeak = math.max(tomorrowPeak, charge);
                        if (to == tomorrow)
                            tomorrowPeak = charge;
                    }
                    if (plotBattery && to <= horizon)
                        RecordActiveBatteryCharge(to);

                    if (warnings && from < horizon)
                    {
                        bool calmHeld = m_Calm.Overlaps(from, to);
                        double unthrottled = math.lerp(a.GridWindWithoutStorm, b.GridWindWithoutStorm, mix);
                        bool windLow = m_NormalWind > 0 && !a.StormLimited && !b.StormLimited &&
                            unthrottled < m_NormalWind * (calmHeld ? 0.50 : 0.35) &&
                            m_NormalWind - unthrottled >= math.max(demand, m_OtherPower + solar + m_NormalWind) *
                                (calmHeld ? 0.10 : 0.15);
                        calm.Observe(from, to, windLow, 2, m_Calm, m_PowerDay);
                    }
                    if (warnings && predictBattery && hasBattery && from >= tomorrow)
                    {
                        bool cloudHeld = m_Cloudy.Overlaps(from, to);
                        double unclouded = math.lerp(a.GridUncloudedSolar, b.GridUncloudedSolar, mix);
                        double loss = unclouded - solar;
                        bool cloudLoss = loss > unclouded * (cloudHeld ? 0.30 : 0.40) &&
                            loss >= math.max(demand, m_OtherPower + wind + unclouded) * (cloudHeld ? 0.10 : 0.15);
                        cloudy.Observe(from, to, cloudLoss, 2, m_Cloudy, m_PowerDay);
                    }
                    last = to;
                    from = to;
                }
            }

            bool completedTomorrow = predictBattery && last >= end - 1e-8 && tomorrowPeak >= 0;
            double tomorrowFraction = hasBattery ? tomorrowPeak / m_BatteryCapacity : 0;
            bool complete = last >= horizon - 1e-8;
            bool completeBatteryOutlook = hasBattery && predictBattery && complete && m_PowerSamples[0].Day <= m_PowerDay;
            double? emptyGap = m_ActiveBatteryCapacity > 0 && m_StoredBatteryCharge <= EmptyCharge
                ? imported + missing : (double?)null;
            var lowest = m_ActiveBatteryCurve.Count > 0
                ? FindLowestBatteryCharge() : (Day: m_PowerDay, Percent: 100.0);
            if (warnings)
                m_Shortage = shortage.Qualified(1);
            double? liveHours = warnings
                ? ReadLiveWarningHours(renewable, predictBattery && hasBattery && !emptyGap.HasValue, firstRecovery) : null;
            var decision = DecideBatteryWarning(m_PowerDay, m_PowerClock, emptyGap, firstDepletion,
                m_BatteryWarningTone != null, completeBatteryOutlook, lowest, liveHours, m_Shortage,
                importCapacity, imported, missing > CityPowerTolerance);
            m_BatteryDepletionForecast = m_PowerReady && decision.Depletes;
            if (m_ActiveBatteryCapacity > 0 && m_PowerReady)
            {
                (m_BatterySummary, m_BatteryOutlookTone) = (decision.Summary, decision.OutlookTone);
                m_BatteryLowest = decision.Lowest;
            }

            if (!warnings)
                ClearSmartWarnings();
            else
            {
                RefreshGridWarnings(settings, decision, complete);
                m_Calm = calm.Qualified(2);
                if (m_Calm.Start is double calmStart)
                {
                    string startTime = PowerClock(calmStart);
                    string endTime = PowerClock(m_Calm.End, showTomorrow: !startTime.StartsWith("tomorrow ", StringComparison.Ordinal));
                    m_SmartAlerts.Add((3, $"Calm wind likely from {startTime} to {endTime}", false));
                }
                m_Cloudy = completedTomorrow && tomorrowFraction < (m_Cloudy.Start.HasValue ? 0.85 : 0.80) &&
                    m_Storage.Exists(cell => !cell.Emergency && cell.ChargeLimit > 0) ? cloudy.Qualified(2) : default;
                if (m_Cloudy.Start.HasValue)
                    m_SmartAlerts.Add((4, "Cloudy tomorrow, batteries likely will not fill", false));
                int slots = 3;
                foreach (var alert in m_Alerts)
                    if (alert.Kind == AlertKind.Storm && alert.Start < horizon)
                        slots--;
                for (int i = 0; i < m_SmartAlerts.Count; i++)
                {
                    if (m_SmartAlerts[i].Priority > 2 && i >= slots)
                    {
                        m_SmartAlerts.RemoveRange(i, m_SmartAlerts.Count - i);
                        break;
                    }
                }
                m_SmartBadge.Update(m_SmartAlerts.Count != 0);
            }
#if TESTCONTROL
            LogBatteryForecast();
#endif
        }

        private (double Day, double Percent) FindLowestBatteryCharge()
        {
            var lowest = m_ActiveBatteryCurve[0];
            foreach (var point in m_ActiveBatteryCurve)
                if (point.Charge < lowest.Charge)
                    lowest = point;
            return (lowest.Day, 100 * math.saturate(lowest.Charge / m_ActiveBatteryCapacity));
        }

        private struct BatteryWarningDecision
        {
            public string Summary, OutlookTone, Lowest, BatteryText, BatteryTone, ShortageText;
            public double? AlertDay;
            public bool Depletes, Merged;
        }

        private static BatteryWarningDecision DecideBatteryWarning(double now, double clock, double? emptyGap,
            (double Day, double Deficit)? depletion, bool previousAlert, bool complete,
            (double Day, double Percent) lowest, double? liveHours, WarningWindow shortage,
            double importCapacity, double imported, bool missingNow)
        {
            if (depletion?.Day > now + 1)
                depletion = null;
            bool empty = emptyGap.HasValue;
            string time = ClockAt(lowest.Day, now, clock);
            double percent = lowest.Percent;
            var decision = new BatteryWarningDecision
            {
                Depletes = empty || depletion.HasValue,
                Lowest = percent > 0 && percent < 100 ? $"{math.clamp(Math.Round(percent), 1, 99):0}% around {time}" : null,
                ShortageText = shortage.Start is double start
                    ? $"Power shortage likely around {ClockAt(math.max(now, start), now, clock)}" : null
            };

            var alertEvent = empty ? (now, emptyGap.Value) : depletion;
            if (alertEvent is { } alert)
            {
                bool soon = !empty && alert.Day - now < BatterySoon - 1e-8;
                bool shortAfterBattery = empty ? missingNow : alert.Deficit > importCapacity + CityPowerTolerance;
                string separator = empty ? " · " : " · then ";
                string consequence = shortAfterBattery ? separator + "the city faces a shortage" :
                    !empty && imported > CityPowerTolerance && alert.Deficit > imported + CityPowerTolerance
                        ? separator + "the city needs more imports"
                        : alert.Deficit > CityPowerTolerance ? separator + "the city needs imports" : "";
                string when = empty ? "is empty" : soon ? "runs out soon" :
                    $"runs out around {BatteryDepletionClock(alert.Day, now, clock)}";
                string message = $"Battery {when}{consequence}";
                decision.OutlookTone = empty ? "red" : "amber";
                decision.Summary = empty ? "Empty" : message;

                // Update an existing alert through its last minutes without starting a new one then.
                if (empty ? shortAfterBattery || alert.Deficit > CityPowerTolerance : !soon || previousAlert)
                {
                    decision.BatteryText = message;
                    decision.BatteryTone = decision.OutlookTone;
                    decision.AlertDay = alert.Day;
                    decision.Merged = shortAfterBattery &&
                        shortage.Overlaps(alert.Day - 1.0 / 24, alert.Day + 1.0 / 24);
                    if (decision.Merged)
                        decision.ShortageText = null;
                }
            }
            else if (percent < 20)
                (decision.Summary, decision.OutlookTone) = ($"Drops to about {decision.Lowest}", "amber");
            else if (complete)
                (decision.Summary, decision.OutlookTone) = ("Will not run out in the next 24 h", "green");

            if (!decision.Depletes && percent < 10)
            {
                decision.BatteryText = $"Battery nearly empty around {time} (about {math.max(1, Math.Round(percent)):0}%)";
                decision.BatteryTone = "amber";
            }
            else if (!decision.Depletes && liveHours is double hours)
            {
                string remaining = hours < 1 ? "less than 1 h" : $"about {Math.Round(hours):0} h";
                decision.BatteryText = $"The city runs on battery, likely empty in {remaining}";
                decision.BatteryTone = "amber";
            }
            return decision;
        }

        private void RefreshGridWarnings(Settings settings, BatteryWarningDecision decision, bool complete)
        {
            m_ShortageNotice.ResetAfterClear(m_PowerDay);
            m_BatteryNotice.ResetAfterClear(m_PowerDay);
            m_BatteryWarningTone = decision.BatteryTone;
            m_BatteryBeforeRestart = decision.AlertDay is double day && m_Alerts.Exists(alert =>
                alert.Kind == AlertKind.Storm && alert.ShutdownStart <= day && day < (alert.ShutdownEnd ?? alert.End));
            if (decision.Merged)
            {
                m_BatteryNotice.Shown |= m_ShortageNotice.Shown;
                m_ShortageNotice.Shown = m_BatteryNotice.Shown;
            }
            if (m_ActiveNotice is { } active)
            {
                bool merged = decision.Merged && active.Kind == NoticeKind.PowerShortage;
                if (decision.AlertDay.HasValue && (active.Kind == NoticeKind.BatteryRunningLow || merged))
                    UpdateActiveSmartNotice(active, decision.BatteryText);
                else if (active.HasMergedBatteryWarning)
                {
                    if (decision.ShortageText == null)
                        ClearActiveNotice();
                    else
                        UpdateActiveSmartNotice(active, decision.ShortageText);
                }
                active.HasMergedBatteryWarning = merged;
            }
            if (decision.ShortageText != null)
                m_SmartAlerts.Add((0, decision.ShortageText, m_Shortage.Start <= m_PowerDay));
            if (decision.BatteryText != null)
                m_SmartAlerts.Add((1, decision.BatteryText, false));
            else if (m_ActiveNotice?.Kind == NoticeKind.BatteryRunningLow)
                ClearActiveNotice();
            RefreshSmartNotice(settings, NoticeKind.PowerShortage, ref m_ShortageNotice,
                decision.ShortageText, complete && !decision.Merged);
            RefreshSmartNotice(settings, NoticeKind.BatteryRunningLow, ref m_BatteryNotice,
                decision.BatteryText, complete && !decision.Depletes);
        }

        private void UpdateActiveSmartNotice(Notice notice, string message)
        {
            string text = NoticeTitle(notice.Kind) + "\n" + message;
            if (text != notice.Text)
            {
                notice.Text = text;
                m_Notice.Update(text);
            }
        }

        private void SimulateStorage(double from, double to, double deficitA, double deficitB, bool predictBattery,
            bool solarBlocked, float sunlight, double threshold, ref WarningWindow shortage,
            ref double charge, ref (double Day, double Deficit)? firstDepletion, ref double? firstRecovery)
        {
            double tick = 1 / m_BatteryTicksPerDay;
            bool diesel = predictBattery && m_HasDiesel;
            bool surplus = deficitA + deficitB < 0;
            for (double start = from; start < to;)
            {
                // Diesel adds energy after the grid flow, with its own start and stop thresholds.
                double end = diesel ? math.min(to, start + tick) : to;
                double a = math.lerp(deficitA, deficitB, (start - from) / (to - from));
                double b = math.lerp(deficitA, deficitB, (end - from) / (to - from));
                double ticks = (end - start) * m_BatteryTicksPerDay;
                if (predictBattery && surplus)
                {
                    double usableBefore = UsableCharge(solarBlocked);
                    charge += ChargeBattery(-(a + b) / 2, sunlight, ticks);
                    if (UsableCharge(solarBlocked) > usableBefore + EmptyCharge)
                        firstRecovery ??= start;
                }
                else if (!surplus)
                    DispatchDeficit(start, end, a, b, predictBattery, solarBlocked, threshold,
                        ref shortage, ref charge, ref firstDepletion);
                if (diesel)
                    RechargeFromDiesel(ticks);
                start = end;
            }
            if (surplus)
                shortage.Observe(from, to, false, 1, m_Shortage, m_PowerDay);
        }

        private void DispatchDeficit(double from, double to, double deficitA, double deficitB, bool useBattery,
            bool solarBlocked, double threshold, ref WarningWindow shortage,
            ref double charge, ref (double Day, double Deficit)? firstDepletion)
        {
            double ticks = (to - from) * m_BatteryTicksPerDay;
            for (double at = 0; at < 1;)
            {
                double start = math.lerp(deficitA, deficitB, at);
                double ticksToEmpty = double.PositiveInfinity;
                double normalPower = 0;
                double cap = useBattery ? DischargeLimit(solarBlocked, out ticksToEmpty, out normalPower) : 0;
                double next = 1;
                if ((start < cap && deficitB > cap) || (start > cap && deficitB < cap))
                {
                    double crossing = math.lerp(at, 1, (cap - start) / (deficitB - start));
                    if (crossing > at + 1e-10)
                        next = crossing;
                }

                double suppliedA = math.clamp(start, 0, cap);
                double suppliedB = math.clamp(math.lerp(deficitA, deficitB, next), 0, cap);
                double span = (next - at) * ticks;
                double moved = (suppliedA + suppliedB) / 2 * span;
                double reserve = cap > 0 ? cap * ticksToEmpty : double.PositiveInfinity;
                bool depleted = moved > 0 && moved >= reserve - EmptyCharge;
                if (depleted)
                {
                    // Integrate the linear supply up to the exact time this cell runs out.
                    double rate = reserve / span;
                    double root = math.sqrt(math.max(0, suppliedA * suppliedA + 2 * (suppliedB - suppliedA) * rate));
                    next = math.lerp(at, next, math.saturate(2 * rate / (suppliedA + root)));
                    moved = reserve;
                }
                double day = math.lerp(from, to, next);
                if (moved > 0)
                {
                    double normalEnergy = DischargeBattery(depleted ? ticksToEmpty : moved / cap, out bool normalDepleted);
                    if (normalEnergy > 0)
                    {
                        charge = math.max(0, charge - normalEnergy);
                        if (normalDepleted && !firstDepletion.HasValue)
                        {
                            double demandGap = math.lerp(deficitA, deficitB, next);
                            double remaining = DischargeLimit(solarBlocked, out _, out double normalRemaining);
                            // A cell running dry matters when it reduces the regular batteries' contribution.
                            if (charge <= EmptyCharge ||
                                math.min(demandGap, normalPower) - normalRemaining > CityPowerTolerance)
                                firstDepletion = (day, math.max(0, demandGap - remaining));
                        }
                        if (!m_HasDiesel && next < 1 && day > m_BatteryCurve[m_BatteryCurve.Count - 1].Day)
                        {
                            m_BatteryCurve.Add((day, charge));
                            if (m_ActiveBatteryCurve.Count > 0 && day <= m_PowerDay + 1)
                                RecordActiveBatteryCharge(day);
                        }
                    }
                }

                double end = math.lerp(deficitA, deficitB, next);
                double startDay = math.lerp(from, to, at);
                double suppliedAtEnd = math.clamp(end, 0, cap);
                double gapA = start - suppliedA;
                double gapB = end - suppliedAtEnd;
                ObserveShortage(startDay, day, gapA, gapB, threshold, ref shortage);
                at = next;
            }
        }

        private void ObserveShortage(double from, double to, double start, double end, double threshold,
            ref WarningWindow shortage)
        {
            bool first = start > threshold, last = end > threshold;
            if (first != last)
            {
                double crossing = math.lerp(from, to, (threshold - start) / (end - start));
                if (crossing > from)
                    shortage.Observe(from, crossing, first, 1, m_Shortage, m_PowerDay);
                from = crossing;
            }
            if (to > from)
                shortage.Observe(from, to, last, 1, m_Shortage, m_PowerDay);
        }

        private static string BatteryDepletionClock(double day, double now, double clock)
        {
            double earliestMinute = (clock + BatterySoon) * 1440;
            double forecastMinute = (clock + day - now) * 1440;
            int minute = (int)Math.Max(Math.Floor(forecastMinute / 15 + 1e-9) * 15, Math.Ceiling(earliestMinute - 1e-9));
            return (minute >= 1440 ? "tomorrow " : "") + ClockText(minute);
        }

        private string PowerClock(double day, bool showTomorrow = true) => ClockAt(day, m_PowerDay, m_PowerClock, showTomorrow);

        private static string ClockAt(double day, double now, double clock, bool showTomorrow = true)
        {
            double quarters = (clock + day - now) * 96;
            int minute = 15 * (int)Math.Round(quarters);
            return (showTomorrow && minute >= 1440 ? "tomorrow " : "") + ClockText(minute);
        }

        private double? ReadLiveWarningHours(double renewable, bool predictBattery, double? recovery)
        {
            double hours = m_LiveDischarge > 0 ? BatteryHours(m_LiveUsableCharge, m_LiveDischarge) : 0;
            bool discharging = predictBattery && hours > 0 && !(recovery < m_PowerDay + hours / 24);
            bool active = discharging && hours <= (m_LiveWarning ? 7 : 6) &&
                m_LiveDischarge >= m_Demand * (m_LiveWarning ? 0.35 : 0.50) &&
                renewable >= m_Demand * (m_LiveWarning ? 0.10 : 0.15);
            if (!active)
            {
                m_LiveSince = null;
                m_LiveClearSince ??= m_PowerDay;
                if (!discharging || m_PowerDay - m_LiveClearSince.Value >= 0.25 / 24 - 1e-8)
                    m_LiveWarning = false;
            }
            else
            {
                m_LiveClearSince = null;
                m_LiveSince ??= m_PowerDay;
                m_LiveWarning |= m_PowerDay - m_LiveSince.Value >= 0.25 / 24 - 1e-8;
            }
            return m_LiveWarning ? hours : (double?)null;
        }

#if TESTCONTROL
        private readonly List<(double Day, double Clock, int Hours, double Charge, double Capacity,
            (Unity.Entities.Entity Entity, double Capacity)[] Batteries)> m_BatteryChecks =
            new List<(double, double, int, double, double, (Unity.Entities.Entity, double)[])>();
        private long? m_LoggedBatteryRun;

        private void LogBatteryForecast()
        {
            if (m_PowerAssetsChangedFrame.HasValue)
                return;
            for (int i = 0; i < m_BatteryChecks.Count;)
            {
                var check = m_BatteryChecks[i];
                if (m_PowerDay < check.Day)
                {
                    i++;
                    continue;
                }
                double delay = (m_PowerDay - check.Day) * 1440;
                double offset = math.frac(m_PowerClock - check.Clock - (m_PowerDay - check.Day) + 0.5) - 0.5;
                if (delay <= 2 && math.abs(offset) <= 2.0 / 1440 && ReadTestCharge(check.Batteries) is double charge)
                    Mod.Log.Info(FormattableString.Invariant(
                        $"Test control | battery +{check.Hours} h | predicted={MegawattHours(check.Charge):F3}/{MegawattHours(check.Capacity):F3} MWh, real={MegawattHours(charge):F3}/{MegawattHours(check.Capacity):F3} MWh, delta={MegawattHours(charge - check.Charge):F3} MWh, sampled +{delay:F1} min after target"));
                else
                    Mod.Log.Info($"Test control | battery +{check.Hours} h comparison cancelled | target missed");
                m_BatteryChecks.RemoveAt(i);
            }

            if (!m_PowerReady || m_LoggedBatteryRun == m_Run.Index)
                return;
            m_LoggedBatteryRun = m_Run.Index;
            string warnings = string.Join(" | ", m_SmartAlerts.ConvertAll(warning => warning.Text));
            var points = new List<string>();
            var batteries = m_TestForecastBatteries.ToArray();
            foreach (int hours in new[] { 0, 1, 3, 6, 12, 24 })
            {
                double day = m_PowerDay + hours / 24.0;
                if (m_BatteryCurve.Count == 0 || day > m_BatteryCurve[m_BatteryCurve.Count - 1].Day)
                    break;
                double charge = ChargeAt(day);
                points.Add(FormattableString.Invariant($"+{hours}h={charge / m_BatteryCapacity:P1}"));
                if (hours == 1 || hours == 3 || hours == 6)
                    m_BatteryChecks.Add((day, m_PowerClock + hours / 24.0, hours, charge, m_BatteryCapacity, batteries));
            }
            Mod.Log.Info(FormattableString.Invariant(
                $"Test control | battery forecast {PowerClock(m_PowerDay)} | demand={m_Demand / UnitsPerMegawatt:F3} MW, other generation={m_OtherPower / UnitsPerMegawatt:F3} MW, import capacity={math.max(m_ImportPower, m_PowerTrade.import) / UnitsPerMegawatt:F3} MW, capacity={MegawattHours(m_BatteryCapacity):F3} MWh, {string.Join(", ", points)} | warnings={(warnings.Length == 0 ? "none" : warnings)}"));
        }
#endif
    }
}
