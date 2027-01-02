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
using Battery = Game.Buildings.Battery;
using StringWriter = System.IO.StringWriter;
using TextWriter = System.IO.TextWriter;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    internal enum NoticeKind
    {
        Front, Storm, Snow, InitialSnow, WindForecast, StormForecast, PowerShortage, BatteryRunningLow, Failure,
#if TESTCONTROL
        MapSurvey
#endif
    }

    public partial class ForecastSystem : UISystemBase
    {
        private const string Group = "dynamicWindSolar";
        private const string EmptyForecastFields =
            ",\"runMinute\":null,\"nextRunMinute\":null,\"uncertain\":false,\"now\":null,\"prevailing\":null," +
            "\"turbineHeights\":[],\"chart\":[],\"bands\":[],\"models\":[]}";
        private const string EmptyForecast =
#if TESTCONTROL
            "{\"screenDiary\":true," +
#else
            "{" +
#endif
            "\"badge\":false,\"empty\":true,\"fixedDaylight\":false" + EmptyForecastFields;
        private const double OpenRefreshSeconds = 1;
        private const double MaxRefreshLoad = 0.005;
        private const uint ClosedRefreshFrames = 4096;
        private const int ChartSteps = 25;
        private const double ChartStep = 1.0 / 24;
        private const int AlertSamplesPerDay = 48;
        private const int MaxScanSamples = 2 * AlertSamplesPerDay + ChartSteps + 8;
        private const long BadgeLead = 12 * ForecastWindEvents.MinutesPerHour;
        private const long NotificationLead = 6 * ForecastWindEvents.MinutesPerHour;

        [Flags]
        private enum TurbineStatus { Running = 1, Throttled = 2, Stopped = 4, Unavailable = 8, SwitchedOff = 16, Disconnected = 32 }
        private enum AlertKind { Front, Storm }

        private sealed class Model
        {
            public string Name;
            public int Id;
            public float? Height;
            public int Count;
            public double Rated;
            public double Now;
            public double MaxWind;
            public double MaxSolar;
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
                MaxWind = 0;
                MaxSolar = 0;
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
            public float Difference, Gust;
            public float Deficit;
            public float CutOut;
            public float RestartWind;
            public int RatedPower;
            public long RatedSolar;
            public float TrackedSolarShare;
            public float SnowCover, SnowHeightCorrection;
            public float Efficiency;
            public float[] ChargeWeather;
            public bool GridConnected, Disconnected;
            public TurbineSystem.StormState Storm;
            public bool AwaitingFirstRestart;
            public long? RestartEstimate;
        }

        private struct PowerSample
        {
            public WeatherModel.Sample Weather;
            public WindForecastStep WindStep;
            public double Wind;
            public double Solar;
            public double GridWind, GridWindWithoutStorm, GridSolar, GridUncloudedSolar;
            public float Sun, BatterySun;
            public bool UnknownGrid;
            public bool UnknownWind;
            public bool UnknownSolar;
            public bool StormLimited;
            public bool AtCutOut;
            public double ShadowLoss;
            public float FrontCloudEffect;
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
            public int PeakStopped;
            public double? ShutdownStart, ShutdownEnd;
            public List<(string Name, int Count)> Models;
        }

        private sealed class Notice
        {
            public NoticeKind Kind;
            public string Text;
            public string TwelveHourText;
            public ForecastWindEvents.Episode Episode;
            public ForecastWindEvents.DeliveryStage Stage;
            public bool IsSmartWarning => Kind == NoticeKind.PowerShortage || Kind == NoticeKind.BatteryRunningLow;
            public bool IsPriority => Kind == NoticeKind.Failure || Kind == NoticeKind.InitialSnow;
        }

        private ValueBinding<string> m_Forecast;
        private ValueBinding<string> m_ForecastClockText;
        private (string Weather, string Shortage, string Battery) m_DisplayedForecastClockText;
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
        private float[] m_ReferenceWakeActivity = Array.Empty<float>();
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
        private readonly List<Alert> m_AlertPool = new List<Alert>();
        private readonly StringBuilder m_ForecastJson = new StringBuilder(4096);
        private string m_LastPublishedChart;
        private const double NoticeSeconds = 12;
        private readonly List<Notice> m_Notices = new List<Notice>();
        private ValueBinding<string> m_Notice;
        private Notice m_ActiveNotice;
        private double m_NoticeEnd;
        private double m_NextOpenRefresh;
        private int m_FirstChartHour;
        private (float Speed, float Heading) m_MapWind;
        private uint? m_MapWindVersion;

        private ForecastWeather m_ForecastWeather;
        private bool m_BoostWind;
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
        private ForecastCapacityWait m_CapacityWait;
        private long m_RatedWind;
        private long m_RatedSolar;
        private long m_OffWind, m_OffSolar;
        private int m_OffWindCount, m_OffSolarCount;
        private bool m_DisconnectedWind, m_DisconnectedSolar;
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
#if TESTCONTROL
            if (this is ForecastTurbineScreenProbe)
                return;
            if (this is ForecastScreenProbe)
            {
                InitializeForecastMoney();
                BindPowerForecast();
                BindAddOns();
                m_Forecast = new ValueBinding<string>(Group, "forecast", EmptyForecast);
                m_ForecastClockText = new ValueBinding<string>(Group, "forecastClockText", "{}");
                m_PanelOpen = new ValueBinding<bool>(Group, "panelOpen", false);
                m_Notice = new ValueBinding<string>(Group, "notice", string.Empty);
                return;
            }
#endif
            m_Tools.EventInfoviewChanged += CloseForInfoview;

            AddBinding(m_Forecast = new ValueBinding<string>(Group, "forecast", EmptyForecast));
            AddBinding(m_ForecastClockText = new ValueBinding<string>(Group, "forecastClockText", "{}"));
            AddBinding(m_PanelOpen = new ValueBinding<bool>(Group, "panelOpen", false));
            AddBinding(new TriggerBinding(Group, "togglePanel", TogglePanel));
            AddBinding(m_DetailsOpen = new ValueBinding<bool>(Group, "forecastDetailsOpen",
                Mod.Options?.ForecastDetailsOpen ?? false));
            AddBinding(new TriggerBinding(Group, "toggleForecastDetails", ToggleDetails));
            BindAddOns();
            InitializeForecastMoney();
            BindPowerForecast();
#if TESTCONTROL
            BindTestDiary();
            AddBinding(new TriggerBinding<string>(Group, "screenDiaryUI", ReceiveScreenUI));
            AddBinding(m_ScreenClosedPanel = new ValueBinding<string>(Group, "screenDiaryPanel", string.Empty));
#endif
            // The game's upkeep row ignores usage scaling for money, although the city budget applies it.
            var selection = World.GetOrCreateSystemManaged<Game.UI.InGame.SelectedInfoUISystem>();
            AddUpdateBinding(new GetterValueBinding<double>(Group, "upkeepSaving", () => ReadSelectedUpkeep(selection.selectedEntity)));
            AddBinding(m_Notice = new ValueBinding<string>(Group, "notice", string.Empty));
            AddBinding(new TriggerBinding(Group, "dismissNotice", () => m_NoticeEnd = 0));
            BindWindShadowNotice();
            BindWhatsNew();
            var map = World.GetOrCreateSystemManaged<WindMapSystem>();
            AddBinding(map.PlacementVisible);
            AddBinding(map.Failed);
            AddBinding(map.Height);
            AddBinding(map.DisplayedHeight);
            AddBinding(map.RotorHeight);
            AddBinding(map.Average);
            AddBinding(map.AverageStops);
            AddBinding(map.Palette);
            AddBinding(new TriggerBinding(Group, "closeWindMapPlacement", map.ClosePlacement));
            AddBinding(new TriggerBinding<int>(Group, "selectWindMapHeight", map.SelectHeight));
            AddBinding(new TriggerBinding<int>(Group, "selectWindMapMode", map.SelectMapMode));
        }

        protected override void OnDestroy()
        {
#if TESTCONTROL
            StopScreenDiary();
            if (this is ForecastScreenProbe || this is ForecastTurbineScreenProbe)
            {
                base.OnDestroy();
                return;
            }
            UnbindTestDiary();
#endif
            m_Tools.EventInfoviewChanged -= CloseForInfoview;
            m_WhatsNewZoomBarrier?.Dispose();
            ClearForecastSites();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
#if TESTCONTROL
            if (this is ForecastScreenProbe || this is ForecastTurbineScreenProbe)
                return;
            ResetScreenDiary();
#endif
            m_Loaded = false;
            CloseWindShadowNotice();
            CloseWindBalanceNotice();
            m_WindBalanceNoticePurpose = null;
            m_WindShadowNoticePending = m_WindShadowNoticeFailed = false;
            m_LoadedWindFrame = null;
#if TESTCONTROL
            ResetDiaryGrid();
            ResetDiaryBuildings();
            ResetDiaryEconomy();
#endif
            m_SolarOutlookFrame = null;
            m_PlacementReady = m_TurbineOutlookRequested = false;
            m_NextUpkeepRefresh = 0;
            m_LastRefresh = null;
            m_MapWindVersion = null;
            ClearForecastSites();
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
            m_UsualWindKey = null;
            ResetWindEvents();
            ResetWindTimeline();
            m_WeatherDeliveries.Reset(all: true);
            m_PanelOpen.Update(false);
            m_Forecast.Update(EmptyForecast);
            ClearAddOns();
            m_LastPublishedChart = null;
            m_ShortageNotice = m_BatteryNotice = default;
            ResetPowerForecast();
            UpdateForecastClockText();
            m_Notices.Clear();
            m_ActiveNotice = null;
            m_NoticeEnd = 0;
            m_Notice.Update(string.Empty);
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
#if TESTCONTROL
            if (this is ForecastScreenProbe || this is ForecastTurbineScreenProbe)
                return;
#endif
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
                QueueWindBalanceNotice(purpose);
            }
            RefreshWhatsNew();
        }

        internal void ResetWeatherHistory(bool rollback)
        {
            m_LastRefresh = null;
            m_SolarOutlookFrame = null;
            m_PlacementReady = false;
            m_WeatherDeliveries.Reset(all: rollback);
            m_Alerts.Clear();
            ResetWindEvents();
            ResetWindTimeline();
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
            m_Notices.RemoveAll(notice => rollback ? !notice.IsPriority : notice.Episode != null);
            try
            {
                if (m_ActiveNotice != null && (rollback ? !m_ActiveNotice.IsPriority : m_ActiveNotice.Episode != null))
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
            NoticeKind.Front or NoticeKind.Storm or NoticeKind.WindForecast or NoticeKind.StormForecast =>
                Localization.ForecastWarning("WeatherNoticeTitle"),
            NoticeKind.Snow or NoticeKind.InitialSnow => "Snowfall",
            NoticeKind.PowerShortage => "Power warning",
            NoticeKind.BatteryRunningLow => "Battery warning",
            NoticeKind.Failure => "Dynamic Wind & Solar",
#if TESTCONTROL
            NoticeKind.MapSurvey => "MAP SURVEY written",
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        private static bool NoticeEnabled(NoticeKind kind, Settings settings) => kind switch
        {
            NoticeKind.Front => settings.WeatherFronts && settings.ShowNotifications,
            NoticeKind.Storm => settings.StormControl && settings.ShowNotifications,
            NoticeKind.Snow or NoticeKind.InitialSnow => settings.SnowOnSolarPanels && settings.ShowNotifications,
            NoticeKind.WindForecast => settings.ForecastNotifications,
            NoticeKind.StormForecast => settings.StormControl && settings.ForecastNotifications,
            NoticeKind.PowerShortage or NoticeKind.BatteryRunningLow => settings.SmartWarnings && settings.ShowNotifications,
            NoticeKind.Failure => true,
#if TESTCONTROL
            NoticeKind.MapSurvey => true,
#endif
            _ => KeepUnmappedNotice(kind)
        };

        private static bool KeepUnmappedNotice(NoticeKind kind)
        {
            Mod.Log.Warn($"No settings rule for notice kind {kind}.");
            return true;
        }

        internal void ApplySettings(Settings settings)
        {
            m_NextForecastClimateCheck = 0;
            m_DetailsOpen.Update(settings.ForecastDetailsOpen);
            if (settings.WindBalance == WindBalanceMode.Classic)
                CloseWindBalanceNotice();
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
            ResetWindEvents();
            m_PowerRun = null;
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
#if TESTCONTROL
                if (kind == NoticeKind.MapSurvey)
                {
                    if (m_ActiveNotice != null)
                        m_Notices.Insert(0, m_ActiveNotice);
                    m_ActiveNotice = notice;
                    m_NoticeEnd = UnityEngine.Time.realtimeSinceStartupAsDouble + 20;
                    PublishNotice(notice);
                    return;
                }
#endif
                if (notice.IsPriority)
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
            int warnings = 0;
            foreach (var item in m_Notices)
                if (!item.IsPriority && item.Episode == null)
                    warnings++;
            if (warnings > 3)
                m_Notices.RemoveAt(m_Notices.FindIndex(item => !item.IsPriority && item.Episode == null));
        }

        private void ClearActiveNotice()
        {
#if TESTCONTROL
            if (!(this is ForecastScreenProbe))
                RecordScreenNotice(null, null);
#endif
            m_ActiveNotice = null;
            m_NoticeEnd = 0;
            m_Notice.Update(string.Empty);
        }

        private void PublishNotice(Notice notice)
        {
            string text = GameClock.UsesTwelveHours ? notice.TwelveHourText ?? notice.Text : notice.Text;
            if (text != m_Notice.value)
                m_Notice.Update(text);
#if TESTCONTROL
            if (!(this is ForecastScreenProbe))
                RecordScreenNotice(notice, text);
#endif
        }

        private void UpdateNotice()
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (m_ActiveNotice != null && now < m_NoticeEnd)
            {
                PublishNotice(m_ActiveNotice);
                return;
            }
            while (m_Notices.Count > 0)
            {
                var notice = m_Notices[0];
                m_Notices.RemoveAt(0);
                if (notice.Episode != null && (notice.Episode.Delivered(notice.Stage) || notice.Episode.Eligible(
                    WeatherMinute(m_Simulation.frameIndex / (double)WindSystemExtension.FramesPerDay), NotificationLead) != notice.Stage))
                    continue;
                m_ActiveNotice = notice;
                PublishNotice(notice);
                m_NoticeEnd = now + NoticeSeconds;
                if (notice.Kind == NoticeKind.PowerShortage)
                    m_ShortageNotice.Shown = true;
                else if (notice.Kind == NoticeKind.BatteryRunningLow)
                    m_BatteryNotice.Shown = true;
                if (notice.Episode != null)
                {
                    notice.Episode.Deliver(notice.Stage);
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
            bool turbinesRefreshed = m_TurbineSystem.RefreshWindForUI(settings);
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
            UpdateWindBalanceNotice(settings);
#if TESTCONTROL
            if (turbinesReady)
            {
                m_TurbineSystem.PollWindSummary();
                m_TurbineSystem.PollStormBatteryLog();
            }
#endif
            if (!FeatureFailures.Disabled(Feature.Forecast))
            {
                try
                {
                    if (turbinesReady)
                    {
                        AdvanceForecastSites(settings);
                        UpdateForecast(settings);
                    }
                    UpdateForecastClockText();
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
            PollScreenDiary(settings, turbinesReady);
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
            m_Notices.RemoveAll(notice => notice.Episode != null);
            cleanup.Run("forecast data", () => m_Forecast.Update(EmptyForecast), error => FeatureFailures.Record(Feature.Forecast, error));
            cleanup.Run("forecast panel", () => m_PanelOpen.Update(false), error => FeatureFailures.Record(Feature.Forecast, error));
            if (noticeFailed || m_ActiveNotice?.Episode != null || m_ActiveNotice?.IsSmartWarning == true)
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
            bool placement = m_TurbineOutlookRequested;
            m_TurbineOutlookRequested = false;
#if !TESTCONTROL
            if (m_LastRefresh.HasValue && !open && !placement && m_Forecast.observerCount == 0 && !settings.ForecastNotifications &&
                !settings.ShowNotifications && !m_TurbineSystem.HasStormLimits)
                return;
#endif

            uint frame = m_Simulation.frameIndex;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            bool fixedDaylight = HasFixedDaylight;
            float? foreignCloudOverride = m_Weather.ForeignCloudOverride;
            var foreignWeather = m_Weather.ForeignWeather;
            bool mixedOutputFailed = m_TurbineSystem.MixedOutputFailed;
            bool boostWind = m_TurbineSystem.PowerBoostEnabled(settings);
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
                ResetWindEvents();
                ResetPowerForecast();
                m_Restarts.Clear();
                RefreshForecastNotices(settings);
                PublishEmpty(false, fixedDaylight);
                return;
            }
            clock = math.frac(clock);
            double day = frame / (double)WindSystemExtension.FramesPerDay;
            long runIndex = ForecastRun.IndexAt(day, clock);
            bool clockJumped = ObserveWind(frame, clock);
            bool powerAssetsChanged = PowerAssetsChanged(now, frame);
            bool forceRefresh = clockJumped || m_RefreshOnOpen || powerAssetsChanged || fixedDaylight != m_FixedDaylight ||
                boostWind != m_BoostWind || (boostWind && mixedOutputFailed != m_MixedOutputFailed);
            if (!forceRefresh && (!placement || m_PlacementReady) && !localeChanged &&
                runIndex == m_Run.Index && day < m_NextFrontStart &&
                (!open || now < m_NextOpenRefresh || foreignWeather.Equals(m_ForeignWeather)) &&
                Nullable.Equals(foreignCloudOverride, m_ForeignCloudOverride) && mixedOutputFailed == m_MixedOutputFailed &&
                snowEnabled == m_ForecastSnowEnabled && plantTrackingEnabled == m_ForecastPlantTrackingEnabled &&
                m_LastRefresh.HasValue &&
                (open ? now < m_NextOpenRefresh :
                    frame - m_LastRefresh.Value < ClosedRefreshFrames))
            {
                RefreshPowerForecast(settings, open, frame, day, clock, force: false);
                return;
            }

            m_WindStrength = m_Weather.Strength;
            if (!math.isfinite(m_WindStrength) || m_WindStrength <= 0f)
            {
                m_Restarts.Clear();
                m_Alerts.Clear();
                ResetWindEvents();
                ClearSmartWarnings();
                RefreshForecastNotices(settings);
                PublishEmpty(false, fixedDaylight);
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
            m_BoostWind = boostWind;
            m_ForecastSnowEnabled = snowEnabled;
            m_ForecastPlantTrackingEnabled = plantTrackingEnabled;
            if (localeChanged)
            {
                m_ModelLocale = locale;
                m_KnownModels.Clear();
            }
            long start = Stopwatch.GetTimestamp();
            Refresh(settings, open, placement, now,
                forceRefresh || m_PowerRun != runIndex);
            m_RefreshOnOpen = false;

            // The open panel follows the city every second. In very large cities it slows down to keep its cost negligible.
            double seconds = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
            m_NextOpenRefresh = now + math.clamp(seconds / MaxRefreshLoad, OpenRefreshSeconds, 5);
            if (open && m_CapacityWait.Deadline is double deadline && now < deadline)
                m_NextOpenRefresh = math.min(m_NextOpenRefresh, deadline);
        }

        private void Refresh(Settings settings, bool open, bool placement, double now, bool refreshPower)
        {
            m_PlacementReady = false;
            m_PlacementSampleCount = 0;
            m_DaysPerYear = m_Time.daysPerYear;
            m_ForecastWeather = new ForecastWeather(this, settings, m_ForeignCloudOverride);
            ReadUsualWind(settings);
            m_Latitude = math.radians(m_Planet.latitude);
            m_DayOfYear = m_Planet.dayOfYear;
            m_CurrentSolarLight = m_Weather.CurrentSolarLight(settings.SunTracking);
            m_CloudPenalty = ReadForecastCloudPenalty(settings);
            var map = WindSystemExtension.ReadWindMap(m_Wind);
            PreparePowerSamples(settings, open);
            bool hasRenewablePlants = ReadPlants(settings, map, open);
            PublishForecastSites();
            RefreshSnowOutlook(m_CitySnowOutlook, m_ForecastSnowEnabled && m_RatedSolar > 0, settings,
                m_ForecastWeather, m_Run, m_Day, m_Clock, m_Latitude, m_DayOfYear, m_DaysPerYear,
                m_FixedDaylight, m_CurrentSolarLight, m_CloudPenalty, math.max(1, m_PowerSampleEnd - m_Day));
            m_PreviousSnowHour = 0;

            m_Restarts.Clear();
            m_RefinedWeather.Clear();
            m_FirstChartHour = FirstForecastHour(m_Clock);
            bool fullWeather = open || settings.SmartWarnings ||
                (m_HasWeatherPowerAssets && (settings.ShowNotifications || settings.ForecastNotifications));
            double horizon = m_Day + (fullWeather ? 1 : BadgeLead / (double)ForecastWindEvents.MinutesPerDay);
            int hours = ScanAlerts(settings, horizon, open, placement, fullWeather);
            ReadWindEvents(map, hours);
            RefreshPowerForecast(settings, open, m_LastRefresh.Value, m_Day, m_Clock, refreshPower);
            m_NextFrontStart = double.PositiveInfinity;
            for (int i = 0; i < m_Alerts.Count; i++)
            {
                var alert = m_Alerts[i];
                if (alert.Kind == AlertKind.Front && alert.Front.RealStartDay > m_Day)
                    m_NextFrontStart = math.min(m_NextFrontStart, alert.Front.RealStartDay);
            }
            bool badge = m_HasWeatherPowerAssets && ForecastWindEvents.HasUpcoming(m_WeatherCandidates, m_WeatherMinute, BadgeLead);
            RefreshForecastNotices(settings);

            if (FeatureFailures.Disabled(Feature.Forecast))
                return;
            if (open)
                Publish(settings, map, badge, now, hasRenewablePlants);
            else
                PublishEmpty(badge, m_FixedDaylight);
            m_PlacementReady = placement && m_PlacementSampleCount > 0;
            if (m_PlacementReady)
                m_PlacementVersion++;
        }

        private void PublishEmpty(bool badge, bool fixedDaylight)
        {
            if (!badge && !fixedDaylight && m_WindNotice == null)
            {
                m_Forecast.Update(EmptyForecast);
                return;
            }

            m_ForecastJson.Clear();
            using var output = new StringWriter(m_ForecastJson, CultureInfo.InvariantCulture);
            using var json = new JsonTextWriter(output);
            json.WriteStartObject();
#if TESTCONTROL
            WriteScreenDiaryMarker(json);
#endif
            json.WritePropertyName("badge");
            json.WriteValue(badge);
            json.WritePropertyName("empty");
            json.WriteValue(true);
            json.WritePropertyName("fixedDaylight");
            json.WriteValue(fixedDaylight);
            json.WritePropertyName("exactMinute");
            json.WriteValue(m_Clock * 1440);
            WriteWindEvents(json, open: false);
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

            double clock =
#if TESTCONTROL
                m_ProbeHour?.Stamp.minute / 1440 ??
#endif
                math.frac((double)m_Time.normalizedTime);
            return math.isfinite(clock) ? ToClockMinute(clock + framesUntilRestart / (double)WindSystemExtension.FramesPerDay) : null;
        }

        private uint? m_LoadedWindFrame;
#if TESTCONTROL
        private uint m_LastWindCheck;
#endif

        private bool IsBuiltForecastSite(Entity entity) =>
            !EntityManager.HasComponent<Game.Objects.UnderConstruction>(entity) && !EntityManager.HasComponent<Destroyed>(entity);

#if TESTCONTROL
        private bool ReadPlants(Settings settings, NativeArray<Wind> map, bool open)
        {
            foreach (int _ in ReadPlantSteps(settings, map, open, sliced: false)) { }
            return m_ScreenHasRenewables;
        }

        private bool m_ScreenHasRenewables;

        private IEnumerable<int> ReadPlantSteps(Settings settings, NativeArray<Wind> map, bool open, bool sliced)
#else
        private bool ReadPlants(Settings settings, NativeArray<Wind> map, bool open)
#endif
        {
            if (open)
                BeginForecastRows();
#if TESTCONTROL
            if (!sliced)
#endif
                m_ForecastSites.Begin();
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
            m_OffWindCount = m_OffSolarCount = 0;
            m_DisconnectedWind = m_DisconnectedSolar = false;
            m_NowWind = m_NowSolar = 0;
            m_LiveWind = m_LiveSolar = default;
            m_LiveTurbines = m_LiveStopped = 0;
            m_UnknownNowWind = m_UnknownNowSolar = false;
            PreparePlantReads();
            bool local = m_TurbineSystem.LocalWindEnabled(settings);
            m_PredictShadow = local && settings.WindShadow;
            var terrain = m_PredictShadow ? m_TurbineSystem.ReadWakeTerrain() : default;
            m_PredictedFarm.Begin(WindFarm.UsesG45(settings));

            bool stormProtection = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            float cutOutMultiplier = stormProtection ? TurbineSystem.CutOutMultiplier(settings) : 0f;
#if TESTCONTROL
            float solarFraction = m_ProbeHour?.SolarFraction ?? (open ? m_Weather.ApplySolarCover(m_CurrentSun) : 0f);
#else
            float solarFraction = open ? m_Weather.ApplySolarCover(m_CurrentSun) : 0f;
#endif
            float transmission = open ? RelativeFactor(solarFraction, m_CurrentSun) : 1f;
            var (normalStrength, _) = WeatherModel.PrevailingWind(settings, m_ForecastWeather.SeasonalSample(), m_ForecastWeather.Balance);
#if TESTCONTROL
            using var liveProducers = sliced ? default : m_Producers.ToEntityArray(Allocator.Temp);
            var producers = sliced ? m_ProbeHour.Producers.AsArray() : liveProducers;
            int readFrame = UnityEngine.Time.frameCount;
#else
            using var producers = m_Producers.ToEntityArray(Allocator.Temp);
#endif
            // The wind in the save can come from another version or weather. The game replaces it every 512 frames.
            uint plantFrame =
#if TESTCONTROL
                m_ProbeHour?.Stamp.frame ??
#endif
                m_Simulation.frameIndex;
            m_LoadedWindFrame ??= plantFrame;
            bool classic = settings.WindBalance == WindBalanceMode.Classic;
            bool liveMap = classic || plantFrame - m_LoadedWindFrame.Value >= 1024;
            bool hasRenewablePlants = false;
#if TESTCONTROL
            float3 windCheck = default;
#endif
            for (int plant = 0; plant < producers.Length; plant++)
            {
                var entity = producers[plant];
#if TESTCONTROL
                if (sliced && plant != 0)
                {
                    yield return 0;
                    if (UnityEngine.Time.frameCount != readFrame)
                    {
                        while (!m_ProbeHour.PlantReads.GetDependency().IsCompleted)
                            yield return -1;
                        readFrame = UnityEngine.Time.frameCount;
                        PreparePlantReads();
                        terrain = m_PredictShadow ? m_TurbineSystem.ReadWakeTerrain() : default;
                    }
                    if (!EntityManager.HasComponent<PrefabRef>(entity) || !EntityManager.HasComponent<ElectricityProducer>(entity))
                        continue;
                }
                var observedAssets = m_ProbeHour?.Assets ?? m_PreviousPowerAssetStates;
                bool known = observedAssets.TryGetValue(entity, out var state);
#else
                bool known = m_PreviousPowerAssetStates.TryGetValue(entity, out var state);
#endif
                bool pending = known && state.Pending;
                if (pending && (!open || hasRenewablePlants))
                    continue;
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                bool hasWind = UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out WindPoweredData windData);
                bool hasSolar = UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out SolarPoweredData solarData);
                // Include renewable buildings in the panel's presence check while their grid observations settle.
                hasRenewablePlants |= hasWind || hasSolar;
                if (pending)
                    continue;
                bool inactive = known ? state.Inactive : PowerBuildingInactive(entity);
                bool disconnected = !inactive && (known ? !state.ProducerConnected :
                    m_TurbineSystem.ReadDisconnectionStatus(entity) != null);
                int ratedWind = math.max(0, windData.m_Production);
                int ratedSolar = math.max(0, solarData.m_Production);
                bool boostWind = m_BoostWind && !(m_MixedOutputFailed && ratedSolar > 0);
                float3 sitePosition = ratedWind > 0 && EntityManager.HasComponent<Transform>(entity)
                    ? EntityManager.GetComponentData<Transform>(entity).m_Position : new float3(float.NaN);
                var heights = ratedWind > 0
                    ? m_TurbineSystem.SiteSpeedMultipliers(entity, prefab, settings.HubHeight) : default;
#if TESTCONTROL
                if (!sliced)
#endif
                if (ratedWind > 0 && IsBuiltForecastSite(entity))
                    RecordForecastSite(entity, prefab, sitePosition, windData, heights, boostWind);
                if (inactive && !open)
                    continue;
                bool showTurbine = open && ratedWind > 0;
                var upgrades = showTurbine || (ratedSolar > 0 && (open || settings.SunTracking))
                    ? m_TurbineSystem.ReadSolarUpgrades(entity, prefab, includeWind: showTurbine) : default;
                long installedWind = ratedWind + upgrades.InactiveWindRating;
                long installedSolar = showTurbine ? upgrades.InstalledSolar : 0;
                long solarMaximum = math.max(ratedSolar, upgrades.InstalledSolar);
                if (open && solarMaximum > 0)
                {
                    if (inactive || ratedSolar == 0)
                        m_OffSolarCount++;
                    bool turbine = ratedWind > 0;
                    int trackedRating = turbine ? m_TurbineSystem.TrackedAssistRating(settings, upgrades)
                        : m_ForecastPlantTrackingEnabled ? upgrades.PlantRating : 0;
                    m_InstalledSolar += solarMaximum;
                    m_PossibleSolar += ClearSolarOutput(solarMaximum, m_CurrentSolarLight, trackedRating, turbine);
                }
                Model model = null;
                if (showTurbine)
                {
                    model = ReadModel(prefab);
                    model.Count++;
                    model.Rated += ratedWind;
                    if (solarMaximum > 0)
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
                            m_OffWindCount++;
                            model.Status |= TurbineStatus.SwitchedOff;
                            if (EntityManager.HasComponent<Transform>(entity))
                            {
                                float wind = math.length(WindSystemExtension.MeasureWindVector(sitePosition, map));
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
                    ?
#if TESTCONTROL
                        m_ProbeHour?.SiteWeather.Storm(entity) ??
#endif
                        m_TurbineSystem.GetStormState(entity) : TurbineSystem.StormState.Running;
                float efficiency = ReadEfficiency(EntityManager, entity, false, m_TurbineSystem);
                double windCapacity = ratedWind * (double)efficiency;
                double solarCapacity = ratedSolar * (double)efficiency;
                bool snow = ratedSolar > 0 && m_TurbineSystem.PanelSnowEnabled(settings, ratedWind > 0);
                float3 position = ratedWind == 0 && snow && EntityManager.HasComponent<Transform>(entity)
                    ? EntityManager.GetComponentData<Transform>(entity).m_Position : sitePosition;
                float snowCover = snow ?
#if TESTCONTROL
                    m_ProbeHour?.SiteWeather.Snow(entity) ??
#endif
                    m_TurbineSystem.ReadPanelSnow(entity, ratedWind > 0) : 0f;
                float snowHeight = snow ? m_Weather.SnowHeightCorrection(position.y) : 0f;
                int tracked = m_ForecastPlantTrackingEnabled ? math.min(upgrades.PlantRating, ratedSolar) : 0;
                float2 siteWind = ratedWind > 0 ? WindSystemExtension.MeasureWindVector(position, map) : new float2(float.NaN);
                float measuredWind = math.length(siteWind);
                var localWind =
#if TESTCONTROL
                    m_ProbeHour?.SiteWeather.Wind(entity, measuredWind) ??
#endif
                    m_TurbineSystem.GetLocalWind(entity, measuredWind);
                if (!boostWind)
                    localWind = localWind.WithoutBoost();
                if (open)
                {
                    var producer =
#if TESTCONTROL
                        sliced ? m_ProbeHour.ProducerValues[plant] :
#endif
                        EntityManager.GetComponentData<ElectricityProducer>(entity);
                    float windFraction = localWind.Fraction(windData.m_MaximumWind);
                    var (wind, solar, _, chargeable) = m_TurbineSystem.ReadCurrentOutput(entity, producer, ratedWind, ratedSolar,
                        windFraction, efficiency, storm, m_CurrentSun, solarFraction, disconnected);
                    if (!disconnected)
                        ReadLiveOutput(entity, model, windData, ratedWind, ratedSolar, localWind, storm, windCapacity, solarCapacity,
                            tracked, snowCover, transmission);
                    else
                    {
                        m_DisconnectedWind |= ratedWind > 0;
                        m_DisconnectedSolar |= ratedSolar > 0;
                    }
                    double supplied = gridConnected ? math.clamp((double)producerEdge.m_Flow, 0, chargeable) : 0;
                    // Split the power that reached the grid using the plant's live production mix.
                    double suppliedSolar = supplied > 0 && ratedWind > 0 && ratedSolar > 0 && wind + solar > 0
                        ? supplied * (solar / (wind + solar)) : 0;
                    m_MoneyPlants.Add((entity, prefab, supplied, suppliedSolar, installedWind, installedSolar));
                    // The paused estimate is for display. Sales use the measured output above.
                    if (!classic && ratedWind > 0 &&
#if TESTCONTROL
                        (m_ProbeHour?.Stamp.paused ?? (m_Simulation.selectedSpeed == 0f)))
#else
                        m_Simulation.selectedSpeed == 0f)
#endif
                        (wind, solar, _, _) = m_TurbineSystem.ReadCurrentOutput(entity, producer, ratedWind, ratedSolar,
                            windFraction, efficiency, storm, m_CurrentSun, solarFraction, disconnected, estimatePausedWind: true);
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
                    float2 referenceWind = math.all(math.isfinite(position))
                        ? m_Weather.ReadSiteWind(position, settings.DynamicWind).Wind : new float2(float.NaN);
                    float liveWind = math.isfinite(measuredWind) && measuredWind >= 0f ? measuredWind / m_WindStrength : float.NaN;
                    float baseWind = liveMap ? liveWind : math.length(referenceWind);
#if TESTCONTROL
                    if (liveMap && math.isfinite(liveWind) && math.all(math.isfinite(referenceWind)))
                        windCheck += new float3(liveWind, math.length(referenceWind), 1f);
#endif
                    if (gridConnected)
                    {
                        var normal = new TurbineWind(baseWind * normalStrength, localWind.Deficit, 0f,
                            localWind.Difference, boostWind, WindFarm.UsesG45(settings));
                        double output = windCapacity * normal.Fraction(windData.m_MaximumWind);
                        if (math.isfinite(output))
                            m_NormalWind += math.max(0, output);
                    }
                    bool baseTurbine = EntityManager.HasComponent<WindPoweredData>(prefab);
                    float cutOut = cutOutMultiplier > 0f && baseTurbine
                        ? EntityManager.GetComponentData<WindPoweredData>(prefab).m_MaximumWind * cutOutMultiplier : 0f;
                    if (open)
                        ReadForecastWind(entity, windData, localWind, cutOut, heights, !disconnected, windCapacity);
                    if (m_PredictShadow)
                    {
                        var dimensions = baseTurbine ? m_TurbineSystem.WakeDimensions(entity, prefab) : (0f, 0f);
                        var wakePosition = TurbineSystem.AtTerrain(position, ref terrain);
                        m_PredictedFarm.Add(new WindFarm.Site(entity, wakePosition, dimensions,
                            liveMap ? siteWind : referenceWind, liveMap ? WindDirectionChange : 0f));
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
                        Gust = localWind.Gust,
                        Deficit = m_PredictShadow ? localWind.Deficit : 0f,
                        CutOut = cutOut,
                        RestartWind = TurbineSystem.RestartWind(cutOut),
                        RatedPower = ratedWind,
                        RatedSolar = ratedSolar,
                        TrackedSolarShare = TurbineSystem.TrackingShare(m_TurbineSystem.TrackedAssistRating(settings, upgrades), ratedSolar),
                        SnowCover = snowCover,
                        SnowHeightCorrection = snowHeight,
                        Efficiency = efficiency,
                        ChargeWeather = m_SampleBatterySun && !classic && gridConnected && efficiency > 0f &&
                            math.isfinite(efficiency) && EntityManager.HasComponent<Battery>(entity)
                            ? CollectWindBatterySamples(entity) : null,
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
                        m_SnowSolarPlants.Add((solarCapacity,
                            TurbineSystem.TrackingShare(tracked, ratedSolar), snowCover, snowHeight, gridConnected));
                    else
                    {
                        AccumulateSolarCapacity(ref (gridConnected ? ref m_GridSolarCapacity : ref m_OffGridSolarCapacity),
                            (ratedSolar - tracked) * (double)efficiency, tracked * (double)efficiency);
                    }
                }
            }
#if TESTCONTROL
            if (!(this is ForecastScreenProbe) && windCheck.z > 0f && m_Simulation.frameIndex - m_LastWindCheck >= 10923)
            {
                m_LastWindCheck = m_Simulation.frameIndex;
                Mod.Log.Info(FormattableString.Invariant($"Test control | site wind check | turbines={windCheck.z:F0}, live/strength={windCheck.x / windCheck.z:F3}, ") +
                    FormattableString.Invariant($"yearly reference={windCheck.y / windCheck.z:F3}, ratio={windCheck.x / windCheck.y:F3}, ") +
                    FormattableString.Invariant($"strength={m_WindStrength:F3}, direction change={m_Weather.DirectionChange:F0}"));
            }
#endif
            if (m_PredictShadow)
            {
                m_PredictedFarm.Update();
                if (m_PredictedWakeActivity.Length < m_Turbines.Count)
                    Array.Resize(ref m_PredictedWakeActivity, m_Turbines.Count);
            }
            else
                m_PredictedFarm.Clear();
#if TESTCONTROL
            m_ScreenHasRenewables = hasRenewablePlants;
#else
            return hasRenewablePlants;
#endif
        }

        private void PreparePlantReads()
        {
            m_Producers.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<Efficiency>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            EntityManager.CompleteDependencyBeforeRO<WindPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<SolarPoweredData>();
            EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            EntityManager.CompleteDependencyBeforeRO<Transform>();
        }

        private static void AccumulateSolarCapacity(ref (double Fixed, double Tracked) capacity, double fixedPower, double tracked)
        {
            capacity.Fixed += fixedPower;
            capacity.Tracked += tracked;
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

            return ReadEfficiency(entities.GetBuffer<Efficiency>(entity, true).AsNativeArray(), entity, turbines, excludedFactor);
        }

        internal static float ReadEfficiency(NativeArray<Efficiency> factors, Entity entity, TurbineSystem turbines,
            EfficiencyFactor? excludedFactor = null)
        {
            // Replace the mod's combined wind/storm factor with the original factor.
            // Keep the remaining building factors, including the service budget.
            float combined = 1f;
            bool unknown = false;
            foreach (var factor in factors)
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

        private uint ForecastWindFrame =>
#if TESTCONTROL
            m_ProbeHour?.LastWindFrame ??
#endif
            m_Weather.LastWindFrame;

        private float WindDirectionChange =>
#if TESTCONTROL
            m_ProbeHour?.Direction ??
#endif
            m_Weather.DirectionChange;

        private float ReadWindStrength(Settings settings, long windFrame) => windFrame == ForecastWindFrame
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
            long sinceWindUpdate = crossing - ForecastWindFrame;
            long updates = (long)Math.Ceiling(sinceWindUpdate / (double)interval);
            return m_TurbineSystem.WindReadFrame(ForecastWindFrame + updates * interval);
        }

        private PowerSample Sample(Settings settings, double day, long frame, bool detail, bool outputRange,
            long previousFrame, bool placement = false, bool explain = false, bool weatherHour = false, int powerSample = -1)
        {
            double offset = day - m_Day;
            double snowHour = offset * 24;
            var weather = m_ForecastWeather.Sample(settings, m_Run, day, offset, out float cover, out var clouds);
            bool now = day == m_Day;
            float strength = now ? m_WindStrength : weather.Strength;
            long windFrame = m_TurbineSystem.WindFrameAtRead(frame);
            long readFrame = m_TurbineSystem.WindReadFrame(windFrame);
            bool futureRead = (m_Turbines.Count > 0 || placement) && settings.StormControl &&
                !FeatureFailures.Disabled(Feature.Storm) && readFrame > FrameAt(m_Day);
            bool predictRead = futureRead && windFrame != ForecastWindFrame;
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
            var windStep = new WindForecastStep(strength, stormStrength, angle, windFrame, readFrame,
                futureRead, m_BoostWind, WindFarm.UsesG45(settings));
            var result = new PowerSample
            {
                Weather = weather, WindStep = windStep, Sun = light.Fixed,
                BatterySun = light.Fixed * transmission, ShadowLoss = double.NaN
            };
            if (weatherHour && clouds.Front > 0 && math.isfinite(cover))
            {
                float withoutFront = math.saturate(math.saturate(clouds.Background) + clouds.Shift);
                result.FrontCloudEffect = cover - m_Run.CloudCover(day, withoutFront, m_Run.Weight(day));
            }
            var geometry = m_PredictShadow && !now ? m_PredictedFarm.Forecast(angle) : null;
            float shadowStrength = WindFarm.Strength(settings);
            OutputWeather windWeather = default, solarWeather = default;
            bool readShadow = weatherHour && m_PredictShadow && m_Turbines.Count > 1;
            var referenceGeometry = readShadow && WindFarm.UsesG45(settings)
                ? geometry ?? m_PredictedFarm.Forecast(WindDirectionChange) : null;
            if (referenceGeometry != null && m_ReferenceWakeActivity.Length < m_Turbines.Count)
                Array.Resize(ref m_ReferenceWakeActivity, m_Turbines.Count);
            var order = (geometry ?? referenceGeometry)?.Order;
            double unshadedAtUsualWind = 0, shadedAtUsualWind = 0;
            for (int step = 0; step < m_Turbines.Count; step++)
            {
                int i = order?[step] ?? step;
                var turbine = m_Turbines[i];
                float referenceAmbient = turbine.BaseWind * m_UsualWindStrength;
                float referenceDeficit = 0f;
                if (referenceGeometry != null)
                {
                    referenceDeficit = referenceGeometry.Deficit(i, m_ReferenceWakeActivity, shadowStrength);
                    float speed = referenceAmbient * (1f - referenceDeficit);
                    float activity = turbine.CutOut > 0f ? TurbineSystem.StormThrottle(speed, turbine.CutOut) : 1f;
                    m_ReferenceWakeActivity[i] = turbine.Efficiency != 0f && referenceAmbient > 0f && turbine.RatedWind > 0f
                        ? WindFarm.WakeActivity(activity, referenceAmbient, turbine.RatedWind, true) : 0f;
                }
                float deficit = geometry?.Deficit(i, m_PredictedWakeActivity, shadowStrength) ?? turbine.Deficit;
                var wind = windStep.Wind(turbine, deficit, now && m_BoostWind ? turbine.Gust : 0f);
                bool mixedFallback = m_MixedOutputFailed && turbine.RatedSolar > 0;
                if (mixedFallback)
                    wind = wind.WithoutBoost();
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
                        ? TurbineSystem.WakeActivity(turbine.Storm, wind.Ambient, turbine.RatedWind, wind.G45) : 0f;
                turbine.Deficit = deficit;
                if (turbine.Disconnected)
                {
                    m_Turbines[i] = turbine;
                    continue;
                }
                if (predictStorm)
                {
                    if (weatherHour && turbine.Efficiency > 0f)
                        result.AtCutOut |= turbine.BaseWind * stormStrength * (1f - deficit) >= turbine.CutOut;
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
                if (readShadow && turbine.Efficiency > 0f && math.isfinite(turbine.BaseWind))
                {
                    // Hold speed fixed so a change in the percentage measures the wake
                    // associated with direction, rather than a change in overall speed.
                    var reference = new TurbineWind(referenceAmbient, referenceGeometry != null ? referenceDeficit : deficit, 0,
                        turbine.Difference, m_BoostWind && !mixedFallback, wind.G45);
                    double capacity = turbine.RatedPower * (double)turbine.Efficiency;
                    unshadedAtUsualWind += capacity * reference.UnshadedFraction(turbine.RatedWind);
                    shadedAtUsualWind += capacity * reference.Fraction(turbine.RatedWind);
                }
                if (math.isfinite(generation))
                {
                    result.Wind += generation;
                    float withoutStorm = stormFactor != 1f && turbine.GridConnected
                        ? Known(WindGeneration(turbine, fraction, 1f)) ?? generation : generation;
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
                double solarGeneration = 0;
                if (turbine.RatedSolar > 0)
                {
                    // Ordinary efficiency applies to both sources on a mixed plant.
                    float solarFactor = mixedFallback ? stormFactor * wind.OutputFactor(turbine.RatedWind) : 1f;
                    if (solarFactor != 0f)
                    {
                        float sun = mixedFallback && m_BoostWind ? light.Fixed : light.Combined(turbine.TrackedSolarShare, turbine: true);
                        float snowFactor = mixedFallback ? 1f : SolarSnow.Factor(turbine.SnowCover);
                        solarGeneration = AddSolar(ref result, turbine.RatedSolar * (double)turbine.Efficiency * solarFactor,
                            sun, transmission, snowFactor, turbine.GridConnected, explain, ref solarWeather);
                    }
                }
                if (powerSample >= 0 && turbine.ChargeWeather != null)
                    turbine.ChargeWeather[powerSample] = (float)((generation + solarGeneration) /
                        ((turbine.RatedPower + (double)turbine.RatedSolar) * turbine.Efficiency));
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
            if (readShadow && unshadedAtUsualWind > 0)
                result.ShadowLoss = TurbineWind.ShadowImpact(unshadedAtUsualWind, shadedAtUsualWind);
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

        private static double AddSolar(ref PowerSample sample, double capacity, float sun, float transmission, float snow,
            bool gridConnected, bool explain, ref OutputWeather weather)
        {
            float sunlight = sun * snow;
            if (explain && math.isfinite(capacity) && math.isfinite(sun))
                weather.Add(capacity, sun, Known(transmission) ?? 1f, snow);
            if (capacity == 0 || sunlight == 0f)
                return 0;

            double unclouded = capacity * sunlight;
            double power = unclouded * transmission;
            if (!math.isfinite(power))
            {
                sample.UnknownSolar = true;
                sample.UnknownGrid |= gridConnected;
                return double.NaN;
            }
            sample.Solar += power;
            if (gridConnected)
            {
                sample.GridSolar += power;
                sample.GridUncloudedSolar += unclouded;
            }
            return power;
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

        private (double Hours, int? Sunrise, int? Sunset) ReadDaylight(double dayOffset = 0) =>
            ReadDaylight(m_FixedDaylight, m_CurrentSolarLight, m_Latitude, m_DayOfYear, m_DaysPerYear, dayOffset);

        private static (double Hours, int? Sunrise, int? Sunset) ReadDaylight(bool fixedDaylight, SolarLight light,
            float latitude, float dayOfYear, int daysPerYear, double dayOffset = 0)
        {
            if (fixedDaylight)
                return (light.Fixed > 0f ? 24 : 0, null, null);
            if (!math.isfinite(latitude) || !math.isfinite(dayOfYear) || daysPerYear <= 0)
                return (double.NaN, null, null);
            var (centre, amplitude) = SunElevation(latitude, dayOfYear + dayOffset * 365 / daysPerYear);
            amplitude = math.max(0, amplitude);
            if (centre + amplitude <= 0)
                return (0, null, null);
            if (centre - amplitude >= 0)
                return (24, null, null);

            double halfDay = math.acos(-centre / amplitude) / (2 * math.PI_DBL);
            return (48 * halfDay, (int)math.round((0.5 - halfDay) * 1440),
                (int)math.round((0.5 + halfDay) * 1440));
        }

#if TESTCONTROL
        private int ScanAlerts(Settings settings, double horizon, bool open, bool placement, bool fullWeather)
        {
            foreach (int _ in ScanAlertSteps(settings, horizon, open, placement, fullWeather, sliced: false)) { }
            return m_ScreenScanHours;
        }

        private IEnumerable<int> ScanAlertSteps(Settings settings, double horizon, bool open, bool placement,
            bool fullWeather, bool sliced)
#else
        private int ScanAlerts(Settings settings, double horizon, bool open, bool placement, bool fullWeather)
#endif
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
            double scanEnd = math.max(m_PowerSampleEnd, fullWeather || placement ? ChartDay(ChartSteps - 1) : horizon);
            int weatherHours = 0;
            long previousFrame = FrameAt(m_Day);
            long previousReadFrame = m_TurbineSystem.WindReadFrame(m_TurbineSystem.WindFrameAtRead(FrameAt(m_Day)));
            m_LowWindStrength = m_HighWindStrength = m_WindStrength;
            for (int i = 0; i < MaxScanSamples; i++)
            {
#if TESTCONTROL
                if (sliced && i != 0)
                    yield return 0;
#endif
                long frame = FrameAt(day);
                bool outputRange = open && day <= horizon;
                bool weatherHour = day == chartDay && (fullWeather || day - ChartStep < horizon);
                bool samplePower = m_ReadPower && day <= m_PowerSampleEnd;
                var sample = Sample(settings, day, frame, open && day <= horizon, outputRange, previousFrame, placement,
                    explain: open && day == chartDay, weatherHour: weatherHour || i == 0,
                    powerSample: samplePower ? m_PowerSamples.Count : -1);
                if (i == 0)
                    m_ChartStart = sample;
                if (samplePower)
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
                    if (weatherHour)
                    {
                        m_ChartSamples[chartIndex] = sample;
                        if (day - ChartStep < horizon - 1e-8)
                            weatherHours++;
                    }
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
                        }
                    }

                    double alertEnd = math.min(next, horizon);
                    if (storm != null)
                    {
                        if (storm.ShutdownStart.HasValue && !storm.ShutdownEnd.HasValue && sample.Stopped == 0)
                            storm.ShutdownEnd = sample.LastRestartFrame is long restartFrame
                                ? math.clamp(restartFrame / (double)WindSystemExtension.FramesPerDay, storm.ShutdownStart.Value, day)
                                : day;
                        if (storm.ShutdownEnd is double recovered && sample.Stopped > 0)
                        {
                            storm.End = recovered;
                            FinishStorm(storm, open);
                            storm = null;
                        }
                    }
                    if (sample.StormLimited && (storm != null || day < horizon))
                    {
                        if (storm == null)
                        {
                            long readFrame = m_TurbineSystem.WindReadFrame(m_TurbineSystem.WindFrameAtRead(frame));
                            double start = readFrame > previousReadFrame
                                ? math.max(m_Day, readFrame / (double)WindSystemExtension.FramesPerDay) : day;
                            storm = AddAlert(AlertKind.Storm, start);
                            if (open)
                            {
                                foreach (var model in m_Models)
                                    model.PeakStopped = 0;
                            }
                        }
                        if (sample.Stopped > 0 && !storm.ShutdownStart.HasValue)
                        {
                            storm.ShutdownStart = day;
                            if (sample.StormFront is WeatherModel.Front stormFront)
                            {
                                storm.FrontSlot = stormFront.Slot;
                                storm.Front = stormFront;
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
#if TESTCONTROL
            m_ScreenScanHours = weatherHours;
#else
            return weatherHours;
#endif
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
            alert.PeakStopped = 0;
            alert.ShutdownStart = alert.ShutdownEnd = null;
            alert.FrontSlot = null;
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

        private static string ClockText(int clockMinute) => ForecastWindEvents.Clock(clockMinute);

        private void UpdateForecastClockText()
        {
            // The forecast JSON is also used in diagnostics. Publish display text independently
            // so changing the clock format does not have to renew either forecast.
            (string Weather, string Shortage, string Battery) text = GameClock.UsesTwelveHours
                ? (m_WindNoticeTwelveHourText, m_ShortageTwelveHourText, m_BatteryTwelveHourText) : default;
            if (text == m_DisplayedForecastClockText)
                return;
            m_ForecastClockText.Update(text == default ? "{}" :
                JsonConvert.SerializeObject(new { weather = text.Weather, shortage = text.Shortage, battery = text.Battery }));
            m_DisplayedForecastClockText = text;
        }

        internal void RefreshForecastOnWeatherChange() => m_LastRefresh = null;

        private void Publish(Settings settings, NativeArray<Wind> map, bool badge, double now, bool hasRenewablePlants)
        {
#if TESTCONTROL
            var (fee, importPrice, exportPrice) = m_ProbeHour?.Prices ?? ReadForecastPrices();
#else
            var (fee, importPrice, exportPrice) = ReadForecastPrices();
#endif
            var (speed, heading) = CurrentMapWind(map);
            m_ForecastJson.Clear();
            using var output = new StringWriter(m_ForecastJson, CultureInfo.InvariantCulture);
            using var json = new JsonTextWriter(output);
            json.WriteStartObject();
#if TESTCONTROL
            WriteScreenDiaryMarker(json);
#endif
            json.WritePropertyName("badge");
            json.WriteValue(badge);
            bool empty = m_RatedWind == 0 && m_RatedSolar == 0 && m_OffWind == 0 && m_OffSolar == 0;
            json.WritePropertyName("empty");
            json.WriteValue(empty);
            json.WritePropertyName("capacityPending");
            json.WriteValue(m_CapacityWait.Update(now, empty, hasRenewablePlants));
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
            json.WritePropertyName("windFrom");
            json.WriteValue(ForecastWindEvents.FromHeading(heading)?.ToString());
            json.WritePropertyName("clouds");
#if TESTCONTROL
            json.WriteValue(Known(m_ProbeHour?.Clouds ?? m_Weather.SolarClouds.Effective));
#else
            json.WriteValue(Known(m_Weather.SolarClouds.Effective));
#endif
            WriteMegawatts(json, "wind", m_UnknownNowWind ? null : m_NowWind);
            WriteMegawatts(json, "solar", m_UnknownNowSolar ? null : m_NowSolar);
            WriteMegawatts(json, "ratedWind", m_RatedWind + m_OffWind);
            WriteMegawatts(json, "ratedSolar", m_InstalledSolar);
            WriteMegawatts(json, "maxWind", m_LiveWind.Weather.Input);
            WriteMegawatts(json, "maxSolar", m_LiveSolar.Weather.Input);
            json.WritePropertyName("windOff");
            json.WriteValue(m_RatedWind == 0 && m_OffWind > 0);
            json.WritePropertyName("solarOff");
            json.WriteValue(m_RatedSolar == 0 && m_InstalledSolar > 0);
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
            json.WritePropertyName("nextSunrise");
            json.WriteValue(sunset.HasValue && m_Clock * 1440 >= sunset ? ReadDaylight(1).Sunrise : sunrise);
            WriteForecastRows(json);
            json.WriteEndObject();
            WriteForecastPrices(json, fee, importPrice, exportPrice);
            WriteCityTrade(json);
            WriteMoney(json, exportPrice);

            float baseSpeed = speed / m_WindStrength;
            var (prevailingStrength, prevailingDirection) = WeatherModel.PrevailingWind(settings, season, m_ForecastWeather.Balance);
#if TESTCONTROL
            float prevailingHeading = heading - (m_ProbeHour?.Direction ?? m_Weather.DirectionChange) + prevailingDirection;
#else
            float prevailingHeading = heading - m_Weather.DirectionChange + prevailingDirection;
#endif
            json.WritePropertyName("prevailing");
            json.WriteStartObject();
            json.WritePropertyName("speed");
            json.WriteValue(Known(baseSpeed * prevailingStrength));
            json.WritePropertyName("heading");
            json.WriteValue(Known(prevailingHeading));
            json.WritePropertyName("windFrom");
            json.WriteValue(ForecastWindEvents.FromHeading(prevailingHeading)?.ToString());
            json.WriteEndObject();
            WriteTurbineHeights(json, settings, map, speed, baseSpeed);

            json.WritePropertyName("chart");
            json.WriteStartArray();
            // Hold current non-weather generation steady while forecasting the renewables connected to the grid.
            for (int i = 0; i < ChartSteps; i++)
            {
                double to = ChartDay(i);
                var sample = m_ChartSamples[i];
                json.WriteStartObject();
                json.WritePropertyName("minute");
                json.WriteValue((m_FirstChartHour + i) * 60);
                WriteMegawatts(json, "wind", sample.UnknownWind ? null : sample.Wind);
                WriteMegawatts(json, "solar", sample.UnknownSolar ? null : sample.Solar);
                WriteMegawatts(json, "production", EstimateCityProduction(sample));
                WriteChartDemand(json, to);
                if (sample.MainCause != null)
                {
                    json.WritePropertyName("cause");
                    json.WriteValue(sample.MainCause);
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();

            WriteWindEvents(json, open: true);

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
                WriteMegawatts(json, "maxWind", model.MaxWind);
                if (model.SolarCount > 0)
                {
                    json.WritePropertyName("solarCount");
                    json.WriteValue(model.SolarCount);
                    WriteMegawatts(json, "solarNow", model.SolarNow);
                    WriteMegawatts(json, "solarRated", model.MaxSolar);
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
            m_LastPublishedChart = chart;
        }


        private void WriteTurbineHeights(JsonTextWriter json, Settings settings, NativeArray<Wind> map, float speed, float baseSpeed)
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
                double fraction;
                if (built)
                    fraction = model.Now / model.Rated;
                else if (m_BoostWind)
                    fraction = ReadMapPowerFraction(map, wind.m_MaximumWind,
                        stormProtection ? TurbineSystem.CutOutMultiplier(settings) : 0f);
                else
                {
                    fraction = TurbineSystem.WindFraction(speed, WindSystemExtension.ToKilometresPerHour(wind.m_MaximumWind));
                    if (stormProtection && math.isfinite(fraction))
                        fraction *= TurbineSystem.StormThrottle(speed,
                            WindSystemExtension.ToKilometresPerHour(TurbineSystem.CutOutWind(wind, settings)));
                }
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

        private static double ReadMapPowerFraction(NativeArray<Wind> map, float rated, float cutOutMultiplier)
        {
            if (!map.IsCreated)
                return double.NaN;

            var average = new WindOutputAverage();
            foreach (var cell in map)
            {
                float speed = math.length(cell.m_Wind);
                float fraction = RegionalWind.PowerFraction(speed, rated, cutOutMultiplier, boost: true);
                if (math.isfinite(fraction))
                    average.Add(fraction, speed);
            }
            return average.Output;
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
        internal static double ForecastHourDay(double day, double clock, int hour) => day + (hour / 24.0 - clock);
        private double ChartDay(int index) => ForecastHourDay(m_Day, m_Clock, m_FirstChartHour + index);

        private int ClockMinute(double day) => ToClockMinute(m_Clock + day - m_Day);

        private static int ToClockMinute(double clock) => (int)Math.Floor(clock * 1440 + 1e-8);

        private (float Speed, float Heading) CurrentMapWind(NativeArray<Wind> map)
        {
#if TESTCONTROL
            if (m_ProbeHour != null)
                return m_MapWind;
#endif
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

            float heading = ForecastWindEvents.ArrowHeading(direction.x, direction.y);
            return (WindSystemExtension.ToKilometresPerHour((float)(totalSpeed / measured)), heading);
        }

        private static float MinKnown(float current, float value) =>
            float.IsNaN(current) || float.IsNaN(value) ? float.NaN : math.min(current, value);

        private static float MaxKnown(float current, float value) =>
            float.IsNaN(current) || float.IsNaN(value) ? float.NaN : math.max(current, value);

        internal static double? Known(double value) => math.isfinite(value) ? value : null;
        internal static float? Known(float value) => math.isfinite(value) ? value : null;
        // The game stores power in units of 0.1 kW.
        internal const double UnitsPerMegawatt = 10000;

        private static void WriteMegawatts(JsonTextWriter json, string name, double? power)
        {
            json.WritePropertyName(name);
            json.WriteValue(power.HasValue ? Known(power.Value / UnitsPerMegawatt) : null);
        }
    }
}
