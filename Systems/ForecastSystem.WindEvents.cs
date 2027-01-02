using System;
using System.Collections.Generic;
using Game.Simulation;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using static DynamicWindSolar.Systems.ForecastWindEvents;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private readonly Level[] m_HourLevels = new Level[ChartSteps];
        private readonly Hour[] m_WeatherHours = new Hour[ChartSteps];
        private readonly List<Band> m_WindBands = new List<Band>(ChartSteps / 2);
        private long? m_FirstLevelMinute;
        private Level m_LeadingLevel;
        private int m_LevelCount;
        private (Entity Climate, float Reference, WindBalanceMode Balance, int Strength, int Variation,
            bool Seasonal, bool Dynamic, bool Fronts)? m_UsualWindKey;
        private float m_UsualWindStrength;
        private readonly List<Event> m_FrontEvents = new List<Event>();
        private readonly List<Event> m_WeatherCandidates = new List<Event>();
        private readonly DeliveryHistory m_WeatherDeliveries = new DeliveryHistory();
        private WindClock m_WindClock;
        private WindReadings m_WindReadings;
        private uint? m_LastWindVersion;
        private Event? m_WindChange, m_WindTurn;
        private Event? m_WindNotice;
        private Alert m_NoticeAlert;
        private string m_WindNoticeText, m_WindNoticeTwelveHourText;
        private long m_WeatherMinute;
        private long m_WeatherMidnight;

        private void ResetWindEvents()
        {
            m_FirstLevelMinute = null;
            m_LeadingLevel = Level.Normal;
            m_LevelCount = 0;
            m_WindNotice = null;
            m_WindChange = m_WindTurn = null;
            m_NoticeAlert = null;
            m_WindNoticeText = m_WindNoticeTwelveHourText = null;
            m_FrontEvents.Clear();
            m_WeatherCandidates.Clear();
            m_WindBands.Clear();
        }

        private void ResetWindTimeline()
        {
            m_WindClock = default;
            m_WindReadings = default;
            m_LastWindVersion = null;
        }

        private bool ObserveWind(uint frame, double clock)
        {
            bool jumped = m_WindClock.Observe(frame, clock, TimeSystem.kTicksPerDay);
            if (jumped)
            {
                m_WindReadings = default;
                ResetWindEvents();
            }
            // Both the open panel and the closed HUD use the same live samples.
            if (m_LastWindVersion != m_Weather.WindVersion)
            {
                m_WindReadings.Observe(m_WindClock.Minute, m_Weather.Strength);
                m_LastWindVersion = m_Weather.WindVersion;
            }
            return jumped;
        }

        private void ReadUsualWind(Settings settings)
        {
            var key = (m_Climate.currentClimate, m_Weather.TypicalWindKmH, settings.WindBalance,
                settings.WindStrength, settings.WindVariation, settings.SeasonalWind, settings.DynamicWind,
                settings.WeatherFronts);
            if (m_UsualWindKey is { } previous && previous.Equals(key))
                return;

            m_UsualWindKey = key;
            m_UsualWindStrength = m_ForecastWeather.UsualWindStrength(settings);
            ResetWindEvents();
        }

        private long WeatherMinute(double day) => m_WeatherMidnight + ClockMinute(day);

        private void ReadWindEvents(NativeArray<Wind> map, int count)
        {
            m_WeatherMidnight = (m_Run.Index >> 3) * MinutesPerDay;
            m_WeatherMinute = WeatherMinute(m_Day);
            long first = m_WeatherMidnight + (m_FirstChartHour - 1) * MinutesPerHour;
            bool wind = m_Turbines.Exists(turbine => !turbine.Disconnected && turbine.Efficiency > 0f);
            bool cloudEffects = (wind || m_RatedSolar > 0) && m_ForecastWeather.FrontClouds;
            int shift = m_FirstLevelMinute is long previous ? (int)((first - previous) / MinutesPerHour) : m_LevelCount;
            if (shift != 0)
                m_LeadingLevel = shift > 0 && shift <= m_LevelCount ? m_HourLevels[shift - 1] : Level.Normal;
            Level level = Level.Normal;
            // Same clock hour on the last renewal is the hysteresis state. Newly exposed hours
            // inherit the adjacent hour instead. Each result still classifies its own bar sample.
            for (int i = 0; i < count; i++)
            {
                var sample = m_ChartSamples[i];
                int oldIndex = i + shift;
                if (shift >= 0 && oldIndex < m_LevelCount)
                    level = m_HourLevels[oldIndex];
                double ratio = sample.WindStep.Strength / m_UsualWindStrength;
                // A turbine that crossed the absolute cut-out stays in its storm band
                // while the same power sample still has it stopped below that threshold.
                level = wind ? Classify(ratio, sample.AtCutOut || sample.Stopped > 0, level) : Level.Normal;
                m_HourLevels[i] = level;
                var front = sample.Weather.ActiveFront?.Slot;
                var hourDay = ChartDay(i);
                m_WeatherHours[i] = new Hour(first + i * MinutesPerHour, level, ratio,
                    wind && !sample.UnknownWind ? sample.Wind / UnitsPerMegawatt : double.NaN,
                    front, (sample.Weather.Strength - sample.Weather.BackgroundStrength) / m_UsualWindStrength,
                    sample.FrontCloudEffect, m_Run.Weight(hourDay) > 0, shadow: sample.ShadowLoss);
            }
            m_FirstLevelMinute = first;
            m_LevelCount = count;
            Join(new ArraySegment<Level>(m_HourLevels, 0, count), m_WindBands, m_LeadingLevel);
            var hours = new ArraySegment<Hour>(m_WeatherHours, 0, count);
            Event? chosen = null;
            m_NoticeAlert = null;
            m_WeatherCandidates.Clear();
#if TESTCONTROL
            uint? liveFront = m_ProbeHour == null ? m_Weather.RegionalFrontSlot : m_ProbeHour.Front;
#else
            uint? liveFront = m_Weather.RegionalFrontSlot;
#endif

            foreach (var alert in m_Alerts)
            {
                if (alert.Kind != AlertKind.Storm)
                    continue;
                bool shutsDown = alert.ShutdownStart.HasValue;
                double start = alert.ShutdownStart ?? alert.Start;
                var storm = new Event(shutsDown ? Effect.Storm : Effect.ReducedPower,
                    WeatherMinute(start), WeatherMinute(alert.ShutdownEnd ?? alert.End))
                {
                    Front = alert.FrontSlot,
                    FrontArrival = alert.FrontSlot.HasValue ? WeatherMinute(alert.Front.StartDay) : (long?)null,
                    StormOnset = shutsDown ? WeatherMinute(alert.Start) : (long?)null,
                    Uncertain = start > m_Day && m_Run.Weight(start) > 0,
                    AlreadyStarted = start <= m_Day
                };
                m_WeatherCandidates.Add(storm);
                if (shutsDown && IsPreferred(chosen, storm))
                {
                    chosen = storm;
                    m_NoticeAlert = alert;
                }
            }
            m_FrontEvents.RemoveAll(front => front.Through < m_WeatherMinute - MinutesPerDay);
            foreach (var alert in m_Alerts)
            {
                if (alert.Kind != AlertKind.Front)
                    continue;
                int index = m_FrontEvents.FindIndex(front => front.Front == alert.FrontSlot);
                Event? remembered = index >= 0 ? m_FrontEvents[index] : null;
                long arrival = WeatherMinute(alert.Start);
                var front = FindFront(hours, m_WindBands, alert.Front.Slot, arrival,
                    m_WeatherMinute, remembered, wind, cloudEffects);
                bool arrived = liveFront == alert.FrontSlot;
                if (arrived || alert.Front.RealStartDay > m_Day)
                {
                    var delivery = front ?? new Event(Effect.FrontArrival, arrival, WeatherMinute(alert.End))
                    {
                        Front = alert.FrontSlot,
                        Uncertain = m_Run.Weight(alert.Start) > 0
                    };
                    delivery.FrontArrival = arrival;
                    delivery.Through = Math.Max(delivery.Through, WeatherMinute(alert.End));
                    delivery.AlreadyStarted = arrived;
                    m_WeatherCandidates.Add(delivery);
                }
                if (front is not Event candidate)
                    continue;
                candidate = Stabilize(remembered, candidate, m_WeatherMinute);
                if (index >= 0)
                    m_FrontEvents[index] = candidate;
                else
                    m_FrontEvents.Add(candidate);
                if (IsPreferred(chosen, candidate))
                {
                    chosen = candidate;
                    m_NoticeAlert = alert;
                }
            }
            if (liveFront is uint liveSlot && !m_WeatherCandidates.Exists(weather => !weather.IsStormImpact && weather.Front == liveSlot))
            {
                m_WeatherCandidates.Add(new Event(Effect.FrontArrival, m_WeatherMinute, m_WeatherMinute + MinutesPerHour)
                {
                    Front = liveSlot, AlreadyStarted = true
                });
            }
            // The speed can stay at the same level after the front's own weather has ended.
            foreach (var front in m_FrontEvents)
            {
                if (front.Front is not uint slot || m_Alerts.Exists(alert => alert.Kind == AlertKind.Front && alert.FrontSlot == slot))
                    continue;
                var tail = FindFront(hours, m_WindBands, slot, front.FrontArrival ?? front.Start,
                    m_WeatherMinute, front, wind, cloudEffects);
                if (tail is Event ongoing && IsPreferred(chosen, ongoing))
                {
                    chosen = Stabilize(front, ongoing, m_WeatherMinute);
                    m_NoticeAlert = null;
                }
            }
            var previousTurn = m_WindTurn;
            m_WindTurn = null;
            if (wind)
            {
                double ratio = m_WindStrength / m_UsualWindStrength;
                m_WindChange = FindChange(hours, m_WindBands, ratio, m_WeatherMinute, m_WindChange, m_WindNotice,
                    m_WindReadings, m_UsualWindStrength);
                if (m_WindChange is Event change)
                {
                    bool held = change.IsBandPickup && m_WindNotice is { IsBandPickup: true } previousBand &&
                        SameEvent(previousBand, change);
                    Event? interruption = change.IsBandPickup ? FindBandInterruption(hours, m_WindBands, m_WeatherCandidates,
                        held ? m_WindNotice.Value.Start : change.Start, m_WeatherMinute) : null;
                    if (interruption is Event blocker && (held || IsPreferred(chosen, change)))
                    {
                        chosen = blocker;
                        m_NoticeAlert = blocker.Kind == Effect.Storm
                            ? m_Alerts.Find(alert => alert.Kind == AlertKind.Storm &&
                                WeatherMinute(alert.ShutdownStart ?? alert.Start) == blocker.Start)
                            : null;
                        if (blocker.Kind == Effect.Calm && !m_WeatherCandidates.Exists(candidate => SameEvent(candidate, blocker)))
                            m_WeatherCandidates.Add(blocker);
                    }
                    else if (held || IsPreferred(chosen, change))
                    {
                        chosen = change;
                        m_NoticeAlert = null;
                    }
                    if (!interruption.HasValue)
                        m_WeatherCandidates.Add(change);
                }
                if (!double.IsNaN(m_ChartStart.ShadowLoss))
                {
                    float heading = CurrentMapWind(map).Heading;
                    double baseHeading = heading - WindDirectionChange;
                    for (int i = 0; i < count; i++)
                        m_WeatherHours[i].From = FromHeading(baseHeading + math.degrees(m_ChartSamples[i].Weather.Angle));
                    m_WindTurn = FindTurn(hours, FromHeading(heading), m_ChartStart.ShadowLoss, m_WeatherMinute, previousTurn);
                    if (m_WindTurn is Event turn)
                    {
                        chosen = Prefer(chosen, turn);
                        m_WeatherCandidates.Add(turn);
                    }
                }
            }
            else
                m_WindChange = null;
            m_WindNotice = chosen is Event current ? Stabilize(m_WindNotice, current, m_WeatherMinute) : null;
            m_WindNoticeText = m_WindNoticeTwelveHourText = null;
            if (m_WindNotice is Event notice)
            {
                long? restart = notice.Kind == Effect.Storm && notice.AlreadyStarted
                    ? m_WeatherMidnight + EarliestRestartMinute() : null;
                m_WindNoticeText = Describe(notice, m_WeatherMinute, Localization.ForecastWarning, restart);
                m_WindNoticeTwelveHourText = Describe(notice, m_WeatherMinute, Localization.ForecastWarning, restart, twelveHours: true);
            }
        }

        private int? EarliestRestartMinute()
        {
            int? earliest = null;
            uint frame =
#if TESTCONTROL
                m_ProbeHour?.Stamp.frame ??
#endif
                m_Simulation.frameIndex;
            foreach (var turbine in m_Restarts.Keys)
                if (GetRestartMinute(turbine, frame) is int minute && (earliest == null || minute < earliest.Value))
                    earliest = minute;
            return earliest;
        }

        private void WriteWindEvents(JsonTextWriter json, bool open)
        {
            if (m_WindNotice is Event weather)
            {
                json.WritePropertyName("weatherNotice");
                json.WriteStartObject();
                json.WritePropertyName("text");
                json.WriteValue(m_WindNoticeText);
                json.WritePropertyName("priority");
                json.WriteValue(weather.Kind == Effect.Storm ? 2 : weather.Kind == Effect.Calm ? 3 :
                    weather.Kind == Effect.Clouds ? 4 : 5);
                if (m_NoticeAlert is { Kind: AlertKind.Storm } storm)
                {
                    json.WritePropertyName("peakStopped");
                    json.WriteValue(storm.PeakStopped);
                    json.WritePropertyName("totalTurbines");
                    json.WriteValue(m_LiveTurbines);
                    json.WritePropertyName("models");
                    json.WriteStartArray();
                    if (storm.Models != null)
                    {
                        foreach (var (name, count) in storm.Models)
                        {
                            json.WriteStartObject();
                            json.WritePropertyName("name");
                            json.WriteValue(name);
                            json.WritePropertyName("count");
                            json.WriteValue(count);
                            json.WriteEndObject();
                        }
                    }
                    json.WriteEndArray();
                    if (open && weather.AlreadyStarted && m_LiveStopped > 0 && m_LiveStopped == m_LiveTurbines)
                    {
                        json.WritePropertyName("tone");
                        json.WriteValue("red");
                    }
                }
                else if (m_NoticeAlert is { Kind: AlertKind.Front } front && front.Start > m_Day)
                {
                    var window = m_Run.ArrivalWindow(front.Front, m_Day - m_Clock, m_ForecastWeather.Balance.UsesTrialF(Mod.Options));
                    if (window is { } arrival)
                    {
                        json.WritePropertyName("arrivalFrom");
                        json.WriteValue(arrival.From);
                        json.WritePropertyName("arrivalTo");
                        json.WriteValue(arrival.To);
                    }
                }
                json.WriteEndObject();
            }
            if (!open)
                return;
            json.WritePropertyName("bands");
            json.WriteStartArray();
            foreach (var band in m_WindBands)
            {
                json.WriteStartObject();
                json.WritePropertyName("from");
                json.WriteValue(m_WeatherHours[band.From].Start - m_WeatherMidnight);
                json.WritePropertyName("to");
                json.WriteValue(m_WeatherHours[band.To - 1].Start + MinutesPerHour - m_WeatherMidnight);
                json.WritePropertyName("label");
                json.WriteValue(band.Level switch { Level.Weak => "Weak wind", Level.Strong => "Strong wind", _ => band.Level.ToString() });
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }

        private void RefreshForecastNotices(Settings settings)
        {
            if (FeatureFailures.NoticeUnavailable)
                return;

            m_WeatherCandidates.Sort((a, b) =>
            {
                if (a.AlreadyStarted != b.AlreadyStarted)
                    return b.AlreadyStarted.CompareTo(a.AlreadyStarted);
                if (a.AlreadyStarted && a.IsStormImpact != b.IsStormImpact)
                    return b.IsStormImpact.CompareTo(a.IsStormImpact);
                int time = a.NoticeStart.CompareTo(b.NoticeStart);
                return time != 0 ? time : a.Priority.CompareTo(b.Priority);
            });
            var episodes = m_WeatherDeliveries.Refresh(m_WeatherCandidates, m_WeatherMinute);
            m_Notices.RemoveAll(notice => notice.Episode != null);
            bool keepActive = false;
            bool shutdownArrived = false;
            foreach (var episode in episodes)
            {
                var stage = episode.Eligible(m_WeatherMinute, NotificationLead);
                if (!m_HasWeatherPowerAssets || stage == DeliveryStage.None)
                    continue;
                var weather = episode.Weather;
                bool arrival = stage == DeliveryStage.Arrival;
                bool matchesPanel = !arrival && MatchesPanelForecast(m_WindNotice, weather);
                if (!arrival && m_WindNotice is Event panel && !panel.IsStormImpact && !matchesPanel && !weather.IsStormImpact)
                    continue;
                var kind = arrival ? (weather.IsStormImpact ? NoticeKind.Storm : NoticeKind.Front) :
                    (weather.IsStormImpact ? NoticeKind.StormForecast : NoticeKind.WindForecast);
                if (!NoticeEnabled(kind, settings))
                    continue;
                string title = NoticeTitle(kind) + "\n";
                if (m_ActiveNotice?.Episode == episode && m_ActiveNotice.Stage == stage)
                {
                    if (matchesPanel)
                    {
                        m_ActiveNotice.Text = title + m_WindNoticeText;
                        m_ActiveNotice.TwelveHourText = title + m_WindNoticeTwelveHourText;
                    }
                    keepActive = true;
                    continue;
                }
                if (episode.Delivered(stage))
                    continue;
                var notice = new Notice
                {
                    Kind = kind, Episode = episode, Stage = stage,
                    Text = title + (matchesPanel ? m_WindNoticeText :
                        DescribeDelivery(weather, stage, m_WeatherMinute, Localization.ForecastWarning)),
                    TwelveHourText = title + (matchesPanel ? m_WindNoticeTwelveHourText :
                        DescribeDelivery(weather, stage, m_WeatherMinute, Localization.ForecastWarning, twelveHours: true))
                };
                if (arrival)
                {
                    int index = m_Notices.FindLastIndex(item => item.IsPriority || item.Stage == DeliveryStage.Arrival);
                    m_Notices.Insert(index + 1, notice);
                    shutdownArrived |= kind == NoticeKind.Storm;
                }
                else
                    m_Notices.Add(notice);
            }

            if (m_ActiveNotice?.Episode != null && (!keepActive || (shutdownArrived && m_ActiveNotice.Kind != NoticeKind.Storm)))
                ClearActiveNotice();
        }
    }
}
