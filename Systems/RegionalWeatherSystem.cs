using System;
using Colossal.Serialization.Entities;
using DynamicWindSolar.Api;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal sealed partial class RegionalWeatherSystem : GameSystemBase
    {
        private const uint FramesPerHour = (uint)TimeSystem.kTicksPerDay / 24u;

        private SimulationSystem m_Simulation;
        private TimeSystem m_Time;
        private PlanetarySystem m_Planet;
        private ClimateSystem m_Climate;
        private PrefabSystem m_Prefabs;
        private WindSystemExtension m_Weather;
        private TurbineSystem m_Turbines;
        private EntityQuery m_ElectricityParameters, m_TimeData, m_TimeSettings;

        private bool m_Loaded, m_LoggedFailure, m_CalendarPending;
        private uint? m_LastFrame;
        private uint m_ClockMovedFrame, m_AttemptFrame;
        private double m_LastClock, m_NextRetry, m_NextForecastRetry;
        private (uint Frame, int Year, byte Month, byte Hour, byte Minute)? m_ClockOrigin;
        private int m_Hour;
        private float? m_RatedWind;
        private RegionalWeather.Series m_Published;
        private bool m_PublishedForecast;
        private (long Run, uint Seed, uint? Front, uint Script, Entity Climate, int DaysPerYear, float2 Location,
            float? CloudOverride, float? TimeOverride, bool FixedDaylight, bool ClockStopped,
            WindBalanceMode Balance, float TypicalWind, int Strength, bool Dynamic, int Variation, bool SeasonalWind,
            bool Fronts, int Uncertainty, float CutOut, bool Boost,
            bool SeasonalSun, bool FrontClouds, bool PassingClouds, bool EnhancedSolar, int CloudPenalty)? m_Inputs;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Time = World.GetOrCreateSystemManaged<TimeSystem>();
            m_Planet = World.GetOrCreateSystemManaged<PlanetarySystem>();
            m_Climate = World.GetOrCreateSystemManaged<ClimateSystem>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_ElectricityParameters = GetEntityQuery(ComponentType.ReadOnly<ElectricityParameterData>());
            m_TimeData = GetEntityQuery(ComponentType.ReadOnly<TimeData>());
            m_TimeSettings = GetEntityQuery(ComponentType.ReadOnly<TimeSettingsData>());
            m_Loaded = GameManager.instance is { } manager && manager.gameMode == GameMode.Game && !manager.isGameLoading;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            ResetCity();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Loaded = mode.IsGame();
        }

        protected override void OnStopRunning()
        {
            if (GameManager.instance?.gameMode != GameMode.Game || !Enabled)
                ResetCity();
            base.OnStopRunning();
        }

        protected override void OnDestroy()
        {
            ResetCity();
            base.OnDestroy();
        }

        private void ResetCity()
        {
            m_Loaded = m_LoggedFailure = false;
            m_LastFrame = null;
            m_ClockOrigin = null;
            m_CalendarPending = false;
            m_RatedWind = null;
            ClearSample();
        }

        private void ClearSample(bool frozen = false)
        {
            m_Inputs = null;
            m_Published = null;
            if (Mod.IsCurrentWorld(World))
                RegionalWeather.Clear(frozen);
        }

        protected override void OnUpdate()
        {
            if (!Mod.IsCurrentWorld(World))
                return;
            var manager = GameManager.instance;
            if (manager?.gameMode != GameMode.Game)
            {
                ResetCity();
                return;
            }
            if (!m_Loaded || manager.isGameLoading || Mod.Options == null)
            {
                ClearSample();
                return;
            }
            // A save puts the stock wind map back for a few frames. The published sample stays true meanwhile.
            if (m_Weather.SaveInProgress || (m_Weather.WindMapNeedsResume && m_Published != null && RegionalWeather.CurrentValid))
                return;

            uint frame = m_Simulation.frameIndex;
            double clock = m_Time.normalizedTime;
            if (!math.isfinite(clock))
            {
                m_LastFrame = null;
                ClearSample(SolarTracking.HasFixedDaylight);
                return;
            }

            clock = math.frac(clock);
            ObserveClock(frame, clock);
            bool clockStopped = frame - m_ClockMovedFrame >= WindSystemExtension.UpdateInterval;
            bool fixedDaylight = SolarTracking.HasFixedDaylight;
            bool calendarReady = ObserveCalendar(frame, fixedDaylight);
            bool canForecast = calendarReady && !clockStopped;
            bool frozen = clockStopped || fixedDaylight;
            var settings = Mod.Options;
            if (!m_Weather.HasRegionalWind(settings, frame))
            {
                ClearSample(frozen);
                return;
            }

            // Match the reader's clock-minute rounding, including at midnight.
            int hour = (int)(clock * 1440) / 60;
            double day = frame / (double)WindSystemExtension.FramesPerDay;
            long runIndex = ForecastRun.IndexAt(day, clock);
            float cutOut = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm)
                ? TurbineSystem.CutOutMultiplier(settings) : 0f;
            float? cloudOverride = m_Weather.ForeignCloudOverride;
            bool boost = m_Turbines.PowerBoostEnabled(settings);
            uint script = 0;
#if TESTCONTROL
            script = TestControl.WeatherRevision;
#endif
            var inputs = (runIndex, m_Weather.FrontSeed, m_Weather.RegionalFrontSlot, script, m_Climate.currentClimate,
                m_Time.daysPerYear, new float2(m_Planet.latitude, m_Planet.longitude), cloudOverride,
                m_Planet.overrideTime ? (float?)m_Planet.time : null, fixedDaylight, clockStopped,
                settings.WindBalance, m_Weather.TypicalWindKmH, settings.WindStrength, settings.DynamicWind, settings.WindVariation,
                settings.SeasonalWind, settings.WeatherFronts,
                settings.ForecastUncertainty, cutOut, boost,
                settings.SeasonalSunshine && !FeatureFailures.Disabled(Feature.Solar),
                !FeatureFailures.Disabled(Feature.FrontClouds), settings.PassingClouds && !FeatureFailures.Disabled(Feature.Solar),
                settings.EnhancedSolarLoss && !FeatureFailures.Disabled(Feature.Solar),
                settings.OvercastSolarLoss);

            bool rebuild = hour != m_Hour || !m_Inputs.HasValue || !m_Inputs.Value.Equals(inputs);
            bool currentValid = m_Published != null && RegionalWeather.CurrentValid;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            bool retryForecast = canForecast && currentValid && !m_PublishedForecast && now >= m_NextForecastRetry;
            // Refresh well before the reader's one-hour limit, counted from the wind frame the sample holds.
            if (!rebuild && !retryForecast && currentValid && frame - RegionalWeather.SampleFrame < FramesPerHour / 2)
                return;
            if (!rebuild && m_Published == null && frame - m_AttemptFrame < WindSystemExtension.UpdateInterval && now < m_NextRetry)
                return;

            m_Inputs = inputs;
            m_Hour = hour;
            m_AttemptFrame = frame;
            m_NextRetry = now + 1;
            try
            {
                Publish(settings, day, clock, runIndex, cloudOverride, cutOut, boost, fixedDaylight, frozen,
                    rebuild || !currentValid || retryForecast, canForecast);
            }
            catch (Exception error)
            {
                m_Published = null;
                RegionalWeather.Clear(frozen);
                LogFailure(error);
            }
        }

        private void LogFailure(Exception error)
        {
            if (m_LoggedFailure)
                return;
            m_LoggedFailure = true;
            Mod.Log.Warn($"Regional weather sample unavailable. {error}");
        }

        private void ObserveClock(uint frame, double clock)
        {
            if (!m_LastFrame.HasValue || frame < m_LastFrame.Value)
            {
                m_ClockMovedFrame = frame;
                ClearSample();
            }
            else if (clock != m_LastClock)
            {
                // Invalidate a clock jump within the same hour. Remove the normal drift and midnight wrap.
                double drift = clock - m_LastClock - (frame - m_LastFrame.Value) / (double)TimeSystem.kTicksPerDay;
                if (Math.Abs(drift - Math.Round(drift)) >= 1.0 / 1440)
                    m_Inputs = null;
                m_ClockMovedFrame = frame;
            }
            m_LastFrame = frame;
            m_LastClock = clock;
        }

        private bool ObserveCalendar(uint frame, bool fixedDaylight)
        {
            if (!m_TimeData.TryGetSingleton<TimeData>(out var time))
                return !m_CalendarPending;

            var origin = (time.m_FirstFrame, time.m_StartingYear, time.m_StartingMonth, time.m_StartingHour, time.m_StartingMinutes);
            if (m_ClockOrigin.HasValue && m_ClockOrigin.Value != origin)
            {
                m_CalendarPending = true;
                m_Inputs = null;
            }
            m_ClockOrigin = origin;
            if (!m_CalendarPending)
                return true;

            // TimeData can change before the simulation clock and rendered sun update.
            if (!m_TimeSettings.TryGetSingleton<TimeSettingsData>(out var settings) || settings.m_DaysPerYear <= 0)
                return false;
            double date = m_Time.GetTimeOfYear(settings, time, (double)(frame - time.m_FirstFrame));
            if (m_Time.year != m_Time.GetYear(settings, time) ||
                DateDistance(m_Time.normalizedDate) > 1.0 / (1440.0 * settings.m_DaysPerYear) ||
                (!fixedDaylight && DateDistance(m_Planet.normalizedDayOfYear) > 1.0 / (24.0 * settings.m_DaysPerYear)))
                return false;

            m_CalendarPending = false;
            m_Inputs = null;
            return true;

            double DateDistance(double current)
            {
                double difference = current - date;
                return Math.Abs(difference - Math.Round(difference));
            }
        }

        private void Publish(Settings settings, double day, double clock, long runIndex,
            float? cloudOverride, float cutOut, bool boost, bool fixedDaylight, bool frozen, bool rebuild, bool canForecast)
        {
            m_RatedWind ??= RegionalWind.ReferenceTurbine(m_Prefabs)?.m_MaximumWind;
            if (!m_RatedWind.HasValue || !m_Planet.SunLight.isValid)
            {
                m_Published = null;
                RegionalWeather.Clear(frozen);
                return;
            }

            float ratedWind = m_RatedWind.Value;
            float liveSun = ForecastSystem.ReadCurrentSun(m_Planet);
            float penalty = ForecastSystem.ReadForecastCloudPenalty(settings, m_ElectricityParameters);
            int daysPerYear = m_Time.daysPerYear;
            float latitude = math.radians(m_Planet.latitude), dayOfYear = m_Planet.dayOfYear;
            var values = new RegionalWeather.Series(rebuild ? null : m_Published);
            float usualSun = frozen ? SunAt(0) : liveSun;
            if (!WriteHour(0, m_Weather.Strength, liveSun, usualSun, m_Weather.SolarClouds.Effective))
            {
                m_Published = null;
                RegionalWeather.Clear(frozen);
                return;
            }

            bool forecastValid = rebuild ? canForecast && WriteForecast() : m_PublishedForecast;
            if (rebuild && canForecast && !forecastValid)
                m_NextForecastRetry = UnityEngine.Time.realtimeSinceStartupAsDouble + 1;
            m_Published = values;
            m_PublishedForecast = forecastValid;
            RegionalWeather.Publish(values, World.SequenceNumber, m_Weather.LastWindFrame, m_Hour, frozen, true, forecastValid);

            float SunAt(double offset) => SolarTracking.FromSine(
                ForecastSystem.ForecastSunSine(latitude, dayOfYear, clock, daysPerYear, offset)).Fixed;

            bool WriteHour(int i, float strength, float sun, float normalSun, float cover)
            {
                float rotorWind = RegionalWind.RotorWind(strength);
                float wind = RegionalWind.PowerFraction(rotorWind, ratedWind, cutOut, boost);
                float solar = WindSystemExtension.SolarFraction(sun, cover, penalty);
                float usual = WindSystemExtension.SolarFraction(normalSun, cover, penalty);
                if (!(wind >= 0f && wind <= 1f && solar >= 0f && solar <= 1f && usual >= 0f && usual <= 1f))
                    return false;
                values.Wind[i] = wind;
                values.Solar[i] = solar;
                values.SolarUsual[i] = usual;
                values.ForecastUncertainty[i] = 0f;
                values.WindLow[i] = values.WindHigh[i] = wind;
                values.SolarUsualLow[i] = values.SolarUsualHigh[i] = usual;
                values.StormCutout[i] = cutOut > 0f && rotorWind >= ratedWind * cutOut;
                return true;
            }

            bool WriteForecast()
            {
                try
                {
                    var weather = new ForecastSystem.ForecastWeather(m_Climate, m_Prefabs, m_Weather, daysPerYear,
                        settings, cloudOverride);
                    var run = new ForecastRun(runIndex, day, clock, m_Weather.FrontSeed, settings.ForecastUncertainty);
                    bool trial = weather.Balance.UsesTrialF(settings);
                    var fronts = PredictedFronts(run, weather.FrontClouds, trial);
                    float shutdown = ratedWind * cutOut;
                    float peak = ForecastBands.PeakWindSpeed(ratedWind, TurbineSystem.ThrottleStart(shutdown), shutdown);
                    Func<float, float> windPower = speed => RegionalWind.PowerFraction(speed, ratedWind, cutOut, boost);
                    Func<float, float, float, float> solarPower = WindSystemExtension.SolarFraction;
                    for (int i = 1; i < RegionalWeather.Hours; i++)
                    {
                        double target = ForecastSystem.ForecastHourDay(day, clock, m_Hour + i);
                        double offset = target - day;
                        var sample = weather.Sample(settings, run, target, offset, out float cover, out var cloudLayers);
                        float sun = SunAt(offset);
                        if (!WriteHour(i, sample.Strength, fixedDaylight ? liveSun : sun, sun, cover))
                            return false;

                        float weight = run.Weight(target);
                        values.ForecastUncertainty[i] = weight;
                        if (weight == 0f)
                            continue;

                        ForecastBands.Front? scripted = sample.ActiveFront is WeatherModel.Front front && front.Scripted
                            ? BandFront(front, run, weather.FrontClouds, trial) : (ForecastBands.Front?)null;
                        var (wind, clouds) = ForecastBands.Weather(target, weight, sample.UnclampedBackgroundStrength, cover,
                            cloudLayers.Front, cloudLayers.Shift, !cloudOverride.HasValue, fronts,
                            scripted ?? (sample.WindFront is WeatherModel.Front nearby && nearby.Scripted
                                ? BandFront(nearby, run, weather.FrontClouds, trial) : (ForecastBands.Front?)null),
                            weather.Balance, sample.SlowNoise, sample.SlowWeight);
                        (values.WindLow[i], values.WindHigh[i]) = ForecastBands.WindPower(
                            RegionalWind.RotorWind(wind.Low), RegionalWind.RotorWind(wind.High), peak, values.Wind[i], windPower);
                        (values.SolarUsualLow[i], values.SolarUsualHigh[i]) =
                            ForecastBands.SolarPower(clouds, sun, values.SolarUsual[i], penalty, solarPower);
                    }
                    return true;
                }
                catch (Exception error)
                {
                    LogFailure(error);
                    return false;
                }
            }

            ForecastBands.Front[] PredictedFronts(ForecastRun run, bool frontClouds, bool trial)
            {
                if (!settings.WeatherFronts || !run.Uncertain)
                    return Array.Empty<ForecastBands.Front>();
#if TESTCONTROL
                if (!TestControl.AutomaticFronts)
                    return Array.Empty<ForecastBands.Front>();
#endif
                // Include slots whose fronts can reach these hours after both the forecast
                // shift and the band allowance. The padded horizon spans at most two slots.
                double margin = 2 * ForecastRun.MaxFrontShift + (trial ? WeatherModel.SlowWindTransition : 0);
                double firstHour = ForecastSystem.ForecastHourDay(day, clock, m_Hour + 1);
                double lastHour = ForecastSystem.ForecastHourDay(day, clock, m_Hour + RegionalWeather.Hours - 1);
                uint first = (uint)Math.Max(0, Math.Floor((firstHour - margin) / WeatherModel.FrontSpacing));
                uint last = (uint)Math.Max(0, Math.Floor((lastHour + margin) / WeatherModel.FrontSpacing));
                var fronts = new ForecastBands.Front[last - first + 1];
                for (uint slot = first; slot <= last; slot++)
                    fronts[slot - first] = BandFront(run.PredictFrontForSlot(slot, trial), run, frontClouds, trial);
                return fronts;
            }
        }

        private static ForecastBands.Front BandFront(WeatherModel.Front front, ForecastRun run, bool frontClouds, bool trial) =>
            new ForecastBands.Front(front.StartDay, front.Hold, front.Scripted ? 0 : run.PredictedFrontAllowance(front.StartDay, trial),
                front.PeakStrength, frontClouds ? front.PeakClouds : 0f);
    }
}
