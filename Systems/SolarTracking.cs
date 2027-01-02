using System;
using Game.Settings;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal sealed class SolarTracking
    {
        private const int SamplesPerDay = 1440;
        private readonly (long Day, (float Plant, float Turbine) K)[] m_Days = new (long, (float, float))[8];
        private readonly (float Intensity, float Fixed, float Cap)[] m_Samples = new (float, float, float)[SamplesPerDay];
        private float m_Latitude;
        private int m_DaysPerYear;

        // The sun also stands still while another mod or photo mode sets the time of day.
        internal static bool HasFixedDaylight => SharedSettings.instance?.gameplay?.dayNightVisual == false ||
            Unity.Entities.World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<Game.Simulation.PlanetarySystem>()?.overrideTime == true;

        internal void Clear() => m_DaysPerYear = 0;

        internal (float Plant, float Turbine)? Coefficients(float latitude, float dayOfYear, double clock, int daysPerYear,
            double simulationDay, double offset)
        {
            if (!math.isfinite(latitude) || !math.isfinite(dayOfYear) || !math.isfinite(clock) || daysPerYear <= 0)
                return null;
            if (latitude != m_Latitude || daysPerYear != m_DaysPerYear)
            {
                for (int i = 0; i < m_Days.Length; i++)
                    m_Days[i].Day = long.MinValue;
                m_Latitude = latitude;
                m_DaysPerYear = daysPerYear;
            }

            long dayOffset = (long)Math.Floor(clock + offset);
            long day = (long)Math.Ceiling(simulationDay - clock - 1e-6) + dayOffset;
            int slot = (int)(day & (m_Days.Length - 1));
            if (m_Days[slot].Day == day)
                return m_Days[slot].K;

            double yearPerDay = 365.0 / daysPerYear;
            double startOfDay = dayOfYear + (dayOffset - clock) * yearPerDay;
            double fixedSum = 0, capSum = 0;
            for (int i = 0; i < SamplesPerDay; i++)
            {
                double time = (i + 0.5) / SamplesPerDay;
                var (centre, amplitude) = ForecastSystem.SunElevation(latitude, startOfDay + time * yearPerDay);
                var light = FromSine((float)(centre + amplitude * Math.Cos(2 * Math.PI * (time - 0.5))));
                fixedSum += light.Fixed;
                float cap = SolarLight.TrackingCap(light.Fixed);
                capSum += cap;
                m_Samples[i] = (light.Intensity, light.Fixed, cap);
            }
            var k = (Fit(fixedSum, turbine: false), Fit(math.min(capSum, fixedSum * SolarLight.TurbineGain), turbine: true));
            m_Days[slot] = (day, k);
            return k;
        }

        private float Fit(double target, bool turbine)
        {
            if (target <= 0)
                return 0f;
            float low = 0f, high = SolarLight.MaxTrackingFactor;
            int steps = turbine ? 26 : 22;
            for (int step = 0; step < steps; step++)
            {
                float middle = (low + high) * 0.5f;
                double sum = 0;
                foreach (var (intensity, fixedSun, cap) in m_Samples)
                    sum += SolarLight.TrackingLight(fixedSun, cap, middle * intensity, turbine);
                if (sum < target)
                    low = middle;
                else
                    high = middle;
            }
            return high;
        }

        internal static SolarLight FromSine(float sine, (float, float)? k = null)
        {
            if (!math.isfinite(sine))
                return new SolarLight(float.NaN, float.NaN);
            float s = math.max(0f, sine);
            return new SolarLight(s, math.smoothstep(0f, 0.3f, s), k);
        }
    }
}
