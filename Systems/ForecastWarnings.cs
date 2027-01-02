using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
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

        private WarningWindow m_Cloudy, m_Shortage;
        private double? m_LiveSince, m_LiveClearSince;
        private bool m_LiveWarning;
        private readonly List<(int Priority, string Text, bool CurrentShortage)> m_SmartAlerts =
            new List<(int, string, bool)>(4);
        private string m_ShortageTwelveHourText, m_BatteryTwelveHourText;
        private string m_BatteryWarningTone;
        private bool m_BatteryBeforeRestart;
#if TESTCONTROL
        private string m_BatterySummary;
#endif
        private SmartNoticeState m_ShortageNotice, m_BatteryNotice;

        private void ClearSmartWarnings()
        {
            m_Cloudy = m_Shortage = default;
            m_LiveSince = m_LiveClearSince = null;
            m_LiveWarning = false;
            m_BatteryWarningTone = null;
            m_BatteryBeforeRestart = false;
            m_SmartAlerts.Clear();
            m_ShortageTwelveHourText = m_BatteryTwelveHourText = null;
            m_SmartBadge.Update(false);
            m_ShortageNotice.ClearSince = m_BatteryNotice.ClearSince = null;
            m_Notices.RemoveAll(notice => notice.IsSmartWarning);
            if (m_ActiveNotice?.IsSmartWarning == true)
                ClearActiveNotice();
        }

        private void RefreshSmartNotice(Settings settings, NoticeKind kind, ref SmartNoticeState state,
            string message, string twelveHourMessage, bool confirmedClear)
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

            var pending = m_Notices.Find(notice => notice.Kind == kind);
            var notice = pending ?? new Notice { Kind = kind };
            SetSmartNoticeText(notice, message, twelveHourMessage);
            if (pending == null)
                QueueNotice(notice);
        }

#if TESTCONTROL
        private IEnumerable<int> FinishPowerForecastSteps(Settings settings, bool sliced)
#else
        private void FinishPowerForecast(Settings settings)
#endif
        {
            m_BatteryCurve.Clear();
            m_ActiveBatteryCurve.Clear();
            m_BatteryMinimumPercent = null;
            m_SmartAlerts.Clear();
            bool warnings = settings.SmartWarnings && m_HasWeatherPowerAssets && m_PowerReady && m_Demand > 0;
            bool classic = settings.WindBalance == WindBalanceMode.Classic;
            bool hasBattery = m_BatteryCapacity > 0;
            bool predictBattery = m_Storage.Count > 0 && m_PowerReady;
            double horizon = m_PowerDay + 1;
            double tomorrow = m_PowerDay + (1 - m_PowerClock);
            double end = hasBattery ? tomorrow + 1 : horizon;
            bool solarStorage = predictBattery && m_Storage.Exists(cell => cell.Solar);
            bool windStorage = predictBattery && m_WindBatterySamples.Count > 0;
            var daylightToday = solarStorage ? ReadStorageDaylight(tomorrow - 1) : default;
            var daylightTomorrow = solarStorage ? ReadStorageDaylight(tomorrow) : default;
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

            double renewable = m_NormalWind, weatherLoss = 0;
            foreach (var point in m_PowerSamples)
                if (point.Day >= m_PowerDay && point.Day <= horizon)
                {
                    renewable = math.max(renewable, math.max(m_NormalWind, point.Sample.GridWind) + point.Sample.GridUncloudedSolar);
                    if (!point.Sample.UnknownGrid)
                        weatherLoss = math.max(weatherLoss, WeatherGenerationLoss(point.Sample));
                }

            WarningWindow cloudy = default, shortage = default;
            double imported = math.max(0, m_PowerTrade.import);
            double importCapacity = math.max(m_ImportPower, imported);
            double? suppliedNow = m_Simulation.selectedSpeed == 0f
                ? EstimateCityProduction(m_PowerSamples[0].Sample) + importCapacity + m_AvailableDischargeNow
                : m_PowerStatistics.fulfilledConsumption;
            double missing = math.max(0, m_Demand - (suppliedNow ?? m_Demand));
            double last = m_PowerDay;
            for (int i = 1; (warnings || predictBattery) && i < m_PowerSamples.Count; i++)
            {
#if TESTCONTROL
                if (sliced)
                    yield return 0;
#endif
                var (left, a) = m_PowerSamples[i - 1];
                var (right, b) = m_PowerSamples[i];
                if (right <= m_PowerDay)
                    continue;
                if (left >= end || a.UnknownGrid || b.UnknownGrid ||
                    (predictBattery && (!math.isfinite(a.Sun) || !math.isfinite(b.Sun))))
                    break;

                // Split at the chart limit, midnight, daylight changes, and grid flow reversals.
                double demandA = DemandAt(left), demandB = DemandAt(right);
                double deficitA = demandA - m_OtherPower - a.GridWind - a.GridSolar;
                double deficitB = demandB - m_OtherPower - b.GridWind - b.GridSolar;
                double lossA = WeatherGenerationLoss(a), lossB = WeatherGenerationLoss(b);
                double crossing = (deficitA < 0) != (deficitB < 0)
                    ? math.lerp(left, right, deficitA / (deficitA - deficitB)) : right;
                double limit = math.min(right, end);
                Func<double, float> sunlight = null;
                for (double from = math.max(left, m_PowerDay); from < limit;)
                {
                    double to = limit;
                    if (from < horizon) to = math.min(to, horizon);
                    if (from < tomorrow) to = math.min(to, tomorrow);
                    if (from < crossing) to = math.min(to, crossing);
                    bool lit = !solarStorage || (from < tomorrow ? daylightToday : daylightTomorrow).Split(from, ref to);
                    double startMix = (from - left) / (right - left);
                    double endMix = (to - left) / (right - left);
                    double mix = (startMix + endMix) / 2;
                    double demand = math.lerp(demandA, demandB, mix);
                    double solar = math.lerp(a.GridSolar, b.GridSolar, mix);
                    double wind = math.lerp(a.GridWind, b.GridWind, mix);
                    double startDeficit = math.lerp(deficitA, deficitB, startMix);
                    double endDeficit = math.lerp(deficitA, deficitB, endMix);
                    bool shortageHeld = m_Shortage.Overlaps(from, to);
                    bool weatherRelated = classic
                        ? renewable >= demand * (shortageHeld ? 0.10 : 0.15)
                        : math.lerp(lossA, lossB, mix) >= CityPowerTolerance;
                    double threshold = warnings && from < horizon && (predictBattery || weatherRelated)
                        ? importCapacity + demand * (shortageHeld ? 0.02 : 0.05) : double.PositiveInfinity;
                    if (solarStorage && lit && startDeficit + endDeficit < 0)
                        sunlight ??= ReadChargingLight(left, right, a, b);
                    if (windStorage && startDeficit + endDeficit < 0)
                        UpdateWindChargeLimits(i, mix);
                    SimulateStorage(from, to, startDeficit, endDeficit, predictBattery, lit, settings.SolarBatteriesAtNight, sunlight,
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

            Func<double, float> ReadChargingLight(double left, double right, PowerSample a, PowerSample b)
            {
                double stepsPerDay = 1 / (right - left);
                if (m_FixedDaylight)
                    return day =>
                    {
                        float mix = (float)((day - left) * stepsPerDay);
                        float fixedSun = math.lerp(a.BatterySun, b.BatterySun, mix);
                        return math.isfinite(fixedSun) ? math.saturate(fixedSun) : 0f;
                    };

                float transmissionA = a.Sun > 0 ? a.BatterySun / a.Sun : b.Sun > 0 ? b.BatterySun / b.Sun : 1f;
                float transmissionB = b.Sun > 0 ? b.BatterySun / b.Sun : transmissionA;
                return day =>
                {
                    float mix = (float)((day - left) * stepsPerDay);
                    float clearSun = SolarTracking.FromSine(StorageSunSine(day)).Fixed;
                    float filteredSun = clearSun * math.lerp(transmissionA, transmissionB, mix);
                    return math.isfinite(filteredSun) ? math.saturate(filteredSun) : 0f;
                };
            }

            bool completedTomorrow = predictBattery && last >= end - 1e-8 && tomorrowPeak >= 0;
            double tomorrowFraction = hasBattery ? tomorrowPeak / m_BatteryCapacity : 0;
            bool complete = last >= horizon - 1e-8;
            bool completeBatteryOutlook = hasBattery && predictBattery && complete && m_PowerSamples[0].Day <= m_PowerDay;
            double? emptyGap = m_ActiveBatteryCapacity > 0 && m_StoredBatteryCharge <= EmptyCharge
                ? imported + missing : (double?)null;
            var lowest = m_ActiveBatteryCurve.Count > 0
                ? FindLowestBatteryCharge() : (Day: m_PowerDay, Percent: 100.0);
            if (m_PowerReady && trackBattery && (completeBatteryOutlook || !plotBattery) &&
                m_ActiveBatteryCurve.Count > 1)
                m_BatteryMinimumPercent = lowest.Percent;
            if (warnings)
                m_Shortage = shortage.Qualified(1);
            double? liveHours = warnings
                ? ReadLiveWarningHours(renewable, !classic && weatherLoss >= CityPowerTolerance,
                    predictBattery && hasBattery && !emptyGap.HasValue, firstRecovery) : null;
            var decision = DecideBatteryWarning(m_PowerDay, m_PowerClock, emptyGap, firstDepletion,
                m_BatteryWarningTone != null, lowest, liveHours, m_Shortage,
                importCapacity, imported, missing > CityPowerTolerance);
            m_BatteryMayDeplete = m_PowerReady && trackBattery && (decision.Depletes || m_BatteryMinimumPercent.HasValue)
                ? decision.Depletes : (bool?)null;
#if TESTCONTROL
            m_BatterySummary = m_PowerReady && m_ActiveBatteryCapacity > 0
                ? decision.DiarySummary ?? (completeBatteryOutlook ? "Will not run out in the next 24 h" : null) : null;
#endif
            if (!warnings)
                ClearSmartWarnings();
            else
            {
                var twelveHourDecision = DecideBatteryWarning(m_PowerDay, m_PowerClock, emptyGap, firstDepletion,
                    m_BatteryWarningTone != null, lowest, liveHours, m_Shortage,
                    importCapacity, imported, missing > CityPowerTolerance, twelveHours: true);
                RefreshGridWarnings(settings, decision, twelveHourDecision, complete);
                m_Cloudy = completedTomorrow && tomorrowFraction < (m_Cloudy.Start.HasValue ? 0.85 : 0.80) &&
                    m_Storage.Exists(cell => !cell.Emergency && cell.ChargeLimit > 0) ? cloudy.Qualified(2) : default;
                if (m_Cloudy.Start.HasValue)
                    m_SmartAlerts.Add((4, Localization.ForecastWarning("ForecastCloudy"), false));
                m_SmartBadge.Update(m_SmartAlerts.Count != 0);
            }
#if TESTCONTROL
            if (!(this is ForecastScreenProbe))
                LogBatteryForecast();
#endif
        }

        private StorageDaylight ReadStorageDaylight(double midnight) => m_FixedDaylight
            ? new StorageDaylight(m_CurrentSolarLight.Fixed > 0f)
            : StorageDaylight.ForDay(midnight, StorageSunSine);

        private float StorageSunSine(double day) =>
            ForecastSunSine(m_Latitude, m_DayOfYear, m_Clock, m_DaysPerYear, day - m_Day);

        private double WeatherGenerationLoss(PowerSample sample) =>
            math.max(0, math.max(m_NormalWind, sample.GridWindWithoutStorm) - sample.GridWind) +
            math.max(0, sample.GridUncloudedSolar - sample.GridSolar);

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
            public string BatteryText, BatteryTone, ShortageText;
            public double? AlertDay;
            public bool Depletes, Merged;
#if TESTCONTROL
            public string DiarySummary;
#endif
        }

        private static BatteryWarningDecision DecideBatteryWarning(double now, double clock, double? emptyGap,
            (double Day, double Deficit)? depletion, bool previousAlert,
            (double Day, double Percent) lowest, double? liveHours, WarningWindow shortage,
            double importCapacity, double imported, bool missingNow, bool twelveHours = false)
        {
            string storageAdvice = Localization.ForecastWarning("ForecastStorageAdvice");
            if (depletion?.Day > now + 1)
                depletion = null;
            bool emptyNeedsWarning = missingNow || emptyGap > CityPowerTolerance;
            bool empty = emptyGap.HasValue && (emptyNeedsWarning || !depletion.HasValue);
            string time = ApproximatePowerClock(QuarterHourMinute(lowest.Day, now, clock), twelveHours);
            double percent = lowest.Percent;
            var decision = new BatteryWarningDecision
            {
                Depletes = empty || depletion.HasValue,
                ShortageText = shortage.Start is double start
                    ? Localization.ForecastWarning("ForecastShortage",
                        ApproximatePowerClock(QuarterHourMinute(math.max(now, start), now, clock), twelveHours), storageAdvice)
                    : null
            };

            var alertEvent = empty ? (now, emptyGap.Value) : depletion;
            if (alertEvent is { } alert)
            {
                bool soon = !empty && alert.Day - now < BatterySoon - 1e-8;
                bool shortAfterBattery = empty ? missingNow : alert.Deficit > importCapacity + CityPowerTolerance;
                string consequence = shortAfterBattery ? "ForecastCityShortage" :
                    !empty && imported > CityPowerTolerance && alert.Deficit > imported + CityPowerTolerance
                        ? "ForecastMoreImports"
                        : alert.Deficit > CityPowerTolerance ? "ForecastNeedsImports" : null;
                string message = empty ? Localization.ForecastWarning("ForecastBatteryEmpty") :
                    soon ? Localization.ForecastWarning("ForecastBatterySoon") :
                    Localization.ForecastWarning("ForecastBatteryRunsOut", BatteryDepletionClock(alert.Day, now, clock, twelveHours));
                if (consequence != null)
                    message = Localization.ForecastWarning(empty ? "ForecastBatteryConsequence" : "ForecastBatteryNextConsequence",
                        message, Localization.ForecastWarning(consequence));

#if TESTCONTROL
                decision.DiarySummary = empty ? "Empty" : message;
#endif

                // Update an existing alert through its last minutes without starting a new one then.
                if (empty ? emptyNeedsWarning : !soon || previousAlert)
                {
                    decision.BatteryText = message;
                    decision.BatteryTone = empty ? "red" : "amber";
                    decision.AlertDay = alert.Day;
                    decision.Merged = shortAfterBattery &&
                        shortage.Overlaps(alert.Day - 1.0 / 24, alert.Day + 1.0 / 24);
                    if (decision.Merged)
                    {
                        decision.ShortageText = null;
                        decision.BatteryText = Localization.ForecastWarning("ForecastBatteryStorage", decision.BatteryText, storageAdvice);
                    }
                }
            }
#if TESTCONTROL
            else if (percent < 20)
            {
                decision.DiarySummary = $"Drops to about {math.clamp(Math.Round(percent), 1, 99):0}% {time}";
            }
#endif
            if (!decision.Depletes && percent < 10)
            {
                decision.BatteryText = Localization.ForecastWarning("ForecastBatteryNearlyEmpty", time, math.max(1, Math.Round(percent)));
                decision.BatteryTone = "amber";
            }
            else if (!decision.Depletes && liveHours is double hours)
            {
                string remaining = hours < 1 ? Localization.ForecastWarning("ForecastLessThanHour") : Localization.ForecastWarning("ForecastAboutHours", Math.Round(hours));
                decision.BatteryText = Localization.ForecastWarning("ForecastCityOnBattery", remaining);
                decision.BatteryTone = "amber";
            }
            return decision;
        }

        private void RefreshGridWarnings(Settings settings, BatteryWarningDecision decision,
            BatteryWarningDecision twelveHourDecision, bool complete)
        {
            m_ShortageTwelveHourText = twelveHourDecision.ShortageText;
            m_BatteryTwelveHourText = twelveHourDecision.BatteryText;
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
                    UpdateActiveSmartNotice(active, decision.BatteryText, m_BatteryTwelveHourText);
                else if (active.Kind == NoticeKind.PowerShortage)
                {
                    if (decision.ShortageText == null)
                        ClearActiveNotice();
                    else
                        UpdateActiveSmartNotice(active, decision.ShortageText, m_ShortageTwelveHourText);
                }
            }
            if (decision.ShortageText != null)
                m_SmartAlerts.Add((0, decision.ShortageText, m_Shortage.Start <= m_PowerDay));
            if (decision.BatteryText != null)
                m_SmartAlerts.Add((1, decision.BatteryText, false));
            else if (m_ActiveNotice?.Kind == NoticeKind.BatteryRunningLow)
                ClearActiveNotice();
            RefreshSmartNotice(settings, NoticeKind.PowerShortage, ref m_ShortageNotice,
                decision.ShortageText, m_ShortageTwelveHourText, complete && !decision.Merged);
            RefreshSmartNotice(settings, NoticeKind.BatteryRunningLow, ref m_BatteryNotice,
                decision.BatteryText, m_BatteryTwelveHourText, complete && !decision.Depletes);
        }

        private static void SetSmartNoticeText(Notice notice, string message, string twelveHourMessage)
        {
            string title = NoticeTitle(notice.Kind) + "\n";
            notice.Text = title + message;
            notice.TwelveHourText = title + twelveHourMessage;
        }

        private void UpdateActiveSmartNotice(Notice notice, string message, string twelveHourMessage)
        {
            SetSmartNoticeText(notice, message, twelveHourMessage);
            PublishNotice(notice);
        }

        private static string BatteryDepletionClock(double day, double now, double clock, bool twelveHours)
        {
            double earliestMinute = (clock + BatterySoon) * 1440;
            double forecastMinute = (clock + day - now) * 1440;
            int minute = (int)Math.Max(Math.Floor(forecastMinute / 15 + 1e-9) * 15, Math.Ceiling(earliestMinute - 1e-9));
            return ApproximatePowerClock(minute, twelveHours);
        }

        private static string ApproximatePowerClock(int minute, bool twelveHours) =>
            ForecastWindEvents.ApproximatePowerTime(minute, (key, args) => Localization.ForecastWarning(key, args), twelveHours);

        private static int QuarterHourMinute(double day, double now, double clock) =>
            15 * (int)Math.Round((clock + day - now) * 96);

        private string PowerClock(double day)
        {
            int minute = QuarterHourMinute(day, m_PowerDay, m_PowerClock);
            return (minute >= ForecastWindEvents.MinutesPerDay ? "tomorrow " : "") + ForecastWindEvents.Clock(minute);
        }

        private double? ReadLiveWarningHours(double renewable, bool weatherRelated, bool predictBattery, double? recovery)
        {
            double hours = m_LiveDischarge > 0 ? BatteryHours(m_LiveUsableCharge, m_LiveDischarge) : 0;
            bool discharging = predictBattery && hours > 0 && !(recovery < m_PowerDay + hours / 24);
            bool active = discharging && hours <= (m_LiveWarning ? 7 : 6) &&
                m_LiveDischarge >= m_Demand * (m_LiveWarning ? 0.35 : 0.50) &&
                (weatherRelated || renewable >= m_Demand * (m_LiveWarning ? 0.10 : 0.15));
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
