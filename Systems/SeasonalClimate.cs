using System.IO;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal sealed class SeasonalClimate
    {
        private readonly float3[] m_Months = new float3[WindClimateData.Months];
        private float m_Latitude;
        private float m_Longitude;
        private bool m_Loaded;
        private bool m_HasLocation;
        private float m_MeanClouds;
#if TESTCONTROL
        private int m_KnownPoint;

        internal (string Name, float Kilometres) SurveySource => m_HasLocation
            ? WindClimateData.SurveySource(m_Latitude, m_Longitude, m_KnownPoint)
            : ("generic wind", float.NaN);
#endif

        internal void Reset() => m_Loaded = false;

        internal void UpdateLocation(float latitude, float longitude)
        {
            if (m_Loaded && m_Latitude.Equals(latitude) && m_Longitude.Equals(longitude))
                return;

            m_Loaded = true;
            m_Latitude = latitude;
            m_Longitude = longitude;
            m_HasLocation = WindClimateData.TryGet(latitude, longitude, m_Months
#if TESTCONTROL
                , out m_KnownPoint
#endif
                );
            m_MeanClouds = 0f;
            if (m_HasLocation)
            {
                foreach (var month in m_Months)
                    m_MeanClouds += month.z;
                m_MeanClouds /= m_Months.Length;
            }
        }

        internal static float WrapDate(double date) =>
            math.isfinite(date) ? math.frac((float)math.frac(date)) : float.NaN;

        internal static float DateAt(float date, double dayOffset, int daysPerYear) =>
            daysPerYear > 0 ? WrapDate(date + dayOffset / daysPerYear) : float.NaN;

        internal float3 Sample(float date)
        {
            if (!math.isfinite(date))
                return new float3(1f, 0f, float.NaN);
            if (!m_HasLocation)
            {
                // Wind peaks in midwinter: January in the north, July in the south.
                float winter = m_Latitude < 0f ? 0.54f : 0.04f;
                return new float3(1f + 0.12f * math.cos(2f * math.PI * (date - winter)), 0f, float.NaN);
            }

            float month = date * m_Months.Length - 0.5f;
            int left = (int)math.floor(month);
            float blend = math.smoothstep(0f, 1f, math.frac(month));
            int first = (left + m_Months.Length) % m_Months.Length;
            int second = (first + 1) % m_Months.Length;
            return math.lerp(m_Months[first], m_Months[second], blend);
        }

        internal float CloudShift(float date)
        {
            float clouds = Sample(date).z;
            return math.isfinite(clouds) ? clouds - m_MeanClouds : 0f;
        }

        internal void WriteReport(TextWriter report)
        {
            report.WriteLine("Seasonal climate | latitude={0:R}, longitude={1:R}, source={2}, annual mean clouds={3:R}",
                m_Latitude, m_Longitude, m_HasLocation ? "NASA POWER" : "generic wind", m_HasLocation ? m_MeanClouds : float.NaN);
            for (int i = 0; i < m_Months.Length; i++)
            {
                var month = m_HasLocation ? m_Months[i] : Sample((i + 0.5f) / m_Months.Length);
                report.WriteLine("Month {0} | strength={1:R}, clockwise degrees={2:R}, mean clouds={3:R}",
                    i + 1, month.x, month.y, month.z);
            }
        }
    }
}
