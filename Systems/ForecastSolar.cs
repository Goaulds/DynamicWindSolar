using System;
using Game.Buildings;
using Game.Prefabs;
using Game.Prefabs.Climate;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        internal readonly struct ForecastWeather
        {
            private readonly ClimateSystem m_Climate;
            private readonly ClimatePrefab m_Prefab;
            private readonly SeasonalClimate m_Season;
            private readonly float m_Date;
            private readonly int m_DaysPerYear;
            private readonly float? m_CloudOverride;
            private readonly bool m_SeasonalSunshine;
            internal readonly bool FrontClouds;
            internal readonly WindBalance Balance;

            internal ForecastWeather(ForecastSystem forecast, Settings settings, float? cloudOverride)
                : this(forecast.m_Climate, forecast.m_Prefabs, forecast.m_Weather, forecast.m_Time.daysPerYear,
                    settings, cloudOverride)
            {
            }

            internal ForecastWeather(ClimateSystem climate, PrefabSystem prefabs, WindSystemExtension weather,
                int daysPerYear, Settings settings, float? cloudOverride)
            {
                m_Climate = climate;
                prefabs.TryGetPrefab<ClimatePrefab>(climate.currentClimate, out m_Prefab);
                m_Season = weather.ReadSeasonalClimate();
                m_Date = weather.ClimateDate;
                m_DaysPerYear = daysPerYear;
                Balance = weather.Balance(settings);
                m_CloudOverride = cloudOverride;
                m_SeasonalSunshine = settings.SeasonalSunshine && !FeatureFailures.Disabled(Feature.Solar);
                FrontClouds = !cloudOverride.HasValue && !FeatureFailures.Disabled(Feature.FrontClouds);
            }

            internal float3 SeasonalSample() => m_Season.Sample(m_Date);

            internal float UsualWindStrength(Settings settings) =>
                ForecastWindEvents.UsualWindStrength(settings, m_Season, Balance, UsualWindClouds);

            private float UsualWindClouds(float date) =>
                m_Prefab != null ? m_Climate.SampleClimate(m_Prefab, date).cloudiness : m_Season.Sample(date).z;

            internal float AverageClouds()
            {
                if (!math.isfinite(m_Date))
                    return float.NaN;
                float seasonal = m_Season.Sample(m_Date).z;
                if (m_SeasonalSunshine && math.isfinite(seasonal))
                    return seasonal;
                return m_Prefab != null ? math.saturate(m_Climate.SampleClimate(m_Prefab, m_Date).cloudiness) : seasonal;
            }

            internal WeatherModel.Sample Sample(Settings settings, ForecastRun run, double day, double offset, out float cover) =>
                Sample(settings, run, day, offset, out cover, out _, false);

            internal WeatherModel.Sample Sample(Settings settings, ForecastRun run, double day, double offset,
                out float cover, out (float Background, float Front, float Shift) layers) =>
                Sample(settings, run, day, offset, out cover, out _, false, out layers);

            internal WeatherModel.Sample Sample(Settings settings, ForecastRun run, double day, double offset,
                out float cover, out (float Temperature, float Precipitation) snow, bool sampleSnow) =>
                Sample(settings, run, day, offset, out cover, out snow, sampleSnow, out _);

            private WeatherModel.Sample Sample(Settings settings, ForecastRun run, double day, double offset,
                out float cover, out (float Temperature, float Precipitation) snow, bool sampleSnow,
                out (float Background, float Front, float Shift) layers)
            {
                float date = SeasonalClimate.DateAt(m_Date, offset, m_DaysPerYear);
                float clouds = NaturalCloudAt(date, sampleSnow, out snow);
                float weight = offset > 0 ? run.Weight(day) : 0f;
                var weather = run.EvaluateWeather(day, date, settings, clouds, m_Season, Balance, weight);
                layers = (clouds, FrontClouds ? weather.CloudIncrease : 0f,
                    m_SeasonalSunshine ? m_Season.CloudShift(date) : 0f);
                cover = math.isfinite(clouds)
                    ? math.saturate(math.saturate(layers.Background + layers.Front) + layers.Shift) : float.NaN;
                if (weight != 0 && !m_CloudOverride.HasValue && math.isfinite(cover))
                    cover = run.CloudCover(day, cover, weight);
                return weather;
            }

            internal float NaturalCloudAt(float date) => NaturalCloudAt(date, false, out _);

            private float NaturalCloudAt(float date, bool sampleSnow, out (float Temperature, float Precipitation) snow)
            {
                bool sampleClimate = (sampleSnow || !m_CloudOverride.HasValue) && m_Prefab != null && math.isfinite(date);
                var climate = sampleClimate ? m_Climate.SampleClimate(m_Prefab, date) : default;
                snow = sampleSnow && sampleClimate
                    ? WindSystemExtension.SnowClimate(m_Climate, climate.temperature, climate.precipitation) : (float.NaN, 0f);
                return m_CloudOverride ?? (sampleClimate ? climate.cloudiness : float.NaN);
            }
        }

        private const int SolarOutlookHours = ChartSteps - 1;
        private uint? m_SolarOutlookFrame;
        private double m_NextSolarOutlookRefresh;
        private bool m_SolarOutlookFixedDaylight;
        private (float?, float?, float?) m_SolarOutlookForeignWeather;
        private bool m_SolarOutlookSnow;
        private float? m_SolarOutlookCloudOverride;
        private readonly (SolarLight Light, float Transmission, double Hours)[] m_SolarOutlook =
            new (SolarLight, float, double)[SolarOutlookHours];
        private readonly double[] m_SolarOutlookSamples = new double[SolarOutlookHours];
        private readonly SolarSnow.Outlook m_PanelSnowOutlook = new SolarSnow.Outlook();
        private bool m_SolarOutlookValid;
        private int m_SolarOutlookFirstHour;

        internal readonly struct SolarOutlook
        {
            internal readonly double Average, Max;
            internal readonly int BestStart, BestEnd;

            internal SolarOutlook(double average, double max, int bestStart = -1, int bestEnd = -1)
            {
                Average = average;
                Max = max;
                BestStart = bestStart;
                BestEnd = bestEnd;
            }
        }

        private static bool HasFixedDaylight => SolarTracking.HasFixedDaylight;

        internal static (float? Sine, float Intensity) ReadSolarLight(PlanetarySystem planet)
        {
            const float referenceLux = 110000f;
            var light = planet.SunLight;
            return light.isValid ? (-light.transform.forward.y, light.additionalData.intensity / referenceLux) : (null, 0f);
        }

        private float ReadForecastCloudPenalty(Settings settings) => ReadForecastCloudPenalty(settings, m_ElectricityParameters);

        internal static float ReadForecastCloudPenalty(Settings settings, EntityQuery electricityParameters)
        {
            if (settings.EnhancedSolarLoss && !FeatureFailures.Disabled(Feature.Solar))
                return math.clamp(settings.OvercastSolarLoss, 10, 90) / 100f;
            electricityParameters.CompleteDependency();
            return electricityParameters.CalculateEntityCount() == 1
                ? electricityParameters.GetSingleton<ElectricityParameterData>().m_CloudinessSolarPenalty : 0.1f;
        }

        internal static double SolarOutput(double rated, float efficiency, float sunlight)
        {
            if (efficiency == 0f || sunlight == 0f)
                return 0;
            return math.isfinite(efficiency) && math.isfinite(sunlight)
                ? rated * math.max(0f, efficiency) * math.saturate(sunlight) : double.NaN;
        }

        private static bool HasMissingWorkers(EntityManager entities, Entity entity)
        {
            if (entities.HasBuffer<Efficiency>(entity))
                foreach (var factor in entities.GetBuffer<Efficiency>(entity, true))
                    if (factor.m_Factor == EfficiencyFactor.NotEnoughEmployees && factor.m_Efficiency >= 0f && factor.m_Efficiency < 1f)
                        return true;
            return false;
        }

        private static double ClearSolarOutput(long rated, SolarLight light, int tracked, bool turbine) =>
            light.ClearOutput(rated, TurbineSystem.TrackingShare(tracked, (int)math.min(rated, int.MaxValue)), turbine);

        internal SolarPanelData ReadSolarPanel(Entity entity, int rated, float efficiency, double? measuredOutput,
            int tracked, bool turbine, string trackerStatus, bool inactive, string disconnection)
        {
            double megawatts = rated / UnitsPerMegawatt;
            var (sine, _) = ReadSolarLight(m_Planet);
            float share = TurbineSystem.TrackingShare(tracked, rated);
            var light = sine.HasValue ? m_Weather.CurrentSolarLight(tracked > 0) : default;
            float sun = sine.HasValue ? light.Combined(share, turbine) : float.NaN;
            double height = sine.HasValue ? math.degrees(math.asin(math.clamp(sine.Value, -1f, 1f))) : double.NaN;
            float cover = m_Weather.SolarClouds.Effective;
            float penalty = m_Weather.ReadSolarPenalty();
            float sunlight = WindSystemExtension.SolarFraction(sun, cover, penalty);
            double cloudyOutput = SolarOutput(megawatts, efficiency, sunlight);
            double clearOutput = SolarOutput(megawatts, efficiency, sun);
            double loss = clearOutput - cloudyOutput;
            double lossPercent = clearOutput > 0 ? 100 * loss / clearOutput : double.NaN;
            float snow = m_TurbineSystem.ReadPanelSnow(entity, turbine);
            float snowFactor = SolarSnow.Factor(snow);
            double snowOutput = cloudyOutput * snowFactor;
            bool available = !inactive && disconnection == null;
            double output = available ? measuredOutput / UnitsPerMegawatt ?? snowOutput : 0;
            bool missingWorkers = !turbine && !inactive && disconnection == null && HasMissingWorkers(EntityManager, entity);
            double workerLoss = missingWorkers ? 0 : double.NaN, workerLossPercent = workerLoss;
            if (missingWorkers && sunlight != 0f)
            {
                double fullStaffOutput, currentOutput;
                if (!math.isfinite(sunlight))
                {
                    fullStaffOutput = currentOutput = double.NaN;
                }
                else
                {
                    float factor = TurbineSystem.PlantSolarFactor(light, share, snowFactor);
                    var (current, fullStaff) = m_TurbineSystem.ReadSolarStaffEfficiencies(entity, factor, protectBattery: snow > 0f);
                    float fixedSunlight = WindSystemExtension.SolarFraction(light.Fixed, cover, penalty);
                    fullStaffOutput = SolarOutput(megawatts, fullStaff, fixedSunlight);
                    currentOutput = SolarOutput(megawatts, current, fixedSunlight);
                }
                workerLoss = math.isfinite(fullStaffOutput - currentOutput)
                    ? math.max(0, fullStaffOutput - currentOutput) : double.NaN;
                workerLossPercent = fullStaffOutput > 0 ? 100 * workerLoss / fullStaffOutput : workerLoss;
            }
            string status = inactive || rated == 0 ? Localization.SolarTurnedOff : disconnection ??
                (sine <= 0f ? Localization.SolarNight :
                lossPercent > 60 ? Localization.SolarHeavyClouds :
                output > 0 ? Localization.SolarProducing : string.Empty);
            var outlook = GetSolarOutlook(Mod.Options, rated, available ? efficiency : 0f, tracked, turbine, snow,
                m_TurbineSystem.ReadPanelHeight(entity));

            return new SolarPanelData
            {
                Status = status, TrackerStatus = trackerStatus, SunHeight = height, CloudCover = cover * 100f,
                CloudLoss = loss, CloudLossPercent = lossPercent, Output = output, Rated = available ? megawatts * efficiency : 0,
                SnowCover = m_TurbineSystem.PanelSnowEnabled(Mod.Options, turbine) ? snow * 100f : double.NaN, SnowLoss = cloudyOutput - snowOutput, SnowLossPercent = 100f * (1f - snowFactor),
                WorkerLoss = workerLoss, WorkerLossPercent = workerLossPercent,
                Outlook = outlook
            };
        }

        internal SolarOutlook? GetSolarOutlook(Settings settings, int rated, float efficiency,
            int tracked, bool turbine, float snow, float height)
        {
            if (!m_Loaded || settings == null || m_Costs.SaveInProgress || !math.isfinite(efficiency) || rated <= 0)
                return null;
            if (efficiency == 0f)
                return new SolarOutlook(0, 0);

            uint frame = m_Simulation.frameIndex;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            bool fixedDaylight = HasFixedDaylight;
            bool snowEnabled = m_TurbineSystem.PanelSnowEnabled(settings, turbine: false);
            float? cloudOverride = m_Weather.ForeignCloudOverride;
            var foreignWeather = m_Weather.ForeignWeather;
            bool inputsChanged = frame != m_SolarOutlookFrame || !foreignWeather.Equals(m_SolarOutlookForeignWeather) || fixedDaylight != m_SolarOutlookFixedDaylight ||
                !Nullable.Equals(cloudOverride, m_SolarOutlookCloudOverride);
            if (!m_SolarOutlookFrame.HasValue || frame < m_SolarOutlookFrame.Value || snowEnabled != m_SolarOutlookSnow ||
                fixedDaylight != m_SolarOutlookFixedDaylight ||
                (now >= m_NextSolarOutlookRefresh && (inputsChanged || !m_SolarOutlookValid)))
            {
                m_SolarOutlookValid = RefreshSolarOutlook(settings, frame, fixedDaylight, cloudOverride);
                m_SolarOutlookFrame = frame;
                m_NextSolarOutlookRefresh = now + OpenRefreshSeconds;
                m_SolarOutlookFixedDaylight = fixedDaylight;
                m_SolarOutlookSnow = snowEnabled;
                m_SolarOutlookForeignWeather = foreignWeather;
                m_SolarOutlookCloudOverride = cloudOverride;
            }

            if (!m_SolarOutlookValid)
                return null;
            float share = TurbineSystem.TrackingShare(tracked, rated);
            bool useSnow = m_TurbineSystem.PanelSnowEnabled(settings, turbine);
            double sum = 0, max = 0;
            double previous = 0;
            float correction = m_Weather.SnowHeightCorrection(height);
            var samples = m_SolarOutlookSamples;
            int peak = -1;
            double capacity = rated / UnitsPerMegawatt * efficiency;
            for (int i = 0; i < samples.Length; i++)
            {
                var (light, transmission, hours) = m_SolarOutlook[i];
                if (useSnow)
                    snow = m_PanelSnowOutlook.Advance(snow, previous, hours, correction, tracked > 0);
                previous = hours;
                double sunlight = samples[i] = light.Combined(share, turbine) * transmission * SolarSnow.Factor(useSnow ? snow : 0f);
                if (!math.isfinite(sunlight))
                    return null;
                sum += sunlight;
                if (sunlight > max)
                {
                    max = sunlight;
                    peak = i;
                }
            }
            int start = peak, end = peak;
            if (peak >= 0)
            {
                double threshold = max * 0.9;
                while (start > 0 && samples[start - 1] >= threshold)
                    start--;
                while (end + 1 < samples.Length && samples[end + 1] >= threshold)
                    end++;
                start += m_SolarOutlookFirstHour;
                end += m_SolarOutlookFirstHour;
            }
            return new SolarOutlook(capacity * sum / SolarOutlookHours, capacity * max, start, end);
        }

        private bool RefreshSolarOutlook(Settings settings, uint frame,
            bool fixedDaylight, float? cloudOverride)
        {
            double clock = m_Time.normalizedTime;
            if (!math.isfinite(clock))
                return false;

            clock = math.frac(clock);
            double day = frame / (double)WindSystemExtension.FramesPerDay;
            var run = new ForecastRun(ForecastRun.IndexAt(day, clock), day, clock, m_Weather.FrontSeed, settings.ForecastUncertainty);
            var weather = new ForecastWeather(this, settings, cloudOverride);
            float latitude = math.radians(m_Planet.latitude);
            float dayOfYear = m_Planet.dayOfYear;
            int daysPerYear = m_Time.daysPerYear;
            var fixedSun = fixedDaylight ? m_Weather.CurrentSolarLight(false) : default;
            float penalty = ReadForecastCloudPenalty(settings);
            int firstHour = m_SolarOutlookFirstHour = FirstForecastHour(clock);
            RefreshSnowOutlook(m_PanelSnowOutlook, m_TurbineSystem.PanelSnowEnabled(settings, turbine: false), settings, weather, run, day,
                clock, latitude, dayOfYear, daysPerYear, fixedDaylight, fixedSun, penalty);
            // Use the chart's next 24 whole hours. It also draws a 25th bar beyond the outlook window.
            for (int i = 0; i < SolarOutlookHours; i++)
            {
                double sampleDay = ForecastHourDay(day, clock, firstHour + i);
                double offset = sampleDay - day;
                var light = fixedDaylight ? fixedSun : ForecastLight(latitude, dayOfYear, clock, daysPerYear,
                    day, offset, settings.SunTracking);
                weather.Sample(settings, run, sampleDay, offset, out float cover);
                float transmission = light.Fixed == 0f ? 1f : WindSystemExtension.SolarFraction(1f, cover, penalty);
                if (!math.isfinite(light.Fixed) || !math.isfinite(transmission))
                    return false;
                m_SolarOutlook[i] = (light, transmission, offset * 24);
            }
            return true;
        }

        private static void RefreshSnowOutlook(SolarSnow.Outlook outlook, bool enabled, Settings settings,
            ForecastWeather weather, ForecastRun run, double day, double clock, float latitude, float dayOfYear,
            int daysPerYear, bool fixedDaylight, SolarLight fixedSun, float penalty, double days = 1)
        {
            outlook.StepCount = enabled ? math.min(outlook.WeatherSteps.Length, (int)math.ceil(days * SolarSnow.StepsPerDay)) : 0;
            for (int i = 0; i < outlook.StepCount; i++)
            {
                double offset = (i + 0.5) / SolarSnow.StepsPerDay;
                weather.Sample(settings, run, day + offset, offset, out float clouds, out var snow, true);
                var light = fixedDaylight ? fixedSun : SolarTracking.FromSine(
                    ForecastSunSine(latitude, dayOfYear, clock, daysPerYear, offset));
                outlook.WeatherSteps[i] = new SolarSnow.Weather(snow.Temperature, snow.Precipitation, light,
                    WindSystemExtension.SolarFraction(1f, clouds, penalty));
            }
        }
    }
}
