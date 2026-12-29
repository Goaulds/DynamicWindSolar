using System;
using Game.Prefabs;
using Game.Prefabs.Climate;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class WindSystemExtension
    {
        internal bool Loaded => m_Loaded;

        internal float SnowHeightCorrection(float height) => math.isfinite(height)
            ? (height - m_Climate.temperatureBaseHeight) * m_Climate.snowTemperatureHeightScale : 0f;

        // Other mods set weather through overrides, which the plain values and SampleClimate(prefab, date) ignore.
        internal static (float Temperature, float Precipitation) SnowClimate(Game.Simulation.ClimateSystem climate, float temperature, float precipitation) =>
            (climate.temperature.overrideState ? climate.temperature.overrideValue : temperature,
                climate.precipitation.overrideState ? climate.precipitation.overrideValue : precipitation);

        // Weather and time set by other mods, to notice changes while the game is paused.
        internal (float? Temperature, float? Precipitation, float? Time) ForeignWeather => (
            m_Climate.temperature.overrideState ? m_Climate.temperature.overrideValue : (float?)null,
            m_Climate.precipitation.overrideState ? m_Climate.precipitation.overrideValue : (float?)null,
            m_Planet.overrideTime ? m_Planet.time : (float?)null);

        internal SolarSnow.Weather ReadLiveSolarSnow()
        {
            float temperature = m_Climate.temperature;
#if TESTCONTROL
            temperature = TestControl.Temperature ?? temperature;
#endif
            var light = CurrentSolarLight(false);
            return new SolarSnow.Weather(temperature, m_Climate.precipitation, light,
                light.Sine > 0f ? ApplySolarCover(1f) : 1f);
        }

        internal void ReadSolarSnowHistory(SolarSnow.Weather[] history)
        {
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            if (!prefabs.TryGetPrefab<ClimatePrefab>(m_Climate.currentClimate, out var prefab) ||
                m_Time.daysPerYear <= 0 || !math.isfinite(ClimateDate))
            {
                Array.Clear(history, 0, history.Length);
                return;
            }

            var settings = Mod.Options;
            float latitude = math.radians(m_Planet.latitude);
            float dayOfYear = m_Planet.dayOfYear;
            double clock = math.frac((double)m_Time.normalizedTime);
            float date = ClimateDate;
            int daysPerYear = m_Time.daysPerYear;
            bool fixedDaylight = SolarTracking.HasFixedDaylight;
            var fixedLight = fixedDaylight ? CurrentSolarLight(false) : default;
            var season = ReadSeasonalClimate();
            bool seasonal = settings.SeasonalSunshine && !FeatureFailures.Disabled(Feature.Solar);
            float penalty = ReadSolarPenalty();
            for (int i = 0; i < history.Length; i++)
            {
                double offset = (i + 0.5) / history.Length - 1;
                float sampleDate = SeasonalClimate.DateAt(date, offset, daysPerYear);
                var climate = m_Climate.SampleClimate(prefab, sampleDate);
                var light = fixedDaylight ? fixedLight : SolarTracking.FromSine(
                    ForecastSystem.ForecastSunSine(latitude, dayOfYear, clock, daysPerYear, offset));
                float clouds = climate.cloudiness + (seasonal ? season.CloudShift(sampleDate) : 0f);
                var snow = SnowClimate(m_Climate, climate.temperature, climate.precipitation);
                history[i] = new SolarSnow.Weather(snow.Temperature, snow.Precipitation, light,
                    SolarFraction(1f, clouds, penalty));
            }
        }

#if TESTCONTROL
        internal long GameHour
        {
            get
            {
                double clock = math.frac((double)m_Time.normalizedTime);
                double day = m_Simulation.frameIndex / (double)FramesPerDay;
                return (long)Math.Ceiling(day - clock - 1e-6) * 24 + (int)(clock * 24);
            }
        }
#endif
    }
}
