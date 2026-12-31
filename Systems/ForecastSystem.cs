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
using Game.City;
using Game.Common;
using Game.Prefabs;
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
    internal enum NoticeKind { Front, Storm, Snow, InitialSnow, FrontForecast, StormForecast, PowerShortage, BatteryRunningLow, Failure, CalmForecast }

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
        private const int MaxScanSamples = 2 * AlertSamplesPerDay + ChartSteps + 8;
        private const double BadgeLead = 12.0 / 24;
        private const double NotificationLead = 6.0 / 24;
        private const int MaxAlerts = 4;

        [Flags]
        private enum TurbineStatus { Running = 1, Throttled = 2, Stopped = 4, Unavailable = 8, SwitchedOff = 16, Disconnected = 32 }
        private enum AlertKind { Front, Storm }
        private enum FrontWind { Change, Stronger, Weaker }

        private sealed class Model
        {
            public string Name;
            public int Id;
            public float? Height;
            public int Count;
            public double Rated;
            public double Now;
            public long InstalledWind, InstalledSolar;
            public double SolarNow;
            public int SolarCount;
            public double SiteWind;
            public int MeasuredSites;
            public float LowestSiteWind;
            public float HighestSiteWind;
            public double SampleSiteWind;
            public int SampleMeasuredSites;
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
                InstalledWind = InstalledSolar = 0;
                SolarNow = 0;
                SolarCount = 0;
                SiteWind = 0;
                MeasuredSites = 0;
                LowestSiteWind = float.PositiveInfinity;
                HighestSiteWind = float.NegativeInfinity;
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
            public float Difference;
            public float Deficit;
            public float CutOut;
            public float RestartWind;
            public int RatedPower;
            public long RatedSolar;
            public float TrackedSolarShare;
            public float SnowCover, SnowHeightCorrection;
            public float Efficiency;
            public bool GridConnected, Disconnected;
            public TurbineSystem.StormState Storm;
            public bool AwaitingFirstRestart;
            public long? RestartEstimate;
        }

        private struct PowerSample
        {
            public WeatherModel.Sample Weather;
            public WindForecastStep WindStep;
            public float Clouds;
            public double Wind;
            public double Solar;
            public double WindLostToStorm;
            public double GridWind, GridWindWithoutStorm, GridSolar, GridUncloudedSolar;
            public float Sun, BatterySun;
            public bool UnknownGrid;
            public bool UnknownWind;
            public bool UnknownSolar;
            public bool StormLimited;
            public int Stopped;
            public string MainCause;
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
            public FrontWind WindChange;
            public StormEpisode Episode;
            public double? DisplayStormFront;
            public bool PeakReduced;
            public int StoppedNow;
            public int PeakStopped;
            public double? ShutdownStart, ShutdownEnd, ActiveUntil;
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
            public bool HasMergedBatteryWarning;
            public double Start;
            public double End;
            public uint? FrontSlot;
            public StormEpisode Episode;
            public (uint Slot, double Start, int Revision)? FrontPrediction;
            public bool IsForecast => ForecastPriority > 0;
            public int ForecastPriority => Kind switch
            {
                NoticeKind.StormForecast => 3,
                NoticeKind.CalmForecast => 2,
                NoticeKind.FrontForecast => 1,
                _ => 0
            };
            public bool IsWeatherChange => Kind == NoticeKind.Front || Kind == NoticeKind.FrontForecast;
            public bool IsSmartWarning => Kind == NoticeKind.PowerShortage || Kind == NoticeKind.BatteryRunningLow;
            public bool IsPriority => Kind == NoticeKind.Failure || Kind == NoticeKind.InitialSnow;

            public bool SameEvent(Notice other) => Kind == other.Kind && (Kind switch
            {
                NoticeKind.FrontForecast => FrontSlot == other.FrontSlot,
                NoticeKind.CalmForecast => NearbyWeatherStarts(Start, other.Start),
                _ => Episode == other.Episode
            });

            public bool CompetingForecast(Notice other) => IsForecast && other.IsForecast && Kind != other.Kind &&
                NearbyWeatherStarts(FrontPrediction?.Start ?? Start, other.FrontPrediction?.Start ?? other.Start);
        }

        private ValueBinding<string> m_Forecast;
        private ValueBinding<bool> m_PanelOpen;
        private ValueBinding<bool> m_DetailsOpen;
        private ToolSystem m_Tools;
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
        private EntityQuery m_TradeParameters;
        private EntityQuery m_EconomyParameters;
        private CitySystem m_City;
        private CityServiceBudgetSystem m_Budget;
        private RunningCostSystem m_Costs;
        private bool m_Loaded;
        private bool m_RefreshOnOpen;
        private uint? m_LastRefresh;

        private readonly Dictionary<Entity, Model> m_KnownModels = new Dictionary<Entity, Model>();
        private string m_ModelLocale;
        private readonly List<Model> m_Models = new List<Model>();
        private readonly List<(Entity Prefab, float Height)> m_TurbineHeights = new List<(Entity, float)>();
        private readonly List<Turbine> m_Turbines = new List<Turbine>();
        private readonly WindFarm m_PredictedFarm = new WindFarm();
        private float[] m_PredictedWakeActivity = Array.Empty<float>();
        private bool m_PredictShadow;
        private readonly List<(Entity Plant, Entity Prefab, double Output, double SolarOutput, long InstalledWind, long InstalledSolar)>
            m_MoneyPlants = new List<(Entity, Entity, double, double, long, long)>();
#if TESTCONTROL
        private readonly TestControl.UpkeepLog m_UpkeepLog = new TestControl.UpkeepLog();
#endif
        private readonly List<int> m_PendingRestarts = new List<int>();
        private readonly Dictionary<Entity, uint> m_Restarts = new Dictionary<Entity, uint>();
        private readonly Dictionary<long, WeatherModel.Sample> m_RefinedWeather = new Dictionary<long, WeatherModel.Sample>();
        private readonly PowerSample[] m_ChartSamples = new PowerSample[ChartSteps];
        private PowerSample m_ChartStart;
        private readonly List<Alert> m_Alerts = new List<Alert>();
        private readonly List<(uint Slot, bool Ongoing, long Run, double End, FrontWind Change)> m_FrontWind =
            new List<(uint, bool, long, double, FrontWind)>();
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

        private ForecastWeather m_ForecastWeather;
        private double m_Day;
        private double m_Clock;
        private ForecastRun m_Run;
        private double m_NextFrontStart;
        private int m_DaysPerYear;
        private float m_Latitude;
        private float m_DayOfYear;
        private float m_CloudPenalty;
        private float? m_ForeignCloudOverride;
        private (float?, float?, float?) m_ForeignWeather;
        private bool m_MixedOutputFailed;
        private bool m_ForecastSnowEnabled, m_ForecastPlantTrackingEnabled;
        private float m_WindStrength;
        private float m_LowWindStrength;
        private float m_HighWindStrength;
        private SolarLight m_CurrentSolarLight;
        private float m_CurrentSun => m_CurrentSolarLight.Fixed;
        private bool m_FixedDaylight;
        private long m_RatedWind;
        private long m_RatedSolar;
        private long m_OffWind, m_OffSolar;
        private double m_NowWind;
        private double m_NowSolar;
        private bool m_UnknownNowWind;
        private bool m_UnknownNowSolar;
        private (double Fixed, double Tracked) m_GridSolarCapacity, m_OffGridSolarCapacity;
        private readonly List<(double Capacity, float TrackingShare, float Cover, float Correction, bool GridConnected)>
            m_SnowSolarPlants = new List<(double, float, float, float, bool)>();
        private readonly SolarSnow.Outlook m_CitySnowOutlook = new SolarSnow.Outlook(2);
        private double m_PreviousSnowHour;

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
                ComponentType.Exclude<Game.Buildings.ServiceUpgrade>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
            m_ElectricityParameters = GetEntityQuery(ComponentType.ReadOnly<ElectricityParameterData>());
            m_TradeParameters = GetEntityQuery(ComponentType.ReadOnly<OutsideTradeParameterData>());
            m_EconomyParameters = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
            m_City = World.GetOrCreateSystemManaged<CitySystem>();
            m_Budget = World.GetOrCreateSystemManaged<CityServiceBudgetSystem>();
            m_Costs = World.GetOrCreateSystemManaged<RunningCostSystem>();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Tools.EventInfoviewChanged += CloseForInfoview;

            AddBinding(m_Forecast = new ValueBinding<string>(Group, "forecast", EmptyForecast));
            AddBinding(m_PanelOpen = new ValueBinding<bool>(Group, "panelOpen", false));
            AddBinding(new TriggerBinding(Group, "togglePanel", TogglePanel));
            AddBinding(m_DetailsOpen = new ValueBinding<bool>(Group, "forecastDetailsOpen",
                Mod.Options?.ForecastDetailsOpen ?? false));
            AddBinding(new TriggerBinding(Group, "toggleForecastDetails", ToggleDetails));
            BindAddOns();
            BindForecastMoney();
            BindPowerForecast();
#if TESTCONTROL
            BindTestDiary();
#endif
            // The game's upkeep row ignores usage scaling for money, although the city budget applies it.
            var selection = World.GetOrCreateSystemManaged<Game.UI.InGame.SelectedInfoUISystem>();
            AddUpdateBinding(new GetterValueBinding<double>(Group, "upkeepSaving", () => ReadSelectedUpkeep(selection.selectedEntity)));
            AddBinding(m_Notice = new ValueBinding<string>(Group, "notice", string.Empty));
            AddBinding(new TriggerBinding(Group, "dismissNotice", () => m_NoticeEnd = 0));
            BindWindShadowNotice();
            var map = World.GetOrCreateSystemManaged<WindMapSystem>();
            AddBinding(map.PlacementVisible);
            AddBinding(map.Failed);
            AddBinding(map.Height);
            AddBinding(map.RotorHeight);
            AddBinding(new TriggerBinding(Group, "closeWindMapPlacement", map.ClosePlacement));
            AddBinding(new TriggerBinding<int>(Group, "selectWindMapHeight", map.SelectHeight));
        }

        protected override void OnDestroy()
        {
#if TESTCONTROL
            UnbindTestDiary();
#endif
            m_Tools.EventInfoviewChanged -= CloseForInfoview;
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            CloseWindShadowNotice();
            m_WindShadowNoticePending = m_WindShadowNoticeFailed = false;
            m_Loaded = false;
#if TESTCONTROL
            ResetDiaryGrid();
            ResetDiaryBuildings();
            ResetDiaryEconomy();
#endif
            m_SolarOutlookFrame = null;
            m_PlacementReady = m_PlacementRequested = false;
            m_NextUpkeepRefresh = 0;
            m_LastRefresh = null;
            m_MapWindVersion = null;
            m_RefreshOnOpen = false;
            m_KnownModels.Clear();
            m_Models.Clear();
            m_TurbineHeights.Clear();
            m_PredictedFarm.Clear();
            m_Turbines.Clear();
            m_MoneyPlants.Clear();
            m_PendingRestarts.Clear();
            m_Restarts.Clear();
            m_RefinedWeather.Clear();
            m_Alerts.Clear();
            m_AlertPool.Clear();
            m_FrontWind.Clear();
            m_StormEpisodes.Clear();
            m_PublishedFronts.Clear();
            m_DeliveredForecasts.Clear();
            m_ForecastNotices.Clear();
            m_PanelOpen.Update(false);
            m_Forecast.Update(EmptyForecast);
            ClearAddOns();
            m_ElectricityFee.Update(-1);
            m_LastPublishedChart = null;
            m_ShortageNotice = m_BatteryNotice = default;
            ResetPowerForecast();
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
#if TESTCONTROL
                StartDiaryCity();
                m_UpkeepLog.Schedule(Mod.Options.RunningCosts);
                m_TurbineSystem.ScheduleWindSummary(Mod.Options, loaded: true);
                try
                {
                    m_TurbineSystem.LogRotorGeometry(Mod.Options);
                }
                catch (Exception e)
                {
                    Mod.Log.Error($"Wind rotor geometry check failed. {e}");
                }
#endif
                QueueWindShadowNotice(purpose);
            }
        }

        internal void ResetWeatherHistory(bool rollback)
        {
            m_LastRefresh = null;
            m_SolarOutlookFrame = null;
            m_PlacementReady = false;
            m_DeliveredForecasts.RemoveAll(notice => rollback || notice.FrontSlot.HasValue || notice.Episode?.FrontSlot != null);
            m_StormEpisodes.RemoveAll(episode => rollback || episode.FrontSlot.HasValue);
            m_PublishedFronts.Clear();
            m_Alerts.Clear();
            m_FrontWind.Clear();
            m_Restarts.Clear();
            m_LastPublishedChart = null;
            if (rollback)
            {
                m_ShortageNotice = m_BatteryNotice = default;
                ResetPowerForecast();
                m_RefinedWeather.Clear();
                m_MapWindVersion = null;
                Array.Clear(m_ChartSamples, 0, m_ChartSamples.Length);
            }
            m_Notices.RemoveAll(notice => rollback ? !notice.IsPriority : notice.IsForecast);
            try
            {
                if (m_ActiveNotice != null && (rollback ? !m_ActiveNotice.IsPriority : m_ActiveNotice.IsForecast))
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
            NoticeKind.Front => "Weather change",
            NoticeKind.Storm => "Storm shutdown",
            NoticeKind.Snow or NoticeKind.InitialSnow => "Snowfall",
            NoticeKind.FrontForecast => "Weather change likely",
            NoticeKind.CalmForecast => "Calm wind likely",
            NoticeKind.StormForecast => "Storm likely",
            NoticeKind.PowerShortage => "Power warning",
            NoticeKind.BatteryRunningLow => "Battery warning",
            NoticeKind.Failure => "Dynamic Wind & Solar",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        private static bool NoticeEnabled(NoticeKind kind, Settings settings) => kind switch
        {
            NoticeKind.Front => settings.WeatherFronts && settings.ShowNotifications,
            NoticeKind.Storm => settings.StormControl && settings.ShowNotifications,
            NoticeKind.Snow or NoticeKind.InitialSnow => settings.SnowOnSolarPanels && settings.ShowNotifications,
            NoticeKind.FrontForecast or NoticeKind.CalmForecast => settings.WeatherFronts && settings.ForecastNotifications,
            NoticeKind.StormForecast => settings.StormControl && settings.ForecastNotifications,
            NoticeKind.PowerShortage or NoticeKind.BatteryRunningLow => settings.SmartWarnings && settings.ShowNotifications,
            NoticeKind.Failure => true,
            _ => KeepUnmappedNotice(kind)
        };

        private static bool KeepUnmappedNotice(NoticeKind kind)
        {
            Mod.Log.Warn($"No settings rule for notice kind {kind}.");
            return true;
        }

        internal void ApplySettings(Settings settings)
        {
            m_DetailsOpen.Update(settings.ForecastDetailsOpen);
            ApplySmartWarningSetting(settings);
            PlacementSettingsVersion++;
            m_SolarOutlookFrame = null;
            m_NextUpkeepRefresh = 0;
#if TESTCONTROL
            if (m_Loaded)
            {
                m_UpkeepLog.ModeChanged(settings.RunningCosts);
                m_TurbineSystem.ScheduleWindSummary(settings);
            }
#endif
            m_LastRefresh = null;
            m_PlacementReady = false;
            m_Restarts.Clear();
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

        internal void ShowNotice(NoticeKind kind, string message, string title)
        {
            if (!m_Loaded || FeatureFailures.NoticeUnavailable)
                return;

            try
            {
                var notice = new Notice { Kind = kind, Text = title + "\n" + message };
                if (kind == NoticeKind.Storm && (m_ActiveNotice?.IsWeatherChange == true ||
                    m_ActiveNotice?.Kind == NoticeKind.StormForecast))
                {
                    m_Notices.RemoveAll(item => item.Kind == NoticeKind.Front || item.Kind == kind);
                    m_ActiveNotice = notice;
                    m_NoticeEnd = UnityEngine.Time.realtimeSinceStartupAsDouble + NoticeSeconds;
                    PublishNotice(notice);
                }
                else if (notice.IsPriority)
                {
                    int index = m_Notices.FindLastIndex(item => kind == NoticeKind.Failure ? item.Kind == NoticeKind.Failure : item.IsPriority);
                    m_Notices.Insert(index + 1, notice);
                }
                else if (m_ActiveNotice?.Kind == kind && UnityEngine.Time.realtimeSinceStartupAsDouble < m_NoticeEnd)
                {
                    m_ActiveNotice = notice;
                    PublishNotice(notice);
                }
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
            int warnings = m_Notices.FindLastIndex(item => item.IsPriority) + 1;
            if (m_Notices.Count - warnings > 3)
                m_Notices.RemoveAt(warnings);
        }

        private void ClearActiveNotice()
        {
            m_ActiveNotice = null;
            m_NoticeEnd = 0;
            m_Notice.Update(string.Empty);
        }

        private void PublishNotice(Notice notice)
        {
            string text = notice.Text;
            if (notice.IsWeatherChange)
            {
                if (m_MapWindVersion != m_Weather.WindVersion)
                    CurrentMapWind(WindSystemExtension.ReadWindMap(m_Wind));
                if (math.isfinite(m_MapWind.Speed))
                    text += $" Average wind on the map is {m_MapWind.Speed:F0} km/h now.";
            }
            if (text != m_Notice.value)
                m_Notice.Update(text);
        }

        private void UpdateNotice()
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            double day = m_Simulation.frameIndex / (double)WindSystemExtension.FramesPerDay;
            if (m_ActiveNotice != null && now < m_NoticeEnd && (!m_ActiveNotice.IsForecast || m_ActiveNotice.Start > day))
            {
                if (m_ActiveNotice.IsWeatherChange)
                    PublishNotice(m_ActiveNotice);
                return;
            }
            while (m_Notices.Count > 0)
            {
                var notice = m_Notices[0];
                m_Notices.RemoveAt(0);
                if (notice.IsForecast && (notice.Start <= day || ForecastAlreadyDelivered(notice)))
                    continue;
                m_ActiveNotice = notice;
                PublishNotice(notice);
                m_NoticeEnd = now + NoticeSeconds;
                if (notice.Kind == NoticeKind.PowerShortage)
                    m_ShortageNotice.Shown = true;
                else if (notice.Kind == NoticeKind.BatteryRunningLow)
                    m_BatteryNotice.Shown = true;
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
                if (open)
                    m_NextPowerAssetCheck = 0;
                m_PanelOpen.Update(open);
            }
            catch (Exception e)
            {
                DisableForecast(e);
            }
        }

        private void ToggleDetails()
        {
            var settings = Mod.Options;
            if (!m_Loaded || !m_PanelOpen.value || settings == null)
                return;
            settings.ForecastDetailsOpen = !settings.ForecastDetailsOpen;
            m_DetailsOpen.Update(settings.ForecastDetailsOpen);
            settings.ApplyAndSave();
        }

        private void CloseForInfoview(InfoviewPrefab view, InfoviewPrefab previous)
        {
            if (view == null || view == previous || view.name == WindMapSystem.InfoviewId || !m_PanelOpen.value)
                return;
            m_RefreshOnOpen = false;
            m_PanelOpen.Update(false);
        }

#if TESTCONTROL
        protected override void OnUpdate()
        {
            using (TestDiary.MeasureUpdate(TestDiary.DiarySystem.Forecast))
                UpdateFrame();
            FlushTestDiary();
        }

        private void UpdateFrame()
#else
        protected override void OnUpdate()
#endif
        {
            if (m_UpdateSystem.currentPhase != SystemUpdatePhase.UIUpdate)
                return;
            if (m_Costs.SaveInProgress)
                return;
            Mod.ApplyPendingSettings();
            m_TurbineSystem.RestoreOutputFactorsAfterSave();
            var settings = Mod.Options;
            if (!m_Loaded || settings == null || Game.SceneFlow.GameManager.instance.isGameLoading)
            {
                base.OnUpdate();
                return;
            }

            m_Weather.CheckTimeline(m_Simulation.frameIndex);
            bool turbinesRefreshed = m_TurbineSystem.UpdateWhilePaused(settings);
            bool turbinesReady = m_TurbineSystem.WindReady;
            if (turbinesReady && m_Costs.RefreshAfterLoadOrSave())
            {
                m_NextUpkeepRefresh = 0;
                m_LastRefresh = null;
            }
            if (turbinesRefreshed || !turbinesReady)
            {
                m_LastRefresh = null;
                m_PlacementReady = false;
            }
            base.OnUpdate();

#if TESTCONTROL
            if (turbinesReady)
                m_UpkeepLog.Poll(ReadBudgetCheck);
#endif
            UpdateWindShadowNotice(settings);
#if TESTCONTROL
            if (turbinesReady)
            {
                m_TurbineSystem.PollWindSummary();
                m_TurbineSystem.PollStormBatteryLog();
            }
#endif
            if (turbinesReady && !FeatureFailures.Disabled(Feature.Forecast))
            {
                try
                {
                    UpdateForecast(settings);
                    if (m_PanelOpen.value)
                        UpdateForecastPrices();
                }
                catch (Exception e)
                {
                    DisableForecast(e);
                }
            }
            if (Settings.AddOnsAvailable)
                UpdateAddOns(settings);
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
#if TESTCONTROL
            UpdateTestDiary(settings);
#endif
        }

        private void DisableForecast(Exception exception, bool noticeFailed = false)
        {
            m_PlacementReady = false;
            bool first = !FeatureFailures.Disabled(Feature.Forecast);
            var cleanup = new Cleanup();
            cleanup.Record("forecast", exception, error => FeatureFailures.Record(Feature.Forecast, error, noticeFailed));
            m_Alerts.Clear();
            m_Restarts.Clear();
            cleanup.Run("power warnings", ResetPowerForecast, error => FeatureFailures.Record(Feature.Forecast, error));
            m_Notices.RemoveAll(notice => notice.IsForecast);
            cleanup.Run("forecast data", () => m_Forecast.Update(EmptyForecast), error => FeatureFailures.Record(Feature.Forecast, error));
            cleanup.Run("forecast panel", () => m_PanelOpen.Update(false), error => FeatureFailures.Record(Feature.Forecast, error));
            if (noticeFailed || m_ActiveNotice?.IsForecast == true || m_ActiveNotice?.IsSmartWarning == true)
            {
                if (noticeFailed)
                    m_Notices.Clear();
                cleanup.Run("forecast notice", ClearActiveNotice, error => FeatureFailures.Record(Feature.Forecast, error, noticeFailed: true));
            }
            cleanup.Report("Disabling forecast");
            if (first && !FeatureFailures.NoticeUnavailable)
            {
                FeatureFailures.Notify(Feature.Forecast);
            }
        }

        private void UpdateForecast(Settings settings)
        {
            // The HUD remains visible when closed, so its badge still needs the short forecast.
            bool open = m_PanelOpen.value;
            bool placement = settings.ShowWindShadowWhenPlacing && m_PlacementRequested;
            m_PlacementRequested = false;
#if !TESTCONTROL
            if (!open && !placement && m_Forecast.observerCount == 0 && !settings.ForecastNotifications && !m_TurbineSystem.HasStormLimits)
                return;
#endif

            uint frame = m_Simulation.frameIndex;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            bool fixedDaylight = HasFixedDaylight;
            float? foreignCloudOverride = m_Weather.ForeignCloudOverride;
            var foreignWeather = m_Weather.ForeignWeather;
            bool mixedOutputFailed = m_TurbineSystem.MixedOutputFailed;
            bool snowEnabled = m_TurbineSystem.PanelSnowEnabled(settings, turbine: false);
            bool plantTrackingEnabled = m_TurbineSystem.PlantTrackingEnabled(settings);
            string locale = open ? Game.SceneFlow.GameManager.instance.localizationManager.activeLocaleId : m_ModelLocale;
            bool localeChanged = locale != m_ModelLocale;
            double clock = m_Time.normalizedTime;
            if (!math.isfinite(clock))
            {
                m_LastRefresh = null;
                m_PlacementReady = false;
                m_Alerts.Clear();
                ResetPowerForecast();
                m_Restarts.Clear();
                RefreshForecastNotices(settings);
                PublishEmpty(false, fixedDaylight);
                return;
            }
            clock = math.frac(clock);
            double day = frame / (double)WindSystemExtension.FramesPerDay;
            long runIndex = ForecastRun.IndexAt(day, clock);
            bool powerAssetsChanged = PowerAssetsChanged(now, frame);
            bool forceRefresh = m_RefreshOnOpen || powerAssetsChanged || fixedDaylight != m_FixedDaylight;
            if (!forceRefresh && (!placement || m_PlacementReady) && !localeChanged &&
                runIndex == m_Run.Index && day < m_NextFrontStart &&
                (!open || now < m_NextOpenRefresh || foreignWeather.Equals(m_ForeignWeather)) &&
                Nullable.Equals(foreignCloudOverride, m_ForeignCloudOverride) && mixedOutputFailed == m_MixedOutputFailed &&
                snowEnabled == m_ForecastSnowEnabled && plantTrackingEnabled == m_ForecastPlantTrackingEnabled &&
                m_LastRefresh.HasValue &&
                (open ? frame == m_LastRefresh.Value || now < m_NextOpenRefresh : frame - m_LastRefresh.Value < ClosedRefreshFrames))
            {
                double? calmStart = m_Calm.Start;
                RefreshPowerForecast(settings, open, frame, day, clock, force: false);
                if (calmStart != m_Calm.Start)
                    RefreshForecastNotices(settings);
                return;
            }

            m_WindStrength = m_Weather.Strength;
            if (!math.isfinite(m_WindStrength) || m_WindStrength <= 0f)
            {
                m_Restarts.Clear();
                m_Alerts.Clear();
                ClearSmartWarnings();
                RefreshForecastNotices(settings);
                return;
            }

            m_LastRefresh = frame;
            m_Clock = clock;
            m_Day = day;
            m_Run = new ForecastRun(runIndex, day, clock, m_Weather.FrontSeed, settings.ForecastUncertainty);
            m_FixedDaylight = fixedDaylight;
            m_ForeignCloudOverride = foreignCloudOverride;
            m_ForeignWeather = foreignWeather;
            m_MixedOutputFailed = mixedOutputFailed;
            m_ForecastSnowEnabled = snowEnabled;
            m_ForecastPlantTrackingEnabled = plantTrackingEnabled;
            if (localeChanged)
            {
                m_ModelLocale = locale;
                m_KnownModels.Clear();
            }
            long start = Stopwatch.GetTimestamp();
            Refresh(settings, open, settings.ShowWindShadowWhenPlacing && (open || placement),
                forceRefresh || m_PowerRun != runIndex);
            m_RefreshOnOpen = false;

            // The open panel follows the city every second. In very large cities it slows down to keep its cost negligible.
            double seconds = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
            m_NextOpenRefresh = now + math.clamp(seconds / MaxRefreshLoad, OpenRefreshSeconds, 5);
        }

        private void Refresh(Settings settings, bool open, bool placement, bool refreshPower)
        {
            m_PlacementReady = false;
            m_PlacementSampleCount = 0;
            m_DaysPerYear = m_Time.daysPerYear;
            m_ForecastWeather = new ForecastWeather(this, settings, m_ForeignCloudOverride);
            m_Latitude = math.radians(m_Planet.latitude);
            m_DayOfYear = m_Planet.dayOfYear;
            m_CurrentSolarLight = m_Weather.CurrentSolarLight(settings.SunTracking);
            m_CloudPenalty = ReadForecastCloudPenalty(settings);
            var map = WindSystemExtension.ReadWindMap(m_Wind);
            PreparePowerSamples(settings, open);
            ReadPlants(settings, map, open);
            RefreshSnowOutlook(m_CitySnowOutlook, m_ForecastSnowEnabled && m_RatedSolar > 0, settings,
                m_ForecastWeather, m_Run, m_Day, m_Clock, m_Latitude, m_DayOfYear, m_DaysPerYear,
                m_FixedDaylight, m_CurrentSolarLight, m_CloudPenalty, math.max(1, m_PowerSampleEnd - m_Day));
            m_PreviousSnowHour = 0;

            m_Restarts.Clear();
            m_RefinedWeather.Clear();
            m_FirstChartHour = FirstForecastHour(m_Clock);
            double horizon = m_Day + (open || settings.SmartWarnings ? 1 : BadgeLead);
            ScanAlerts(settings, horizon, open, placement);
            m_FrontWind.RemoveAll(front => front.End < m_Day - 1);
            RefreshPowerForecast(settings, open, m_LastRefresh.Value, m_Day, m_Clock, refreshPower);
            bool badge = false;
            m_NextFrontStart = double.PositiveInfinity;
            for (int i = 0; i < m_Alerts.Count; i++)
            {
                var alert = m_Alerts[i];
                double lead = alert.Start - m_Day;
                if (alert.Kind == AlertKind.Front && alert.Front.RealStartDay > m_Day)
                    m_NextFrontStart = math.min(m_NextFrontStart, alert.Front.RealStartDay);
                badge |= m_HasWeatherPowerAssets && lead > 0 && lead <= BadgeLead;
            }
            RefreshForecastNotices(settings);

            if (FeatureFailures.Disabled(Feature.Forecast))
                return;
            if (open)
                Publish(settings, map, badge);
            else
                PublishEmpty(badge, m_FixedDaylight, settings.SmartWarnings);
            m_PlacementReady = placement && m_PlacementSampleCount > 0;
            if (m_PlacementReady)
                m_PlacementVersion++;
        }

        private void PublishEmpty(bool badge, bool fixedDaylight, bool smartWarnings = false)
        {
            if (!badge && !fixedDaylight && m_Alerts.Count == 0)
            {
                m_Forecast.Update(EmptyForecast);
                return;
            }

            m_ForecastJson.Clear();
            using var output = new StringWriter(m_ForecastJson, CultureInfo.InvariantCulture);
            using var json = new JsonTextWriter(output);
            json.WriteStartObject();
            json.WritePropertyName("badge");
            json.WriteValue(badge);
            json.WritePropertyName("empty");
            json.WriteValue(true);
            json.WritePropertyName("fixedDaylight");
            json.WriteValue(fixedDaylight);
            json.WritePropertyName("exactMinute");
            json.WriteValue(m_Clock * 1440);
            WriteAlerts(json, smartWarnings, open: false);
            json.WriteEndObject();
            m_Forecast.Update(m_ForecastJson.ToString());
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
            m_MoneyPlants.Clear();
            m_PendingRestarts.Clear();
            m_GridSolarCapacity = m_OffGridSolarCapacity = default;
            m_SnowSolarPlants.Clear();
            foreach (var model in m_Models)
                model.Reset();
            m_Models.Clear();
            m_RatedWind = m_RatedSolar = 0;
            m_OffWind = m_OffSolar = 0;
            m_NowWind = m_NowSolar = 0;
            m_LiveWind = m_LiveSolar = default;
            m_LiveTurbines = m_LiveStopped = 0;
            m_UnknownNowWind = m_UnknownNowSolar = false;
            m_Producers.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            bool local = m_TurbineSystem.LocalWindEnabled(settings);
            m_PredictShadow = local && settings.WindShadow;
            var terrain = m_PredictShadow ? m_TurbineSystem.ReadWakeTerrain() : default;
            if (open || m_PredictShadow)
                EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            m_PredictedFarm.Begin();
            EntityManager.CompleteDependencyBeforeRO<Transform>();

            bool stormProtection = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            float cutOutMultiplier = stormProtection ? TurbineSystem.CutOutMultiplier(settings) : 0f;
            float solarFraction = open ? m_Weather.ApplySolarCover(m_CurrentSun) : 0f;
            float transmission = open ? RelativeFactor(solarFraction, m_CurrentSun) : 1f;
            var (normalStrength, _) = WeatherModel.PrevailingWind(settings, m_ForecastWeather.SeasonalSample());
            normalStrength = WeatherModel.ClampNonFrontStrength(normalStrength);
            using var producers = m_Producers.ToEntityArray(Allocator.Temp);
            foreach (var entity in producers)
            {
                bool known = m_PreviousPowerAssetStates.TryGetValue(entity, out var state);
                bool inactive = known ? state.Inactive : PowerBuildingInactive(entity);
                if ((inactive && !open) || (known && state.Pending))
                    continue;
                bool disconnected = !inactive && (known ? !state.ProducerConnected :
                    m_TurbineSystem.ReadDisconnectionStatus(entity) != null);
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out WindPoweredData windData);
                UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out SolarPoweredData solarData);
                int ratedWind = math.max(0, windData.m_Production);
                int ratedSolar = math.max(0, solarData.m_Production);
                bool showTurbine = open && ratedWind > 0;
                var upgrades = showTurbine || (ratedSolar > 0 && settings.SunTracking)
                    ? m_TurbineSystem.ReadSolarUpgrades(entity, prefab, includeWind: showTurbine) : default;
                long installedWind = ratedWind + upgrades.InactiveWindRating;
                long installedSolar = showTurbine ? upgrades.InstalledSolar : 0;
                Model model = null;
                if (showTurbine)
                {
                    model = ReadModel(prefab);
                    model.Count++;
                    model.Rated += ratedWind;
                    model.InstalledWind += installedWind;
                    model.InstalledSolar += installedSolar;
                    if (installedSolar > 0)
                        model.SolarCount++;
                }
                if (inactive)
                {
                    if (ratedWind > 0 || ratedSolar > 0)
                    {
                        m_OffWind += ratedWind;
                        m_OffSolar += ratedSolar;
                        if (model != null)
                        {
                            m_LiveTurbines++;
                            model.Status |= TurbineStatus.SwitchedOff;
                            if (EntityManager.HasComponent<Transform>(entity))
                            {
                                var site = EntityManager.GetComponentData<Transform>(entity).m_Position;
                                float wind = math.length(WindSystemExtension.MeasureWindVector(site, map));
                                if (math.isfinite(wind))
                                {
                                    model.SiteWind += wind;
                                    model.MeasuredSites++;
                                }
                            }
                        }
                        m_MoneyPlants.Add((entity, prefab, 0, 0, installedWind, installedSolar));
                    }
                    continue;
                }
                if (ratedWind == 0 && ratedSolar == 0)
                {
                    if (m_ReadPower && !disconnected)
                        m_OtherProducers.Add(entity);
                    continue;
                }
                ElectricityFlowEdge producerEdge = default;
                bool gridConnected = m_ReadPower && !disconnected;
                if (gridConnected && open)
                    TryReadProducerEdge(entity, out producerEdge);

                var storm = stormProtection && ratedWind > 0
                    ? m_TurbineSystem.GetStormState(entity) : TurbineSystem.StormState.Running;
                float efficiency = ReadEfficiency(EntityManager, entity, false, m_TurbineSystem);
                bool snow = ratedSolar > 0 && m_TurbineSystem.PanelSnowEnabled(settings, ratedWind > 0);
                float3 position = (ratedWind > 0 || snow) && EntityManager.HasComponent<Transform>(entity)
                    ? EntityManager.GetComponentData<Transform>(entity).m_Position : new float3(float.NaN);
                float snowCover = snow ? m_TurbineSystem.ReadPanelSnow(entity, ratedWind > 0) : 0f;
                float snowHeight = snow ? m_Weather.SnowHeightCorrection(position.y) : 0f;
                int tracked = m_ForecastPlantTrackingEnabled ? math.min(upgrades.PlantRating, ratedSolar) : 0;
                float2 siteWind = ratedWind > 0 ? WindSystemExtension.MeasureWindVector(position, map) : new float2(float.NaN);
                float measuredWind = math.length(siteWind);
                var localWind = m_TurbineSystem.GetLocalWind(entity, measuredWind);
                if (open)
                {
                    var producer = EntityManager.GetComponentData<ElectricityProducer>(entity);
                    var (wind, solar, _, chargeable) = m_TurbineSystem.ReadCurrentOutput(entity, producer, ratedWind, ratedSolar,
                        localWind.Fraction(windData.m_MaximumWind), efficiency, storm, m_CurrentSun, solarFraction, disconnected);
                    if (!disconnected)
                        ReadLiveOutput(entity, windData, ratedWind, ratedSolar, localWind, storm, efficiency,
                            tracked, snowCover, transmission);
                    double supplied = gridConnected ? math.clamp((double)producerEdge.m_Flow, 0, chargeable) : 0;
                    // Split the power that reached the grid using the plant's live production mix.
                    double suppliedSolar = supplied > 0 && ratedWind > 0 && ratedSolar > 0
                        ? supplied * (solar / (wind + solar)) : 0;
                    m_MoneyPlants.Add((entity, prefab, supplied, suppliedSolar, installedWind, installedSolar));
                    if (model != null)
                    {
                        model.Now += wind;
                        model.SolarNow += solar;
                    }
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
                    if (!disconnected)
                    {
                        m_LiveTurbines++;
                        if (open && storm.Stopped)
                            m_LiveStopped++;
                    }
                    if (model != null)
                    {
                        if (math.isfinite(measuredWind))
                        {
                            model.SiteWind += localWind.StormWind;
                            model.MeasuredSites++;
                        }
                        model.Status |= disconnected ? TurbineStatus.Disconnected :
                            storm.Stopped ? TurbineStatus.Stopped : efficiency == 0f ? TurbineStatus.Unavailable :
                            storm.Factor < 1f ? TurbineStatus.Throttled : TurbineStatus.Running;
                    }
                    float baseWind = math.isfinite(measuredWind) && measuredWind >= 0f
                        ? measuredWind / m_WindStrength : float.NaN;
                    if (gridConnected)
                    {
                        float normal = baseWind * normalStrength * (1f - localWind.Deficit);
                        double output = ratedWind * (double)efficiency *
                            TurbineWind.FractionAt(normal, windData.m_MaximumWind, 0f, localWind.Difference);
                        if (math.isfinite(output))
                            m_NormalWind += math.max(0, output);
                    }
                    bool baseTurbine = EntityManager.HasComponent<WindPoweredData>(prefab);
                    float cutOut = cutOutMultiplier > 0f && baseTurbine
                        ? EntityManager.GetComponentData<WindPoweredData>(prefab).m_MaximumWind * cutOutMultiplier : 0f;
                    if (m_PredictShadow)
                    {
                        var dimensions = baseTurbine ? m_TurbineSystem.WakeDimensions(entity, prefab) : (0f, 0f);
                        var wakePosition = TurbineSystem.AtTerrain(position, ref terrain);
                        m_PredictedFarm.Add(new WindFarm.Site(entity, wakePosition, dimensions, siteWind, m_Weather.DirectionChange));
                    }
                    if (!disconnected && !open && storm.Stopped && math.isfinite(baseWind) && cutOut > 0f && math.isfinite(cutOut))
                        m_PendingRestarts.Add(m_Turbines.Count);
                    m_RatedWind += ratedWind;
                    m_Turbines.Add(new Turbine
                    {
                        Entity = entity,
                        Model = model,
                        BaseWind = baseWind,
                        RatedWind = windData.m_MaximumWind,
                        Difference = local && baseTurbine && settings.SmallTurbineDifferences
                            ? TurbineWind.SmallDifference(position) : 1f,
                        Deficit = m_PredictShadow ? localWind.Deficit : 0f,
                        CutOut = cutOut,
                        RestartWind = TurbineSystem.RestartWind(cutOut),
                        RatedPower = ratedWind,
                        RatedSolar = ratedSolar,
                        TrackedSolarShare = TurbineSystem.TrackingShare(m_TurbineSystem.TrackedAssistRating(settings, upgrades), ratedSolar),
                        SnowCover = snowCover,
                        SnowHeightCorrection = snowHeight,
                        Efficiency = efficiency,
                        GridConnected = gridConnected,
                        Disconnected = disconnected,
                        Storm = storm,
                        AwaitingFirstRestart = storm.Stopped
                    });
                }

                m_RatedSolar += ratedSolar;
                if (!disconnected && ratedSolar > 0 && ratedWind == 0)
                {
                    if (snow && efficiency != 0f)
                        m_SnowSolarPlants.Add((ratedSolar * (double)efficiency,
                            TurbineSystem.TrackingShare(tracked, ratedSolar), snowCover, snowHeight, gridConnected));
                    else
                    {
                        ref var capacity = ref (gridConnected ? ref m_GridSolarCapacity : ref m_OffGridSolarCapacity);
                        capacity.Fixed += (ratedSolar - tracked) * (double)efficiency;
                        capacity.Tracked += tracked * (double)efficiency;
                    }
                }
            }
            if (m_PredictShadow)
            {
                m_PredictedFarm.Update();
                if (m_PredictedWakeActivity.Length < m_Turbines.Count)
                    Array.Resize(ref m_PredictedWakeActivity, m_Turbines.Count);
            }
            else
                m_PredictedFarm.Clear();
        }

        // The name from the game's build menu, or a readable asset name for custom turbines without one.
        private string ReadName(Entity prefab, string fallback = "Wind turbine")
        {
            if (!m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var asset))
                return fallback;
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

        internal static float ReadCurrentSun(PlanetarySystem planet)
        {
            var (sine, intensity) = ReadSolarLight(planet);
            return sine.HasValue ? math.max(0f, sine.Value) * math.saturate(intensity) : 0f;
        }

        internal static float ReadEfficiency(EntityManager entities, Entity entity, bool inactive, TurbineSystem turbines,
            EfficiencyFactor? excludedFactor = null)
        {
            if (inactive)
                return 0f;
            if (!entities.HasBuffer<Efficiency>(entity))
                return 1f;

            // Replace the mod's combined wind/storm factor with the original factor.
            // Keep the remaining building factors, including the service budget.
            float combined = 1f;
            bool unknown = false;
            foreach (var factor in entities.GetBuffer<Efficiency>(entity, true))
            {
                if (factor.m_Factor == EfficiencyFactor.WindSpeed || factor.m_Factor == EfficiencyFactor.SunIntensity ||
                    factor.m_Factor == excludedFactor)
                    continue;
                float efficiency = factor.m_Factor == EfficiencyFactor.Disabled
                    ? turbines.OriginalOutputFactor(entity, factor.m_Efficiency) : factor.m_Efficiency;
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

        private WeatherModel.Sample SampleWeather(Settings settings, double day, out float cover) =>
            m_ForecastWeather.Sample(settings, m_Run, day, day - m_Day, out cover);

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

        private long FindRestartFrame(Settings settings, Turbine turbine, long previousFrame, long upper, float deficit)
        {
            long lower = m_TurbineSystem.WindFrameAtRead(previousFrame);
            float threshold = turbine.RestartWind;
            float previousWind = turbine.BaseWind * ReadWindStrength(settings, lower) * (1f - turbine.Deficit);
            if (!math.isfinite(previousWind))
                return RoundRestartFrame(upper);
            if (previousWind < threshold)
            {
                long readFrame = RoundRestartFrame(lower);
                return readFrame > FrameAt(m_Day) ? readFrame : RoundRestartFrame(upper);
            }

            // The samples bracket a downward crossing. Bisect at simulation-frame precision.
            long start = lower, end = upper;
            while (upper - lower > 1)
            {
                long middle = lower + (upper - lower) / 2;
                float strength = ReadWindStrength(settings, middle);
                float shade = math.lerp(turbine.Deficit, deficit, (middle - start) / (float)(end - start));
                if (turbine.BaseWind * strength * (1f - shade) < threshold)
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
            long previousFrame, bool placement = false, bool explain = false)
        {
            double offset = day - m_Day;
            double snowHour = offset * 24;
            var weather = SampleWeather(settings, day, out float cover);
            bool now = day == m_Day;
            float strength = now ? m_WindStrength : weather.Strength;
            long windFrame = m_TurbineSystem.WindFrameAtRead(frame);
            long readFrame = m_TurbineSystem.WindReadFrame(windFrame);
            bool futureRead = (m_Turbines.Count > 0 || placement) && settings.StormControl &&
                !FeatureFailures.Disabled(Feature.Storm) && readFrame > FrameAt(m_Day);
            bool predictRead = futureRead && windFrame != m_Weather.LastWindFrame;
            var stormWeather = predictRead ? ReadForecastWeather(settings, windFrame) : default;
            float stormStrength = predictRead ? stormWeather.Strength : m_WindStrength;
            SolarLight light = default;
            float transmission = 1f;
            if (m_RatedSolar > 0 || m_SampleBatterySun)
            {
                light = now || m_FixedDaylight ? m_CurrentSolarLight :
                    ForecastLight(m_Latitude, m_DayOfYear, m_Clock, m_DaysPerYear, m_Day, offset, settings.SunTracking);
                if (light.Fixed != 0f)
                    transmission = WindSystemExtension.SolarFraction(1f, cover, m_CloudPenalty);
            }
            if (detail)
            {
                foreach (var model in m_Models)
                {
                    if (outputRange)
                    {
                        model.SampleOutput = 0;
                        model.SampleSiteWind = 0;
                        model.SampleMeasuredSites = 0;
                    }
                    model.SampleStopped = 0;
                }
            }
            float angle = predictRead ? math.degrees(stormWeather.Angle) : math.degrees(weather.Angle);
            var windStep = new WindForecastStep(strength, stormStrength, angle, windFrame, readFrame, futureRead);
            var result = new PowerSample
            {
                Weather = weather, Clouds = cover, WindStep = windStep, Sun = light.Fixed,
                BatterySun = light.Fixed * transmission
            };
            var geometry = m_PredictShadow && !now ? m_PredictedFarm.Forecast(angle) : null;
            float shadowStrength = WindFarm.Strength(settings);
            OutputWeather windWeather = default, solarWeather = default;
            for (int step = 0; step < m_Turbines.Count; step++)
            {
                int i = geometry == null ? step : geometry.Order[step];
                var turbine = m_Turbines[i];
                float deficit = geometry?.Deficit(i, m_PredictedWakeActivity, shadowStrength) ?? turbine.Deficit;
                var wind = windStep.Wind(turbine, deficit);
                if (outputRange && math.isfinite(wind.StormWind))
                {
                    turbine.Model.SampleSiteWind += wind.StormWind;
                    turbine.Model.SampleMeasuredSites++;
                }
                if (turbine.Efficiency == 0f)
                {
                    if (m_PredictShadow)
                        m_PredictedWakeActivity[i] = 0f;
                    continue;
                }

                bool predictStorm = turbine.CutOut > 0f && math.isfinite(turbine.CutOut);
                bool wasStopped = turbine.Storm.Stopped;
                long? restart = null;
                float stormFactor = predictStorm
                    ? AdvanceForecastStorm(settings, ref turbine, windStep, previousFrame, deficit, out restart) : 1f;
                if (m_PredictShadow)
                    m_PredictedWakeActivity[i] = turbine.BaseWind > 0f && turbine.RatedWind > 0f
                        ? TurbineSystem.WakeActivity(turbine.Storm) : 0f;
                turbine.Deficit = deficit;
                if (turbine.Disconnected)
                {
                    m_Turbines[i] = turbine;
                    continue;
                }
                if (predictStorm)
                {
                    result.StormLimited |= turbine.Storm.Stopped || stormFactor < 1f;
                    if (restart.HasValue)
                    {
                        if (turbine.Efficiency > 0f)
                            result.LastRestartFrame = Math.Max(result.LastRestartFrame ?? restart.Value, restart.Value);
                        if (turbine.AwaitingFirstRestart)
                        {
                            m_Restarts[turbine.Entity] = unchecked((uint)restart.Value);
                            turbine.AwaitingFirstRestart = false;
                        }
                    }
                    if (!wasStopped && turbine.Storm.Stopped && turbine.Efficiency > 0f &&
                        stormWeather.ActiveFront is WeatherModel.Front front &&
                        turbine.BaseWind * stormWeather.BackgroundStrength * (1f - deficit) < turbine.CutOut)
                        result.StormFront = front;
                    if (turbine.Storm.Stopped && turbine.Efficiency > 0f)
                    {
                        result.Stopped++;
                        if (detail)
                            turbine.Model.SampleStopped++;
                    }
                }
                if (turbine.RatedSolar > 0 && m_ForecastSnowEnabled && !m_MixedOutputFailed)
                    turbine.SnowCover = m_CitySnowOutlook.Advance(turbine.SnowCover, m_PreviousSnowHour, snowHour,
                        turbine.SnowHeightCorrection, turbine.TrackedSolarShare > 0f);
                m_Turbines[i] = turbine;
                float fraction = wind.Fraction(turbine.RatedWind);
                float generation = WindGeneration(turbine, fraction, stormFactor);
                if (math.isfinite(generation))
                {
                    result.Wind += generation;
                    float withoutStorm = stormFactor != 1f && (detail || turbine.GridConnected)
                        ? Known(WindGeneration(turbine, fraction, 1f)) ?? generation : generation;
                    if (detail)
                        result.WindLostToStorm += math.max(0, withoutStorm - generation);
                    if (explain && math.isfinite(fraction) && math.isfinite(turbine.Efficiency))
                    {
                        float unshaded = wind.UnshadedFraction(turbine.RatedWind);
                        windWeather.Add(turbine.RatedPower * (double)turbine.Efficiency,
                            unshaded, RelativeFactor(fraction, unshaded), stormFactor);
                    }
                    if (turbine.GridConnected)
                    {
                        result.GridWind += generation;
                        result.GridWindWithoutStorm += withoutStorm;
                    }
                }
                else
                {
                    result.UnknownWind = true;
                    result.UnknownGrid |= turbine.GridConnected;
                }
                if (outputRange)
                    turbine.Model.SampleOutput += generation;
                if (turbine.RatedSolar > 0)
                {
                    // Ordinary efficiency applies to both sources on a mixed plant.
                    float solarFactor = m_MixedOutputFailed ? stormFactor * wind.OutputFactor(turbine.RatedWind) : 1f;
                    if (solarFactor != 0f)
                    {
                        float sun = light.Combined(turbine.TrackedSolarShare, turbine: true);
                        float snowFactor = m_MixedOutputFailed ? 1f : SolarSnow.Factor(turbine.SnowCover);
                        AddSolar(ref result, turbine.RatedSolar * (double)turbine.Efficiency * solarFactor,
                            sun, transmission, snowFactor, turbine.GridConnected, explain, ref solarWeather);
                    }
                }
            }

            if (m_GridSolarCapacity.Fixed != 0 || m_OffGridSolarCapacity.Fixed != 0)
            {
                AddSolar(ref result, m_GridSolarCapacity.Fixed, light.Fixed, transmission, 1f, true, explain, ref solarWeather);
                AddSolar(ref result, m_OffGridSolarCapacity.Fixed, light.Fixed, transmission, 1f, false, explain, ref solarWeather);
            }
            if (m_GridSolarCapacity.Tracked != 0 || m_OffGridSolarCapacity.Tracked != 0)
            {
                float sun = light.Tracked();
                AddSolar(ref result, m_GridSolarCapacity.Tracked, sun, transmission, 1f, true, explain, ref solarWeather);
                AddSolar(ref result, m_OffGridSolarCapacity.Tracked, sun, transmission, 1f, false, explain, ref solarWeather);
            }
            for (int i = 0; i < m_SnowSolarPlants.Count; i++)
            {
                var plant = m_SnowSolarPlants[i];
                plant.Cover = m_CitySnowOutlook.Advance(plant.Cover, m_PreviousSnowHour, snowHour, plant.Correction,
                    plant.TrackingShare > 0f);
                m_SnowSolarPlants[i] = plant;
                float sun = light.Combined(plant.TrackingShare, turbine: false);
                AddSolar(ref result, plant.Capacity, sun, transmission, SolarSnow.Factor(plant.Cover),
                    plant.GridConnected, explain, ref solarWeather);
            }
            if (explain)
            {
                var main = (Name: (string)null, Loss: 0.01 * (m_RatedWind + m_RatedSolar + m_OffWind + m_OffSolar));
                if (m_OffWind + m_OffSolar > main.Loss)
                    main = ("Switched off", m_OffWind + m_OffSolar);
                windWeather.FindMainCause(ref main, "Wind speed", "Wind shadow", result.Stopped > 0 ? "Storm stop" : "Storm limit");
                solarWeather.FindMainCause(ref main, light.Sine <= 0f ? "Night" : "Low sun", "Clouds", "Snow on panels");
                result.MainCause = main.Name;
            }
            m_PreviousSnowHour = snowHour;
            return result;
        }

        private static float WindGeneration(Turbine turbine, float windFraction, float stormFactor) =>
            stormFactor == 0f ? 0f : turbine.RatedPower * windFraction * stormFactor * turbine.Efficiency;

        private float AdvanceForecastStorm(Settings settings, ref Turbine turbine, WindForecastStep step,
            long previousFrame, float deficit, out long? restarted, float? previousStormStrength = null)
        {
            restarted = null;
            if (turbine.CutOut <= 0f || !math.isfinite(turbine.CutOut))
                return 1f;
            if (!step.FutureRead)
                return turbine.Storm.Factor;
            float wind = turbine.BaseWind * step.StormStrength * (1f - deficit);
            if (!math.isfinite(wind))
                return float.NaN;
            if (turbine.Storm.Stopped && wind < turbine.RestartWind)
            {
                long restart = turbine.RestartEstimate ?? (previousStormStrength.HasValue
                    ? FindPlacementRestartFrame(turbine, previousFrame, step, deficit, previousStormStrength.Value)
                    : FindRestartFrame(settings, turbine, previousFrame, step.WindFrame, deficit));
                turbine.RestartEstimate = restart;
                if (restart <= step.ReadFrame)
                {
                    turbine.Storm = TurbineSystem.AdvanceStorm(turbine.Storm, wind, turbine.CutOut, unchecked((uint)restart));
                    turbine.RestartEstimate = null;
                    restarted = restart;
                }
            }
            else
                turbine.RestartEstimate = null;
            if (!turbine.RestartEstimate.HasValue)
                turbine.Storm = TurbineSystem.AdvanceStorm(turbine.Storm, wind, turbine.CutOut, unchecked((uint)step.ReadFrame));
            return turbine.Storm.Factor;
        }

        private static void AddSolar(ref PowerSample sample, double capacity, float sun, float transmission, float snow,
            bool gridConnected, bool explain, ref OutputWeather weather)
        {
            float sunlight = sun * snow;
            if (explain && math.isfinite(capacity) && math.isfinite(sun))
                weather.Add(capacity, sun, Known(transmission) ?? 1f, snow);
            if (capacity == 0 || sunlight == 0f)
                return;

            double unclouded = capacity * sunlight;
            double power = unclouded * transmission;
            if (!math.isfinite(power))
            {
                sample.UnknownSolar = true;
                sample.UnknownGrid |= gridConnected;
                return;
            }
            sample.Solar += power;
            if (gridConnected)
            {
                sample.GridSolar += power;
                sample.GridUncloudedSolar += unclouded;
            }
        }

        private SolarLight ForecastLight(float latitude, float currentDayOfYear, double clock, int daysPerYear,
            double simulationDay, double offset, bool tracking)
        {
            float sine = ForecastSunSine(latitude, currentDayOfYear, clock, daysPerYear, offset);
            var k = tracking ? m_Weather.Tracking.Coefficients(latitude, currentDayOfYear, clock, daysPerYear, simulationDay, offset)
                : null;
            return SolarTracking.FromSine(sine, k);
        }

        internal static float ForecastSunSine(float latitude, float currentDayOfYear, double clock, int daysPerYear, double offset,
            bool fixedDate = false)
        {
            if (!math.isfinite(latitude) || !math.isfinite(currentDayOfYear) || !math.isfinite(clock) || daysPerYear <= 0)
                return float.NaN;

            double dayOfYear = fixedDate ? currentDayOfYear : currentDayOfYear + offset * 365 / daysPerYear;
            var (centre, amplitude) = SunElevation(latitude, dayOfYear);
            double hourAngle = 2 * math.PI_DBL * (clock + offset - 0.5);
            return (float)(centre + amplitude * math.cos(hourAngle));
        }

        internal static (double Centre, double Amplitude) SunElevation(float latitude, double dayOfYear)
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

        private void ScanAlerts(Settings settings, double horizon, bool open, bool placement)
        {
            m_Alerts.Clear();
            Alert storm = null;
            uint? lastFrontSlot = null;

            // Align samples to the simulation calendar so successive scans agree on the start of an event.
            double tick = Math.Floor(m_Day * AlertSamplesPerDay) + 1;
            double day = m_Day;
            // Visit chart times in both modes so opening the panel cannot change the short forecast.
            int chartIndex = 0;
            double chartDay = ChartDay(0);
            double scanEnd = math.max(m_PowerSampleEnd, open || placement ? ChartDay(ChartSteps - 1) : horizon);
            long previousFrame = FrameAt(m_Day);
            long previousReadFrame = m_TurbineSystem.WindReadFrame(m_TurbineSystem.WindFrameAtRead(FrameAt(m_Day)));
            m_LowWindStrength = m_HighWindStrength = m_WindStrength;
            for (int i = 0; i < MaxScanSamples; i++)
            {
                long frame = FrameAt(day);
                bool outputRange = open && day <= horizon;
                var sample = Sample(settings, day, frame, open && day <= horizon, outputRange, previousFrame, placement,
                    explain: open && day == chartDay);
                if (open && i == 0)
                    m_ChartStart = sample;
                if (m_ReadPower && day <= m_PowerSampleEnd)
                    m_PowerSamples.Add((day, sample));
                bool placementHour = day == chartDay && chartIndex < ChartSteps - 1;
                if (placement && (day <= m_Day + 1 || placementHour))
                    CachePlacementStep(sample.WindStep, placementHour);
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
                    chartDay = chartIndex < ChartSteps ? ChartDay(chartIndex) : double.PositiveInfinity;
                }
                double gridDay = tick / AlertSamplesPerDay;
                double next = math.min(day < horizon ? horizon : scanEnd, math.min(gridDay, chartDay));
                if (m_ReadPower)
                {
                    if (day < m_Day + 1)
                        next = math.min(next, m_Day + 1);
                    if (day < m_PowerSampleEnd)
                        next = math.min(next, m_PowerSampleEnd);
                }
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
                            alert.WindChange = ClassifyFront(settings, m_ForecastWeather, m_Run, front, m_Day, m_WindStrength);
                        }
                    }

                    double alertEnd = math.min(next, horizon);
                    if (storm != null)
                    {
                        if (storm.ShutdownStart.HasValue && !storm.ShutdownEnd.HasValue && sample.Stopped == 0)
                            storm.ShutdownEnd = sample.LastRestartFrame is long restartFrame
                                ? math.clamp(restartFrame / (double)WindSystemExtension.FramesPerDay, storm.ShutdownStart.Value, day)
                                : day;
                        if (storm.Start == m_Day && !storm.ActiveUntil.HasValue &&
                            (storm.StoppedNow > 0) != (sample.Stopped > 0))
                            storm.ActiveUntil = storm.StoppedNow > 0 ? storm.ShutdownEnd ?? day : day;
                    }
                    if (sample.StormLimited && (storm != null || day < horizon))
                    {
                        if (storm == null)
                        {
                            long readFrame = m_TurbineSystem.WindReadFrame(m_TurbineSystem.WindFrameAtRead(frame));
                            double start = readFrame > previousReadFrame
                                ? math.max(m_Day, readFrame / (double)WindSystemExtension.FramesPerDay) : day;
                            storm = AddAlert(AlertKind.Storm, start);
                            storm.StoppedNow = day == m_Day ? sample.Stopped : 0;
                            storm.FrontSlot = sample.StormFront?.Slot;
                            storm.Front = sample.StormFront.GetValueOrDefault();
                            storm.DisplayStormFront = (sample.StormFront ?? sample.Weather.ActiveFront)?.StartDay;
                            if (open)
                            {
                                foreach (var model in m_Models)
                                    model.PeakStopped = 0;
                            }
                        }
                        if (sample.Stopped > 0)
                            storm.ShutdownStart ??= day;
                        storm.End = alertEnd;
                        storm.PeakStopped = math.max(storm.PeakStopped, sample.Stopped);
                        storm.PeakReduced |= sample.WindLostToStorm > 0 &&
                            sample.WindLostToStorm >= 0.01 * (sample.Wind + sample.WindLostToStorm);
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

                    if (day == horizon)
                    {
                        if (storm != null)
                            storm.BeyondForecast = true;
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
            if (!open && !placement && scanEnd < ChartDay(ChartSteps - 1) && m_PendingRestarts.Count > 0)
                ScanRemainingRestarts(settings, tick, chartIndex, previousFrame);
            m_Alerts.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Kind.CompareTo(b.Kind));
        }

        private void ScanRemainingRestarts(Settings settings, double tick, int chartIndex, long previousFrame)
        {
            double horizon = ChartDay(ChartSteps - 1);
            for (int step = 0; step < MaxScanSamples; step++)
            {
                m_PendingRestarts.RemoveAll(index => !m_Turbines[index].AwaitingFirstRestart);
                if (m_PendingRestarts.Count == 0)
                    break;

                double gridDay = tick / AlertSamplesPerDay;
                double chartDay = ChartDay(chartIndex);
                double day = math.min(horizon, math.min(gridDay, chartDay));
                long frame = FrameAt(day);
                Sample(settings, day, frame, detail: false, outputRange: false, previousFrame);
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
                if (model.SampleMeasuredSites > 0)
                {
                    float wind = (float)(model.SampleSiteWind / model.SampleMeasuredSites);
                    model.LowestSiteWind = math.min(model.LowestSiteWind, wind);
                    model.HighestSiteWind = math.max(model.HighestSiteWind, wind);
                }
            }
        }

        private static long FrameAt(double day) => (long)Math.Round(day * WindSystemExtension.FramesPerDay);

        private Alert AddAlert(AlertKind kind, double start)
        {
            int index = m_Alerts.Count;
            if (index == m_AlertPool.Count)
                m_AlertPool.Add(new Alert());
            var alert = m_AlertPool[index];
            alert.Kind = kind;
            alert.Start = start;
            alert.BeyondForecast = false;
            alert.StoppedNow = 0;
            alert.PeakStopped = 0;
            alert.PeakReduced = false;
            alert.DisplayStormFront = null;
            alert.ShutdownStart = alert.ShutdownEnd = alert.ActiveUntil = null;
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

        private static bool NearbyWeatherStarts(double first, double second) =>
            Math.Abs(first - second) <= 30.0 / 1440 + 1e-8;

        private bool ForecastAlreadyDelivered(Notice notice) =>
            m_DeliveredForecasts.Exists(delivered => notice.SameEvent(delivered) || notice.CompetingForecast(delivered));

        private bool StormStartsNear(double start) =>
            m_Alerts.Exists(alert => alert.Kind == AlertKind.Storm && NearbyWeatherStarts(start, alert.Start));

        private void RefreshForecastNotices(Settings settings)
        {
            if (FeatureFailures.NoticeUnavailable || !m_HasWeatherPowerAssets)
                return;

            bool stormNotices = NoticeEnabled(NoticeKind.StormForecast, settings);
            if (stormNotices)
                MatchStormEpisodes();
            m_DeliveredForecasts.RemoveAll(notice => (notice.Episode?.End ?? notice.End) < m_Day - 1);
            m_PublishedFronts.RemoveAll(front => front.Start < m_Day - 1);
            m_ForecastNotices.Clear();
            foreach (var alert in m_Alerts)
            {
                double lead = alert.Start - m_Day;
                Notice notice;
                if (alert.Kind == AlertKind.Front && NoticeEnabled(NoticeKind.FrontForecast, settings))
                {
                    if (stormNotices && StormStartsNear(alert.Start))
                        continue;
                    if (m_Calm.Start is double calmStart && NearbyWeatherStarts(alert.Start, calmStart))
                    {
                        double calmLead = calmStart - m_Day;
                        if (calmLead <= 0 || calmLead > NotificationLead || (stormNotices && StormStartsNear(calmStart)))
                            continue;
                        notice = new Notice
                        {
                            Kind = NoticeKind.CalmForecast,
                            Text = $"{NoticeTitle(NoticeKind.CalmForecast)}\nExpected at {FrontTime(ClockMinute(calmStart))}.",
                            Start = calmStart,
                            End = m_Calm.End,
                            FrontSlot = alert.FrontSlot
                        };
                    }
                    else
                    {
                        if (lead <= 0 || lead > NotificationLead || alert.Front.RealStartDay <= m_Day)
                            continue;
                        int revision = ArrivalRevision(alert.Front);
                        notice = new Notice
                        {
                            Kind = NoticeKind.FrontForecast,
                            Text = FrontDescription(alert.WindChange, HasFrontClouds(m_ForecastWeather, alert.Front)) +
                                " likely\n" + FrontForecastMessage(alert.Front, revision),
                            Start = Math.Min(alert.Start, alert.Front.RealStartDay),
                            End = alert.End,
                            FrontSlot = alert.FrontSlot,
                            FrontPrediction = (alert.Front.Slot, alert.Front.StartDay, revision)
                        };
                    }
                }
                else if (alert.Kind == AlertKind.Storm && stormNotices && lead > 0 && lead <= NotificationLead)
                {
                    notice = new Notice
                    {
                        Kind = NoticeKind.StormForecast,
                        Text = NoticeTitle(NoticeKind.StormForecast) + "\n" +
                            $"Turbines may {(alert.PeakStopped > 0 ? "stop" : "run at reduced power")} " +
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
                foreach (var notice in m_ForecastNotices)
                {
                    if (notice.ForecastPriority > (updated ?? m_ActiveNotice).ForecastPriority &&
                        notice.CompetingForecast(m_ActiveNotice))
                        updated = notice;
                }
                if (updated != null && updated.Kind != m_ActiveNotice.Kind && !m_DeliveredForecasts.Exists(updated.SameEvent))
                    m_DeliveredForecasts.Add(updated);
                if (updated == null)
                    ClearActiveNotice();
                else
                {
                    m_ActiveNotice = updated;
                    PublishNotice(updated);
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
                if (!ForecastAlreadyDelivered(notice) && !m_Notices.Exists(notice.SameEvent))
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

        private FrontWind ClassifyFront(Settings settings, ForecastWeather weather, ForecastRun run,
            WeatherModel.Front front, double day, float currentStrength)
        {
            bool ongoing = front.StartDay <= day;
            int index = m_FrontWind.FindIndex(entry => entry.Slot == front.Slot && entry.Ongoing == ongoing);
            if (index >= 0 && m_FrontWind[index].Run == run.Index)
                return m_FrontWind[index].Change;

            double end = front.StartDay + front.Duration;
            double average = AverageFrontWind(settings, weather, run, day, Math.Max(day, front.StartDay), end);
            double reference = ongoing ? AverageFrontWind(settings, weather, run, day, end, end + 6 * ChartStep)
                : currentStrength;
            if (ongoing && !math.isfinite(reference))
            {
                var (normal, _) = WeatherModel.PrevailingWind(settings, weather.SeasonalSample());
                reference = WeatherModel.ClampNonFrontStrength(normal);
            }

            // Wind strength scales the same map-wide base speed in both periods.
            double ratio = reference > 0 ? average / reference : double.NaN;
            FrontWind previous = index >= 0 ? m_FrontWind[index].Change : FrontWind.Change;
            // Hold each label for this run and require a three-point retreat to leave a stronger or weaker label.
            FrontWind change = ratio >= (previous == FrontWind.Stronger ? 1.12 : 1.15) ? FrontWind.Stronger :
                ratio <= (previous == FrontWind.Weaker ? 0.88 : 0.85) ? FrontWind.Weaker : FrontWind.Change;
            var entry = (front.Slot, ongoing, run.Index, end, change);
            if (index >= 0)
                m_FrontWind[index] = entry;
            else
                m_FrontWind.Add(entry);
            return change;
        }

        private static double AverageFrontWind(Settings settings, ForecastWeather weather, ForecastRun run,
            double day, double from, double to)
        {
            int samples = (int)Math.Ceiling((to - from) * AlertSamplesPerDay);
            if (samples <= 0)
                return double.NaN;

            double step = (to - from) / samples;
            double sum = 0;
            for (int i = 0; i < samples; i++)
            {
                double sampleDay = from + (i + 0.5) * step;
                sum += weather.Sample(settings, run, sampleDay, sampleDay - day, out _).Strength;
            }
            return sum / samples;
        }

        private static bool HasFrontClouds(ForecastWeather weather, WeatherModel.Front front) =>
            weather.FrontClouds && front.PeakClouds > 0;

        private static string FrontDescription(FrontWind change, bool clouds) => change switch
        {
            FrontWind.Stronger => clouds ? "Stronger wind and clouds" : "Stronger wind",
            FrontWind.Weaker => clouds ? "Weaker wind and clouds" : "Weaker wind",
            _ => clouds ? "Wind turns, more clouds" : "Wind turns",
        };

        internal void ShowFrontArrival(Settings settings, WeatherModel.Front front, double day)
        {
            if (!m_Loaded || FeatureFailures.NoticeUnavailable || !m_HasWeatherPowerAssets)
                return;

            try
            {
                double clock = math.frac((double)m_Time.normalizedTime);
                var weather = new ForecastWeather(this, settings, m_Weather.ForeignCloudOverride);
                var change = FrontWind.Change;
                if (math.isfinite(clock))
                {
                    var run = new ForecastRun(ForecastRun.IndexAt(day, clock), day, clock,
                        m_Weather.FrontSeed, settings.ForecastUncertainty);
                    change = ClassifyFront(settings, weather, run, front, day, m_Weather.Strength);
                }
                Mod.Notify(NoticeKind.Front, "The front has arrived.", FrontDescription(change, HasFrontClouds(weather, front)));
            }
            catch (Exception e)
            {
                DisableForecast(e);
            }
        }

        private static string FrontTime(int minute, int? start = null)
        {
            int day = (int)Math.Floor(minute / 1440.0);
            string clock = ClockText(minute);
            if (day == 0 || (start is int from && day == (int)Math.Floor(from / 1440.0)))
                return clock;
            return day switch
            {
                -1 => $"yesterday {clock}",
                1 => $"tomorrow {clock}",
                _ => $"day {day:+0;-0} {clock}",
            };
        }

        private string FrontForecastMessage(WeatherModel.Front front, int revision)
        {
            var window = m_Run.ArrivalWindow(front, m_Day - m_Clock);
            string time = window is { } range
                ? $"around {FrontTime(range.From)} to {FrontTime(range.To, range.From)}"
                : $"at {FrontTime(ClockMinute(front.StartDay))}";
            return revision == 0 ? $"Expected {time}." :
                $"Expected {time}, {(revision < 0 ? "earlier" : "later")} than previously expected.";
        }

        private bool IsNearFront(Alert alert) => alert.Kind == AlertKind.Front &&
            math.min(alert.Start, alert.Front.RealStartDay) <= m_Day + ForecastRun.Interval;

        private void Publish(Settings settings, NativeArray<Wind> map, bool badge)
        {
            var (speed, heading) = CurrentMapWind(map);
            m_ForecastJson.Clear();
            using var output = new StringWriter(m_ForecastJson, CultureInfo.InvariantCulture);
            using var json = new JsonTextWriter(output);
            json.WriteStartObject();
            json.WritePropertyName("badge");
            json.WriteValue(badge);
            json.WritePropertyName("empty");
            json.WriteValue(m_RatedWind == 0 && m_RatedSolar == 0 && m_OffWind == 0 && m_OffSolar == 0);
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
            WriteMegawatts(json, "ratedWind", m_RatedWind + m_OffWind);
            WriteMegawatts(json, "ratedSolar", m_RatedSolar + m_OffSolar);
            json.WritePropertyName("windOff");
            json.WriteValue(m_RatedWind == 0 && m_OffWind > 0);
            json.WritePropertyName("solarOff");
            json.WriteValue(m_RatedSolar == 0 && m_OffSolar > 0);
            WriteCityPower(json);
            WriteOutputReasons(json, wind: true);
            WriteOutputReasons(json, wind: false);
            json.WritePropertyName("stoppedTurbines");
            json.WriteValue(m_LiveStopped);
            json.WritePropertyName("totalTurbines");
            json.WriteValue(m_LiveTurbines);
            var (hours, sunrise, sunset) = ReadDaylight();
            var season = m_ForecastWeather.SeasonalSample();
            json.WritePropertyName("daylightHours");
            json.WriteValue(Known(hours));
            json.WritePropertyName("sunrise");
            json.WriteValue(sunrise);
            json.WritePropertyName("sunset");
            json.WriteValue(sunset);
            json.WriteEndObject();
            WriteMoney(json);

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
            // Hold current non-weather generation steady while forecasting the renewables connected to the grid.
            double? otherProduction = m_PowerFlow.ready && !m_ChartStart.UnknownGrid
                ? math.max(0, m_PowerStatistics.production - m_ChartStart.GridWind - m_ChartStart.GridSolar) : null;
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
                WriteMegawatts(json, "production", sample.UnknownGrid ? null :
                    otherProduction + sample.GridWind + sample.GridSolar);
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
                if (sample.MainCause != null)
                {
                    json.WritePropertyName("cause");
                    json.WriteValue(sample.MainCause);
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();

            m_ChartFronts.Clear();
            WriteAlerts(json, settings.SmartWarnings, open: true);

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
                WriteMegawatts(json, "rated", model.InstalledWind);
                if (model.SolarCount > 0)
                {
                    json.WritePropertyName("solarCount");
                    json.WriteValue(model.SolarCount);
                    WriteMegawatts(json, "solarNow", model.SolarNow);
                    WriteMegawatts(json, "solarRated", model.InstalledSolar);
                }
                WriteMegawatts(json, "low", model.Lowest);
                WriteMegawatts(json, "high", model.Highest);
                json.WritePropertyName("status");
                json.WriteValue(model.Status switch
                {
                    TurbineStatus.Running => "Running",
                    TurbineStatus.Throttled => "Throttled",
                    TurbineStatus.Stopped => "Storm stopped",
                    TurbineStatus.Unavailable => "Unavailable",
                    TurbineStatus.SwitchedOff => "Switched off",
                    TurbineStatus.Disconnected => "Disconnected",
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

        private void WriteAlerts(JsonTextWriter json, bool smartWarnings, bool open)
        {
            json.WritePropertyName("alerts");
            json.WriteStartArray();
            int otherAlerts = smartWarnings || open ? m_Alerts.Count : MaxAlerts;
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
                if (alert.Kind == AlertKind.Front)
                {
                    json.WritePropertyName("windChange");
                    json.WriteValue(alert.WindChange.ToString());
                    json.WritePropertyName("moreClouds");
                    json.WriteValue(HasFrontClouds(m_ForecastWeather, alert.Front));
                }
                else
                {
                    json.WritePropertyName("stoppedNow");
                    json.WriteValue(open && alert.Start <= m_Day ? m_LiveStopped : alert.StoppedNow);
                    if (open)
                    {
                        json.WritePropertyName("stormFront");
                        json.WriteValue(alert.DisplayStormFront);
                        json.WritePropertyName("stormStart");
                        json.WriteValue(alert.Start);
                        json.WritePropertyName("stormEnd");
                        json.WriteValue(alert.End);
                        json.WritePropertyName("peakReduced");
                        json.WriteValue(alert.PeakReduced);
                        var wind = m_LiveWind.Weather;
                        json.WritePropertyName("reducedNow");
                        json.WriteValue(wind.Second > 0 && wind.Second - wind.Third >= 0.01 * wind.Second);
                    }
                    json.WritePropertyName("activeUntil");
                    json.WriteValue(alert.ActiveUntil is double until ? ClockMinute(until) :
                        alert.BeyondForecast ? (int?)null : ClockMinute(alert.End));
                }
                json.WritePropertyName("from");
                json.WriteValue(ClockMinute(math.max(m_Day, alert.Start)));
                json.WritePropertyName("to");
                json.WriteValue(ClockMinute(alert.End));
                json.WritePropertyName("ongoing");
                json.WriteValue(alert.Start <= m_Day);
                json.WritePropertyName("beyondForecast");
                json.WriteValue(alert.Kind == AlertKind.Front ? alert.End > m_Day + 1 : alert.BeyondForecast);
                bool futureFront = alert.Kind == AlertKind.Front && alert.Start > m_Day;
                var window = futureFront ? m_Run.ArrivalWindow(alert.Front, m_Day - m_Clock) : null;
                int revision = futureFront ? ArrivalRevision(alert.Front) : 0;
                json.WritePropertyName("arrivalFrom");
                json.WriteValue(window?.From);
                json.WritePropertyName("arrivalTo");
                json.WriteValue(window?.To);
                json.WritePropertyName("arrivalRevision");
                json.WriteValue(revision);
                if (open && futureFront)
                    m_ChartFronts.Add((alert.Front.Slot, alert.Front.StartDay, revision));
                json.WritePropertyName("peakStopped");
                json.WriteValue(alert.PeakStopped);
                json.WritePropertyName("totalTurbines");
                json.WriteValue(m_LiveTurbines);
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
            // City averages and turbine sites are not comparable, so list only one kind.
            bool anyBuilt = false;
            foreach (var (prefab, _) in m_TurbineHeights)
                anyBuilt |= GetModel(prefab).Count > 0;
            json.WritePropertyName("turbineHeights");
            json.WriteStartArray();
            foreach (var (prefab, height) in m_TurbineHeights)
            {
                var model = GetModel(prefab);
                var wind = EntityManager.GetComponentData<WindPoweredData>(prefab);
                bool built = model.Count > 0;
                if (anyBuilt && !built)
                    continue;
                float currentSpeed = model.MeasuredSites > 0
                    ? WindSystemExtension.ToKilometresPerHour((float)(model.SiteWind / model.MeasuredSites)) : speed;
                float siteBaseSpeed = model.MeasuredSites > 0 ? currentSpeed / m_WindStrength : baseSpeed;
                float lowSpeed = m_PredictShadow && math.isfinite(model.LowestSiteWind) ?
                    WindSystemExtension.ToKilometresPerHour(model.LowestSiteWind) :
                    siteBaseSpeed * m_LowWindStrength;
                float highSpeed = m_PredictShadow && math.isfinite(model.HighestSiteWind) ?
                    WindSystemExtension.ToKilometresPerHour(model.HighestSiteWind) :
                    siteBaseSpeed * m_HighWindStrength;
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
                json.WriteValue(Known(lowSpeed * multiplier));
                json.WritePropertyName("high");
                json.WriteValue(Known(highSpeed * multiplier));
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
            report.WriteLine("Current power forecast JSON:");
            report.WriteLine(m_PowerForecast.value);
            if (m_LastPublishedChart != null && m_LastPublishedChart != m_Forecast.value)
            {
                report.WriteLine("Last full chart JSON:");
                report.WriteLine(BugReport.SafeForecastJson(m_LastPublishedChart));
            }
        }

        // Chart samples lie on whole clock hours, so the chart can slide past them without the values changing places.
        private static int FirstForecastHour(double clock) => (int)Math.Floor(clock * 24) + 1;
        private static double ForecastHourDay(double day, double clock, int hour) => day + (hour / 24.0 - clock);
        private double ChartDay(int index) => ForecastHourDay(m_Day, m_Clock, m_FirstChartHour + index);

        private int ClockMinute(double day) => ToClockMinute(m_Clock + day - m_Day);

        private static int ToClockMinute(double clock) => (int)Math.Floor(clock * 1440 + 1e-8);

        private (float Speed, float Heading) CurrentMapWind(NativeArray<Wind> map)
        {
            if (m_MapWindVersion != m_Weather.WindVersion)
            {
                m_MapWind = ReadMapWind(map);
                m_MapWindVersion = m_Weather.WindVersion;
            }
            return m_MapWind;
        }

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
