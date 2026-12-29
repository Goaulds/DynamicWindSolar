using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Prefabs.Climate;
using Game.Settings;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using StringWriter = System.IO.StringWriter;
using TextWriter = System.IO.TextWriter;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    internal enum NoticeKind { Front, Storm, FrontForecast, StormForecast, Failure }

    public partial class ForecastSystem : UISystemBase
    {
        private const string Group = "dynamicWindSolar";
        private const string EmptyForecastFields =
            ",\"runMinute\":null,\"nextRunMinute\":null,\"uncertain\":false,\"now\":null,\"prevailing\":null," +
            "\"turbineHeights\":[],\"chart\":[],\"alerts\":[],\"models\":[]}";
        private const string EmptyForecast = "{\"badge\":false,\"empty\":true,\"fixedDaylight\":false" + EmptyForecastFields;
        private const double OpenRefreshSeconds = 1;
        private const double MaxRefreshLoad = 0.005;
        private const uint ClosedRefreshFrames = 4096;
        private const int ChartSteps = 25;
        private const double ChartStep = 1.0 / 24;
        private const int AlertSamplesPerDay = 48;
        private const int MaxScanSamples = 2 * AlertSamplesPerDay + ChartSteps + 4;
        private const long MergeGapFrames = (long)((WindSystemExtension.FramesPerDay + 12) / 24);
        private const double BadgeLead = 12.0 / 24;
        private const double NotificationLead = 6.0 / 24;
        private const int MaxAlerts = 4;

        [Flags]
        private enum TurbineStatus { Running = 1, Throttled = 2, Stopped = 4 }
        private enum AlertKind { Front, Storm, LowWind, LowSolar }

        private sealed class Model
        {
            public string Name;
            public int Id;
            public float? Height;
            public int Count;
            public double Rated;
            public double Now;
            public double SiteWind;
            public int MeasuredSites;
            public float Lowest;
            public float Highest;
            public TurbineStatus Status;
            public float SampleOutput;
            public int SampleStopped;
            public int PeakStopped;

            public void Reset()
            {
                Count = 0;
                Rated = Now = 0;
                SiteWind = 0;
                MeasuredSites = 0;
                Lowest = float.PositiveInfinity;
                Highest = float.NegativeInfinity;
                Status = 0;
                PeakStopped = 0;
            }
        }

        private struct Turbine
        {
            public Entity Entity;
            public Model Model;
            public float BaseWind;
            public float RatedWind;
            public float CutOut;
            public float RestartWind;
            public int RatedPower;
            public long RatedSolar;
            public float Efficiency;
            public TurbineSystem.StormState Storm;
            public bool AwaitingFirstRestart;
            public long? RestartEstimate;
        }

        private struct PowerSample
        {
            public WeatherModel.Sample Weather;
            public float Clouds;
            public double Wind;
            public double Solar;
            public double ClearSolar;
            public bool UnknownWind;
            public bool UnknownSolar;
            public int Stopped;
            public WeatherModel.Front? StormFront;
            public long? LastRestartFrame;
        }

        private sealed class Alert
        {
            public AlertKind Kind;
            public double Start;
            public double End;
            public bool BeyondForecast;
            public uint? FrontSlot;
            public WeatherModel.Front Front;
            public StormEpisode Episode;
            public int PeakStopped;
            public List<(string Name, int Count)> Models;
        }

        private sealed class StormEpisode
        {
            public double Start;
            public double End;
            public uint? FrontSlot;
            public double FrontStart;
            public bool Matched;

            public double MatchDistance(Alert alert)
            {
                bool sameFront = FrontSlot.HasValue && alert.FrontSlot.HasValue;
                if (sameFront && FrontSlot != alert.FrontSlot)
                    return double.PositiveInfinity;

                // Compare phases within a front so moving the entire front preserves its shutdown episodes.
                double shift = sameFront ? alert.Front.StartDay - FrontStart : 0;
                double distance = Math.Abs(alert.Start - (Start + shift));
                bool overlap = alert.Start <= End + shift && alert.End >= Start + shift;
                return overlap || (sameFront && distance <= 1.0 / AlertSamplesPerDay)
                    ? distance : double.PositiveInfinity;
            }

            public void Update(Alert alert)
            {
                Start = alert.Start;
                End = alert.End;
                if (alert.FrontSlot.HasValue)
                {
                    FrontSlot = alert.FrontSlot;
                    FrontStart = alert.Front.StartDay;
                }
                Matched = true;
                alert.Episode = this;
            }
        }

        private sealed class Notice
        {
            public NoticeKind Kind;
            public string Text;
            public double Start;
            public double End;
            public uint? FrontSlot;
            public StormEpisode Episode;
            public (uint Slot, double Start, int Revision)? FrontPrediction;
            public bool IsForecast => Kind == NoticeKind.FrontForecast || Kind == NoticeKind.StormForecast;

            public bool SameEvent(Notice other) => Kind == other.Kind &&
                (Kind == NoticeKind.FrontForecast ? FrontSlot == other.FrontSlot : Episode == other.Episode);
        }

        private ValueBinding<string> m_Forecast;
        private ValueBinding<bool> m_PanelOpen;
        private UpdateSystem m_UpdateSystem;
        private SimulationSystem m_Simulation;
        private TimeSystem m_Time;
        private ClimateSystem m_Climate;
        private PlanetarySystem m_Planet;
        private WindSystem m_Wind;
        private WindSystemExtension m_Weather;
        private TurbineSystem m_TurbineSystem;
        private PrefabSystem m_Prefabs;
        private EntityQuery m_Producers;
        private EntityQuery m_ElectricityParameters;
        private bool m_Loaded;
        private bool m_RefreshOnOpen;
        private uint? m_LastRefresh;
        private UpdateTimings m_RefreshTimings;

        private readonly Dictionary<Entity, Model> m_KnownModels = new Dictionary<Entity, Model>();
        private string m_ModelLocale;
        private readonly List<Model> m_Models = new List<Model>();
        private readonly List<(Entity Prefab, float Height)> m_TurbineHeights = new List<(Entity, float)>();
        private readonly List<Turbine> m_Turbines = new List<Turbine>();
        private readonly List<int> m_PendingRestarts = new List<int>();
        private readonly Dictionary<Entity, uint> m_Restarts = new Dictionary<Entity, uint>();
        private readonly Dictionary<long, WeatherModel.Sample> m_RefinedWeather = new Dictionary<long, WeatherModel.Sample>();
        private readonly PowerSample[] m_ChartSamples = new PowerSample[ChartSteps];
        private readonly List<Alert> m_Alerts = new List<Alert>();
        private readonly List<Alert> m_AlertPool = new List<Alert>();
        private readonly List<StormEpisode> m_StormEpisodes = new List<StormEpisode>();
        private readonly List<(uint Slot, double Start, int Revision)> m_PublishedFronts =
            new List<(uint, double, int)>();
        private readonly List<(uint Slot, double Start, int Revision)> m_ChartFronts =
            new List<(uint, double, int)>();
        private readonly StringBuilder m_ForecastJson = new StringBuilder(4096);
        private string m_LastPublishedChart;
        private const double NoticeSeconds = 12;
        private readonly List<Notice> m_Notices = new List<Notice>();
        private readonly List<Notice> m_ForecastNotices = new List<Notice>();
        private readonly List<Notice> m_DeliveredForecasts = new List<Notice>();
        private ValueBinding<string> m_Notice;
        private Notice m_ActiveNotice;
        private double m_NoticeEnd;
        private double m_NextOpenRefresh;
        private int m_FirstChartHour;
        private (float Speed, float Heading) m_MapWind;
        private uint? m_MapWindVersion;
        private double m_FrameRateStart;
        private float m_LongestFrame;
        private int m_FrameCount;
        private bool m_FrameRatePanelOpen;
        private bool m_FrameRateStarted;

        private ClimatePrefab m_ClimatePrefab;
        private SeasonalClimate m_SeasonalClimate;
        private double m_Day;
        private double m_Clock;
        private ForecastRun m_Run;
        private double m_NextFrontStart;
        private float m_ClimateDate;
        private int m_DaysPerYear;
        private float m_Latitude;
        private float m_DayOfYear;
        private float m_CloudPenalty;
        private bool m_FrontClouds;
        private float? m_ForeignCloudOverride;
        private bool m_SeasonalSunshine;
        private float m_WindStrength;
        private float m_LowWindStrength;
        private float m_HighWindStrength;
        private float m_CurrentSun;
        private bool m_FixedDaylight;
        private long m_RatedWind;
        private long m_RatedSolar;
        private double m_NowWind;
        private double m_NowSolar;
        private bool m_UnknownNowWind;
        private bool m_UnknownNowSolar;
        private double m_EffectiveSolarCapacity;

        public override GameMode gameMode => GameMode.Game;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_UpdateSystem = World.GetOrCreateSystemManaged<UpdateSystem>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Time = World.GetOrCreateSystemManaged<TimeSystem>();
            m_Climate = World.GetOrCreateSystemManaged<ClimateSystem>();
            m_Planet = World.GetOrCreateSystemManaged<PlanetarySystem>();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_TurbineSystem = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Producers = GetEntityQuery(
                ComponentType.ReadOnly<ElectricityProducer>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
            m_ElectricityParameters = GetEntityQuery(ComponentType.ReadOnly<ElectricityParameterData>());

            AddBinding(m_Forecast = new ValueBinding<string>(Group, "forecast", EmptyForecast));
            AddBinding(m_PanelOpen = new ValueBinding<bool>(Group, "panelOpen", false));
            AddBinding(new TriggerBinding(Group, "togglePanel", TogglePanel));
            AddBinding(m_Notice = new ValueBinding<string>(Group, "notice", string.Empty));
            AddBinding(new TriggerBinding(Group, "dismissNotice", () => m_NoticeEnd = 0));
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_Loaded = false;
            m_LastRefresh = null;
            m_MapWindVersion = null;
            m_RefreshTimings = default;
            m_FrameRateStarted = false;
            m_RefreshOnOpen = false;
            m_KnownModels.Clear();
            m_Models.Clear();
            m_TurbineHeights.Clear();
            m_Turbines.Clear();
            m_PendingRestarts.Clear();
            m_Restarts.Clear();
            m_RefinedWeather.Clear();
            m_Alerts.Clear();
            m_AlertPool.Clear();
            m_StormEpisodes.Clear();
            m_PublishedFronts.Clear();
            m_DeliveredForecasts.Clear();
            m_ForecastNotices.Clear();
            m_PanelOpen.Update(false);
            m_Forecast.Update(EmptyForecast);
            m_LastPublishedChart = null;
            m_Notices.Clear();
            m_ActiveNotice = null;
            m_NoticeEnd = 0;
            m_Notice.Update(string.Empty);
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Loaded = mode.IsGame();
            if (m_Loaded)
            {
                FeatureFailures.Reset();
                Mod.Log.Info("City loaded.");
                m_TurbineSystem.ApplyLoadedStormProtection(Mod.Options);
            }
        }

        internal void ResetWeatherHistory(bool rollback)
        {
            m_LastRefresh = null;
            m_DeliveredForecasts.RemoveAll(notice => rollback || notice.FrontSlot.HasValue || notice.Episode?.FrontSlot != null);
            m_StormEpisodes.RemoveAll(episode => rollback || episode.FrontSlot.HasValue);
            m_PublishedFronts.Clear();
            m_Alerts.Clear();
            m_Restarts.Clear();
            m_LastPublishedChart = null;
            if (rollback)
            {
                m_RefinedWeather.Clear();
                m_MapWindVersion = null;
                m_RefreshTimings = default;
                m_FrameRateStarted = false;
                Array.Clear(m_ChartSamples, 0, m_ChartSamples.Length);
            }
            m_Notices.RemoveAll(notice => rollback ? notice.Kind != NoticeKind.Failure : notice.IsForecast);
            try
            {
                if (m_ActiveNotice != null && (rollback ? m_ActiveNotice.Kind != NoticeKind.Failure : m_ActiveNotice.IsForecast))
                    ClearActiveNotice();
                m_Forecast.Update(EmptyForecast);
            }
            catch (Exception e)
            {
                DisableForecast(e);
            }
        }

        // The game's own notifications are only visible in its menus, so messages appear next to the forecast button instead.
        internal static string NoticeTitle(NoticeKind kind) => kind switch
        {
            NoticeKind.Front => "Weather front",
            NoticeKind.Storm => "Storm shutdown",
            NoticeKind.FrontForecast => "Weather front forecast",
            NoticeKind.StormForecast => "Storm shutdown forecast",
            NoticeKind.Failure => "Dynamic Wind & Solar",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        private static bool NoticeEnabled(NoticeKind kind, Settings settings) => kind switch
        {
            NoticeKind.Front => settings.WeatherFronts && settings.ShowNotifications,
            NoticeKind.Storm => settings.StormControl && settings.ShowNotifications,
            NoticeKind.FrontForecast => settings.WeatherFronts && settings.ForecastNotifications,
            NoticeKind.StormForecast => settings.StormControl && settings.ForecastNotifications,
            NoticeKind.Failure => true,
            _ => false
        };

        internal void ApplySettings(Settings settings)
        {
            m_LastRefresh = null;
            m_Restarts.Clear();
            if (!settings.DetailedLogging)
            {
                m_RefreshTimings = default;
                m_FrameRateStarted = false;
            }

            if (FeatureFailures.NoticeUnavailable)
                return;
            try
            {
                ApplyNoticeSettings(settings);
            }
            catch (Exception e)
            {
                DisableForecast(e, noticeFailed: true);
            }
        }

        private void ApplyNoticeSettings(Settings settings)
        {
            for (int i = m_Notices.Count - 1; i >= 0; i--)
            {
                if (!NoticeEnabled(m_Notices[i].Kind, settings))
                    m_Notices.RemoveAt(i);
            }
            if (m_ActiveNotice != null && !NoticeEnabled(m_ActiveNotice.Kind, settings))
                ClearActiveNotice();
        }

        internal void ShowNotice(NoticeKind kind, string message)
        {
            if (!m_Loaded || FeatureFailures.NoticeUnavailable)
                return;

            try
            {
                var notice = new Notice { Kind = kind, Text = NoticeTitle(kind) + "\n" + message };
                if (kind == NoticeKind.Failure)
                {
                    int index = m_Notices.FindLastIndex(item => item.Kind == NoticeKind.Failure);
                    m_Notices.Insert(index + 1, notice);
                }
                else if (m_ActiveNotice?.Kind == kind && UnityEngine.Time.realtimeSinceStartupAsDouble < m_NoticeEnd)
                    m_Notice.Update(notice.Text);
                else
                {
                    m_Notices.RemoveAll(item => item.Kind == kind);
                    QueueNotice(notice);
                }
            }
            catch (Exception e)
            {
                DisableForecast(e, noticeFailed: true);
            }
        }

        private void QueueNotice(Notice notice)
        {
            m_Notices.Add(notice);
            int warnings = m_Notices.FindLastIndex(item => item.Kind == NoticeKind.Failure) + 1;
            if (m_Notices.Count - warnings > 3)
                m_Notices.RemoveAt(warnings);
        }

        private void ClearActiveNotice()
        {
            m_ActiveNotice = null;
            m_NoticeEnd = 0;
            m_Notice.Update(string.Empty);
        }

        private void UpdateNotice()
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            double day = m_Simulation.frameIndex / (double)WindSystemExtension.FramesPerDay;
            if (m_ActiveNotice != null && now < m_NoticeEnd && (!m_ActiveNotice.IsForecast || m_ActiveNotice.Start > day))
                return;
            while (m_Notices.Count > 0)
            {
                var notice = m_Notices[0];
                m_Notices.RemoveAt(0);
                if (notice.IsForecast && (notice.Start <= day || m_DeliveredForecasts.Exists(notice.SameEvent)))
                    continue;
                m_ActiveNotice = notice;
                m_Notice.Update(notice.Text);
                m_NoticeEnd = now + NoticeSeconds;
                if (notice.FrontPrediction is { } prediction)
                    RememberFrontPrediction(prediction);
                if (notice.IsForecast)
                {
                    m_DeliveredForecasts.Add(notice);
                    if (Mod.Options.DetailedLogging)
                        Mod.Log.Info("Notice | " + notice.Text.Replace("\n", ": "));
                }
                return;
            }
            if (m_ActiveNotice != null)
                ClearActiveNotice();
        }

        private void TogglePanel()
        {
            if (!m_Loaded || FeatureFailures.Disabled(Feature.Forecast))
                return;

            try
            {
                bool open = !m_PanelOpen.value;
                m_RefreshOnOpen = open;
                m_PanelOpen.Update(open);
            }
            catch (Exception e)
            {
                DisableForecast(e);
            }
        }

        protected override void OnUpdate()
        {
            if (m_UpdateSystem.currentPhase != SystemUpdatePhase.UIUpdate)
                return;
            m_TurbineSystem.RestoreStormLimitsAfterSave();
            base.OnUpdate();
            var settings = Mod.Options;
            if (!m_Loaded || settings == null)
                return;

            m_Weather.CheckTimeline(m_Simulation.frameIndex);
            m_TurbineSystem.UpdateWhilePaused(settings);
            if (!FeatureFailures.Disabled(Feature.Forecast))
            {
                try
                {
                    UpdateForecast(settings);
                }
                catch (Exception e)
                {
                    DisableForecast(e);
                }
            }
            if (!FeatureFailures.NoticeUnavailable)
            {
                try
                {
                    UpdateNotice();
                }
                catch (Exception e)
                {
                    DisableForecast(e, noticeFailed: true);
                }
            }
        }

        private void DisableForecast(Exception exception, bool noticeFailed = false)
        {
            bool first = FeatureFailures.Record(Feature.Forecast, exception, noticeFailed);
            m_Alerts.Clear();
            m_Restarts.Clear();
            m_Notices.RemoveAll(notice => notice.IsForecast);
            try
            {
                m_Forecast.Update(EmptyForecast);
            }
            catch (Exception e)
            {
                FeatureFailures.Record(Feature.Forecast, e);
            }
            try
            {
                m_PanelOpen.Update(false);
            }
            catch (Exception e)
            {
                FeatureFailures.Record(Feature.Forecast, e);
            }
            if (noticeFailed || m_ActiveNotice?.IsForecast == true)
            {
                if (noticeFailed)
                    m_Notices.Clear();
                try
                {
                    ClearActiveNotice();
                }
                catch (Exception e)
                {
                    FeatureFailures.Record(Feature.Forecast, e, noticeFailed: true);
                }
            }
            if (first && !FeatureFailures.NoticeUnavailable)
            {
                FeatureFailures.Notify(Feature.Forecast);
            }
        }

        private void UpdateForecast(Settings settings)
        {
            if (settings.DetailedLogging)
                RecordFrameRate();

            // The HUD remains visible when closed, so its badge still needs the short forecast.
            bool open = m_PanelOpen.value;
            if (!open && m_Forecast.observerCount == 0 && !settings.ForecastNotifications && !m_TurbineSystem.HasStormLimits)
                return;

            uint frame = m_Simulation.frameIndex;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            bool fixedDaylight = !m_Planet.overrideTime && SharedSettings.instance?.gameplay?.dayNightVisual == false;
            float? foreignCloudOverride = m_Weather.ForeignCloudOverride;
            string locale = open ? Game.SceneFlow.GameManager.instance.localizationManager.activeLocaleId : m_ModelLocale;
            bool localeChanged = locale != m_ModelLocale;
            double clock = m_Time.normalizedTime;
            if (!math.isfinite(clock))
            {
                m_LastRefresh = null;
                m_Alerts.Clear();
                m_Restarts.Clear();
                RefreshForecastNotices(settings);
                PublishEmpty(false, fixedDaylight);
                return;
            }
            clock = math.frac(clock);
            double day = frame / (double)WindSystemExtension.FramesPerDay;
            long runIndex = ForecastRun.IndexAt(day, clock);
            if (!m_RefreshOnOpen && !localeChanged && fixedDaylight == m_FixedDaylight &&
                runIndex == m_Run.Index && day < m_NextFrontStart &&
                Nullable.Equals(foreignCloudOverride, m_ForeignCloudOverride) && m_LastRefresh.HasValue &&
                (open ? frame == m_LastRefresh.Value || now < m_NextOpenRefresh : frame - m_LastRefresh.Value < ClosedRefreshFrames))
                return;

            m_WindStrength = m_Weather.Strength;
            if (!math.isfinite(m_WindStrength) || m_WindStrength <= 0f)
            {
                m_Restarts.Clear();
                m_Alerts.Clear();
                RefreshForecastNotices(settings);
                return;
            }

            m_LastRefresh = frame;
            m_RefreshOnOpen = false;
            m_Clock = clock;
            m_Day = day;
            m_Run = new ForecastRun(runIndex, day, clock, m_Weather.FrontSeed, settings.ForecastUncertainty);
            m_FixedDaylight = fixedDaylight;
            m_ForeignCloudOverride = foreignCloudOverride;
            if (localeChanged)
            {
                m_ModelLocale = locale;
                m_KnownModels.Clear();
            }
            long start = Stopwatch.GetTimestamp();
            Refresh(settings, open);
            if (settings.DetailedLogging)
                m_RefreshTimings.Record("Forecast refresh", frame, start);

            // The open panel follows the city every second. In very large cities it slows down to keep its cost negligible.
            double seconds = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
            m_NextOpenRefresh = now + math.clamp(seconds / MaxRefreshLoad, OpenRefreshSeconds, 5);
        }

        private void RecordFrameRate()
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            bool open = m_PanelOpen.value;
            double elapsed = now - m_FrameRateStart;
            if (!m_FrameRateStarted || open != m_FrameRatePanelOpen || elapsed > 60)
            {
                // Start again so that open and closed panel readings are never mixed.
                m_FrameRatePanelOpen = open;
                m_FrameRateStarted = true;
                m_FrameRateStart = now;
                m_LongestFrame = 0f;
                m_FrameCount = 0;
                return;
            }

            m_FrameCount++;
            m_LongestFrame = math.max(m_LongestFrame, UnityEngine.Time.unscaledDeltaTime);
            if (elapsed < 20)
                return;
            Mod.Log.Info($"Frame rate | forecast panel open={open}, average={m_FrameCount / elapsed:F1} fps, longest frame={m_LongestFrame * 1000:F0} ms, simulation speed={m_Simulation.selectedSpeed:F0}.");
            m_FrameRateStart = now;
            m_LongestFrame = 0f;
            m_FrameCount = 0;
        }

        private void Refresh(Settings settings, bool open)
        {
            m_ClimateDate = m_Weather.ClimateDate;
            m_DaysPerYear = m_Time.daysPerYear;
            m_SeasonalClimate = m_Weather.ReadSeasonalClimate();
            m_Latitude = math.radians(m_Planet.latitude);
            m_DayOfYear = m_Planet.dayOfYear;
            m_CurrentSun = ReadCurrentSun(m_Planet);
            m_Prefabs.TryGetPrefab<ClimatePrefab>(m_Climate.currentClimate, out m_ClimatePrefab);
            m_FrontClouds = !m_ForeignCloudOverride.HasValue && !FeatureFailures.Disabled(Feature.FrontClouds);
            m_SeasonalSunshine = settings.SeasonalSunshine && !FeatureFailures.Disabled(Feature.Solar);
            if (settings.EnhancedSolarLoss && !FeatureFailures.Disabled(Feature.Solar))
                m_CloudPenalty = math.clamp(settings.OvercastSolarLoss, 10, 90) / 100f;
            else
            {
                m_ElectricityParameters.CompleteDependency();
                m_CloudPenalty = m_ElectricityParameters.CalculateEntityCount() == 1
                    ? m_ElectricityParameters.GetSingleton<ElectricityParameterData>().m_CloudinessSolarPenalty : 0.1f;
            }
            var map = WindSystemExtension.ReadWindMap(m_Wind);
            ReadPlants(settings, map, open);

            m_Restarts.Clear();
            m_RefinedWeather.Clear();
            m_FirstChartHour = (int)Math.Floor(m_Clock * 24) + 1;
            double horizon = m_Day + (open ? 1 : BadgeLead);
            ScanAlerts(settings, horizon, open);
            bool badge = false;
            m_NextFrontStart = double.PositiveInfinity;
            for (int i = 0; i < m_Alerts.Count; i++)
            {
                var alert = m_Alerts[i];
                double lead = alert.Start - m_Day;
                if (alert.Kind == AlertKind.Front && alert.Front.RealStartDay > m_Day)
                    m_NextFrontStart = math.min(m_NextFrontStart, alert.Front.RealStartDay);
                badge |= lead > 0 && lead <= BadgeLead;
            }
            RefreshForecastNotices(settings);

            if (FeatureFailures.Disabled(Feature.Forecast))
                return;
            if (open)
                Publish(settings, map, badge);
            else
                PublishEmpty(badge, m_FixedDaylight);
        }

        private void PublishEmpty(bool badge, bool fixedDaylight)
        {
            m_Forecast.Update(!badge && !fixedDaylight ? EmptyForecast :
                "{\"badge\":" + (badge ? "true" : "false") + ",\"empty\":true,\"fixedDaylight\":" +
                (fixedDaylight ? "true" : "false") + EmptyForecastFields);
        }

        internal int? GetRestartMinute(Entity turbine, uint frame)
        {
            if (!m_Loaded || !m_Restarts.TryGetValue(turbine, out uint restart))
                return null;

            int framesUntilRestart = unchecked((int)(restart - frame));
            if (framesUntilRestart < 0)
                return null;

            double clock = math.frac((double)m_Time.normalizedTime);
            return math.isfinite(clock) ? ToClockMinute(clock + framesUntilRestart / (double)WindSystemExtension.FramesPerDay) : null;
        }

        private void ReadPlants(Settings settings, NativeArray<Wind> map, bool open)
        {
            m_Turbines.Clear();
            m_PendingRestarts.Clear();
            m_EffectiveSolarCapacity = 0;
            foreach (var model in m_Models)
                model.Reset();
            m_Models.Clear();
            m_RatedWind = m_RatedSolar = 0;
            m_NowWind = m_NowSolar = 0;
            m_UnknownNowWind = m_UnknownNowSolar = false;
            m_Producers.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            if (open)
                EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            EntityManager.CompleteDependencyBeforeRO<Transform>();

            bool stormProtection = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            float cutOutMultiplier = stormProtection ? TurbineSystem.CutOutMultiplier(settings) : 0f;
            using var producers = m_Producers.ToEntityArray(Allocator.Temp);
            foreach (var entity in producers)
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out WindPoweredData windData);
                UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out SolarPoweredData solarData);
                int ratedWind = math.max(0, windData.m_Production);
                int ratedSolar = math.max(0, solarData.m_Production);
                if (ratedWind == 0 && ratedSolar == 0)
                    continue;

                var storm = stormProtection && ratedWind > 0
                    ? m_TurbineSystem.GetStormState(entity) : TurbineSystem.StormState.Running;
                bool inactive = EntityManager.HasComponent<Building>(entity) &&
                    BuildingUtils.CheckOption(EntityManager.GetComponentData<Building>(entity), BuildingOption.Inactive);
                float efficiency = ReadEfficiency(EntityManager, entity, inactive, m_TurbineSystem);
                float measuredWind = ratedWind > 0 && (open || efficiency != 0f) && EntityManager.HasComponent<Transform>(entity)
                    ? WindSystemExtension.MeasureWind(EntityManager.GetComponentData<Transform>(entity).m_Position, map)
                    : float.NaN;
                double windNow = 0;
                if (open)
                {
                    var producer = EntityManager.GetComponentData<ElectricityProducer>(entity);
                    float fraction = efficiency == 0f || storm.Factor == 0f || ratedWind == 0 || ratedSolar == 0
                        ? 0f : TurbineSystem.WindFraction(measuredWind, windData.m_MaximumWind);
                    var (wind, solar) = CurrentOutput(producer, ratedWind, ratedSolar, fraction, efficiency, storm.Factor, m_CurrentSun);
                    windNow = wind;
                    if (math.isfinite(wind))
                        m_NowWind += wind;
                    else
                        m_UnknownNowWind = true;
                    if (math.isfinite(solar))
                        m_NowSolar += solar;
                    else
                        m_UnknownNowSolar = true;
                }
                if (ratedWind > 0)
                {
                    Model model = null;
                    if (open)
                    {
                        model = ReadModel(prefab);
                        model.Count++;
                        model.Rated += ratedWind;
                        model.Now += windNow;
                        if (math.isfinite(measuredWind))
                        {
                            model.SiteWind += measuredWind;
                            model.MeasuredSites++;
                        }
                        model.Status |= efficiency == 0f || storm.Stopped ? TurbineStatus.Stopped :
                            storm.Factor < 1f ? TurbineStatus.Throttled : TurbineStatus.Running;
                    }
                    float baseWind = math.isfinite(measuredWind) && measuredWind >= 0f
                        ? measuredWind / m_WindStrength : float.NaN;
                    float cutOut = cutOutMultiplier > 0f && !inactive && EntityManager.HasComponent<WindPoweredData>(prefab)
                        ? EntityManager.GetComponentData<WindPoweredData>(prefab).m_MaximumWind * cutOutMultiplier : 0f;
                    if (!open && storm.Stopped && math.isfinite(baseWind) && cutOut > 0f && math.isfinite(cutOut))
                        m_PendingRestarts.Add(m_Turbines.Count);
                    m_RatedWind += ratedWind;
                    m_Turbines.Add(new Turbine
                    {
                        Entity = entity,
                        Model = model,
                        BaseWind = baseWind,
                        RatedWind = windData.m_MaximumWind,
                        CutOut = cutOut,
                        RestartWind = TurbineSystem.RestartWind(cutOut),
                        RatedPower = ratedWind,
                        RatedSolar = ratedSolar,
                        Efficiency = efficiency,
                        Storm = storm,
                        AwaitingFirstRestart = storm.Stopped
                    });
                }

                m_RatedSolar += ratedSolar;
                if (ratedSolar > 0 && ratedWind == 0)
                    m_EffectiveSolarCapacity += ratedSolar * (double)efficiency;
            }
        }

        // The name from the game's build menu, or a readable asset name for custom turbines without one.
        private string ReadName(Entity prefab)
        {
            if (!m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var asset))
                return "Wind turbine";
            var names = Game.SceneFlow.GameManager.instance.localizationManager.activeDictionary;
            if (names != null && names.TryGetValue($"Assets.NAME[{asset.name}]", out string name) && !string.IsNullOrWhiteSpace(name))
                return name;
            return Regex.Replace(asset.name.Replace('_', ' ').Replace('-', ' '), "(?<=[a-z])(?=[A-Z])|(?<=[a-zA-Z])(?=[0-9])", " ");
        }

        private Model ReadModel(Entity prefab)
        {
            var model = GetModel(prefab);
            if (model.Count == 0)
            {
                model.Height = Known(TurbineSystem.ReadHubHeight(EntityManager, prefab));
                m_Models.Add(model);
            }
            return model;
        }

        private Model GetModel(Entity prefab)
        {
            if (!m_KnownModels.TryGetValue(prefab, out var model))
            {
                string name = ReadName(prefab);
                model = new Model { Name = name, Id = prefab.Index };
                model.Reset();
                m_KnownModels.Add(prefab, model);
            }
            return model;
        }

        internal static (double Wind, double Solar) CurrentOutput(ElectricityProducer producer, int ratedWind,
            int ratedSolar, float windFraction, float efficiency, float stormFactor, float sun)
        {
            // Available output, like the game's own panel; m_LastProduction only counts power that was actually used.
            double measured = math.max(0, producer.m_Capacity);
            if (ratedWind == 0 && ratedSolar > 0)
                return (0, measured);
            if (efficiency == 0f || stormFactor == 0f)
                return (0, 0);
            if (ratedSolar <= 0)
                return (measured, 0);
            if (measured == 0)
                return (0, 0);
            if (!math.isfinite(sun))
                return (double.NaN, double.NaN);

            // The producer reports combined output, updated less often than the wind. Clear-sky solar limits the share that
            // can come from the panels; the rest is wind.
            double windCapacity = ratedWind * (double)windFraction * efficiency * stormFactor;
            if (!math.isfinite(windCapacity))
                return (double.NaN, double.NaN);
            double solarLimit = ratedSolar * (double)efficiency * stormFactor * math.saturate(sun);
            double solar = math.clamp(measured - math.min(windCapacity, ratedWind), 0, solarLimit);
            return (math.min(measured - solar, ratedWind), solar);
        }

        internal static float ReadCurrentSun(PlanetarySystem planet)
        {
            const float referenceLux = 110000f;
            var light = planet.SunLight;
            return light.isValid ? math.max(0f, -light.transform.forward.y) * (light.additionalData.intensity / referenceLux) : 0f;
        }

        internal static float ReadEfficiency(EntityManager entities, Entity entity, bool inactive, TurbineSystem turbines)
        {
            if (inactive)
                return 0f;
            if (!entities.HasBuffer<Efficiency>(entity))
                return 1f;

            // Wind and sun are evaluated at each sample. Keep the remaining building factors.
            float combined = 1f;
            bool unknown = false;
            foreach (var factor in entities.GetBuffer<Efficiency>(entity, true))
            {
                if (factor.m_Factor == EfficiencyFactor.WindSpeed || factor.m_Factor == EfficiencyFactor.SunIntensity)
                    continue;
                float efficiency = factor.m_Factor == EfficiencyFactor.Disabled
                    ? turbines.OriginalStormFactor(entity, factor.m_Efficiency) : factor.m_Efficiency;
                if (!math.isfinite(efficiency))
                    unknown = true;
                else if (efficiency <= 0f)
                    return 0f;
                else
                    combined *= efficiency;
            }
            if (unknown)
                return float.NaN;
            return combined > 0f ? math.max(0.01f, math.round(combined * 100f) / 100f) : 0f;
        }

        private WeatherModel.Sample SampleWeather(Settings settings, double day, out float cover)
        {
            float date = SeasonalClimate.DateAt(m_ClimateDate, day - m_Day, m_DaysPerYear);
            float clouds = m_ForeignCloudOverride ?? (m_ClimatePrefab != null && math.isfinite(date)
                ? m_Climate.SampleClimate(m_ClimatePrefab, date).cloudiness : float.NaN);
            float weight = day > m_Day ? m_Run.Weight(day) : 0f;
            var weather = weight == 0
                ? WeatherModel.Evaluate(day, date, settings, clouds, m_SeasonalClimate, m_Weather.FrontSeed)
                : WeatherModel.Evaluate(day, date, settings, clouds, m_SeasonalClimate,
                    settings.WeatherFronts ? m_Run.ActiveFront(day) : null,
                    1f + m_Run.WindError(day, weight), math.radians(m_Run.DirectionError(day, weight)));
            float shift = m_SeasonalSunshine ? m_SeasonalClimate.CloudShift(date) : 0f;
            cover = math.isfinite(clouds)
                ? math.saturate(math.saturate(clouds + (m_FrontClouds ? weather.CloudIncrease : 0f)) + shift) : float.NaN;
            if (weight != 0 && !m_ForeignCloudOverride.HasValue && math.isfinite(cover))
                cover = m_Run.CloudCover(day, cover, weight);
            return weather;
        }

        private WeatherModel.Sample ReadForecastWeather(Settings settings, long windFrame)
        {
            if (!m_RefinedWeather.TryGetValue(windFrame, out var weather))
            {
                weather = SampleWeather(settings, windFrame / (double)WindSystemExtension.FramesPerDay, out _);
                m_RefinedWeather.Add(windFrame, weather);
            }
            return weather;
        }

        private float ReadWindStrength(Settings settings, long windFrame) => windFrame == m_Weather.LastWindFrame
            ? m_WindStrength : ReadForecastWeather(settings, windFrame).Strength;

        private long FindRestartFrame(Settings settings, Turbine turbine, long previousFrame, long upper)
        {
            long lower = m_TurbineSystem.WindFrameAtRead(previousFrame);
            float threshold = turbine.RestartWind;
            float previousWind = turbine.BaseWind * ReadWindStrength(settings, lower);
            if (!math.isfinite(previousWind))
                return RoundRestartFrame(upper);
            if (previousWind < threshold)
            {
                long readFrame = RoundRestartFrame(lower);
                return readFrame > FrameAt(m_Day) ? readFrame : RoundRestartFrame(upper);
            }

            // The samples bracket a downward crossing. Bisect at simulation-frame precision.
            while (upper - lower > 1)
            {
                long middle = lower + (upper - lower) / 2;
                float strength = ReadWindStrength(settings, middle);
                if (turbine.BaseWind * strength < threshold)
                    upper = middle;
                else
                    lower = middle;
            }
            return RoundRestartFrame(upper);
        }

        private long RoundRestartFrame(long crossing)
        {
            const int interval = WindSystemExtension.UpdateInterval;
            long sinceWindUpdate = crossing - m_Weather.LastWindFrame;
            long updates = (long)Math.Ceiling(sinceWindUpdate / (double)interval);
            return m_TurbineSystem.WindReadFrame(m_Weather.LastWindFrame + updates * interval);
        }

        private PowerSample Sample(Settings settings, double day, long frame, bool detail, bool outputRange,
            long previousFrame)
        {
            double offset = day - m_Day;
            var weather = SampleWeather(settings, day, out float cover);
            var result = new PowerSample { Weather = weather, Clouds = cover };
            bool now = day == m_Day;
            float strength = now ? m_WindStrength : weather.Strength;
            long windFrame = m_TurbineSystem.WindFrameAtRead(frame);
            long readFrame = m_TurbineSystem.WindReadFrame(windFrame);
            bool futureRead = m_Turbines.Count > 0 && settings.StormControl &&
                !FeatureFailures.Disabled(Feature.Storm) && readFrame > FrameAt(m_Day);
            bool predictRead = futureRead && windFrame != m_Weather.LastWindFrame;
            var stormWeather = predictRead ? ReadForecastWeather(settings, windFrame) : default;
            float stormStrength = predictRead ? stormWeather.Strength : m_WindStrength;
            float sun = 0f, cloudFactor = 0f;
            if (m_RatedSolar > 0)
            {
                sun = now || m_FixedDaylight ? m_CurrentSun : SunFactor(m_Latitude, m_DayOfYear, m_Clock, m_DaysPerYear, offset);
                cloudFactor = math.isfinite(cover) && math.isfinite(m_CloudPenalty)
                    ? 1f - cover * math.saturate(m_CloudPenalty) : float.NaN;
            }
            if (detail)
            {
                foreach (var model in m_Models)
                {
                    if (outputRange)
                        model.SampleOutput = 0;
                    model.SampleStopped = 0;
                }
            }
            for (int i = 0; i < m_Turbines.Count; i++)
            {
                var turbine = m_Turbines[i];
                if (turbine.Efficiency == 0f)
                    continue;

                float stormWind = turbine.BaseWind * stormStrength;
                float stormFactor = 1f;
                if (turbine.CutOut > 0f && math.isfinite(turbine.CutOut))
                {
                    if (futureRead && math.isfinite(stormWind))
                    {
                        if (turbine.Storm.Stopped && stormWind < turbine.RestartWind)
                        {
                            long restart = turbine.RestartEstimate ?? FindRestartFrame(settings, turbine, previousFrame, windFrame);
                            turbine.RestartEstimate = restart;
                            if (restart <= readFrame)
                            {
                                turbine.Storm = TurbineSystem.AdvanceStorm(turbine.Storm, stormWind, turbine.CutOut, unchecked((uint)restart));
                                turbine.RestartEstimate = null;
                                if (turbine.Efficiency > 0f)
                                    result.LastRestartFrame = Math.Max(result.LastRestartFrame ?? restart, restart);
                                if (turbine.AwaitingFirstRestart)
                                {
                                    m_Restarts[turbine.Entity] = unchecked((uint)restart);
                                    turbine.AwaitingFirstRestart = false;
                                }
                            }
                        }
                        else
                            turbine.RestartEstimate = null;
                        if (!turbine.RestartEstimate.HasValue)
                        {
                            bool wasStopped = turbine.Storm.Stopped;
                            turbine.Storm = TurbineSystem.AdvanceStorm(turbine.Storm, stormWind, turbine.CutOut, unchecked((uint)readFrame));
                            if (!wasStopped && turbine.Storm.Stopped && turbine.Efficiency > 0f &&
                                stormWeather.ActiveFront is WeatherModel.Front front &&
                                turbine.BaseWind * stormWeather.BackgroundStrength < turbine.CutOut)
                                result.StormFront = front;
                        }
                        m_Turbines[i] = turbine;
                    }
                    stormFactor = !futureRead || math.isfinite(stormWind) ? turbine.Storm.Factor : float.NaN;
                    if (turbine.Storm.Stopped && stormFactor == 0f && turbine.Efficiency > 0f)
                    {
                        result.Stopped++;
                        if (detail)
                            turbine.Model.SampleStopped++;
                    }
                }
                float generation = stormFactor == 0f ? 0f : turbine.RatedPower *
                    TurbineSystem.WindFraction(turbine.BaseWind * strength, turbine.RatedWind) * stormFactor * turbine.Efficiency;
                if (math.isfinite(generation))
                    result.Wind += generation;
                else
                    result.UnknownWind = true;
                if (outputRange)
                    turbine.Model.SampleOutput += generation;
                if (turbine.RatedSolar > 0)
                    AddSolar(ref result, turbine.RatedSolar, turbine.Efficiency, sun, cloudFactor, stormFactor);
            }

            if (m_EffectiveSolarCapacity != 0)
                AddSolar(ref result, m_EffectiveSolarCapacity, sun, cloudFactor);
            return result;
        }

        private static void AddSolar(ref PowerSample sample, long rated, float efficiency, float sun,
            float cloudFactor, float stormFactor)
        {
            if (efficiency == 0f || stormFactor == 0f)
                return;

            AddSolar(ref sample, rated * (double)efficiency * stormFactor, sun, cloudFactor);
        }

        private static void AddSolar(ref PowerSample sample, double capacity, float sun, float cloudFactor)
        {
            if (sun == 0f)
                return;

            float cloudySun = sun * cloudFactor;
            if (!math.isfinite(capacity) || !math.isfinite(cloudySun))
            {
                sample.UnknownSolar = true;
                return;
            }
            sample.ClearSolar += capacity * math.saturate(sun);
            sample.Solar += capacity * math.saturate(cloudySun);
        }

        private static float SunFactor(float latitude, float currentDayOfYear, double clock, int daysPerYear, double offset)
        {
            if (!math.isfinite(latitude) || !math.isfinite(currentDayOfYear) || !math.isfinite(clock) || daysPerYear <= 0)
                return float.NaN;

            double dayOfYear = currentDayOfYear + offset * 365 / daysPerYear;
            var (centre, amplitude) = SunElevation(latitude, dayOfYear);
            double hourAngle = 2 * math.PI_DBL * (clock + offset - 0.5);
            float sine = (float)(centre + amplitude * math.cos(hourAngle));
            return sine > 0f ? sine * math.smoothstep(0f, 0.3f, sine) : 0f;
        }

        private static (double Centre, double Amplitude) SunElevation(float latitude, double dayOfYear)
        {
            double declination = math.radians(23.44) * math.sin(2 * math.PI_DBL * (dayOfYear - 80) / 365);
            return (math.sin(latitude) * math.sin(declination), math.cos(latitude) * math.cos(declination));
        }

        private (double Hours, int? Sunrise, int? Sunset) ReadDaylight()
        {
            if (m_FixedDaylight)
                return (m_CurrentSun > 0f ? 24 : 0, null, null);
            if (!math.isfinite(m_Latitude) || !math.isfinite(m_DayOfYear) || m_DaysPerYear <= 0)
                return (double.NaN, null, null);
            var (centre, amplitude) = SunElevation(m_Latitude, m_DayOfYear);
            amplitude = math.max(0, amplitude);
            if (centre + amplitude <= 0)
                return (0, null, null);
            if (centre - amplitude >= 0)
                return (24, null, null);

            double halfDay = math.acos(-centre / amplitude) / (2 * math.PI_DBL);
            return (48 * halfDay, (int)math.round((0.5 - halfDay) * 1440),
                (int)math.round((0.5 + halfDay) * 1440));
        }

        private void ScanAlerts(Settings settings, double horizon, bool open)
        {
            m_Alerts.Clear();
            Alert storm = null, lowWind = null, lowSolar = null;
            uint? lastFrontSlot = null;

            // Align samples to the simulation calendar so successive scans agree on the start of an event.
            double tick = Math.Floor(m_Day * AlertSamplesPerDay) + 1;
            double day = m_Day;
            // Visit chart times in both modes so opening the panel cannot change the short forecast.
            int chartIndex = 0;
            double chartDay = ChartDay(0);
            double scanEnd = open ? Math.Max(horizon, ChartDay(ChartSteps - 1)) : horizon;
            long previousFrame = FrameAt(m_Day);
            long previousReadFrame = m_TurbineSystem.WindReadFrame(m_TurbineSystem.WindFrameAtRead(FrameAt(m_Day)));
            m_LowWindStrength = m_HighWindStrength = m_WindStrength;
            for (int i = 0; i < MaxScanSamples; i++)
            {
                long frame = FrameAt(day);
                bool outputRange = open && day <= horizon;
                var sample = Sample(settings, day, frame, open, outputRange, previousFrame);
                previousFrame = frame;
                float strength = day == m_Day ? m_WindStrength : sample.Weather.Strength;
                if (outputRange)
                {
                    RecordOutputRange();
                    m_LowWindStrength = math.min(m_LowWindStrength, strength);
                    m_HighWindStrength = math.max(m_HighWindStrength, strength);
                }
                if (day == chartDay)
                {
                    if (open && chartIndex < ChartSteps)
                        m_ChartSamples[chartIndex] = sample;
                    chartIndex++;
                    chartDay = ChartDay(chartIndex);
                }
                double gridDay = tick / AlertSamplesPerDay;
                double next = math.min(day < horizon ? horizon : scanEnd, math.min(gridDay, chartDay));
                if (day <= horizon)
                {
                    if (sample.Weather.ActiveFront is WeatherModel.Front front && front.Slot != lastFrontSlot)
                    {
                        lastFrontSlot = front.Slot;
                        if (front.StartDay < horizon &&
                            !m_Alerts.Exists(alert => alert.Kind == AlertKind.Front && alert.FrontSlot == front.Slot))
                        {
                            var alert = AddAlert(AlertKind.Front, front.StartDay);
                            alert.End = front.StartDay + front.Duration;
                            alert.BeyondForecast = alert.End > horizon;
                            alert.FrontSlot = front.Slot;
                            alert.Front = front;
                        }
                    }

                    double alertEnd = math.min(next, horizon);
                    if (sample.Stopped > 0 && (storm != null || day < horizon))
                    {
                        if (storm == null)
                        {
                            long readFrame = m_TurbineSystem.WindReadFrame(m_TurbineSystem.WindFrameAtRead(frame));
                            double start = readFrame > previousReadFrame
                                ? math.max(m_Day, readFrame / (double)WindSystemExtension.FramesPerDay) : day;
                            storm = AddAlert(AlertKind.Storm, start);
                            storm.FrontSlot = sample.StormFront?.Slot;
                            storm.Front = sample.StormFront.GetValueOrDefault();
                            if (open)
                            {
                                foreach (var model in m_Models)
                                    model.PeakStopped = 0;
                            }
                        }
                        storm.End = alertEnd;
                        storm.PeakStopped = math.max(storm.PeakStopped, sample.Stopped);
                        if (open)
                        {
                            foreach (var model in m_Models)
                                model.PeakStopped = math.max(model.PeakStopped, model.SampleStopped);
                        }
                    }
                    else
                    {
                        if (storm != null && sample.LastRestartFrame is long restart)
                            storm.End = math.clamp(restart / (double)WindSystemExtension.FramesPerDay, storm.Start, day);
                        FinishStorm(storm, open);
                        storm = null;
                    }

                    bool windLow = !sample.UnknownWind && m_RatedWind > 0 && sample.Wind < m_RatedWind * 0.25;
                    bool solarLow = !sample.UnknownSolar && sample.ClearSolar > 0 && sample.Solar < sample.ClearSolar * 0.4;
                    if (sample.UnknownWind)
                        lowWind = null;
                    if (sample.UnknownSolar)
                        lowSolar = null;
                    UpdateWindow(ref lowWind, AlertKind.LowWind, windLow, day, alertEnd);
                    UpdateWindow(ref lowSolar, AlertKind.LowSolar, solarLow, day, alertEnd);
                    if (day == horizon)
                    {
                        if (storm != null)
                            storm.BeyondForecast = true;
                        if (lowWind != null)
                            lowWind.BeyondForecast = windLow;
                        if (lowSolar != null)
                            lowSolar.BeyondForecast = solarLow;
                        FinishStorm(storm, open);
                    }
                }

                if (day >= scanEnd || next <= day)
                    break;
                previousReadFrame = m_TurbineSystem.WindReadFrame(m_TurbineSystem.WindFrameAtRead(frame));
                if (next == gridDay)
                    tick++;
                day = next;
            }
            if (!open && m_PendingRestarts.Count > 0)
                ScanRemainingRestarts(settings, tick, chartIndex, previousFrame);
            m_Alerts.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Kind.CompareTo(b.Kind));
        }

        private void ScanRemainingRestarts(Settings settings, double tick, int chartIndex, long previousFrame)
        {
            for (int i = m_PendingRestarts.Count - 1; i >= 0; i--)
            {
                if (!m_Turbines[m_PendingRestarts[i]].AwaitingFirstRestart)
                {
                    m_PendingRestarts[i] = m_PendingRestarts[m_PendingRestarts.Count - 1];
                    m_PendingRestarts.RemoveAt(i);
                }
            }

            double horizon = ChartDay(ChartSteps - 1);
            for (int step = 0; step < MaxScanSamples && m_PendingRestarts.Count > 0; step++)
            {
                double gridDay = tick / AlertSamplesPerDay;
                double chartDay = ChartDay(chartIndex);
                double day = math.min(horizon, math.min(gridDay, chartDay));
                long frame = FrameAt(day);
                long windFrame = m_TurbineSystem.WindFrameAtRead(frame);
                long readFrame = m_TurbineSystem.WindReadFrame(windFrame);
                float strength = readFrame > FrameAt(m_Day) ? ReadWindStrength(settings, windFrame) : float.NaN;
                for (int i = m_PendingRestarts.Count - 1; i >= 0; i--)
                {
                    var turbine = m_Turbines[m_PendingRestarts[i]];
                    if (turbine.BaseWind * strength < turbine.RestartWind)
                    {
                        long restart = turbine.RestartEstimate ?? FindRestartFrame(settings, turbine, previousFrame, windFrame);
                        m_Restarts[turbine.Entity] = unchecked((uint)restart);
                        m_PendingRestarts[i] = m_PendingRestarts[m_PendingRestarts.Count - 1];
                        m_PendingRestarts.RemoveAt(m_PendingRestarts.Count - 1);
                    }
                }
                if (day >= horizon)
                    break;
                if (day == gridDay)
                    tick++;
                if (day == chartDay)
                    chartIndex++;
                previousFrame = frame;
            }
        }

        private void RecordOutputRange()
        {
            foreach (var model in m_Models)
            {
                model.Lowest = MinKnown(model.Lowest, model.SampleOutput);
                model.Highest = MaxKnown(model.Highest, model.SampleOutput);
            }
        }

        private static long FrameAt(double day) => (long)Math.Round(day * WindSystemExtension.FramesPerDay);

        private void UpdateWindow(ref Alert window, AlertKind kind, bool active, double day, double next)
        {
            // Short breaks do not split a calm or dull period into several alerts.
            if (window != null && FrameAt(day) - FrameAt(window.End) > MergeGapFrames)
                window = null;
            if (!active)
                return;
            if (window == null)
            {
                if (day == next)
                    return;
                window = AddAlert(kind, day);
            }
            window.End = next;
        }

        private Alert AddAlert(AlertKind kind, double start)
        {
            int index = m_Alerts.Count;
            if (index == m_AlertPool.Count)
                m_AlertPool.Add(new Alert());
            var alert = m_AlertPool[index];
            alert.Kind = kind;
            alert.Start = start;
            alert.BeyondForecast = false;
            alert.PeakStopped = 0;
            alert.FrontSlot = null;
            alert.Episode = null;
            alert.Models?.Clear();
            m_Alerts.Add(alert);
            return alert;
        }

        private void FinishStorm(Alert storm, bool open)
        {
            if (storm == null || !open || m_Models.Count <= 1)
                return;
            storm.Models ??= new List<(string, int)>();
            foreach (var model in m_Models)
            {
                if (model.PeakStopped > 0)
                    storm.Models.Add((model.Name, model.PeakStopped));
            }
            storm.Models.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        }

        private static string ClockText(int clockMinute)
        {
            int minute = (clockMinute % 1440 + 1440) % 1440;
            return $"{minute / 60:00}:{minute % 60:00}";
        }

        private void MatchStormEpisodes()
        {
            m_StormEpisodes.RemoveAll(episode => episode.End < m_Day - ChartStep);
            foreach (var episode in m_StormEpisodes)
                episode.Matched = false;

            // Match the closest pairs first, and let each previous episode match at most one current alert.
            while (true)
            {
                StormEpisode closestEpisode = null;
                Alert closestAlert = null;
                double closestDistance = double.PositiveInfinity;
                foreach (var alert in m_Alerts)
                {
                    if (alert.Kind != AlertKind.Storm || alert.Episode != null)
                        continue;
                    foreach (var episode in m_StormEpisodes)
                    {
                        if (episode.Matched)
                            continue;
                        double distance = episode.MatchDistance(alert);
                        if (distance < closestDistance)
                        {
                            closestEpisode = episode;
                            closestAlert = alert;
                            closestDistance = distance;
                        }
                    }
                }
                if (closestEpisode == null)
                    break;
                closestEpisode.Update(closestAlert);
            }

            foreach (var alert in m_Alerts)
            {
                if (alert.Kind != AlertKind.Storm || alert.Episode != null)
                    continue;
                var episode = new StormEpisode();
                episode.Update(alert);
                m_StormEpisodes.Add(episode);
            }
        }

        private void RefreshForecastNotices(Settings settings)
        {
            if (FeatureFailures.NoticeUnavailable)
                return;

            if (NoticeEnabled(NoticeKind.StormForecast, settings))
                MatchStormEpisodes();
            m_DeliveredForecasts.RemoveAll(notice => (notice.Episode?.End ?? notice.End) < m_Day - 1);
            m_PublishedFronts.RemoveAll(front => front.Start < m_Day - 1);
            m_ForecastNotices.Clear();
            foreach (var alert in m_Alerts)
            {
                double lead = alert.Start - m_Day;
                if (lead <= 0 || lead > NotificationLead)
                    continue;

                Notice notice;
                if (alert.Kind == AlertKind.Front && alert.Front.RealStartDay > m_Day &&
                    NoticeEnabled(NoticeKind.FrontForecast, settings))
                {
                    int revision = ArrivalRevision(alert.Front);
                    notice = new Notice
                    {
                        Kind = NoticeKind.FrontForecast,
                        Text = NoticeTitle(NoticeKind.FrontForecast) + "\n" + FrontForecastMessage(alert.Front, revision),
                        Start = Math.Min(alert.Start, alert.Front.RealStartDay),
                        End = alert.End,
                        FrontSlot = alert.FrontSlot,
                        FrontPrediction = (alert.Front.Slot, alert.Front.StartDay, revision)
                    };
                }
                else if (alert.Kind == AlertKind.Storm && NoticeEnabled(NoticeKind.StormForecast, settings))
                {
                    notice = new Notice
                    {
                        Kind = NoticeKind.StormForecast,
                        Text = NoticeTitle(NoticeKind.StormForecast) + "\n" +
                            $"Up to {alert.PeakStopped} of {m_Turbines.Count} turbines may stop at the same time " +
                            $"around {ClockText(ClockMinute(alert.Start))}.",
                        Start = alert.Start,
                        End = alert.End,
                        Episode = alert.Episode
                    };
                }
                else
                    continue;

                if (!m_ForecastNotices.Exists(notice.SameEvent))
                    m_ForecastNotices.Add(notice);
            }

            if (m_ActiveNotice?.IsForecast == true)
            {
                var updated = m_ForecastNotices.Find(m_ActiveNotice.SameEvent);
                if (updated == null)
                    ClearActiveNotice();
                else
                {
                    m_ActiveNotice = updated;
                    m_Notice.Update(updated.Text);
                    if (updated.FrontPrediction is { } prediction)
                        RememberFrontPrediction(prediction);
                }
            }

            for (int i = m_Notices.Count - 1; i >= 0; i--)
            {
                if (!m_Notices[i].IsForecast)
                    continue;
                var updated = m_ForecastNotices.Find(m_Notices[i].SameEvent);
                if (updated == null)
                    m_Notices.RemoveAt(i);
                else
                    m_Notices[i] = updated;
            }

            foreach (var notice in m_ForecastNotices)
            {
                if (!m_DeliveredForecasts.Exists(notice.SameEvent) && !m_Notices.Exists(notice.SameEvent))
                    QueueNotice(notice);
            }
        }

        private int ArrivalRevision(WeatherModel.Front front)
        {
            int index = m_PublishedFronts.FindIndex(prediction => prediction.Slot == front.Slot);
            if (index < 0)
                return 0;

            var previous = m_PublishedFronts[index];
            double change = front.StartDay - previous.Start;
            if (change == 0)
                return previous.Revision;
            return Math.Abs(change) >= 1.0 / AlertSamplesPerDay ? Math.Sign(change) : 0;
        }

        private void RememberFrontPrediction((uint Slot, double Start, int Revision) prediction)
        {
            int index = m_PublishedFronts.FindIndex(previous => previous.Slot == prediction.Slot);
            if (index < 0)
                m_PublishedFronts.Add(prediction);
            else
                m_PublishedFronts[index] = prediction;
        }

        private string FrontForecastMessage(WeatherModel.Front front, int revision)
        {
            string change = m_FrontClouds ? "A change in the wind and more clouds are" : "A change in the wind is";
            var window = m_Run.ArrivalWindow(front, m_Day - m_Clock);
            string time = window is { } range ? $"around {ClockText(range.From)}-{ClockText(range.To)}"
                : $"at {ClockText(ClockMinute(front.StartDay))}";
            return revision == 0 ? $"{change} expected {time}." :
                $"{change} expected {time}, {(revision < 0 ? "earlier" : "later")} than previously expected.";
        }

        private bool IsNearFront(Alert alert) => alert.Kind == AlertKind.Front &&
            math.min(alert.Start, alert.Front.RealStartDay) <= m_Day + ForecastRun.Interval;

        private void Publish(Settings settings, NativeArray<Wind> map, bool badge)
        {
            if (m_MapWindVersion != m_Weather.WindVersion)
            {
                m_MapWind = ReadMapWind(map);
                m_MapWindVersion = m_Weather.WindVersion;
            }
            var (speed, heading) = m_MapWind;
            m_ForecastJson.Clear();
            using var output = new StringWriter(m_ForecastJson, CultureInfo.InvariantCulture);
            using var json = new JsonTextWriter(output);
            json.WriteStartObject();
            json.WritePropertyName("badge");
            json.WriteValue(badge);
            json.WritePropertyName("empty");
            json.WriteValue(m_RatedWind == 0 && m_RatedSolar == 0);
            json.WritePropertyName("fixedDaylight");
            json.WriteValue(m_FixedDaylight);
            json.WritePropertyName("runMinute");
            json.WriteValue(m_Run.Minute);
            json.WritePropertyName("nextRunMinute");
            json.WriteValue(m_Run.NextMinute);
            json.WritePropertyName("uncertain");
            json.WriteValue(m_Run.Uncertain);
            json.WritePropertyName("now");
            json.WriteStartObject();
            json.WritePropertyName("minute");
            json.WriteValue(ClockMinute(m_Day));
            json.WritePropertyName("exactMinute");
            json.WriteValue(m_Clock * 1440);
            json.WritePropertyName("speed");
            json.WriteValue(Known(speed));
            json.WritePropertyName("heading");
            json.WriteValue(Known(heading));
            json.WritePropertyName("clouds");
            json.WriteValue(Known(m_Weather.SolarClouds.Effective));
            WriteMegawatts(json, "wind", m_UnknownNowWind ? null : m_NowWind);
            WriteMegawatts(json, "solar", m_UnknownNowSolar ? null : m_NowSolar);
            WriteMegawatts(json, "ratedWind", m_RatedWind);
            WriteMegawatts(json, "ratedSolar", m_RatedSolar);
            var (hours, sunrise, sunset) = ReadDaylight();
            var season = m_SeasonalClimate.Sample(m_ClimateDate);
            json.WritePropertyName("daylightHours");
            json.WriteValue(Known(hours));
            json.WritePropertyName("sunrise");
            json.WriteValue(sunrise);
            json.WritePropertyName("sunset");
            json.WriteValue(sunset);
            json.WritePropertyName("sunshineHours");
            json.WriteValue(Known(hours * (1 - season.z)));
            json.WriteEndObject();

            float baseSpeed = speed / m_WindStrength;
            var (prevailingStrength, prevailingDirection) = WeatherModel.PrevailingWind(settings, season);
            json.WritePropertyName("prevailing");
            json.WriteStartObject();
            json.WritePropertyName("speed");
            json.WriteValue(Known(baseSpeed * WeatherModel.ClampNonFrontStrength(prevailingStrength)));
            json.WritePropertyName("heading");
            json.WriteValue(Known(heading - m_Weather.DirectionChange + prevailingDirection));
            json.WriteEndObject();
            WriteTurbineHeights(json, settings, speed, baseSpeed);

            json.WritePropertyName("chart");
            json.WriteStartArray();
            for (int i = 0; i < ChartSteps; i++)
            {
                double to = ChartDay(i);
                double from = math.max(m_Day, to - ChartStep);
                var sample = m_ChartSamples[i];
                bool frontInInterval = false;
                bool stormInInterval = false;
                foreach (var alert in m_Alerts)
                {
                    if (alert.Start > math.min(to, m_Day + 1) || alert.End <= from)
                        continue;
                    frontInInterval |= alert.Kind == AlertKind.Front;
                    stormInInterval |= alert.Kind == AlertKind.Storm;
                }
                json.WriteStartObject();
                json.WritePropertyName("minute");
                json.WriteValue((m_FirstChartHour + i) * 60);
                WriteMegawatts(json, "wind", sample.UnknownWind ? null : sample.Wind);
                WriteMegawatts(json, "solar", sample.UnknownSolar ? null : sample.Solar);
                json.WritePropertyName("speed");
                json.WriteValue(Known(baseSpeed * sample.Weather.Strength));
                json.WritePropertyName("heading");
                json.WriteValue(Known(heading - m_Weather.DirectionChange + math.degrees(sample.Weather.Angle)));
                json.WritePropertyName("clouds");
                json.WriteValue(Known(sample.Clouds));
                json.WritePropertyName("frontInInterval");
                json.WriteValue(frontInInterval);
                json.WritePropertyName("stormInInterval");
                json.WriteValue(stormInInterval);
                json.WritePropertyName("stoppedTurbines");
                json.WriteValue(sample.Stopped);
                json.WritePropertyName("totalTurbines");
                json.WriteValue(m_Turbines.Count);
                json.WriteEndObject();
            }
            json.WriteEndArray();

            json.WritePropertyName("alerts");
            json.WriteStartArray();
            m_ChartFronts.Clear();
            int otherAlerts = MaxAlerts;
            foreach (var alert in m_Alerts)
            {
                if (IsNearFront(alert))
                    otherAlerts--;
            }
            foreach (var alert in m_Alerts)
            {
                if (alert.Start >= m_Day + 1)
                    break;
                if (!IsNearFront(alert) && otherAlerts-- <= 0)
                    continue;
                json.WriteStartObject();
                json.WritePropertyName("kind");
                json.WriteValue(alert.Kind.ToString());
                json.WritePropertyName("from");
                json.WriteValue(ClockMinute(math.max(m_Day, alert.Start)));
                json.WritePropertyName("to");
                json.WriteValue(ClockMinute(alert.End));
                json.WritePropertyName("ongoing");
                json.WriteValue(alert.Start <= m_Day);
                json.WritePropertyName("beyondForecast");
                json.WriteValue(alert.BeyondForecast);
                bool futureFront = alert.Kind == AlertKind.Front && alert.Start > m_Day;
                var window = futureFront ? m_Run.ArrivalWindow(alert.Front, m_Day - m_Clock) : null;
                int revision = futureFront ? ArrivalRevision(alert.Front) : 0;
                json.WritePropertyName("arrivalFrom");
                json.WriteValue(window?.From);
                json.WritePropertyName("arrivalTo");
                json.WriteValue(window?.To);
                json.WritePropertyName("arrivalRevision");
                json.WriteValue(revision);
                if (futureFront)
                    m_ChartFronts.Add((alert.Front.Slot, alert.Front.StartDay, revision));
                json.WritePropertyName("peakStopped");
                json.WriteValue(alert.PeakStopped);
                json.WritePropertyName("totalTurbines");
                json.WriteValue(m_Turbines.Count);
                json.WritePropertyName("models");
                json.WriteStartArray();
                if (alert.Models != null)
                {
                    foreach (var (name, count) in alert.Models)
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
                json.WriteEndObject();
            }
            json.WriteEndArray();

            m_Models.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            json.WritePropertyName("models");
            json.WriteStartArray();
            foreach (var model in m_Models)
            {
                json.WriteStartObject();
                json.WritePropertyName("id");
                json.WriteValue(model.Id);
                json.WritePropertyName("name");
                json.WriteValue(model.Name);
                json.WritePropertyName("count");
                json.WriteValue(model.Count);
                json.WritePropertyName("height");
                json.WriteValue(model.Height);
                WriteMegawatts(json, "now", model.Now);
                WriteMegawatts(json, "rated", model.Rated);
                WriteMegawatts(json, "low", model.Lowest);
                WriteMegawatts(json, "high", model.Highest);
                json.WritePropertyName("status");
                json.WriteValue(model.Status switch
                {
                    TurbineStatus.Running => "Running",
                    TurbineStatus.Throttled => "Throttled",
                    TurbineStatus.Stopped => "Stopped",
                    _ => "Mixed"
                });
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            string chart = m_ForecastJson.ToString();
            m_Forecast.Update(chart);
            foreach (var prediction in m_ChartFronts)
                RememberFrontPrediction(prediction);
            m_LastPublishedChart = chart;
        }

        private void WriteTurbineHeights(JsonTextWriter json, Settings settings, float speed, float baseSpeed)
        {
            m_TurbineHeights.Clear();
            using var prefabs = m_TurbineSystem.ReadTurbinePrefabs();
            foreach (var prefab in prefabs)
                m_TurbineHeights.Add((prefab, TurbineSystem.ReadHubHeight(EntityManager, prefab)));
            m_TurbineHeights.Sort((a, b) =>
            {
                float left = math.isfinite(a.Height) ? a.Height : float.PositiveInfinity;
                float right = math.isfinite(b.Height) ? b.Height : float.PositiveInfinity;
                return left != right ? left.CompareTo(right) : a.Prefab.Index.CompareTo(b.Prefab.Index);
            });

            bool stormProtection = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            json.WritePropertyName("turbineHeights");
            json.WriteStartArray();
            foreach (var (prefab, height) in m_TurbineHeights)
            {
                var model = GetModel(prefab);
                var wind = EntityManager.GetComponentData<WindPoweredData>(prefab);
                bool built = model.Count > 0;
                float currentSpeed = built ? (model.MeasuredSites > 0
                    ? WindSystemExtension.ToKilometresPerHour((float)(model.SiteWind / model.MeasuredSites)) : float.NaN) : speed;
                float siteBaseSpeed = built ? currentSpeed / m_WindStrength : baseSpeed;
                double fraction = built ? model.Now / model.Rated :
                    TurbineSystem.WindFraction(speed, WindSystemExtension.ToKilometresPerHour(wind.m_MaximumWind));
                if (!built && stormProtection && math.isfinite(fraction))
                    fraction *= TurbineSystem.StormThrottle(speed,
                        WindSystemExtension.ToKilometresPerHour(TurbineSystem.CutOutWind(wind, settings)));
                float multiplier = TurbineSystem.HubHeightMultiplier(height, settings.HubHeight);
                json.WriteStartObject();
                json.WritePropertyName("id");
                json.WriteValue(prefab.Index);
                json.WritePropertyName("name");
                json.WriteValue(model.Name);
                json.WritePropertyName("height");
                json.WriteValue(Known(height));
                json.WritePropertyName("now");
                json.WriteValue(Known(currentSpeed * multiplier));
                json.WritePropertyName("low");
                json.WriteValue(Known(siteBaseSpeed * m_LowWindStrength * multiplier));
                json.WritePropertyName("high");
                json.WriteValue(Known(siteBaseSpeed * m_HighWindStrength * multiplier));
                json.WritePropertyName("ratedShare");
                json.WriteValue(Known(fraction * 100f));
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }

        internal void WriteReport(TextWriter report)
        {
            report.WriteLine("Panel open={0}, last refresh frame={1}", m_PanelOpen.value, m_LastRefresh);
            report.WriteLine("Forecast run index={0}", m_LastRefresh.HasValue ? (long?)m_Run.Index : null);
            foreach (var alert in m_Alerts)
                report.WriteLine("{0} | start day={1:R}, end day={2:R}, beyond forecast={3}, peak stopped={4}",
                    alert.Kind, alert.Start, alert.End, alert.BeyondForecast, alert.PeakStopped);
            report.WriteLine("Current published JSON:");
            report.WriteLine(BugReport.SafeForecastJson(m_Forecast.value));
            if (m_LastPublishedChart != null && m_LastPublishedChart != m_Forecast.value)
            {
                report.WriteLine("Last full chart JSON:");
                report.WriteLine(BugReport.SafeForecastJson(m_LastPublishedChart));
            }
        }

        // Chart samples lie on whole clock hours, so the chart can slide past them without the values changing places.
        private double ChartDay(int index) => m_Day + ((m_FirstChartHour + index) / 24.0 - m_Clock);

        private int ClockMinute(double day) => ToClockMinute(m_Clock + day - m_Day);

        private static int ToClockMinute(double clock) => (int)Math.Floor(clock * 1440 + 1e-8);

        private static (float Speed, float Heading) ReadMapWind(NativeArray<Wind> map)
        {
            if (!map.IsCreated)
                return (float.NaN, float.NaN);

            double totalSpeed = 0;
            float2 direction = default;
            int measured = 0;
            foreach (var cell in map)
            {
                float speed = math.length(cell.m_Wind);
                if (!math.isfinite(speed))
                    continue;
                totalSpeed += speed;
                direction += cell.m_Wind;
                measured++;
            }
            if (measured == 0)
                return (float.NaN, float.NaN);

            // Compass headings start at +y (north) and increase toward +x (east).
            float heading = math.lengthsq(direction) > 0f
                ? math.degrees(math.atan2(direction.x, direction.y)) : float.NaN;
            return (WindSystemExtension.ToKilometresPerHour((float)(totalSpeed / measured)), heading);
        }

        private static float MinKnown(float current, float value) =>
            float.IsNaN(current) || float.IsNaN(value) ? float.NaN : math.min(current, value);

        private static float MaxKnown(float current, float value) =>
            float.IsNaN(current) || float.IsNaN(value) ? float.NaN : math.max(current, value);

        private static double? Known(double value) => math.isfinite(value) ? value : null;
        private static float? Known(float value) => math.isfinite(value) ? value : null;
        // The game stores power in units of 0.1 kW.
        internal const double UnitsPerMegawatt = 10000;

        private static void WriteMegawatts(JsonTextWriter json, string name, double? power)
        {
            json.WritePropertyName(name);
            json.WriteValue(power.HasValue ? Known(power.Value / UnitsPerMegawatt) : null);
        }
    }
}
