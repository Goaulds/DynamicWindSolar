using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal static class SolarSnow
    {
        internal const int StepsPerDay = 48;
        internal const double StepHours = 24.0 / StepsPerDay;

        internal static float Factor(float cover) => 1f - 0.8f * math.saturate(cover);

        internal readonly struct Weather
        {
            internal readonly float Temperature;
            internal readonly float Precipitation;
            private readonly float m_Light;

            internal Weather(float temperature, float precipitation, SolarLight light, float transmission)
            {
                Temperature = temperature;
                Precipitation = math.isfinite(precipitation) ? math.saturate(precipitation) : 0f;
                m_Light = light.Sine > 0f && math.isfinite(light.Intensity * transmission)
                    ? math.saturate(light.Intensity * transmission) : 0f;
            }

            internal bool Snowing(float heightCorrection) =>
                math.isfinite(Temperature) && Temperature - heightCorrection <= 0f && Precipitation > 0f;

            internal float Advance(float cover, double hours, float heightCorrection, bool tracked)
            {
                float temperature = Temperature - heightCorrection;
                float growth = Snowing(heightCorrection) ? Precipitation / 6f : 0f;
                float melt = math.isfinite(temperature) ? math.max(0f, temperature) / 15f : 0f;
                // Fresh snow keeps the panels covered, so sunlight clears them only once the snowfall eases.
                float clearing = Snowing(heightCorrection) ? 1f - math.saturate(Precipitation * 10f) : 1f;
                float removal = (m_Light / 8f * clearing + melt) * (tracked ? 2f : 1f);
                return math.saturate(cover + (float)(hours * (growth - removal)));
            }
        }

        // A shared half-hour weather grid keeps every forecast consumer on the same timeline.
        internal sealed class Outlook
        {
            internal readonly Weather[] WeatherSteps;
            internal int StepCount;

            internal Outlook(int days = 1) => WeatherSteps = new Weather[days * StepsPerDay];

            internal float Advance(float cover, double fromHours, double toHours, float heightCorrection, bool tracked)
            {
                double end = math.min(toHours, StepCount * StepHours);
                while (fromHours < end)
                {
                    int step = (int)(fromHours / StepHours);
                    double next = math.min(end, (step + 1) * StepHours);
                    cover = WeatherSteps[step].Advance(cover, next - fromHours, heightCorrection, tracked);
                    fromHours = next;
                }
                return cover;
            }
        }
    }
}
